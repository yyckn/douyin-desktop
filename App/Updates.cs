using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using Windows.UI.Notifications;

namespace MyDouyin;
public sealed partial class MainWindow
{
    static readonly Version CurrentBuild=new(typeof(App).Assembly.GetName().Version!.ToString(3));
    static readonly UpdateSources updates=new(new HttpClient());
    Release? available;
    string? installed;
    bool downloading,asking;
    bool updateWindowActive,pendingAutoUpdate;
    TextBlock? lastCheckHint;
    string LastCheckLabel => "上次检查时间："+(prefs.LastUpdateCheck?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")??"尚未检查");
    int generation;
    readonly CancellationTokenSource updateLifetime=new();

    void UpdateChannelChanged()
    {
        if(downloading||installed!=null)return;
        generation++;
        pendingAutoUpdate=false;
        available=null;
        UpdateEntry.Visibility=Visibility.Collapsed;
        if(prefs.CheckUpdates) _=CheckRelease(false);
    }

    void StartPendingUpdate()
    {
        if(!pendingAutoUpdate || closing || !updateWindowActive || asking || downloading ||
            !prefs.CheckUpdates || !prefs.SilentUpdates || available is not {} update)return;
        pendingAutoUpdate=false;
        Run(()=>InstallUpdate(update));
    }

    void ShowUpdateStatus(string status,int? percent=null)
    {
        UpdateStatus.Text=status;
        UpdatePercent.Text=percent.HasValue?$"{percent}%":"";
        UpdatePercent.Visibility=Show(percent.HasValue);
        var label=percent.HasValue?$"{status} {percent}%":status;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UpdateEntry,label);
        ToolTipService.SetToolTip(UpdateEntry,label);
        UpdateEntry.Visibility=Visibility.Visible;
    }

    async Task CheckRelease(bool manual)
    {
        if(installed!=null || downloading){if(manual) Toast(installed==null?"正在更新":"重启后即可使用新版");return;}
        var token=updateLifetime.Token;
        int check=++generation;
        try
        {
            var best=await updates.Find(prefs.PreviewUpdates,prefs.UpdateSource,token);
            if(best!=null && best.Number<=CurrentBuild)best=null;
            if(check!=generation||downloading||installed!=null||token.IsCancellationRequested||!manual&&!prefs.CheckUpdates)return;
            prefs.LastUpdateCheck=DateTimeOffset.UtcNow;
            prefs.Save();
            if(lastCheckHint!=null)lastCheckHint.Text=LastCheckLabel;
            available=best;
            pendingAutoUpdate=false;
            if(best==null)
            {
                UpdateEntry.Visibility=Visibility.Collapsed;
                if(manual)Toast("没有可用的新版本");
                return;
            }
            ShowUpdateStatus("发现新版本");
            if(manual) await AskUpdate();
            else if(prefs.SilentUpdates)
            {
                pendingAutoUpdate=true;
                StartPendingUpdate();
            }
        }
        catch(Exception ex){Debug.WriteLine(ex.Message);if(manual&&!closing&&check==generation)Toast("检查更新失败，请检查网络或更新源");}
    }

