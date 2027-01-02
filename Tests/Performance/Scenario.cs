using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using MyDouyin.Messaging;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyDouyin;

// Compiled only in the isolated benchmark build.
internal static class Measurement
{
    internal static readonly Dictionary<string,double> Results = new();
    internal static bool Shots => File.Exists("screens");
    internal static bool Stress => File.Exists("stress");
    internal static void Mark(string name,double value)
    {
        Results[name]=Math.Round(value,4);
        File.AppendAllText("trace.txt", $"{name} {Results[name]}\n");
    }

    internal static void Memory(string label)
    {
        using var app = Process.GetCurrentProcess();
        var core = (Process)typeof(Api).GetField("process", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        core.Refresh();
        Mark(label+"AppPrivateMiB", app.PrivateMemorySize64 / 1048576d);
        Mark(label+"CorePrivateMiB", core.PrivateMemorySize64 / 1048576d);
        Mark(label+"PrivateMiB", (app.PrivateMemorySize64 + core.PrivateMemorySize64) / 1048576d);
        Mark(label+"WorkingMiB", (app.WorkingSet64 + core.WorkingSet64) / 1048576d);
    }

    internal static async Task Until(Func<bool> ready, string description)
    {
        var wait=Stopwatch.StartNew();
        while(!ready())
        {
            if(wait.ElapsedMilliseconds>10000) throw new TimeoutException(description);
            await Task.Delay(5);
        }
    }
}

public sealed partial class MainWindow
{
    async Task Snapshot(string file, UIElement? element=null)
    {
        if(!Measurement.Shots) return;
        await Task.Delay(420);
        Root.UpdateLayout();
        var target=new RenderTargetBitmap();
        await target.RenderAsync(element ?? Root);
        var pixels=await target.GetPixelsAsync();
        using var stream=new InMemoryRandomAccessStream();
        var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)target.PixelWidth,(uint)target.PixelHeight,96,96,pixels.ToArray());
        await encoder.FlushAsync();
        stream.Seek(0);
        using var output=File.Create(file+".png");
        await stream.AsStreamForRead().CopyToAsync(output);
    }

    internal async void RunMeasurements()
    {
        try
        {
            using var app = Process.GetCurrentProcess();
            var started = app.StartTime.ToUniversalTime();
            Measurement.Mark("activateMs",(DateTime.UtcNow-started).TotalMilliseconds);
            if (File.Exists("feed"))
            {
                await MeasureFeed(started);
                File.WriteAllText("results.json",JsonSerializer.Serialize(Measurement.Results));
                return;
            }
            await Measurement.Until(()=>items.Count==36 && Tiles.IsLoaded && !busy,"Picks");
            Root.UpdateLayout();
            if(Tiles.ContainerFromIndex(0)==null) throw new Exception("No first tile");
            Measurement.Mark("picksMs",(DateTime.UtcNow-started).TotalMilliseconds);
            Measurement.Mark("scale",Root.XamlRoot.RasterizationScale);
            Measurement.Mark("width",Root.ActualWidth);
            Measurement.Mark("height",Root.ActualHeight);
            await Measurement.Until(()=>signedIn && inbox?.HasSnapshot==true,"background badge snapshot");
            await Task.Delay(800);
            Measurement.Memory("home");
            await Snapshot("picks");
            var timer=Stopwatch.StartNew();
            Navigate(new("Messages","私信"));
            Root.UpdateLayout();
            if(inbox?.ReadyForMeasurement!=true) throw new Exception("Contacts missing");
            Measurement.Mark("inboxMs",timer.Elapsed.TotalMilliseconds);
            await inbox.MeasureThreads();
            await Task.Delay(300);
            Measurement.Memory("inbox");
            await Snapshot("inbox");
            timer.Restart();
            Navigate(new("Notices","互动消息"));
            await Measurement.Until(()=>inbox.NoticeRows==24,"notifications");
            Root.UpdateLayout();
            Measurement.Mark("noticesMs",timer.Elapsed.TotalMilliseconds);
            await Snapshot("notices");
            timer.Restart();
            Navigate(new("Settings","设置"));
            Root.UpdateLayout();
            Measurement.Mark("settingsMs",timer.Elapsed.TotalMilliseconds);
            await Snapshot("settings");
            SettingsSelector.SelectedItem=PlaybackSection;
            Root.UpdateLayout();
            await Snapshot("playback");
            timer.Restart();
            for(int i=0;i<5;i++){
                SettingsSelector.SelectedItem=InterfaceSection;
                Root.UpdateLayout();
                SettingsSelector.SelectedItem=PlaybackSection;
                Root.UpdateLayout();
            }
            Measurement.Mark("settingsSwitchMs",timer.Elapsed.TotalMilliseconds/10);
            Navigate(page with {Tab=1});
            await Snapshot("shortcuts");
            if(Measurement.Shots)
            {
                Navigate(new("Settings","设置"));
                SettingsSelector.SelectedItem=AboutSection;
                await Snapshot("about");
                SettingsSelector.SelectedItem=UpdatesSection;
                await Snapshot("updates");
                SettingsSelector.SelectedItem=PlaybackSection;
                var old=AppWindow.Size;
                var scale=Root.XamlRoot.RasterizationScale;
                AppWindow.Resize(new((int)(454*scale),(int)(700*scale)));
                await Snapshot("narrow");
                AppWindow.Resize(old);
                await Task.Delay(200);
                Navigate(new("SearchUsers","搜索","摄影"));
                await Measurement.Until(()=>!busy && items.Count>0,"user search");
                await Snapshot("users");
                Navigate(new("MyPosts","我的"));
                await Measurement.Until(()=>!busy && items.Count==36,"profile");
                await Snapshot("profile");
                AppWindow.Resize(new((int)(428*scale),(int)(720*scale)));
                await Snapshot("profile-narrow");
                Navigate(new("Settings","设置"));
                Navigate(page with {Tab=1});
                await Snapshot("shortcuts-narrow");
                AppWindow.Resize(old);
                await Task.Delay(200);
                Root.RequestedTheme=ElementTheme.Light;
                Navigate(new("Settings","设置"));
                SettingsSelector.SelectedItem=PlaybackSection;
                await Snapshot("light");
                Root.RequestedTheme=ElementTheme.Dark;
            }
            Navigate(new("Picks","精选"));
            await Measurement.Until(()=>items.Count==36 && !busy,"return");
            await Task.Delay(200);
            await MeasurePipes();
            await MeasureAlbum();
            var clip=Path.Combine(AppContext.BaseDirectory,"test.mp4");
            if(File.Exists(clip))
            {
                var video=new Video { Local=true, Desc="本地播放测试", ID=clip, PlayURL=new Uri(clip).AbsoluteUri };
                items.Clear();
                items.Add(new Card {Video=video});
                timer.Restart();
                OpenVideo(video,0);
                await Measurement.Until(()=>player?.FrameWidth>0,"local video");
                if(player?.FrameWidth!=320 || player.FrameHeight!=180)throw new Exception("Local frame size");
                Measurement.Mark("localFrameSizeMs",timer.Elapsed.TotalMilliseconds);
                await Snapshot("player");
                Navigate(new("Picks","精选"));
                await Measurement.Until(()=>items.Count==36 && !busy,"return from player");
            }
            if(Measurement.Stress) await AdditionalChecks();
            await Task.Delay(400);
            Measurement.Memory("end");
            await MeasureTypedIpc();
            File.WriteAllText("results.json",JsonSerializer.Serialize(Measurement.Results));
        }
        catch(Exception e){File.WriteAllText("error.txt",e.ToString());}
        finally{ Close(); }
    }
    async Task MeasureFeed(DateTime started)
    {
        await Measurement.Until(()=>current?.Local==true && player?.FrameWidth==320,"Feed playback");
        Measurement.Mark("feedFrameSizeMs",(DateTime.UtcNow-started).TotalMilliseconds);
        Measurement.Mark("width", Root.ActualWidth);
        Measurement.Mark("height", Root.ActualHeight);
        Measurement.Mark("scale", Root.XamlRoot.RasterizationScale);
        await Measurement.Until(()=>player!.PositionSeconds>=.35,"Playback clock");
        Measurement.Mark("feedClockMs",(DateTime.UtcNow-started).TotalMilliseconds);
        await Task.Delay(450);
        Measurement.Memory("feed");
        await Snapshot("feed");
        double Drag()
        {
            var timer=Stopwatch.StartNew();
            if (!StartSwipe(false)) throw new Exception("First swipe unavailable");
            DragSwipe(-100);
            Root.UpdateLayout();
            if (NextPage?.Item?.ID!="local1" || swipeOffset != -100)
                throw new Exception("Swipe lost its neighbor");
            double ms=timer.Elapsed.TotalMilliseconds;
            ResetSwipe();
            return ms;
        }
        Measurement.Mark("firstDragMs",Drag());
        double sum=0;
        for (int i=0;i<10;i++) sum+=Drag();
        Measurement.Mark("repeatDragMs",sum/10);
        await Task.Delay(200);
        Measurement.Memory("afterDrag");
    }

    partial void ExtendChecks(List<Func<Task>> checks);
    async Task AdditionalChecks()
    {
        var checks=new List<Func<Task>>();
        ExtendChecks(checks);
        foreach(var check in checks)await check();
        Measurement.Mark("extraSuites",checks.Count);
    }

    static async Task MeasurePipes()
    {
        await Api.Call<Conversation[]>("Chats");
        long before=GC.GetTotalAllocatedBytes(true);
        var sw=Stopwatch.StartNew();
        for(int i=0;i<10;i++)
        {
            var chats=await Api.Call<Conversation[]>("Chats");
            if(chats.Length!=120 || chats.Sum(c=>c.Msgs!.Count)!=2880) throw new Exception("IPC data loss");
        }
        double elapsed=sw.Elapsed.TotalMilliseconds;
        long bytes=GC.GetTotalAllocatedBytes(true)-before;
        Measurement.Mark("chatsIpcMs",elapsed/10);
        Measurement.Mark("chatsAllocMiB",bytes/10485760d);
        using var cancel=new CancellationTokenSource(8);
        try {await Api.Call<bool>("PerfDelay",ct:cancel.Token); throw new Exception("Missing cancellation");}
        catch(OperationCanceledException){}
        try {await Api.Call<bool>("PerfError"); throw new Exception("Missing error");}
        catch(ApiException ex) when(ex.Message=="fixture failed"){}
        if((await Api.Call<int[]>("PerfJson")).Sum()!=6) throw new Exception("Recovery failed");
    }

    // Use production Go structs in addition to the unchanging original wire fixture.
    // Run last so these extra allocations do not change the original memory checkpoints.
    static async Task MeasureTypedIpc()
    {
        _ = await Api.Call<Conversation[]>("PerfTyped");
        var before=GC.GetTotalAllocatedBytes(true);
        var sw=Stopwatch.StartNew();
        for (int i=0;i<10;i++)
        {
            var chats=await Api.Call<Conversation[]>("PerfTyped");
            if (chats.Length!=120 || chats.Any(c=>c.Msgs?.Count!=24 || c.Msgs[0].Mine ||
                !c.Msgs[2].Mine || c.Msgs[1].Sender.ID!="" || c.Msgs[1].Share.ID!="" ||
                c.Msgs[0].Sticker!=null || string.IsNullOrEmpty(c.Msgs[0].Text)))
                throw new Exception("Chat DTO mismatch");
        }
        double elapsed=sw.Elapsed.TotalMilliseconds;
        long bytes=GC.GetTotalAllocatedBytes(true)-before;
        Measurement.Mark("typedIpcMs",elapsed/10);
        Measurement.Mark("typedAllocMiB",bytes/10485760d);
    }

    sealed class Images : HttpMessageHandler
    {
        readonly byte[] data=new byte[256*1024];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new ByteArrayContent(data)});
        }
    }
    static async Task MeasureAlbum()
    {
        using var http=new HttpClient(new Images());
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var batch=Enumerable.Range(0,100).Select(i=>new Photo{ URL="https://fixture.invalid/"+i }).ToArray();
        var before=GC.GetTotalAllocatedBytes(true);
        var sw=Stopwatch.StartNew();
        using var album=new AlbumBuffer(batch,http);
        for(int i=0;i<100;i++)
        {
            object? result=await album.Read(i,cts.Token);
            using var lease=result as Stream;
            long? length=result is byte[] imageBytes ? imageBytes.LongLength : lease?.Length;
            if (length!=262144) throw new Exception("Album bytes");
        }
        double elapsed=sw.Elapsed.TotalMilliseconds;
        long bytes=GC.GetTotalAllocatedBytes(true)-before;
        Measurement.Mark("albumMs",elapsed);
        Measurement.Mark("albumAllocMiB",bytes/1048576d);
    }
}

