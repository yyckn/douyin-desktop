using Windows.UI.Notifications;
using Microsoft.Win32;
using System.Xml.Linq;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace MyDouyin;
public sealed partial class MainWindow
{
    Card[] RecentDownloads() => prefs.Downloads.Where(File.Exists).Select(path=>new Card
    {
        Video=new Video{ID=path,Local=true,PlayURL=new Uri(path).AbsoluteUri,Author="下载",Desc=Path.GetFileNameWithoutExtension(path)}
    }).ToArray();

    private static readonly HttpClient Downloader = new(new SocketsHttpHandler { UseProxy = false });
    private readonly HashSet<string> downloads = [];
    private async Task<StorageFolder?> PickFolder(PickerLocationId start)
    {
        var picker = new FolderPicker { SuggestedStartLocation = start };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        return await picker.PickSingleFolderAsync();
    }
    void BrowseLocal(object sender, RoutedEventArgs args) => LocalAction("folder");

    Task<Card[]> LocalFiles(int tab,CancellationToken ct)
    {
        var folder=prefs.Folder;
        var tags=new Dictionary<string,int[]>(prefs.Categories);
        return Task.Run(() =>
        {
            if (!Directory.Exists(folder)) return Array.Empty<Card>();
            return Directory.EnumerateFiles(folder).Where(file=>
            {
                ct.ThrowIfCancellationRequested();
                if (tab!=0 && !(tags.TryGetValue(file,out var ids) && ids.Contains(tab))) return false;
                return Path.GetExtension(file).ToLowerInvariant() is ".mp4" or ".mov" or ".m4v" or ".mkv" or ".avi" or ".webm" or ".wmv";
            }).OrderByDescending(File.GetLastWriteTimeUtc).Select(file=>new Card{Video=new Video{
                Local=true,ID=file,PlayURL=new Uri(file).AbsoluteUri,Desc=Path.GetFileNameWithoutExtension(file),Author="本地视频"
            }}).ToArray();
        },ct);
    }

    void LocalAction(string action,int? photoIndex=null) => Run(async () =>
    {
        if (action=="folder")
        {
            var dir=await PickFolder(PickerLocationId.VideosLibrary);
            if (dir==null) return;
            prefs.Folder=dir.Path;
            prefs.Save();
            Navigate(new("Local","本地视频"),false);
            return;
        }
        if (current is not { } v) return;
        if (action is ("download" or "coverDownload" or "audioDownload") && !v.Local && v.Live==null)
        {
            string key=action switch { "coverDownload"=>v.ID+":cover", "audioDownload"=>v.ID+":audio", _=>v.ID };
            if(photoIndex is int i) key+=$":photo:{i}";
            if (jobs.Values.FirstOrDefault(x=>x.VideoId==key) is { } existing)
            {
                existing.Show();
                return;
            }
            if (!downloads.Add(key)) return;
            try { await Download(v,key,action,photoIndex); }
            finally { downloads.Remove(key); }
            return;
        }
        if (!v.Local) return;
        if (action=="delete")
        {
            var ask=new ContentDialog{
                Title="移入回收站？",Content=v.ID,XamlRoot=Root.XamlRoot,
                PrimaryButtonText="移入回收站",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close
            };
            if(await ask.ShowAsync()!=ContentDialogResult.Primary || current!=v)return;
            LeavePlayer();
            await Task.Run(()=>Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(v.ID,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin));
            prefs.Categories.Remove(v.ID);
            prefs.Save();
            Navigate(page,false);
            return;
        }
        var tags=(prefs.Categories.GetValueOrDefault(v.ID)??[]).ToHashSet();
        void Toggle(int id)
        {
            if (!tags.Add(id)) tags.Remove(id);
            prefs.Categories[v.ID]=tags.Order().ToArray();
            prefs.Save();
            Toast(tags.Contains(id)?$"已添加到分类 {id}":$"已移出分类 {id}");
        }
        var menu=new MenuFlyout();
        foreach (int i in Enumerable.Range(1,9))
        {
            var item=new ToggleMenuFlyoutItem{Text=$"分类 {i}",IsChecked=tags.Contains(i)};
            item.Click+=(_,_)=>Toggle(i);
            menu.Items.Add(item);
        }
        menu.ShowAt(Options);
    });

