using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using Windows.UI.Notifications;

namespace MyDouyin;
public sealed partial class MainWindow
{
    static readonly Version CurrentBuild=new(typeof(App).Assembly.GetName().Version!.ToString(3));
    static readonly HttpClient updates=new(){Timeout=TimeSpan.FromMinutes(3)};
    record Release(Version Number,string Tag,string Url,long Size,string Hash,bool Preview);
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
            using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.github.com/repos/yyckn/douyin-desktop/releases?per_page=100");
            request.Headers.UserAgent.ParseAdd("Douyin-Desktop/"+CurrentBuild);
            using var response=await updates.SendAsync(request,token);
            response.EnsureSuccessStatusCode();
            using var data=JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            Release? best=null;
            foreach(var item in data.RootElement.EnumerateArray())
            {
                bool preview=item.GetProperty("prerelease").GetBoolean();
                if(item.GetProperty("draft").GetBoolean() || preview && !prefs.PreviewUpdates) continue;
                var tag=item.GetProperty("tag_name").GetString()??"";
                var label=tag.TrimStart('v','V');
                var number=label.Split('-','+')[0];
                if(!Version.TryParse(number,out var version)||version.Build<0||version<=CurrentBuild)continue;
                if(best!=null && (version<best.Number || version==best.Number && (preview||!best.Preview)))continue;
                foreach(var asset in item.GetProperty("assets").EnumerateArray())
                {
                    var name=asset.GetProperty("name").GetString();
                    if(name!=$"Douyin_Desktop-Setup-v{number}-x64.exe" && name!=$"Douyin_Desktop-Setup-v{label}-x64.exe")continue;
                    var url=asset.GetProperty("browser_download_url").GetString()??"";
                    if(!url.StartsWith("https://github.com/yyckn/douyin-desktop/releases/download/",StringComparison.Ordinal))continue;
                    var digest=asset.TryGetProperty("digest",out var hash)?hash.GetString():null;
                    best=new(version,tag,url,asset.GetProperty("size").GetInt64(),digest??"",preview);
                    break;
                }
            }
            if(check!=generation||downloading||installed!=null||token.IsCancellationRequested||!manual&&!prefs.CheckUpdates)return;
            available=best;
            UpdateEntry.Visibility=Show(best!=null);
            if(best==null){if(manual)Toast("没有可用的新版本");return;}
            if(manual) await AskUpdate();
            else if(prefs.SilentUpdates) await InstallUpdate(best);
        }
        catch(Exception ex){Debug.WriteLine(ex.Message);if(manual&&!closing)Toast("检查更新失败，请检查 GitHub 连接");}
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
            if(update.Size<=0||update.Hash.Length!=71||!update.Hash.StartsWith("sha256:"))throw new InvalidDataException("安装包缺少 SHA-256 校验值");
            Directory.CreateDirectory(folder);
            UpdateEntry.Content="正在下载更新";
            UpdateProgress("正在下载 "+update.Tag,0,update.Size,true);
            using var response=await updates.GetAsync(update.Url,HttpCompletionOption.ResponseHeadersRead,token);
            response.EnsureSuccessStatusCode();
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using(var input=await response.Content.ReadAsStreamAsync(token))
            await using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true))
            {
                var buffer=new byte[131072];
                long last=0;
                int count;
                while((count=await input.ReadAsync(buffer,token))>0)
                {
                    bytes+=count;
                    if(bytes>update.Size)throw new InvalidDataException("安装包大小不符");
                    hash.AppendData(buffer,0,count);
                    await output.WriteAsync(buffer.AsMemory(0,count),token);
                    if(Environment.TickCount64-last<600)continue;
                    last=Environment.TickCount64;
                    UpdateProgress("正在下载 "+update.Tag,bytes,update.Size);
                }
            }
            if(bytes!=update.Size||!Convert.ToHexString(hash.GetHashAndReset()).Equals(update.Hash[7..],StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包校验失败");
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
