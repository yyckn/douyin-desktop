using System.Diagnostics;
using System.Net;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyDouyin;

public sealed partial class MainWindow
{
    private async Task CheckLifetime()
    {
        // Never force a collection in production or in a measured run.
        var oldPanels = new List<WeakReference>();
        for (int i = 0; i < 4; i++)
        {
            Navigate(new("Settings", "设置"));
            foreach (var section in new[] { InterfaceSection, PlaybackSection, UpdatesSection, AboutSection })
            {
                SettingsSelector.SelectedItem = section;
                Root.UpdateLayout();
                oldPanels.Add(new WeakReference(SettingsList));
            }
            Navigate(new("Picks", "精选"));
            await Measurement.Until(() => !busy && items.Count == 36, "Repeated navigation");
            await Task.Delay(60);
        }
        await Task.Delay(700);
        for (int pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            await Task.Run(GC.WaitForPendingFinalizers);
            await Task.Delay(100);
        }
        Measurement.Mark("panelsObserved", oldPanels.Count);
        Measurement.Mark("panelsRetained", oldPanels.Count(w => w.IsAlive));

        // The search box may open while the previous request is in flight.
        await Task.WhenAll(LoadHotSearch(), LoadHotSearch());
        if (hot.Length != 2 || hot[0] != "春天") throw new Exception("Missing on-demand search suggestions");
        await LoadHotSearch();
        Measurement.Mark("searchChecks", 1);
        new PlayerView(previewOnly:true).CheckDensity();
    }

