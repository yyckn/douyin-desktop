using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Numerics;
using Windows.UI.ViewManagement;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private readonly UISettings animationSettings = new();
    private BitmapImage? previousCover, nextCover;

    // Decode only neighboring covers. The outgoing video continues to play
    // during the push, and its decoder is released before the next one starts.
    internal void PrepareNeighbors(Video? previous, Video? next)
    {
        previousCover = PrepareCover(previous, previousCover);
        nextCover = PrepareCover(next, nextCover);
    }

    internal static BitmapImage? PrepareCover(Video? v, BitmapImage? cached)
    {
        if (v == null || v.Local) return null;
        string address = v.Album?.Photos.FirstOrDefault()?.URL is { Length: > 0 } photoUrl
            ? photoUrl : v.Poster.Length > 0 ? v.Poster : v.Cover;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return null;
        if (cached?.UriSource == uri) return cached;
        return new BitmapImage { DecodePixelWidth = 780, CreateOptions = BitmapCreateOptions.None, UriSource = uri };
    }

    internal bool CanSlide => !listening && animationSettings.AnimationsEnabled;
    internal bool AnimationsEnabled => animationSettings.AnimationsEnabled;
    internal BitmapImage? NeighborCover(Video next, int direction) =>
        PrepareCover(next, direction > 0 ? nextCover : previousCover);
    internal void MatchPreview(Microsoft.UI.Xaml.Controls.Image image, Microsoft.UI.Xaml.Media.ScaleTransform scale)
    {
        image.Stretch = Still.Stretch;
        scale.ScaleX = scale.ScaleY = PresetZoom;
    }
}

public sealed partial class MainWindow
{
    private long swipeId;
    private void ViewportChanged(object sender, SizeChangedEventArgs args)
    {
        ViewportClip.Rect = new(0, 0, args.NewSize.Width, args.NewSize.Height);
        player?.SetFullViewportWidth(args.NewSize.Width);
    }
    private void PreviewSized(object sender, SizeChangedEventArgs args) =>
        PreviewClip.Rect = new(0, 0, args.NewSize.Width, args.NewSize.Height);

    private static Visual SwipeVisual(UIElement element)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        return ElementCompositionPreview.GetElementVisual(element);
    }

    private void ResetSwipe()
    {
        if (Arrival.Visibility == Visibility.Collapsed) return;
        swipeId++;
        Arrival.Visibility = Visibility.Collapsed;
        ArrivalCover.Source = null;
        if(arrivalBlur!=null) arrivalBlur.Source=null;
        foreach (var element in new[] { Watch, Arrival })
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Translation.Y");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    private async Task<BitmapImage?> SlideTo(Video next, int direction, CancellationToken token)
    {
        var preview = player!.NeighborCover(next, direction);
        if (!player.CanSlide || Watch.ActualHeight < 1) return preview;
        var id = ++swipeId;
        var distance = (float)Watch.ActualHeight * Math.Sign(direction);
        SetPlaybackBackground(ArrivalStage,ref arrivalBlur,preview);
        ArrivalCover.Source = preview;
        player.MatchPreview(ArrivalCover, ArrivalZoom);
        ArrivalAside.Visibility = Show(ShouldOpenThread(next));
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(ArrivalAside,bottomDrawer ? 0 : 1);
        ArrivalAside.VerticalAlignment=Aside.VerticalAlignment;
        ArrivalAside.Height=Aside.Height;
        ArrivalAside.CornerRadius=Aside.CornerRadius;
        ArrivalAside.Background=Aside.Background;
        ArrivalAside.Width = Aside.Width;
        ArrivalHeader.Margin = AsideContent.Padding;
        ArrivalTitle.Text = next.Live == null ? $"评论  {Card.Count(next.Comments)}" : "直播互动";
        var origin = Stage.TransformToVisual(Watch).TransformPoint(new(0,0));
        ArrivalStage.Margin = new(origin.X, origin.Y,
            Math.Max(0, Watch.ActualWidth - origin.X - Stage.ActualWidth - Aside.ActualWidth),
            Math.Max(0, Watch.ActualHeight - origin.Y - Stage.ActualHeight));
        ArrivalStage.CornerRadius = Stage.CornerRadius;
        Arrival.Visibility = Visibility.Visible;
        try
        {
            var outgoing = SwipeVisual(Watch);
            var incoming = SwipeVisual(Arrival);
            var compositor = outgoing.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new(.22f, .65f), new(.25f, 1));
            void Move(Visual visual, float from, float to)
            {
                var animation = compositor.CreateScalarKeyFrameAnimation();
                animation.InsertKeyFrame(0, from);
                animation.InsertKeyFrame(1, to, easing);
                animation.Duration = TimeSpan.FromMilliseconds(220);
                visual.StartAnimation("Translation.Y", animation);
            }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            Move(outgoing, 0, -distance);
            Move(incoming, distance, 0);
            batch.Completed += (_, _) => done.TrySetResult();
            batch.End();
            // Minimized windows can suspend composition. Never stall navigation.
            await Task.WhenAny(done.Task, Task.Delay(360, token));
            token.ThrowIfCancellationRequested();
            return preview;
        }
        finally
        {
            if (id == swipeId) ResetSwipe();
        }
    }
}

