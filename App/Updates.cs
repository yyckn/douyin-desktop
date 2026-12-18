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
    int generation;
    readonly CancellationTokenSource updateLifetime=new();

    async Task CheckRelease(bool manual)
    {
        if(installed!=null || downloading){if(manual) Toast(installed==null?"正在更新":"重启后即可使用新版");return;}
        var token=updateLifetime.Token;
        int check=++generation;
        try
        {
            var best=await updates.Find(prefs.PreviewUpdates,token);
            if(best!=null && best.Number<=CurrentBuild)best=null;
            if(check!=generation||downloading||installed!=null||token.IsCancellationRequested||!manual&&!prefs.CheckUpdates)return;
            available=best;
            UpdateEntry.Visibility=Show(best!=null);
            if(best==null){if(manual)Toast("没有可用的新版本");return;}
            if(manual) await AskUpdate();
            else if(prefs.SilentUpdates) await InstallUpdate(best);
        }
        catch(Exception ex){Debug.WriteLine(ex.Message);if(manual&&!closing&&check==generation)Toast("检查更新失败，请检查网络或更新源");}
    }

    async Task AskUpdate()
    {
        if(available is not {} update || downloading || asking || installed!=null)return;
        asking=true;
        try
        {
            var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="检测到新版本",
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
        var token=updateLifetime.Token;
        string folder=Path.Combine(App.Folder,"Updates",Guid.NewGuid().ToString("N"));
        string file=Path.Combine(folder,"Setup.exe");
        long bytes=0;
        try
        {
            Directory.CreateDirectory(folder);
            UpdateEntry.Content="正在下载更新";
            UpdateProgress("正在下载 "+update.Tag,0,update.Size,true);
            var progress=new Progress<(string Source,long Bytes)>(p=>{
                if(!downloading || token.IsCancellationRequested || bytes==update.Size)return;
                bytes=p.Bytes;
                UpdateProgress($"正在下载 {update.Tag} · {p.Source}",bytes,update.Size);
            });
            await updates.Download(update,prefs.UpdateSource,file,progress,token);
            bytes=update.Size;
            token.ThrowIfCancellationRequested();
            if(update.Preview&&!prefs.PreviewUpdates)return;
            string target=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","MyDouyin.WinUI-"+update.Number);
            string exe=Path.Combine(target,"MyDouyin.exe");
            UpdateEntry.Content="正在安装更新";
            UpdateProgress("正在安装",bytes,update.Size);
            using var setup=Process.Start(new ProcessStartInfo(file,"/S /D="+target){UseShellExecute=false,WorkingDirectory=folder})!;
            await setup.WaitForExitAsync();
            if(setup.ExitCode!=0||!File.Exists(exe)||!Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion,out var actual)||actual.ToString(3)!=update.Number.ToString(3))
                throw new InvalidDataException("未能确认新版本安装成功");
            installed=exe;
            UpdateEntry.Visibility=Visibility.Collapsed;
            UpdateProgress("安装完成，重启后生效",bytes,update.Size);
            UpdateBar.Title="已自动安装新版本，重启后生效";
            UpdateBar.IsOpen=true;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex)
        {
            App.Report(ex);
            UpdateProgress("更新失败",bytes,update.Size,true);
            Toast(ex is InvalidDataException ? ex.Message : "更新失败，请重试");
        }
        finally
        {
            downloading=false;
            UpdateEntry.Content="检测到新版本";
            try{File.Delete(file);Directory.Delete(folder);}catch(Exception ex){Debug.WriteLine(ex.Message);}
        }
    }

    void RestartUpdatedApp(object sender,RoutedEventArgs args)
    {
        if(installed==null||!File.Exists(installed))return;
        var start=new ProcessStartInfo(installed,"--restart-after "+Environment.ProcessId)
            {UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(installed)!};
        try{Process.Start(start);Close();}catch(Exception ex){Error(ex);}
    }
}