    async Task Download(Video v,string key,string action,int? photoIndex)
    {
        bool audio=action=="audioDownload";
        string audioSource=v.Album?.MusicURL ?? v.ReplayAudioURLs.FirstOrDefault(s=>!string.IsNullOrWhiteSpace(s)) ?? v.PlayURL;
        if (audio && string.IsNullOrWhiteSpace(audioSource)) { Toast("此作品暂无可下载的音频"); return; }
        var folder=await PickFolder(PickerLocationId.Downloads);
        if (folder==null) return;
        string name=string.Join("_",(v.Author+" "+v.Desc).Split(Path.GetInvalidFileNameChars())).Trim(' ','.');
        if (name.Length>64) name=name[..64].TrimEnd();
        if (name.Length>0 && char.IsHighSurrogate(name[^1])) name=name[..^1];
        name+=" "+string.Concat(v.ID.Where(char.IsDigit));
        bool group=v.Album!=null && action=="download" && photoIndex==null;
        if(group)
        {
            name=string.Join("_",v.Desc.Split(Path.GetInvalidFileNameChars())).Trim(' ','.');
            if(name.Length>90) name=name[..90].TrimEnd(' ','.');
            if(name.Length>0 && char.IsHighSurrogate(name[^1])) name=name[..^1];
            if(string.IsNullOrWhiteSpace(name)) name="图文 "+string.Concat(v.ID.Where(char.IsDigit));
            if(System.Text.RegularExpressions.Regex.IsMatch(name,@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase)) name="_"+name;
        }
        var job=new Transfer(this,key,folder.Path,name.Trim(),group,audio);
        if (audio) job.Files.Add((audioSource,AudioExport.Extension));
        else if(action=="coverDownload")
        {
            string url=new[]{v.Cover,v.Poster,v.WideCover}.FirstOrDefault(s=>!string.IsNullOrWhiteSpace(s))??"";
            if(url==""){Toast("此视频暂无可下载的封面");return;}
            job.Files.Add((url,"_封面.jpg"));
        }
        else if (v.Album is { } album)
        {
            int start=photoIndex ?? 0;
            if((uint)start>=album.Photos.Length)return;
            int end=group ? album.Photos.Length : start+1;
            for(int index=start;index<end;index++)
            {
                var photo=album.Photos[index];
                string url=photo.DownloadURL!=""?photo.DownloadURL:photo.FallbackURL!=""?photo.FallbackURL:photo.URL;
                string suffix=group ? $"{index+1:000}" : $"_{index+1:000}";
                job.Files.Add((url,suffix+(url.Contains("webp")?".webp":".jpg")));
            }
        }
        else job.Files.Add((v.PlayURL,".mp4"));
        if (job.Files.Count==0) return;
        jobs.Add(job.Tag,job);
        job.Start();
    }

    readonly Dictionary<string,Transfer> jobs=new();
    const string DownloadAppId="MyDouyin.WinUI.Downloads";
    internal const string Scheme="mydouyin-download";
    ToastNotifier? notifier;
    static string Receipt(string tag)=>Path.Combine(App.Folder,"download-"+tag+".txt");

    internal static bool QueueDownloadAction()
    {
        var raw=Environment.GetCommandLineArgs().ElementAtOrDefault(1);
        if(raw==null || !raw.StartsWith(Scheme+":",StringComparison.OrdinalIgnoreCase)) return false;
        var value=raw[(Scheme.Length+1)..].TrimEnd('/');
        if(!System.Text.RegularExpressions.Regex.IsMatch(value,@"\A[0-9a-f]{16}:(pause|resume|retry|cancel|open|folder|status)\z")) return false;
        var path=Path.Combine(App.Folder,"toast-"+Guid.NewGuid().ToString("N"));
        File.WriteAllText(path,value);
        File.Move(path,path+".action");
        return true;
    }

