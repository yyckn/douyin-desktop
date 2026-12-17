using Microsoft.UI.Xaml;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace MyDouyin;

public sealed partial class PlayerView
{
    // A slide owns at most one muted visual clip. Its music continues in the
    // ordinary album player and is never restarted by the replay button.
    private MediaPlayer? motion;
    private MediaSource? motionSource;
    private CancellationTokenSource? motionAttempt;
    private Uri? motionFallback;
    private bool motionForSlide, motionOpened, motionReplay;
    private double motionElapsed;

    private void SetMotionPhoto(Photo image, bool replay = false)
    {
        CloseMotion();
        if (listening) return;
        motionForSlide = true;
        if (!Uri.TryCreate(image.LiveVideoURL, UriKind.Absolute, out var uri) ||
            !(uri.Scheme is "https" or "http" || uri.IsFile && current?.Local == true)) return;

        ReplayMotion.Visibility = Visibility.Visible;
        MotionLabel.Text = "实况";
        motionReplay = replay;
        motionElapsed = 0;
        motionAttempt = new CancellationTokenSource();
        if (uri.Host == "www.douyin.com" && uri.AbsolutePath.StartsWith("/aweme/", StringComparison.Ordinal))
            _ = OpenMotionProxy(uri, motionAttempt);
        else
        {
            if (!uri.IsFile && !uri.IsLoopback) motionFallback = uri;
            OpenMotion(uri);
        }
    }

    private async Task OpenMotionProxy(Uri uri, CancellationTokenSource attempt)
    {
        try
        {
            var url = await Api.Call<string>("MediaProxy", new { url = uri.AbsoluteUri }, attempt.Token);
            if (motionAttempt != attempt) return;
            if (Uri.TryCreate(url, UriKind.Absolute, out var local) && local.IsLoopback && local.Scheme == "http")
            {
                OpenMotion(local);
                return;
            }
        }
        catch (Exception) { if (motionAttempt != attempt) return; }
        CloseMotion(keepBadge: true, error: true);
    }

    private void OpenMotion(Uri uri)
    {
        try
        {
            motion = new MediaPlayer { AutoPlay = false, IsMuted = true, Volume = 0, IsLoopingEnabled = false };
            motion.CommandManager.IsEnabled = false;
            motion.MediaOpened += MotionOpened;
            motion.MediaEnded += MotionEnded;
            motion.MediaFailed += MotionFailed;
            motionSource = MediaSource.CreateFromUri(uri);
            Screen.SetMediaPlayer(motion);
            motion.Source = motionSource;
            SyncMotionPlayback();
        }
        catch (Exception) { RetryMotion(); }
    }

    private void MotionOpened(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (sender != motion) return;
        motionOpened = true;
        SetMotionRate();
        SyncMotionPlayback();
    });

    private void MotionEnded(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (sender == motion) CloseMotion(keepBadge: true);
    });

    private void MotionFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (sender == motion) RetryMotion();
    });

    private void RetryMotion()
    {
        if (motionFallback is { } uri && motionAttempt != null)
        {
            ReleaseMotionDecoder();
            _ = OpenMotionProxy(uri, motionAttempt);
        }
        else CloseMotion(keepBadge: true, error: true);
    }

    private void SetMotionRate()
    {
        if (!motionOpened || motion == null) return;
        try { motion.PlaybackSession.PlaybackRate = EffectiveRate; }
        catch (Exception) { /* Unsupported rates leave the clip at its native speed. */ }
    }

    private void SyncMotionPlayback()
    {
        if (motion == null) return;
        // Explicit replay works even while the slide show and its music are paused.
        if (paused && !motionReplay) motion.Pause();
        else motion.Play();
    }

    private void TickMotion(double delta)
    {
        if (motionAttempt == null || paused && !motionReplay) return;
        motionElapsed += delta * Math.Min(1, EffectiveRate);
        // Limit the dwell even when a CDN stalls or a clip has no known duration.
        if (motionElapsed >= 10)
        {
            CloseMotion(keepBadge: true, error: !motionOpened);
            return;
        }
        if (motionOpened && motion != null && Still.Visibility == Visibility.Visible &&
            motion.PlaybackSession.PlaybackState == MediaPlaybackState.Playing &&
            motion.PlaybackSession.Position > TimeSpan.Zero)
            Still.Visibility = Visibility.Collapsed;
    }

    private void ReplayMotionClicked(object sender, RoutedEventArgs e)
    {
        if (current?.Album is not { } album || (uint)photo >= album.Photos.Length || listening) return;
        SetMotionPhoto(album.Photos[photo], replay: true);
        ShowChrome();
    }

    private void ReleaseMotionDecoder()
    {
        Still.Visibility = Visibility.Visible;
        motionOpened = false;
        motionFallback = null;
        if (motion is { } old)
        {
            motion = null;
            old.MediaOpened -= MotionOpened;
            old.MediaEnded -= MotionEnded;
            old.MediaFailed -= MotionFailed;
            if (Screen.MediaPlayer == old) Screen.SetMediaPlayer(null);
            old.Dispose();
        }
        motionSource?.Dispose();
        motionSource = null;
    }

    private void CloseMotion(bool keepBadge = false, bool error = false)
    {
        var attempt = motionAttempt;
        motionAttempt = null;
        attempt?.Cancel();
        attempt?.Dispose();
        ReleaseMotionDecoder();
        motionReplay = false;
        motionForSlide = keepBadge;
        ReplayMotion.Visibility = Visible(keepBadge);
        MotionLabel.Text = error ? "重试实况" : "重播实况";
    }
}
