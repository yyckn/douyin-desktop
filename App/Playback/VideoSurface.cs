using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Playback;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private bool stableScreen;
    private double fullViewportWidth;
    private double videoAspect;
    // Clockwise quarter turns belong to the current item, never to playback.json.
    internal int QuarterTurns { get; private set; }
    private bool Sideways => (QuarterTurns & 1) != 0;
    private double DisplayAspect => Sideways && videoAspect > 0 ? 1 / videoAspect : videoAspect;

    private void TurnPicture(int delta)
    {
        QuarterTurns = (QuarterTurns + delta + 4) % 4;
        UpdateVideoSurface();
        // A pan valid for a landscape frame might hide a portrait frame.
        if (freeMove) TransformPicture(default, 1, 0, 0);
        else ShowChrome();
    }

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
        var width = Stage.ActualWidth;
        var height = Math.Max(0, Stage.ActualHeight - DrawerInset.Y);
        if (width <= 0 || height <= 0) return;

        if (Still.Source != null) SizePicture(Still, StillTransform, width, height);
        foreach (var frame in photoFrames.Values) SizePicture(frame.View, frame.Transform, width, height);
        if (previewOnly) return;

        if (mpvSelected)
        {
            if (videoAspect > 0 && MpvScreen.Width > 0 && MpvScreen.Height > 0)
                FitVideoSurface(MpvTransform, MpvScreen.Width, MpvScreen.Height, width, height);
            return;
        }

        if (!stableScreen || videoAspect <= 0)
        {
            Screen.Stretch = Still.Stretch;
            ScreenTransform.ScaleX = ScreenTransform.ScaleY = 1;
            SizePicture(Screen, ScreenTransform, width, height);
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
        double aspect = DisplayAspect;
        double displayWidth = Still.Stretch switch
        {
            Stretch.Uniform => Math.Min(width, height * aspect),
            Stretch.UniformToFill => Math.Max(width, height * aspect),
            _ => width
        };
        double displayHeight = Still.Stretch == Stretch.Fill ? height : displayWidth / aspect;
        // The decoder and its backing buffer stay in the source orientation.
        // Scale in source axes, rotate, then place the result in screen axes.
        transform.ScaleX = (Sideways ? displayHeight : displayWidth) / surfaceWidth;
        transform.ScaleY = (Sideways ? displayWidth : displayHeight) / surfaceHeight;
        double top = DrawerInset.Y > 0 && displayHeight < height
            ? height - displayHeight : (height - displayHeight) / 2;
        PlacePicture(transform, displayWidth, displayHeight, (width - displayWidth) / 2, top);
    }

    // Posters, album frames and motion photos do their own Stretch. Arrange
    // them in the unrotated viewport so 90° never clips a fitted portrait.
    private void SizePicture(FrameworkElement element, CompositeTransform transform, double width, double height)
    {
        var (w, h) = Sideways ? (height, width) : (width, height);
        if (element.Width != w) element.Width = w;
        if (element.Height != h) element.Height = h;
        PlacePicture(transform, width, height, 0, 0);
    }

    private void PlacePicture(CompositeTransform transform, double width, double height, double left, double top)
    {
        // Canvas children rotate about (0,0); compensate for the rotated origin.
        transform.Rotation = QuarterTurns * 90;
        transform.TranslateX = left + (QuarterTurns is 1 or 2 ? width : 0);
        transform.TranslateY = top + (QuarterTurns >= 2 ? height : 0);
    }

    internal readonly TranslateTransform DrawerInset = new();
    private void InitializeDrawerInset()
    {
        DrawerInset.RegisterPropertyChangedCallback(TranslateTransform.YProperty, (_, _) => UpdateVideoSurface());
    }
    internal void SetDrawerInset(double height) => DrawerInset.Y = height;
}
