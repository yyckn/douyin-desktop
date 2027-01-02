using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace MyDouyin;

internal sealed record FrameCapture(TimeSpan Position, Func<Task<FramePixels?>> Read)
{
    [DllImport("DouyinMpv.dll",CallingConvention=CallingConvention.Cdecl)] static extern nint engine_capture(nint engine);
    [DllImport("DouyinMpv.dll",CallingConvention=CallingConvention.Cdecl)] static extern nint capture_pixels(nint client, out int width, out int height, out int stride);
    [DllImport("libmpv-2.dll",CallingConvention=CallingConvention.Cdecl)] static extern void mpv_destroy(nint client);

    internal static FrameCapture? FromMpv(nint engine)
    {
        MpvBridge.engine_poll(engine, out var state);
        var client = engine_capture(engine);
        if (client == 0) return null;
        var pixels = Task.Run(() =>
        {
            try
            {
                var data = capture_pixels(client, out int width, out int height, out int stride);
                if (data == 0) return null;
                int rowBytes = checked(width * 4);
                var bytes = GC.AllocateUninitializedArray<byte>(checked(rowBytes * height));
                for (int y = 0; y < height; y++)
                    Marshal.Copy(data + y * stride, bytes, y * rowBytes, rowBytes);
                return new FramePixels(width, height, bytes);
            }
            finally { mpv_destroy(client); }
        });
        var time = double.IsFinite(state.Position) ? Math.Max(0, state.Position) : 0;
        return new(TimeSpan.FromSeconds(time), () => pixels);
    }

    // The playback surface may contain a decoded frame ahead of the playback clock.
    // Seek an independent, silent frame server only when the user requests the file.
    internal static FrameCapture FromWindows(Uri uri, TimeSpan position) =>
        new(position, () => Task.Run<FramePixels?>(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var media = MediaSource.CreateFromUri(uri);
            using var decoder = new MediaPlayer { IsMuted=true, AutoPlay=false, IsVideoFrameServerEnabled=true };
            decoder.CommandManager.IsEnabled = false;
            var session = decoder.PlaybackSession;
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sought = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            decoder.MediaOpened += (_,_) => opened.TrySetResult();
            decoder.VideoFrameAvailable += (_,_) => first.TrySetResult();
            decoder.MediaFailed += (_,_) =>
            {
                opened.TrySetCanceled();
                first.TrySetCanceled();
                sought.TrySetCanceled();
            };
            decoder.Source = media;
            await opened.Task.WaitAsync(timeout.Token);
            await first.Task.WaitAsync(timeout.Token);
            if (position > TimeSpan.Zero)
            {
                if (!session.CanSeek) return null;
                session.SeekCompleted += (_,_) => sought.TrySetResult();
                session.Position = position;
                await sought.Task.WaitAsync(timeout.Token);
            }
            int width = checked((int)session.NaturalVideoWidth);
            int height = checked((int)session.NaturalVideoHeight);
            if (width == 0 || height == 0 || (long)width * height > 40_000_000) return null;
            using var target = new CanvasRenderTarget(CanvasDevice.GetSharedDevice(), width, height, 96,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
            decoder.CopyFrameToVideoSurface(target);
            return new FramePixels(width, height, target.GetPixelBytes());
        }));
}

internal sealed record FramePixels(int Width, int Height, byte[] Bgra)
{
    internal async Task EncodePng(IRandomAccessStream encoded)
    {
        var png = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        png.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)Width, (uint)Height, 96, 96, Bgra);
        await png.FlushAsync();
        encoded.Seek(0);
        if (encoded.Size == 0) throw new IOException("Empty frame");
    }

    internal async Task SavePng(StorageFile file)
    {
        using var encoded = new InMemoryRandomAccessStream();
        await EncodePng(encoded);
        using var transaction = await file.OpenTransactedWriteAsync();
        var output = transaction.Stream;
        output.Size = 0;
        if (await RandomAccessStream.CopyAsync(encoded, output) != encoded.Size ||
            !await output.FlushAsync()) throw new IOException("PNG write failed");
        await transaction.CommitAsync();
    }
}

public sealed partial class PlayerView
{
    internal FrameCapture? CaptureFrame()
    {
        if (!ready || failed || Album || LiveNow) return null;
        try
        {
            if (mpv != 0) return FrameCapture.FromMpv(mpv);
            if (player != null && source?.Uri is { } uri)
                return FrameCapture.FromWindows(uri, player.PlaybackSession.Position);
        }
        catch (Exception ex) { DiagnosticsLog.Log($"frame.capture error={ex.GetType().Name}"); }
        return null;
    }
}

public sealed partial class MainWindow
{
    void AddFrameActions(MenuFlyout menu)
    {
        // One snapshot per menu, even if playback continues before the click.
        var frame = player?.CaptureFrame();
        void Add(string title, string glyph, bool copy)
        {
            var item = new MenuFlyoutItem
            {
                Text=title, Icon=new FontIcon { Glyph=glyph }, IsEnabled=frame!=null
            };
            item.Click += (_,_) =>
            {
                if (frame is { } shot) Run(() => ExportFrame(shot,copy));
            };
            menu.Items.Add(item);
        }
        Add("保存当前视频画面","\uE722",false);
        Add("复制当前视频画面","\uE8C8",true);
        // Release the full-size frame after any pending menu click has run.
        menu.Closed += (_,_) => DispatcherQueue.TryEnqueue(() => frame = null);
    }

    async Task ExportFrame(FrameCapture shot, bool copy)
    {
        try
        {
            if (await shot.Read() is not { } pixels)
            {
                Toast("无法读取该帧，请重新打开菜单再试。");
                return;
            }
            if (copy)
            {
                await ClipboardWriter.CopyBitmapAsync(WinRT.Interop.WindowNative.GetWindowHandle(this), pixels.Width, pixels.Height, pixels.Bgra);
                Toast("已复制当前视频画面");
                return;
            }
            var picker = new FileSavePicker
            {
                SuggestedStartLocation=PickerLocationId.PicturesLibrary,
                SuggestedFileName=$"抖音画面-{DateTime.Now:yyyyMMdd-HHmmss}-{shot.Position:hh\\-mm\\-ss\\.fff}"
            };
            picker.FileTypeChoices.Add("PNG 图片", [".png"]);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSaveFileAsync() is not { } file) return;
            await Task.Run(() => pixels.SavePng(file));
            Toast("已保存视频画面");
        }
        catch (Exception ex)
        {
            if (copy && ex is System.ComponentModel.Win32Exception native)
            {
                DiagnosticsLog.Log($"frame.export copy=True step={DiagnosticsLog.Name(native.Message)} win32={native.NativeErrorCode}");
                Toast(native.Message == "OpenClipboard" ? "剪贴板正被占用，请稍后再试。" : "复制视频画面失败，请重试。");
                return;
            }
            DiagnosticsLog.Log($"frame.export copy={copy} error={ex.GetType().Name} hr={ex.HResult:X8}");
            Toast(copy ? "复制视频画面失败，请重试。" : "保存视频画面失败，请重试。");
        }
    }
}