public sealed partial class MessagesView
{
    internal bool HasSnapshot => _inbox.Count==120;
    internal bool ReadyForMeasurement => Chats.Items.Count==120 && Chats.ContainerFromIndex(0)!=null;
    internal int NoticeRows => Notices.Items.Count;
    internal async Task MeasureThreads()
    {
        SetCurrent((Conversation)Chats.Items[0]);
        Chats.SelectedItem=_current;
        await Task.Delay(180);
        Root.UpdateLayout();
        if(Thread.Items.Count!=24)throw new Exception("Message count");
        var before=GC.GetTotalAllocatedBytes(true);
        var sw=Stopwatch.StartNew();
        for(int i=0;i<20;i++){ FilterInbox(); Chats.UpdateLayout(); }
        double elapsed=sw.Elapsed.TotalMilliseconds;
        long bytes=GC.GetTotalAllocatedBytes(true)-before;
        Measurement.Mark("contactRefreshMs",elapsed/20);
        Measurement.Mark("contactAllocKiB",bytes/20480d);
        var incoming=new List<Conversation[]>();
        for(int i=0;i<10;i++) incoming.Add(await Api.Call<Conversation[]>("Chats"));
        sw.Restart();
        foreach(var next in incoming)
        {
            CacheInbox(next);
            _current=_inbox.First(c=>c.ID==_current?.ID);
            FilterInbox();
            Chats.UpdateLayout();
        }
        Measurement.Mark("snapshotUpdateMs",sw.Elapsed.TotalMilliseconds/10);
        sw.Restart();
        for(int i=0;i<10;i++)
        {
            SetCurrent((Conversation)Chats.Items[i%3]);
            Root.UpdateLayout();
        }
        Measurement.Mark("switchThreadMs",sw.Elapsed.TotalMilliseconds/10);
        Chats.SelectedItem=_current;
        await Task.Delay(250);
        if(Chats.Items.Count!=120 || Thread.Items.Count!=24 || _current?.ID!="thread0")throw new Exception("Selection");
    }
}

public sealed partial class PlayerView
{
    internal long FrameWidth => mpvSelected ? mpvSize.Width : player?.PlaybackSession.NaturalVideoWidth ?? 0;
    internal long FrameHeight => mpvSelected ? mpvSize.Height : player?.PlaybackSession.NaturalVideoHeight ?? 0;
}
