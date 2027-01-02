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
    // Populate the real transport controls without opening media, starting clocks
    // or registering another Windows media session.
    internal void ShowPreview(Video item, BitmapImage? cover, PlayerView source, string qualityPreference,
        bool previous, bool next, double inset, bool mini, int quarterTurns)
    {
        current=item;
        // The active page may still be resolving stream metadata.
        Chrome.IsHitTestVisible=false;
        if(source!=this)
        {
            mode=source.mode;
            speed=source.speed;
            volume=source.volume;
            muted=source.muted;
            DanmakuEnabled=source.DanmakuEnabled;
            autoNext=source.autoNext;
            canReverse=source.canReverse;
            reverse=source.reverse;
            SetPresentation(source.clean,source.systemFull,true,source.clean?source.Comments.Margin.Top:0,mini);
        }
        hasPrevious=previous;
        hasNext=next;
        duration=Album ? item.Album!.Photos.Length*PhotoSeconds : item.Duration/Nanoseconds;
        position=0;
        Still.Source=cover;
        Surface.Visibility=Visibility.Visible;
        QuarterTurns=quarterTurns;
        SetDrawerInset(inset);
        if(Album)PhotoIndex.Text=$"1 / {item.Album!.Photos.Length}";
        definitions.Clear();
        if(item.Live is {} live)
            BuildLiveDefinitions(live);
        else
        {
            smartLabel=Resolution.Automatic(item);
            definitions.Add(("智能",[]));
            foreach(var q in item.Qualities)
                if(!string.IsNullOrWhiteSpace(q.URL))definitions.Add((q.Name,[]));
        }
        decodedLabel=decodedRange=null;
        quality=Resolution.Resolve(qualityPreference,definitions.Select(d=>d.Name).ToArray(),LiveNow);
        selectedResolution=qualityPreference is "智能" or "最高" ? qualityPreference : definitions[quality].Name;
        DefinitionText.Text=ResolutionLabel(selectedResolution,quality,true);
        ApplyVolume();
        ApplyScale();
        ShowChrome();
        UpdateButtons();
        RedrawChapters();
        Progress();
    }

    internal void ClearPreview()
    {
        current=null;
        Still.Source=null;
        QuarterTurns=0;
        definitions.Clear();
        liveVariants=[];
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

    // Create the two expensive XAML trees only for real neighbors. The first
    // interaction may run before idle preparation; both paths use the same page.
    private SwipePreview? PreviousPage, NextPage;

    private SwipePreview SwipePage(int direction)
    {
        ref var slot = ref (direction > 0 ? ref NextPage : ref PreviousPage);
        if (slot != null) return slot;
        var page = new SwipePreview
        {
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            AllowFocusOnInteraction = false
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(page,
            Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        SwipeStrip.Children.Add(page);
        return slot = page;
    }

    private bool previewWarmQueued;

    private void QueueSwipePreview()
    {
        if (previewWarmQueued || current == null || selected < 0 || PlaybackCount <= 1 ||
            NextPage?.PreviewPlayer != null && PreviousPage?.PreviewPlayer != null) return;
        // Limit each idle callback to one neighbor. Never start a decoder or
        // fetch data on behalf of a preview.
        previewWarmQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            previewWarmQueued = false;
            if (closing || browserMinimized || authActive || mini || swipeTracking ||
                current == null || selected < 0 || player?.CanPreload != true) return;
            int step = player.Reverse ? -1 : 1;
            if (NextPage?.PreviewPlayer == null && (uint)(selected + step) < PlaybackCount)
            {
                SwipePage(1).EnsurePreviewControls();
                QueueSwipePreview();
            }
            else if (PreviousPage?.PreviewPlayer == null && (uint)(selected - step) < PlaybackCount)
                SwipePage(-1).EnsurePreviewControls();
        });
    }

    private void PrepareSwipePages()
    {
        int step = player!.Reverse ? -1 : 1;
        Prepare(selected - step, -1);
        Prepare(selected + step, 1);

        void Prepare(int index, int direction)
        {
            var item = (uint)index < PlaybackCount ? VideoAt(index) : null;
            var page = direction > 0 ? NextPage : PreviousPage;
            if (item == page?.Item) return;
            if (item == null) page?.Clear();
            else PrepareSwipePage(SwipePage(direction), item, direction, direction);
        }
    }

    private void PrepareSwipePage(SwipePreview preview, Video item, int direction, int motion)
    {
        var active=player!;
        var index=selected+(active.Reverse?-direction:direction);
        var before=index>0;
        var after=index+1<PlaybackCount || PlaybackMore;
        var showPanel=ShouldOpenThread(item);
        var cover=active.NeighborCover(item,direction);
        var controls=preview.Prepare(item,cover,motion*Watch.ActualHeight);
        preview.VideoMica.CornerRadius=VideoMica.CornerRadius;
        SetPlaybackBackground(preview.Stage,ref preview.Blur,cover,preview.VideoMica);
        preview.Prev.IsEnabled=active.Reverse?after:before;
        preview.Next.IsEnabled=active.Reverse?before:after;
        controls.ShowPreview(item,cover,active,prefs.DefaultQuality,preview.Prev.IsEnabled,preview.Next.IsEnabled,
            showPanel && bottomDrawer?Aside.Height:0,mini,PreviewTurns(item,Environment.TickCount64));
        controls.RailHost.Margin=active.RailHost.Margin;
        preview.Rail.Visibility=Rail.Visibility;
        preview.StepGroup.Visibility=StepGroup.Visibility;
        preview.StepGroup.Margin=StepGroup.Margin;
        preview.StepGroup.Background=StepGroup.Background;
        preview.StepGroup.BorderBrush=StepGroup.BorderBrush;
        preview.Prev.Height=preview.Next.Height=Prev.Height;
        preview.RailAuthor.Margin=RailAuthor.Margin;
        preview.ActionGroup.Spacing=ActionGroup.Spacing;
        foreach(Microsoft.UI.Xaml.Controls.Button button in preview.ActionGroup.Children)button.Padding=Like.Padding;
        preview.LikeText.Visibility=preview.DiscussText.Visibility=preview.SaveText.Visibility=preview.ShareText.Visibility=LikeText.Visibility;
        preview.Options.Height=Options.Height;
        preview.Options.Margin=Options.Margin;
        preview.Caption.Visibility=Caption.Visibility;
        preview.Caption.Margin=Caption.Margin;
        preview.CaptionScroll.MaxHeight=CaptionScroll.MaxHeight;
        preview.Created.Visibility=Created.Visibility;
        preview.AuthorButton.MaxWidth=AuthorButton.MaxWidth;
        preview.PlaybackHeader.Visibility=PlaybackHeader.Visibility;
        preview.ReturnButton.Visibility=ReturnButton.Visibility;
        preview.ReturnLabel.Text=PlaybackBackLabel(false);
        controls.SetLiveMode(GuestFor(preview,item),mini);
        preview.OpenSearch.Visibility=OpenSearch.Visibility;
        preview.OverlayListTitle.Text=OverlayListTitle.Text;
        preview.OverlayListTitle.MaxWidth=OverlayListTitle.MaxWidth;
        RenderInfo(preview,item);
        preview.Aside.Visibility=Show(showPanel);
        if(showPanel)
        {
            int tab=inner==null?0:Math.Max(0,SideTabs.SelectedIndex);
            PreparePanel(preview,item,tab);
        }
        preview.Visibility=Visibility.Visible;
    }

    private void PreparePanel(SwipePreview view, Video item, int tab)
    {
        view.Thread.Items.Clear();
        view.Thread.Header=view.Thread.Footer=null;
        var panel=view.Aside;
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(panel,bottomDrawer?0:2);
        Microsoft.UI.Xaml.Controls.Grid.SetColumnSpan(panel,bottomDrawer?3:1);
        panel.VerticalAlignment=Aside.VerticalAlignment;
        panel.HorizontalAlignment=Aside.HorizontalAlignment;
        panel.Height=Aside.Height;
        panel.Width=Aside.Width;
        panel.CornerRadius=Aside.CornerRadius;
        panel.BorderThickness=Aside.BorderThickness;
        panel.Style=Aside.Style;
        view.AsideContent.Width=AsideContent.Width;
        view.AsideContent.Padding=AsideContent.Padding;
        view.AsideBodyFill.Visibility=Show(!bottomDrawer);
        tab=SetPanelContent(view,item,tab);
        view.CommentProgress.Visibility=Show(tab==0 && item.Live==null);
        if(tab==0 && item.Live==null)
        {
            SetCommentHeader(view,item);
            ShowPreviewComments(view);
        }
        if(tab==1 && item.Live==null)
        {
            view.SideAvatar.ProfilePicture=Card.Image(item.Avatar,96);
            view.SideAvatar.DisplayName=item.Author;
            view.SideName.Text="@"+item.Author;
        }
    }

    private void DragSwipe(double offset)
    {
        if (!swipeTracking || swipeVisual == null) return;
        // Both neighboring pages are already placed. One compositor property moves
        // picture, controls and discussion without a measure pass on pointer moves.
        double height = Watch.ActualHeight;
        var target = offset < 0 ? NextPage : PreviousPage;
        swipeOffset = (float)(target?.Item == null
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
        PreviousPage?.Clear();
        NextPage?.Clear();
    }

    private async Task<BitmapImage?> SlideTo(Video next, int direction, int motion, CancellationToken token)
    {
        commentDirection=direction;
        PrimeComments();
        if (Watch.ActualHeight < 1 || swipeVisual == null && !player!.CanSlide)
            return player!.NeighborCover(next, direction);
        if (swipeVisual == null) StartStrip();
        var preview = SwipePage(direction);
        if (preview.Item != next) PrepareSwipePage(preview, next, direction, motion);
        var cover = preview.Poster;
        await SettleSwipe(-Math.Sign(motion) * (float)Watch.ActualHeight, token);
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