    async Task AskUpdate()
    {
        if(installed!=null || available is not {} update || downloading || asking)return;
        pendingAutoUpdate=false;
        asking=true;
        try
        {
            var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="发现新版本",
                Content=$"抖音 Desktop {update.Tag}{(update.Preview?"（预览版）":"")}，约 {update.Size/1048576d:F1} MB。是否下载并安装？当前窗口可继续使用，重启后生效。",
                PrimaryButtonText="下载并安装",CloseButtonText="稍后再说"};
            if(await dialog.ShowAsync()==ContentDialogResult.Primary && available==update)await InstallUpdate(update);
        }
        finally{asking=false;}
    }

    void UpdateProgress(string status,long bytes,long total,bool first=false)
    {
        try
        {
            var progress=new NotificationData();
            progress.Values["state"]=status;
            progress.Values["value"]=(bytes/(double)Math.Max(total,1)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            progress.Values["amount"]=$"{bytes/1048576d:F1} / {total/1048576d:F1} MB";
            if(!first && notifier?.Update(progress,"update","updates")==NotificationUpdateResult.Succeeded)return;
            var xml=new Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml("<toast><visual><binding template='ToastGeneric'><text>抖音 Desktop 更新</text><progress value='{value}' status='{state}' valueStringOverride='{amount}'/></binding></visual></toast>");
            notifier?.Show(new ToastNotification(xml){Tag="update",Group="updates",Data=progress,SuppressPopup=!first});
        }
        catch(Exception ex){Debug.WriteLine(ex.Message);}
    }

    async Task InstallUpdate(Release update)
    {
        if(downloading||installed!=null||available!=update)return;
        downloading=true;
        pendingAutoUpdate=false;
        int operation=++generation;
        var token=updateLifetime.Token;
        string folder=Path.Combine(App.Folder,"Updates",Guid.NewGuid().ToString("N"));
        string file=Path.Combine(folder,"Setup.exe");
        long bytes=0;
        try
        {
            Directory.CreateDirectory(folder);
            bool installing=false;
            ShowUpdateStatus("正在下载新版本",0);
            UpdateProgress("正在下载 "+update.Tag,0,update.Size,true);
            var progress=new Progress<(string Source,long Bytes)>(p=>{
                if(!downloading || token.IsCancellationRequested || operation!=generation || installing)return;
                bytes=p.Bytes;
                ShowUpdateStatus("正在下载新版本",(int)Math.Min(99,bytes*100/update.Size));
                UpdateProgress($"正在下载 {update.Tag} · {p.Source}",bytes,update.Size);
            });
            await updates.Download(update,prefs.UpdateSource,file,progress,token);
            installing=true;
            bytes=update.Size;
            token.ThrowIfCancellationRequested();
            if(update.Preview&&!prefs.PreviewUpdates)
            {
                available=null;
                UpdateEntry.Visibility=Visibility.Collapsed;
                UpdateProgress("已取消预览版更新",bytes,update.Size);
                return;
            }
            string target=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","MyDouyin.WinUI-"+update.Number);
            string exe=Path.Combine(target,"MyDouyin.exe");
            ShowUpdateStatus("正在安装新版本");
            UpdateProgress("正在安装",bytes,update.Size);
            using var setup=Process.Start(new ProcessStartInfo(file,"/S /D="+target){UseShellExecute=false,WorkingDirectory=folder})!;
            await setup.WaitForExitAsync();
            if(setup.ExitCode!=0||!File.Exists(exe)||!Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion,out var actual)||actual.ToString(3)!=update.Number.ToString(3))
                throw new InvalidDataException("未能确认新版本安装成功");
            installed=exe;
            ShowUpdateStatus("重启以完成更新");
            UpdateProgress("安装完成，重启后生效",bytes,update.Size);
            UpdateBar.Title="已自动安装新版本，重启后生效";
            UpdateBar.IsOpen=true;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex)
        {
            App.Report(ex);
            ShowUpdateStatus("更新失败，重试");
            UpdateProgress("更新失败",bytes,update.Size,true);
            Toast(ex is InvalidDataException ? ex.Message : "更新失败，请重试");
        }
        finally
        {
            downloading=false;
            try{File.Delete(file);Directory.Delete(folder);}catch(Exception ex){Debug.WriteLine(ex.Message);}
        }
    }

    void RestartUpdatedApp(object sender,RoutedEventArgs args) => LaunchInstalledUpdate();

    void LaunchInstalledUpdate()
    {
        if(installed==null||!File.Exists(installed))return;
        var start=new ProcessStartInfo(installed,"--restart-after "+Environment.ProcessId)
            {UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(installed)!};
        try{Process.Start(start);Close();}catch(Exception ex){Error(ex);}
    }
}
