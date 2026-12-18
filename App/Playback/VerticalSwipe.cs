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
    private bool swipeTracking;
    private float swipeOffset;
    private Visual? swipeVisual;

    private void ViewportChanged(object sender, SizeChangedEventArgs args)
    {
        ViewportClip.Rect = new(0, 0, args.NewSize.Width, args.NewSize.Height);
        player?.SetFullViewportWidth(args.NewSize.Width);
        if (swipeTracking) player?.CancelVideoDrag();
    }

    private void StartStrip()
    {
        player!.SwipeActive = true;
        ElementCompositionPreview.SetIsTranslationEnabled(SwipeStrip, true);
        swipeVisual = ElementCompositionPreview.GetElementVisual(SwipeStrip);
    }

    private bool StartSwipe(bool titlePress)
    {
        if (stepping || swipeTracking || current == null || player == null || authActive ||
            Watch.ActualHeight < 1 || selected < 0 ||
            titlePress && AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
            return false;
        FinishPanelMotion();
        StartStrip();
        swipeTracking = true;
        PrepareSwipePages();
        return true;
    }

    private void PrepareSwipePages()
    {
        int step = player!.Reverse ? -1 : 1;
        Prepare(PreviousPage, selected - step, -1);
        Prepare(NextPage, selected + step, 1);

        void Prepare(SwipePreview preview, int index, int direction)
        {
            var item = (uint)index < PlaybackCount ? VideoAt(index) : null;
            if (item == preview.Item) return;
            if (item == null) preview.Clear();
            else PrepareSwipePage(preview, item, direction);
        }
    }

    private void PrepareSwipePage(SwipePreview preview, Video item, int direction)
    {
        var tab = (inner == null ? 0 : SideTabs.SelectedIndex) switch
        {
            1 => "作者",
            2 when item.Mix.ID.Length > 0 => "合集",
            3 => "相关推荐",
            _ => $"评论  {Card.Count(item.Comments)}"
        };
        preview.Prepare(player!, item, direction, Watch.ActualHeight, PublishedTime(item.Created),
            mini, ShouldOpenThread(item) ? Aside : null, bottomDrawer, AsideContent.Padding, tab);
        preview.Mica.CornerRadius = VideoMica.CornerRadius;
        SetPlaybackBackground(preview.Host, ref preview.Blur, preview.Poster, preview.Mica);
        preview.Visibility = Visibility.Visible;
    }

    private void DragSwipe(double offset)
    {
        if (!swipeTracking || swipeVisual == null) return;
        // Both neighboring pages are already placed. One compositor property moves
        // picture, controls and discussion without a measure pass on pointer moves.
        double height = Watch.ActualHeight;
        var target = offset < 0 ? NextPage : PreviousPage;
        swipeOffset = (float)(target.Item == null
            ? Math.Clamp(offset * .18, -56, 56)
            : Math.Clamp(offset, -height, height));
        swipeVisual.Properties.InsertVector3("Translation", new(0, swipeOffset, 0));
    }

    private void EndSwipe(double offset, double velocity, bool canceled)
    {
        if (!swipeTracking) return;
        swipeTracking = false;
        double distance = Math.Abs(offset);
        bool flick = distance >= 26 && Math.Abs(velocity) >= .55 && Math.Sign(offset) == Math.Sign(velocity);
        bool commit = !canceled && (distance >= Math.Min(160, Watch.ActualHeight * .25) || flick);
        Run(() => Step(commit ? -Math.Sign(offset) : 0, fromDrag:true));
    }

    private void ResetSwipe()
    {
        swipeTracking = false;
        if (swipeVisual == null) return;
        swipeVisual.StopAnimation("Translation.Y");
        swipeVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        swipeVisual = null;
        swipeOffset = 0;
        if (player != null) player.SwipeActive = false;
        PreviousPage.Clear();
        NextPage.Clear();
    }

    private async Task<BitmapImage?> SlideTo(Video next, int direction, CancellationToken token)
    {
        if (Watch.ActualHeight < 1 || swipeVisual == null && !player!.CanSlide)
            return player!.NeighborCover(next, direction);
        if (swipeVisual == null) StartStrip();
        var preview = direction > 0 ? NextPage : PreviousPage;
        if (preview.Item != next) PrepareSwipePage(preview, next, direction);
        var cover = preview.Poster;
        await SettleSwipe(-Math.Sign(direction) * (float)Watch.ActualHeight, token);
        return cover;
    }

    private async Task SettleSwipe(float target, CancellationToken token)
    {
        if (swipeVisual == null || player?.AnimationsEnabled != true || Math.Abs(target - swipeOffset) < 1) return;
        float portion = Math.Abs(target - swipeOffset) / Math.Max(1, (float)Watch.ActualHeight);
        var compositor = swipeVisual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new(.22f, .65f), new(.25f, 1));
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0, swipeOffset);
        animation.InsertKeyFrame(1, target, easing);
        animation.Duration = TimeSpan.FromMilliseconds(90 + 130 * Math.Min(1, portion));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        swipeVisual.StartAnimation("Translation.Y", animation);
        batch.Completed += (_, _) => done.TrySetResult();
        batch.End();
        await Task.WhenAny(done.Task, Task.Delay(360, token));
        token.ThrowIfCancellationRequested();
        swipeOffset = target;
    }
}