    private async Task CheckSwipe()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "test.mp4");
        if (!File.Exists(file)) return;
        Navigate(new("Picks", "精选"));
        await Measurement.Until(() => !busy && items.Count == 36, "Return to Picks");
        var rows = new[] { "A", "B", "C" }.Select(t => new Video {
            Local = true, Desc = t, ID = "swipe-" + t, PlayURL = new Uri(file).AbsoluteUri
        }).ToArray();
        items.Clear();
        foreach (var v in rows) items.Add(new Card { Video = v });
        OpenVideo(rows[1], 1);
        await Measurement.Until(() => player?.FrameWidth == 320 && Watch.ActualHeight > 0, "Playback");
        Root.UpdateLayout();
        for (int i = 0; i < 12; i++)
        {
            bool reverse = (i & 1) == 1;
            player!.SetOrderContext(true, reverse);
            if (!StartSwipe(false)) throw new Exception("Swipe didn't start");
            if (NextPage?.Item != rows[reverse ? 0 : 2] || PreviousPage?.Item != rows[reverse ? 2 : 0])
                throw new Exception("Wrong swipe preview direction");
            DragSwipe(-80);
            if (swipeOffset != -80) throw new Exception("Drag did not track");
            DragSwipe(60);
            if (swipeOffset != 60) throw new Exception("Return drag did not track");
            ResetSwipe();
            if (swipeTracking || swipeOffset != 0 || NextPage.Item != null || PreviousPage.Item != null || current != rows[1])
                throw new Exception("Cancelled gesture retained state");
            if (i % 4 == 0) await Task.Delay(35);
        }
        Measurement.Mark("swipePasses", 12);
        await CheckPictureRotation(rows);
        await CheckReplyAccess(rows[1]);
        if (File.Exists("hdr-checks")) await CheckHdrPlayback();
    }

    private async Task CheckSettings()
    {
        Navigate(new("Settings", "设置"));
        Root.UpdateLayout();
        var tabs = new [] { InterfaceSection, PlaybackSection, UpdatesSection, AboutSection };
        for (int i = 0; i < 32; i++)
        {
            SettingsSelector.SelectedItem = tabs[i % tabs.Length];
            Root.UpdateLayout();
            if (SettingsPanels.Children.Count > 4 ||
                SettingsPanels.Children.Count(c => c.Visibility == Visibility.Visible) != 1 ||
                SettingsList.Children.Count == 0) throw new Exception("Settings page visibility");
        }
        var size = AppWindow.Size;
        var scale = Root.XamlRoot.RasterizationScale;
        AppWindow.Resize(new((int)(410 * scale), (int)(695 * scale)));
        await Measurement.Until(() => Root.ActualWidth < 450, "Narrow window");
        try
        {
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                Root.RequestedTheme = theme;
                foreach (var tab in tabs)
                {
                    SettingsSelector.SelectedItem = tab;
                    Root.UpdateLayout();
                    await Task.Delay(90);
                    if (SettingsList.ActualWidth < 100 || SettingsList.ActualWidth > Root.ActualWidth)
                        throw new Exception("Incorrect settings width");
                    foreach (var card in SettingsList.Children.OfType<Border>())
                    {
                        if (card.Child is not Grid grid || grid.ColumnDefinitions.Count != 3) continue;
                        foreach (var element in grid.Children.OfType<FrameworkElement>())
                        {
                            var right = element.TransformToVisual(card).TransformPoint(new(element.ActualWidth, 0)).X;
                            if (element.Visibility == Visibility.Visible && right > card.ActualWidth + 1)
                                throw new Exception($"Settings overflow: {tab.Text} {element.GetType().Name} {right}/{card.ActualWidth}");
                        }
                    }
                }
            }
            Navigate(page with { Tab=1 });
            if (settingsSections.Count != 0 || SettingsPanels.Children.Count != 1 || SettingsList.Children.Count < 3)
                throw new Exception("Settings cache survived entering secondary page");
        }
        finally { AppWindow.Resize(size); }
        Navigate(new("Picks", "精选"));
        await Measurement.Until(() => !busy && items.Count == 36, "Settings exit");
        if (SettingsPanels.Children.Count != 0 || startPageBox != null || lastCheckHint != null)
            throw new Exception("Stale settings");
        Measurement.Mark("settingsPasses", 40);
    }

    sealed class UnknownLength(byte[] data) : MemoryStream(data, false)
    {
        public override bool CanSeek => false;
    }

    sealed class ImageFaults : HttpMessageHandler
    {
        public readonly byte[] Bytes = Enumerable.Range(0, 284033).Select(n => (byte)(n % 251)).ToArray();
        public int Active, Peak;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            int n = Interlocked.Increment(ref Active);
            try
            {
                int last;
                do { last = Peak; }
                while (n > last && Interlocked.CompareExchange(ref Peak, n, last) != last);
                await Task.Delay(10, token);
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/wait") await Task.Delay(Timeout.Infinite, token);
                if (path == "/throw") throw new HttpRequestException("offline");
                if (path == "/404") return new(HttpStatusCode.NotFound);
                HttpContent content = path switch {
                    "/chunked" => new StreamContent(new UnknownLength(Bytes)),
                    "/empty" => new ByteArrayContent([]),
                    "/png" => new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Tile150x150.png"), token)),
                    "/large" => new ByteArrayContent(new byte[1400000]),
                    _ => new ByteArrayContent(Bytes)
                };
                if (path == "/huge") content.Headers.ContentLength = 24 * 1024 * 1024 + 1;
                if (path == "/short") content.Headers.ContentLength = Bytes.Length + 41;
                return new(HttpStatusCode.OK) { Content = content };
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }

    private static async Task CheckAlbum()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var faults = new ImageFaults();
        using var http = new HttpClient(faults);
        static Photo Image(string path) => new() { URL = "https://fixture.invalid/" + path };
        var input = new[] { "chunked", "normal", "huge", "short", "404", "empty", "throw" }.Select(Image).ToArray();
        using (var album = new AlbumBuffer(input, http))
        {
            for (int i = 0; i < input.Length; i++)
            {
                using var data = await album.Read(i, timeout.Token);
                if (i <= 1 ? data == null || !data.ToArray().SequenceEqual(faults.Bytes) : data != null)
                    throw new Exception($"Album content mismatch #{i}");
            }
        }
        using (var album = new AlbumBuffer(Enumerable.Range(0, 61).Select(i => Image(i.ToString())).ToArray(), http))
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 61).Select(i => {
                album.Focus((i * 13) % 61, (i % 2) * 2 - 1);
                return album.Read(i, timeout.Token);
            }));
            if (faults.Peak > 6 || results.Any(b => b == null || !b.ToArray().SequenceEqual(faults.Bytes)))
                throw new Exception("Random focus, partial data or concurrency limit");
            foreach (var frame in results) frame!.Dispose();
        }
        using (var decode = new AlbumBuffer([Image("png"), Image("large")], http))
        {
            // Exercise the same .NET / WinRT ownership boundary as DecodePhoto.
            for (int i=0; i<8; i++)
            {
                using var image = await decode.Read(0, timeout.Token);
                if (image == null) throw new Exception("Missing PNG");
                using var stream = image.AsRandomAccessStream();
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                if (bitmap.PixelWidth <= 0 || bitmap.PixelWidth != bitmap.PixelHeight)
                    throw new Exception("Frame decode failed");
            }
            using var large = await decode.Read(1, timeout.Token);
            if (large?.Length != 1400000) throw new Exception("Image was truncated");
            Measurement.Mark("imageDecodes", 8);
        }
        var stalled = new AlbumBuffer(Enumerable.Repeat(Image("wait"), 16).ToArray(), http);
        var waits = Enumerable.Range(0,16).Select(i => stalled.Read(i, timeout.Token)).ToArray();
        using var cancel = new CancellationTokenSource(40);
        try { await stalled.Read(0, cancel.Token); throw new Exception("Reader didn't cancel"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) {}
        stalled.Dispose();
        stalled.Dispose();
        if ((await Task.WhenAll(waits)).Any(b => b != null)) throw new Exception("Disposed album leaked data");
        await Measurement.Until(() => faults.Active == 0, "Active HTTP reads");
        Measurement.Mark("albumChecks", 7 + 61 + 16);
    }

    private static async Task CheckWorkerRestart()
    {
        var slow = Api.Call<bool>("PerfDelay");
        var core = (Process)typeof(Api).GetField("process", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        if (!Path.GetFullPath(core.MainModule!.FileName).Equals(Path.Join(AppContext.BaseDirectory, "core.exe"), StringComparison.OrdinalIgnoreCase))
            throw new Exception("Worker outside isolated test build");
        core.Kill();
        try { await slow.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Request after worker exit"); }
        catch (ApiException) {}
        if ((await Api.Call<int[]>("PerfJson")).Sum() != 6) throw new Exception("Worker didn't recover");
        Measurement.Mark("workerRestart", 1);
    }
}

public sealed partial class PlayerView
{
    internal void CheckDensity()
    {
        duration = 10;
        var lines = Enumerable.Range(1,3).Select(n => new Danmaku { At=n*1_000_000_000L, Text="测试" }).ToArray();
        SetHeatWindow(0, lines[..2]);
        SetHeatWindow(0, lines[..2]);
        if (HeatCurve.Visibility != Visibility.Collapsed) throw new Exception("Repeated window counted twice");
        SetHeatWindow(0, lines);
        if (HeatCurve.Visibility != Visibility.Visible || HeatCurve.Data == null)
            throw new Exception("Density threshold at 0.3");
        ClearHeat();
        if (HeatCurve.Visibility != Visibility.Collapsed || HasHeatWindow(0)) throw new Exception("Stale curve");
        Measurement.Mark("heatChecks", 3);
    }
}
