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
    bool downloading;
    enum UpdateStage { Available, Downloading, Installing, Installed, Failed }
    UpdateStage updateStage;
    int updatePercent;
    ContentDialog? updateDialog;
    bool updateWindowActive,pendingAutoUpdate;
    TextBlock? lastCheckHint;
    string LastCheckLabel => "上次检查时间："+(prefs.LastUpdateCheck?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")??"尚未检查");
    int generation;
    readonly CancellationTokenSource updateLifetime=new();

    readonly DispatcherTimer updateTimer=new(){Interval=TimeSpan.FromMinutes(60)};
    bool checkingRelease;

    void ScheduleUpdateChecks()
    {
        updateTimer.Stop();
        if(!prefs.CheckUpdates || closing || installed!=null)return;
        updateTimer.Start();
        _=CheckRelease(false);
    }

    void CheckAutomatically()
    {
        if(!prefs.CheckUpdates || closing || checkingRelease || downloading || installed!=null ||
            updateDialog!=null || updateDemo!=null || (pendingAutoUpdate && prefs.SilentUpdates))return;
        _=CheckRelease(false);
    }

    void UpdateChannelChanged()
    {
        if(downloading||installed!=null)return;
        generation++;
        pendingAutoUpdate=false;
        available=null;
        UpdateEntry.Visibility=Visibility.Collapsed;
        ScheduleUpdateChecks();
    }

    void StartPendingUpdate()
    {
        if(updateDemo!=null || !pendingAutoUpdate || closing || !updateWindowActive || updateDialog!=null || downloading ||
            !prefs.CheckUpdates || !prefs.SilentUpdates || available is not {} update)return;
        pendingAutoUpdate=false;
        Run(()=>InstallUpdate(update));
    }

    void ShowUpdateStatus(UpdateStage stage,int percent=0)
    {
        if(UpdateEntry.Visibility==Visibility.Visible && updateStage==stage && updatePercent==percent)return;
        updateStage=stage;
        updatePercent=percent;
        RenderUpdateEntry(stage,percent);
        RefreshUpdateDialog();
    }

    string compactUpdateLabel="发现新版本";
    void RenderUpdateEntry(UpdateStage stage,int percent)
    {
        compactUpdateLabel=stage switch
        {
            UpdateStage.Downloading=>$"下载{percent}%",
            UpdateStage.Installing=>"安装中",
            UpdateStage.Installed=>"重启更新",
            UpdateStage.Failed=>"更新失败",
            _=>"发现新版本"
        };
        if(prefs.StackedNavigation)UpdateEntry.Content=compactUpdateLabel;
        UpdateStatus.Text=stage switch
        {
            UpdateStage.Downloading=>"正在下载新版本",
            UpdateStage.Installing=>"正在安装新版本",
            UpdateStage.Installed=>"重启以完成更新",
            UpdateStage.Failed=>"更新失败，重试",
            _=>"发现新版本"
        };
        UpdatePercent.Text=stage==UpdateStage.Downloading ? $"{percent}%" : "";
        UpdatePercent.Visibility=Show(stage==UpdateStage.Downloading);
        var label=stage==UpdateStage.Downloading ? $"{UpdateStatus.Text} {UpdatePercent.Text}" : UpdateStatus.Text;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UpdateEntry,label);
        ToolTipService.SetToolTip(UpdateEntry,label);
        UpdateEntry.Visibility=Visibility.Visible;
    }

    void RefreshUpdateDialog()
    {
        if(updateDialog is not {} dialog || available is not {} update)return;
        var (status,action,close)=updateStage switch
        {
            UpdateStage.Downloading=>($"正在下载新版本，已完成 {updatePercent}%。关闭此窗口后将继续下载。","","关闭"),
            UpdateStage.Installing=>("正在安装新版本，安装期间可以继续使用应用。","","关闭"),
            UpdateStage.Installed=>("新版本已安装，重启应用后生效。","立即重启","稍后重启"),
            UpdateStage.Failed=>("更新失败，请检查网络或更新源后重试。","重试","关闭"),
            _=>("是否下载并安装？安装期间可以继续使用应用，重启后生效。","下载并安装","稍后再说")
        };
        dialog.Content=$"抖音 Desktop {update.Tag}{(update.Preview?"（预览版）":"")} · {update.Size/1048576d:F1} MB\n\n{status}";
        dialog.PrimaryButtonText=action;
        dialog.CloseButtonText=close;
    }

    async Task CheckRelease(bool manual)
    {
        if(installed!=null || downloading){if(manual) await AskUpdate();return;}
        var token=updateLifetime.Token;
        int check=++generation;
        checkingRelease=true;
        try
        {
            var best=await updates.Find(prefs.PreviewUpdates,prefs.UpdateSource,token);
            if(best!=null && best.Number<=CurrentBuild)best=null;
            if(check!=generation||downloading||installed!=null||token.IsCancellationRequested||!manual&&!prefs.CheckUpdates)return;
            StopUpdateDemo();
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
            ShowUpdateStatus(UpdateStage.Available);
            if(manual) await AskUpdate();
            else if(prefs.SilentUpdates)
            {
                pendingAutoUpdate=true;
                StartPendingUpdate();
            }
        }
        catch(Exception ex){Debug.WriteLine(ex.Message);if(manual&&!closing&&check==generation)Toast("检查更新失败，请检查网络或更新源");}
        finally{if(check==generation)checkingRelease=false;}
    }

    async Task AskUpdate()
    {
        if(updateDemo!=null){Toast("正在模拟更新，不会下载或安装文件");return;}
        if(available is not {} update || updateDialog!=null)return;
        pendingAutoUpdate=false;
        updateDialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="新版本"};
        ContentDialogResult result;
        try
        {
            RefreshUpdateDialog();
            result=await updateDialog.ShowAsync();
        }
        finally{updateDialog=null;}
        if(result!=ContentDialogResult.Primary || available!=update || closing)return;
        if(installed!=null) LaunchInstalledUpdate();
        else await InstallUpdate(update);
    }

    void UpdateProgress(string status,long bytes,long total,bool first=false,bool demo=false)
    {
        try
        {
            string tag=demo ? "update-demo" : "update";
            var progress=new NotificationData();
            progress.Values["state"]=status;
            progress.Values["value"]=(bytes/(double)Math.Max(total,1)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            progress.Values["amount"]=$"{bytes/1048576d:F1} / {total/1048576d:F1} MB";
            if(!first && notifier?.Update(progress,tag,"updates")==NotificationUpdateResult.Succeeded)return;
            var xml=new Windows.Data.Xml.Dom.XmlDocument();
            var title=demo ? "抖音 Desktop 更新（模拟测试）" : "抖音 Desktop 更新";
            xml.LoadXml($"<toast><visual><binding template='ToastGeneric'><text>{title}</text><progress value='{{value}}' status='{{state}}' valueStringOverride='{{amount}}'/></binding></visual></toast>");
            notifier?.Show(new ToastNotification(xml){Tag=tag,Group="updates",Data=progress,SuppressPopup=!first});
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
            ShowUpdateStatus(UpdateStage.Downloading);
            UpdateProgress("正在下载 "+update.Tag,0,update.Size,true);
            var progress=new Progress<(string Source,long Bytes)>(p=>{
                if(!downloading || token.IsCancellationRequested || operation!=generation || installing)return;
                bytes=p.Bytes;
                ShowUpdateStatus(UpdateStage.Downloading,(int)Math.Min(99,bytes*100/update.Size));
                UpdateProgress($"正在下载 {update.Tag} · {p.Source}",bytes,update.Size);
            });
            await updates.Download(update,prefs.UpdateSource,file,progress,token);
            installing=true;
            bytes=update.Size;
            token.ThrowIfCancellationRequested();
            if(update.Preview&&!prefs.PreviewUpdates)
            {
                available=null;
                updateDialog?.Hide();
                UpdateEntry.Visibility=Visibility.Collapsed;
                UpdateProgress("已取消预览版更新",bytes,update.Size);
                return;
            }
            string target=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","MyDouyin.WinUI-"+update.Number);
            string exe=Path.Combine(target,"MyDouyin.exe");
            ShowUpdateStatus(UpdateStage.Installing);
            UpdateProgress("正在安装",bytes,update.Size);
            using var setup=Process.Start(new ProcessStartInfo(file,"/S /D="+target){UseShellExecute=false,WorkingDirectory=folder})!;
            await setup.WaitForExitAsync();
            if(setup.ExitCode!=0||!File.Exists(exe)||!Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion,out var actual)||actual.ToString(3)!=update.Number.ToString(3))
                throw new InvalidDataException("未能确认新版本安装成功");
            using(var pe=new System.Reflection.PortableExecutable.PEReader(File.OpenRead(exe)))
            {
                var machine=pe.PEHeaders.CoffHeader.Machine;
                if(machine!=(UpdateSources.Arch=="arm64" ? System.Reflection.PortableExecutable.Machine.Arm64 : System.Reflection.PortableExecutable.Machine.Amd64))
                    throw new InvalidDataException("安装后的程序架构不匹配");
            }
            installed=exe;
            updateTimer.Stop();
            ShowUpdateStatus(UpdateStage.Installed);
            UpdateProgress("安装完成，重启后生效",bytes,update.Size);
            UpdateBar.Title="已自动安装新版本，重启后生效";
            UpdateBar.IsOpen=true;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex)
        {
            App.Report(ex);
            ShowUpdateStatus(UpdateStage.Failed);
            UpdateProgress("更新失败",bytes,update.Size,true);
            Toast(ex is InvalidDataException ? ex.Message : "更新失败，请重试");
        }
        finally
        {
            downloading=false;
            try{File.Delete(file);Directory.Delete(folder);}catch(Exception ex){Debug.WriteLine(ex.Message);}
        }
    }

    const string DemoHint="仅模拟更新流程，不会实际下载、安装或重启。";
    CancellationTokenSource? updateDemo;
    void StopUpdateDemo()=>updateDemo?.Cancel();

    async Task RunUpdateDemo(Button button,TextBlock status,ProgressBar progress)
    {
        if(updateDemo!=null || downloading || installed!=null || updateDialog!=null || pendingAutoUpdate)
        {
            Toast("请先完成当前更新再测试");
            return;
        }
        using var demo=CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        var token=demo.Token;
        var previous=UpdateEntry.Visibility;
        var oldTitle=UpdateBar.Title;
        var restart=(Button)UpdateBar.ActionButton;
        var oldAction=restart.Content;
        updateDemo=demo;
        button.Content="停止测试";
        const long mb=1024*1024;
        void Stage(UpdateStage stage,int percent=0)
        {
            token.ThrowIfCancellationRequested();
            RenderUpdateEntry(stage,percent);
            status.Text="模拟测试 · "+UpdateStatus.Text+" "+UpdatePercent.Text;
        }
        using var registration=token.Register(Reset);
        try
        {
            Stage(UpdateStage.Available);
            await Task.Delay(2000,token);
            progress.Visibility=Visibility.Visible;
            for(int percent=0;percent<=100;percent++)
            {
                Stage(UpdateStage.Downloading,percent);
                progress.Value=percent;
                if(percent%5==0)UpdateProgress("正在下载",percent*mb,100*mb,percent==0,demo:true);
                await Task.Delay(40,token);
            }
            Stage(UpdateStage.Installing);
            progress.IsIndeterminate=true;
            UpdateProgress("正在安装",100*mb,100*mb,demo:true);
            await Task.Delay(3000,token);
            Stage(UpdateStage.Installed);
            progress.Visibility=Visibility.Collapsed;
            UpdateProgress("安装完成，重启后生效",100*mb,100*mb,demo:true);
            UpdateBar.Title="（模拟测试）已自动安装新版本，重启后生效";
            restart.Content="模拟重启";
            UpdateBar.IsOpen=true;
            await Task.Delay(3000,token);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) {}
        finally { Reset(); }

        void Reset()
        {
            if(updateDemo==demo)
            {
                updateDemo=null;
                try{ToastNotificationManager.History.Remove("update-demo","updates",DownloadAppId);}
                catch(Exception ex){Debug.WriteLine(ex.Message);}
                if(!closing)
                {
                    button.Content="开始测试";
                    status.Text=DemoHint;
                    progress.IsIndeterminate=false;
                    progress.Visibility=Visibility.Collapsed;
                    progress.Value=0;
                    UpdateBar.IsOpen=false;
                    UpdateBar.Title=oldTitle;
                    restart.Content=oldAction;
                    RenderUpdateEntry(updateStage,updatePercent);
                    UpdateEntry.Visibility=previous;
                }
            }
        }
    }

    void RestartUpdatedApp(object sender,RoutedEventArgs args)
    {
        if(updateDemo!=null){StopUpdateDemo();return;}
        LaunchInstalledUpdate();
    }

    void LaunchInstalledUpdate()
    {
        if(installed==null||!File.Exists(installed))return;
        var start=new ProcessStartInfo(installed,"--restart-after "+Environment.ProcessId)
            {UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(installed)!};
        try{Process.Start(start);Close();}catch(Exception ex){Error(ex);}
    }
}
