using Windows.Media;
using Windows.Storage.Streams;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private SystemMediaTransportControls? transport;
    private CancellationTokenSource? artworkRequest;
    private IRandomAccessStream? artwork;

    private void PublishMedia(Video video)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Main);
            transport = Windows.Media.SystemMediaTransportControlsInterop.GetForWindow(hwnd);
            transport.ButtonPressed += MediaButtonPressed;
            var display = transport.DisplayUpdater;
            display.ClearAll();
            // The Windows media card exposes the creator line via MusicProperties.Artist.
            display.Type = MediaPlaybackType.Music;
            var title = video.Desc.Replace('\r',' ').Replace('\n',' ').Trim();
            display.MusicProperties.Title = title.Length > 0 ? title :
                video.Live != null ? "直播" : video.Album != null ? "图文" : "抖音视频";
            display.MusicProperties.Artist = video.Author.Trim();
            display.Update();
            transport.IsEnabled = true;
            SyncMediaControls();
            artworkRequest = new();
            _ = LoadArtwork(video, artworkRequest.Token);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine(e);
            CloseMediaControls();
        }
    }

    private async Task LoadArtwork(Video video, CancellationToken ct)
    {
        string?[] candidates = [video.Cover,video.Poster,video.WideCover,video.Album?.Photos.FirstOrDefault()?.URL,video.Avatar];
        foreach (var address in candidates.Distinct())
        {
            if (ct.IsCancellationRequested) return;
            if (!Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http")) continue;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                var stream = await RandomAccessStreamReference.CreateFromUri(uri).OpenReadAsync().AsTask(timeout.Token);
                if (ct.IsCancellationRequested || transport == null || stream.Size == 0)
                {
                    stream.Dispose();
                    continue;
                }
                artwork?.Dispose();
                artwork = stream;
                var display = transport.DisplayUpdater;
                display.Thumbnail = RandomAccessStreamReference.CreateFromStream(stream);
                display.Update();
                return;
            }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine(e); }
        }
    }

    private void MediaButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs e)
    {
        var button = e.Button;
        var item = current;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (transport != sender || item == null || item != current) return;
            switch (button)
            {
                case SystemMediaTransportControlsButton.Play: Handle(failed ? "retry" : "play"); break;
                case SystemMediaTransportControlsButton.Pause: Handle("pause"); break;
                case SystemMediaTransportControlsButton.Previous when hasPrevious: Command?.Invoke("prev"); break;
                case SystemMediaTransportControlsButton.Next when hasNext: Command?.Invoke("next"); break;
            }
        });
    }

    private void SyncMediaControls()
    {
        if (transport == null) return;
        try
        {
            transport.IsPlayEnabled = true;
            transport.IsPauseEnabled = !failed;
            transport.IsPreviousEnabled = hasPrevious;
            transport.IsNextEnabled = hasNext;
            transport.PlaybackStatus = failed ? MediaPlaybackStatus.Stopped :
                paused ? MediaPlaybackStatus.Paused : !ready && !Album ? MediaPlaybackStatus.Changing : MediaPlaybackStatus.Playing;
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine(e); }
    }

    private void CloseMediaControls()
    {
        artworkRequest?.Cancel();
        artworkRequest?.Dispose();
        artworkRequest = null;
        if (transport != null)
        {
            try
            {
                transport.ButtonPressed -= MediaButtonPressed;
                transport.PlaybackStatus = MediaPlaybackStatus.Closed;
                transport.IsEnabled = false;
                transport.DisplayUpdater.ClearAll();
                transport.DisplayUpdater.Update();
            }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine(e); }
            transport = null;
        }
        artwork?.Dispose();
        artwork = null;
    }
}