    internal bool DrainDownloadActions()
    {
        bool handled=false;
        foreach(var path in Directory.EnumerateFiles(App.Folder,"toast-*.action"))
        {
            try
            {
                var command=File.ReadAllText(path);
                File.Delete(path);
                handled=true;
                OnDownloadAction(command);
            }
            catch(IOException) {}
        }
        return handled;
    }

    internal void RegisterDownloads()
    {
        try
        {
            using var identity=Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\"+DownloadAppId);
            identity.SetValue("DisplayName","抖音 Desktop");
            identity.SetValue("ShowInSettings",1,RegistryValueKind.DWord);
            using var protocol=Registry.CurrentUser.CreateSubKey(@"Software\Classes\"+Scheme);
            protocol.SetValue("","URL:抖音 Desktop 下载");
            protocol.SetValue("URL Protocol","");
            using var command=protocol.CreateSubKey(@"shell\open\command");
            command.SetValue("",$"\"{Environment.ProcessPath}\" \"%1\"");
            notifier=ToastNotificationManager.CreateToastNotifier(DownloadAppId);
            Closed+=(_,_)=>{
                foreach(var job in jobs.Values.ToArray()) job.Cancel();
            };
        }
        catch(Exception ex){App.Report(ex);}
        DrainDownloadActions();
    }

    async void OnDownloadAction(string argument)
    {
        try
        {
            var args=argument.Split(':');
            if(args.Length!=2 || args[0].Length!=16 || !args[0].All(Uri.IsHexDigit)) return;
            string tag=args[0], action=args[1];
            if(jobs.TryGetValue(tag,out var job))
            {
                switch(action)
                {
                    case "pause": job.Pause();break;
                    case "resume": job.Start();break;
                    case "retry": job.Start(true);break;
                    case "cancel": job.Cancel();break;
                    default: job.Show();break;
                }
                return;
            }
            if(action is not ("open" or "folder")) return;
            var path=File.ReadAllText(Receipt(tag));
            if(!File.Exists(path)){Toast("文件已移动或删除。");return;}
            var file=await StorageFile.GetFileFromPathAsync(path);
            if(action=="open")
            {
                if(!await Windows.System.Launcher.LaunchFileAsync(file)) Toast("无法打开文件。");
            }
            else
            {
                var options=new Windows.System.FolderLauncherOptions();
                options.ItemsToSelect.Add(file);
                await Windows.System.Launcher.LaunchFolderAsync(await file.GetParentAsync(),options);
            }
        }
        catch(Exception){Toast("无法打开下载文件或所在位置。");}
    }

    sealed class Transfer(MainWindow owner,string id,string folder,string name,bool group,bool audio)
    {
        public string VideoId=>id;
        public readonly string Tag=Guid.NewGuid().ToString("N")[..16];
        public readonly List<(string Url,string Suffix)> Files=[];
        string Temp(int i)=>Path.Combine(folder,$".{Tag}-{i}.partial");
        string AudioTemp=>Path.Combine(folder,$".{Tag}-audio.partial");
        bool audioFetched;
        double audioPercent;
        string? failureMessage;
        CancellationTokenSource? running;
        string state="正在下载";
        bool restart, cancelled, warned;
        int index;
        long bytes,total,last;
        uint sequence;
        string? validator;
        NotificationData Progress()
        {
            var data=new NotificationData { SequenceNumber=++sequence };
            data.Values["status"]=state+(Files.Count>1?$" · {index+1}/{Files.Count}":"");
            if (audioFetched)
            {
                data.Values["value"]=(audioPercent/100).ToString(CultureInfo.InvariantCulture);
                data.Values["amount"]=$"{audioPercent:0}%";
                return data;
            }
            data.Values["value"]=total>0 ? Math.Clamp((index+(double)bytes/total)/Files.Count,0,1).ToString(CultureInfo.InvariantCulture) : "indeterminate";
            data.Values["amount"]=total>0?$"{100d*bytes/total:0}% · {bytes/1048576d:0.0} MB":$"{bytes/1048576d:0.0} MB";
            return data;
        }

        public void Show()
        {
            bool done=state=="下载完成", failed=state=="下载失败";
            try
            {
                var notifier=owner.notifier ?? throw new InvalidOperationException();
                string Link(string action)=>Scheme+":"+Tag+":"+action;
                var binding=new XElement("binding",new XAttribute("template","ToastGeneric"),
                    new XElement("text",done||failed?state:audio?"下载音频":"下载作品"),new XElement("text",audio?name+AudioExport.Extension:name));
                if(!done && !failed)
                    binding.Add(new XElement("progress",new XAttribute("value","{value}"),
                        new XAttribute("status","{status}"),new XAttribute("valueStringOverride","{amount}")));
                if(failed) binding.Add(new XElement("text",failureMessage ?? "请检查网络和保存位置后重试。"));
                var actions=new XElement("actions");
                void Button(string label,string key)=>actions.Add(new XElement("action",
                    new XAttribute("content",label),new XAttribute("arguments",Link(key)),
                    new XAttribute("activationType","protocol")));
                if(done){Button("打开文件","open");Button("打开所在位置","folder");}
                else
                {
                    if(state=="已暂停") Button("继续下载","resume");
                    else if(!failed) Button("暂停","pause");
                    Button("重新下载","retry");
                    Button("取消下载","cancel");
                }
                var payload=new XElement("toast",new XAttribute("activationType","protocol"),
                    new XAttribute("launch",Link(done?"open":"status")),new XElement("visual",binding),actions);
                var doc=new Windows.Data.Xml.Dom.XmlDocument();
                doc.LoadXml(payload.ToString(SaveOptions.DisableFormatting));
                var toast=new ToastNotification(doc){Tag=Tag,Group="downloads"};
                if(!done && !failed) toast.Data=Progress();
                notifier.Show(toast);
                warned=false;
            }
            catch(Exception ex){App.Report(ex);warned=true;}
        }

        public void Pause()
        {
            if(running==null) return;
            state="已暂停";
            running.Cancel();
            Show();
        }
        public void Cancel()
        {
            cancelled=true;
            running?.Cancel();
            if(running==null) Cleanup();
            try { ToastNotificationManager.History.Remove(Tag,"downloads",DownloadAppId); } catch(Exception ex){ App.Report(ex); }
        }
        void Cleanup()
        {
            owner.jobs.Remove(Tag);
            for(int i=0;i<Files.Count;i++) DeleteTemp(Temp(i));
            if (audio) DeleteTemp(AudioTemp);
        }

        static void DeleteTemp(string path)
        {
            try{File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}
        }

        public async void Start(bool reset=false)
        {
            if(cancelled) return;
            restart|=reset;
            state="正在下载";
            if(running!=null){if(reset) running.Cancel();return;}
            using var source=new CancellationTokenSource();
            running=source;
            var ct=source.Token;
            failureMessage=null;
            try
            {
                if(restart)
                {
                    restart=false;
                    index=0;
                    bytes=total=0;
                    validator=null;
                    audioFetched=false;
                    audioPercent=0;
                    for(int i=0;i<Files.Count;i++) File.Delete(Temp(i));
                }
                if (!audioFetched) Show();
                while(index<Files.Count)
                {
                    if (!audioFetched) await Fetch(ct);
                    ct.ThrowIfCancellationRequested();
                    if (audio)
                    {
                        audioFetched=true;
                        audioPercent=0;
                        state="正在提取音频";
                        Show();
                        var progress=new Progress<double>(percent=>
                        {
                            if (running!=source || ct.IsCancellationRequested || state!="正在提取音频") return;
                            audioPercent=Math.Clamp(percent,0,100);
                            UpdateProgress();
                        });
                        await AudioExport.SaveAsync(Temp(index),AudioTemp,progress,ct);
                        ct.ThrowIfCancellationRequested();
                    }
                    index++;
                    bytes=total=0;
                    validator=null;
                }
                string destination=folder;
                if(group)
                {
                    destination=Path.Combine(folder,name);
                    for(int n=1;Directory.Exists(destination)||File.Exists(destination);n++)
                        destination=Path.Combine(folder,$"{name} ({n})");
                    Directory.CreateDirectory(destination);
                }
                string? first=null;
                for(int i=0;i<Files.Count;i++)
                {
                    var suffix=Files[i].Suffix;
                    if(!audio && suffix!=".mp4")
                    {
                        using var file=File.OpenRead(Temp(i));
                        var header=new byte[16];
                        file.ReadExactly(header);
                        var ext=header[0]==0x89?".png":header[0]==0x47?".gif":header[0]==0x52?".webp":
                            header[4]==0x66?".avif":".jpg";
                        suffix=Path.ChangeExtension(suffix,ext);
                    }
                    string path=Path.Combine(destination,group?suffix:name+suffix);
                    for(int n=1;File.Exists(path);n++) path=Path.Combine(folder,$"{name} ({n}){suffix}");
                    File.Move(audio?AudioTemp:Temp(i),path);
                    first??=path;
                }
                File.WriteAllText(Receipt(Tag),first);
                owner.jobs.Remove(Tag);
                state="下载完成";
                Show();
            }
            catch(Exception) when(ct.IsCancellationRequested){}
            catch(InvalidDataException ex) when(audioFetched)
            {
                failureMessage=ex.Message;
                state="下载失败";
                Show();
            }
            catch(Exception ex){App.Report(ex);state="下载失败";Show();}
            finally
            {
                if (audioFetched)
                {
                    DeleteTemp(AudioTemp);
                    if (state is "下载失败" or "下载完成") DeleteTemp(Temp(0));
                }
                running=null;
                if(cancelled) Cleanup();
                else if(ct.IsCancellationRequested && state=="正在下载") Start();
            }
        }

        async Task Fetch(CancellationToken ct)
        {
            string path=Temp(index);
            var url=Files[index].Url;
            var proxy=await Api.Call<string>("MediaProxy",new{url},ct);
            using var request=new HttpRequestMessage(HttpMethod.Get,proxy);
            long offset=File.Exists(path)?new FileInfo(path).Length:0;
            if(offset>0 && offset==total) return;
            if(offset>0)
            {
                request.Headers.Range=new(offset,null);
                if(validator!=null) request.Headers.TryAddWithoutValidation("If-Range",validator);
            }
            using var response=await Downloader.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            response.EnsureSuccessStatusCode();
            var headers=response.Content.Headers;
            bool append=response.StatusCode==System.Net.HttpStatusCode.PartialContent;
            if(append && headers.ContentRange?.From!=offset) throw new IOException();
            bytes=append?offset:0;
            total=headers.ContentRange?.Length??(headers.ContentLength+bytes)??0;
            validator=response.Headers.ETag?.ToString();
            await using var output=new FileStream(path,append?FileMode.Append:FileMode.Create,FileAccess.Write,FileShare.None,131072,true);
            await using var input=await response.Content.ReadAsStreamAsync(ct);
            var buf=new byte[131072];
            int count;
            while((count=await input.ReadAsync(buf,ct))>0)
            {
                await output.WriteAsync(buf.AsMemory(0,count),ct);
                bytes+=count;
                UpdateProgress();
            }
            if(bytes==0 || total>0 && bytes!=total) throw new IOException();
        }

        void UpdateProgress()
        {
            if(warned || Environment.TickCount64-last<600) return;
            last=Environment.TickCount64;
            try{owner.notifier?.Update(Progress(),Tag,"downloads");}
            catch(Exception){warned=true;}
        }
    }
}
