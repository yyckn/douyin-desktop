using Microsoft.UI.Xaml.Media;
using Windows.Media.Playback;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private bool stableScreen;
    private double fullViewportWidth;
    private double videoAspect;

    internal void SetFullViewportWidth(double width)
    {
        fullViewportWidth = width;
        if (stableScreen) UpdateVideoSurface();
    }

    private void ScreenSizeChanged(MediaPlaybackSession session, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (player?.PlaybackSession == session) RefreshVideoAspect(session);
        });

    private void RefreshVideoAspect(MediaPlaybackSession session)
    {
        if (session.NaturalVideoWidth > 0 && session.NaturalVideoHeight > 0)
        {
            string? range = null;
            if (!LiveNow && !Album)
            {
                try { range=MediaInfo.WindowsRange(player); }
                catch (Exception ex) { PlaybackDiagnostic($"range_unavailable type={DiagnosticsLog.Outcome(ex)}"); }
            }
            UpdateResolutionLabel((int)session.NaturalVideoWidth,(int)session.NaturalVideoHeight,range);
        }
        if (stableScreen && session.NaturalVideoWidth > 0 && session.NaturalVideoHeight > 0)
            videoAspect = (double)session.NaturalVideoWidth / session.NaturalVideoHeight;
        UpdateVideoSurface();
    }

    private void UpdateVideoSurface()
    {
        if(previewOnly)return;
        var width = Stage.ActualWidth;
        var height = Math.Max(0, Stage.ActualHeight - DrawerInset.Y);
        if (width <= 0 || height <= 0) return;

        if (mpvSelected)
        {
            if (videoAspect > 0 && MpvScreen.Width > 0 && MpvScreen.Height > 0)
                FitVideoSurface(MpvTransform, MpvScreen.Width, MpvScreen.Height, width, height);
            return;
        }

        if (!stableScreen || videoAspect <= 0)
        {
            Screen.Stretch = Still.Stretch;
            Screen.Width = width;
            Screen.Height = height;
            ScreenTransform.ScaleX = ScreenTransform.ScaleY = 1;
            ScreenTransform.TranslateX = ScreenTransform.TranslateY = 0;
            return;
        }

        double aspect = videoAspect;
        // Keep the decoder's render target at the full viewport size while the
        // comment column moves. Only the displayed rectangle changes per frame.
        var surfaceWidth = Math.Max(1, Math.Min(fullViewportWidth > 0 ? fullViewportWidth : width, height * aspect));
        var surfaceHeight = surfaceWidth / aspect;
        Screen.Stretch = Stretch.Fill;
        if (Screen.Width != surfaceWidth) Screen.Width = surfaceWidth;
        if (Screen.Height != surfaceHeight) Screen.Height = surfaceHeight;
        FitVideoSurface(ScreenTransform, surfaceWidth, surfaceHeight, width, height);
    }

    private void FitVideoSurface(CompositeTransform transform, double surfaceWidth, double surfaceHeight,
        double width, double height)
    {
        double aspect = videoAspect;
        double displayWidth = Still.Stretch switch
        {
            Stretch.Uniform => Math.Min(width, height * aspect),
            Stretch.UniformToFill => Math.Max(width, height * aspect),
            _ => width
        };
        double displayHeight = Still.Stretch == Stretch.Fill ? height : displayWidth / aspect;
        transform.ScaleX = displayWidth / surfaceWidth;
        transform.ScaleY = displayHeight / surfaceHeight;
        transform.TranslateX = (width - displayWidth) / 2;
        transform.TranslateY = DrawerInset.Y > 0 && displayHeight < height
            ? height - displayHeight : (height - displayHeight) / 2;
    }
    internal readonly TranslateTransform DrawerInset = new();
    private void InitializeDrawerInset()
    {
        DrawerInset.RegisterPropertyChangedCallback(TranslateTransform.YProperty, (_, _) => UpdateVideoSurface());
    }
    internal void SetDrawerInset(double height) => DrawerInset.Y = height;
}
