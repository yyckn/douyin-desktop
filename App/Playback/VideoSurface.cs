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
        if (quality == 0 && !Album && session.NaturalVideoWidth > 0 && session.NaturalVideoHeight > 0)
            smartLabel = Resolution.FromSize((int)session.NaturalVideoWidth,(int)session.NaturalVideoHeight);
        if (stableScreen && session.NaturalVideoWidth > 0 && session.NaturalVideoHeight > 0)
            videoAspect = (double)session.NaturalVideoWidth / session.NaturalVideoHeight;
        UpdateVideoSurface();
    }

    private void UpdateVideoSurface()
    {
        var width = Stage.ActualWidth;
        var height = Math.Max(0, Stage.ActualHeight - DrawerInset.Y);
        if (width <= 0 || height <= 0) return;

        if (mpvSelected && videoAspect>0)
        {
            var w=Still.Stretch switch
            {
                Stretch.Uniform => Math.Min(width,height*videoAspect),
                Stretch.UniformToFill => Math.Max(width,height*videoAspect),
                _ => width
            };
            var h=Still.Stretch==Stretch.Fill?height:w/videoAspect;
            MpvScreen.Width=w;
            MpvScreen.Height=h;
            MpvTransform.TranslateX=(width-w)/2;
            MpvTransform.TranslateY=DrawerInset.Y>0 && h<height?height-h:(height-h)/2;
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

        double displayWidth = Still.Stretch switch
        {
            Stretch.Uniform => Math.Min(width, height * aspect),
            Stretch.UniformToFill => Math.Max(width, height * aspect),
            _ => width
        };
        double displayHeight = Still.Stretch == Stretch.Fill ? height : displayWidth / aspect;
        ScreenTransform.ScaleX = displayWidth / surfaceWidth;
        ScreenTransform.ScaleY = displayHeight / surfaceHeight;
        ScreenTransform.TranslateX = (width - displayWidth) / 2;
        ScreenTransform.TranslateY = DrawerInset.Y > 0 && displayHeight < height
            ? height - displayHeight : (height - displayHeight) / 2;
    }
    internal readonly TranslateTransform DrawerInset = new();
    private void InitializeDrawerInset()
    {
        DrawerInset.RegisterPropertyChangedCallback(TranslateTransform.YProperty, (_, _) => UpdateVideoSurface());
    }
    internal void SetDrawerInset(double height) => DrawerInset.Y = height;
}
