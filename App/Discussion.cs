using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Text.RegularExpressions;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using TextRun = Microsoft.UI.Xaml.Documents.Run;

namespace MyDouyin;

public sealed partial class Comment
{
    // Keep data (never controls) with the cached root when its row is recycled.
    internal ReplyThread? ThreadState { get; set; }
    public Comment[]? IncludedReplies { get; set; }
    public CommentLink[] Links { get; set => field = value ?? []; } = [];
}

internal sealed class ReplyThread(Comment root)
{
    public List<Comment> Items { get; } = Included(root);
    // An inline preview is not a server page. Only a complete set can
    // finish the thread; otherwise merge the real first page by reply ID.
    public int NextPage { get; private set; } =
        root.IncludedReplies is {Length:>0} rows && rows.Length==root.Replies ? -1 : 0;

    static List<Comment> Included(Comment root)
    {
        if (root.IncludedReplies is not {Length:>0} items) return [];
        foreach (var child in items) child.ParentID=root.ID;
        return [..items];
    }
    public bool Expanded { get; set; }
    public long VerificationUntil { get; set; }
    public int VerificationRevision { get; set; }

    public int InsertSent(Comment target, Comment sent)
    {
        Expanded = true;
        // A concurrent page load may already have returned this reply.
        Items.RemoveAll(r => r.ID == sent.ID);
        sent.ParentID = root.ID;
        sent.ReplyTo = target.Author;
        sent.ReplyToID = target.AuthorID;
        int index = target.ID == root.ID ? 0 : Items.FindIndex(r => r.ID == target.ID) + 1;
        Items.Insert(index, sent);
        root.Replies++;
        return index;
    }

    public int MergePage(Comment[] batch)
    {
        int old = Items.Count;
        var seen = Items.Select(r => r.ID).ToHashSet(StringComparer.Ordinal);
        foreach (var reply in batch)
        {
            if (reply.ID.Length!=0 && !seen.Add(reply.ID)) continue;
            reply.ParentID = root.ID;
            Items.Add(reply);
        }
        // An overlapping page can consist entirely of locally inserted replies.
        NextPage = batch.Length == 0 || Items.Count >= root.Replies ? -1 : NextPage + 1;
        Expanded = Items.Count > 0;
        return Items.Count - old;
    }
}

public sealed partial class CommentPic
{
    public string StickerID { get; set; } = "";
    public string StickerURI { get; set; } = "";
    public int StickerType { get; set; }
}

public sealed partial class MainWindow
{
    public sealed record RoomGift(long ID, string Name, int Price, string? Icon=null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string Cost => $"{Price}钻";
        [System.Text.Json.Serialization.JsonIgnore]
        public BitmapImage? Picture => Card.Image(Icon,96);
        [System.Text.Json.Serialization.JsonIgnore]
        public Visibility Placeholder => Show(string.IsNullOrEmpty(Icon));
    }
    private sealed record UserBullet(string ID, string Text, long At);
    private CancellationTokenSource? discussion, bulletSession;
    private DyEmoji[]? emojis;
    private readonly Dictionary<string, string> emojiUrls = new();
    private readonly HashSet<string> commentIds = [];
    private readonly HashSet<ulong> liveIds = [];
    private (Comment Target, Action<Comment, Comment> Insert)? replying;
    private string? picturePath;
    private byte[]? pictureBytes;
    private bool sending, gifting;
    private int commentPage;
    private ImagePreviewWindow? imagePreview;

    static void DiscussionHint(Button button, string label)
    {
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }

    Button DiscussionActionButton(string glyph, string label, Action? onClick = null, string? caption = null)
    {
        var button = new Button { Style = (Style)Aside.Resources["DiscussionButton"] };
        SetDiscussionIcon(button, glyph, label, caption);
        if (onClick != null) button.Click += (_, _) => onClick();
        return button;
    }

    static void SetDiscussionIcon(Button button, string glyph, string label, string? caption = null, bool liked = false)
    {
        DiscussionHint(button, label);
        var icon = new FontIcon { Glyph = glyph, FontSize = 15 };
        if (liked) icon.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Crimson);
        if (string.IsNullOrEmpty(caption))
        {
            button.Content = icon;
            return;
        }
        var content = new Grid { ColumnSpacing = 5 };
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var text = new TextBlock
        {
            Text = caption, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(text, 1);
        content.Children.Add(icon);
        content.Children.Add(text);
        button.Content = content;
    }

    Button CommentPager(Video video, CancellationToken ct, bool retry = false)
    {
        var button = DiscussionActionButton(retry ? "\uE72C" : "\uE712", retry ? "重新加载评论" : "加载更多评论",
            () => Run(() => MoreComments(video, ct)),retry ? "重新加载评论" : null);
        button.HorizontalAlignment = HorizontalAlignment.Center;
        if (!retry) button.Width = 56;
        return button;
    }

    private Storyboard? panelMotion;
    private ScrollViewer? commentScroll;
    private bool commentLoading, commentHasMore = true;
    private int pendingReplyLoads;
    private bool hasReplyThreads;

    void UpdateReplyInterest()
    {
        account.SetReplyInterest(signedIn && hasReplyThreads && !closing && discussion!=null &&
            current is {Live:null} && SideTabs.SelectedIndex==0);
    }

    private void UpdateCommentProgress()
    {
        CommentProgress.Visibility = Show(discussion != null && SideTabs.SelectedIndex == 0 &&
            (commentLoading || pendingReplyLoads > 0 || waitingForCommentPanel));
    }

    private void FinishPanelMotion()
    {
        if (panelMotion == null) return;
        var motion = panelMotion;
        panelMotion = null;
        motion.Stop();
        if (discussion == null) ClearThread();
    }

    // A single animated column drives both the video viewport and the left
    // edge of the panel. Its contents keep their final width while sliding.
    private void SlidePanel(double from, double to)
    {
        if (bottomDrawer)
        {
            var slide = new Storyboard();
            panelMotion=slide;
            var offset=new DoubleAnimation {
                From=to==0 ? 0 : Aside.Height, To=to==0 ? Aside.Height : 0,
                Duration=new Duration(TimeSpan.FromMilliseconds(240)),
                EasingFunction=new CubicEase { EasingMode=to==0 ? EasingMode.EaseIn : EasingMode.EaseOut }
            };
            Storyboard.SetTarget(offset,DrawerOffset);
            Storyboard.SetTargetProperty(offset,"Y");
            slide.Children.Add(offset);
            if (player != null)
            {
                var inset=new DoubleAnimation {
                    From=to==0 ? Aside.Height : 0, To=to==0 ? 0 : Aside.Height,
                    Duration=offset.Duration, EnableDependentAnimation=true,
                    EasingFunction=new CubicEase { EasingMode=to==0 ? EasingMode.EaseIn : EasingMode.EaseOut }
                };
                Storyboard.SetTarget(inset,player.DrawerInset);
                Storyboard.SetTargetProperty(inset,"Y");
                slide.Children.Add(inset);
            }
            slide.Completed+=(_,_)=>{if(panelMotion==slide) FinishPanelMotion();};
            slide.Begin();
            return;
        }
        var motion = panelMotion = new Storyboard();
        var width = new DoubleAnimation
        {
            From=from, To=to, Duration=TimeSpan.FromMilliseconds(210),
            EnableDependentAnimation=true,
            EasingFunction=new CubicEase { EasingMode=EasingMode.EaseOut }
        };
        Storyboard.SetTarget(width,Aside);
        Storyboard.SetTargetProperty(width,"Width");
        motion.Children.Add(width);
        motion.Completed += (_,_) => { if (panelMotion==motion) FinishPanelMotion(); };
        motion.Begin();
    }

    void EndThread(bool animate=false,bool carryComments=false)
    {
        CancelCommentPanelCheck();
        StopRoster();
        var from = Aside.ActualWidth;
        smilePopup?.Hide();
        discussion?.Cancel();
        discussion?.Dispose();
        discussion = null;
        if (!carryComments) DropCommentLeads();
        hasReplyThreads=false;
        account.SetReplyInterest(false);
        pendingReplyLoads = 0;
        UpdateCommentProgress();
        if (Aside.Visibility == Visibility.Collapsed) return;
        Aside.IsHitTestVisible=false;
        panelMotion?.Stop();
        panelMotion=null;
        if (animate && from>0 && player?.AnimationsEnabled==true && !closing)
        {
            SlidePanel(from,0);
            return;
        }
        ClearThread();
    }

    private void ClearThread()
    {
        Aside.Visibility = Visibility.Collapsed;
        UpdateAsideBackdrop(0);
        ClearSideLists();
        Thread.Items.Clear();
        Thread.Header = Thread.Footer = null;
        commentIds.Clear();
        ClearLiveMessages();
        commentPage = 0;
        CommentProgress.Visibility=Visibility.Collapsed;
        commentLoading = false;
        commentHasMore = true;
        ResetInput();
        if (!closing) LayoutPlayer();
    }

    bool inheritedComments;
    void ShowThread(bool animate=false, int tab=0, bool waitForLive=false, bool inherited=false)
    {
        if (current is not { Local: false } v || discussion != null) return;
        DiagnosticsLog.Log($"side.open play={playbackId} tab={tab} animate={animate}");
        var from = Aside.Visibility==Visibility.Visible ? Aside.ActualWidth : 0;
        FinishPanelMotion();
        discussion = CancellationTokenSource.CreateLinkedTokenSource(videoToken.Token);
        Thread.Loaded -= ThreadLoaded;
        Thread.Loaded += ThreadLoaded;
        commentScroll = null;
        bool live = v.Live != null;
        Aside.Visibility = Visibility.Visible;
        Aside.IsHitTestVisible=true;
        inheritedComments=inherited && tab==0;
        SelectSideTab(live ? 0 : tab);
        player?.Focus(FocusState.Programmatic);
        Input.MaxLength = live ? 50 : 1000;
        Input.IsEnabled = Send.IsEnabled = Smiles.IsEnabled = Bullet.IsEnabled = Attachment.IsEnabled = ReplyTo.IsEnabled = !sending;
        LayoutPlayer();
        if (animate && player?.AnimationsEnabled==true) SlidePanel(from,Aside.Width);
        if (live)
        {
            LiveStatusText("正在接收直播消息…");
            if (!waitForLive && (bulletSession == null || player?.DanmakuEnabled!=true)) BeginBullets();
        }
    }

    void ThreadLoaded(object sender, RoutedEventArgs args)
    {
        commentScroll = FindScrollViewer(Thread);
        if (commentScroll is { } viewer)
        {
            viewer.ViewChanged -= CommentsViewChanged;
            viewer.ViewChanged += CommentsViewChanged;
            EnsureCommentsFill();
        }
    }

    internal static ScrollViewer? FindScrollViewer(DependencyObject node)
    {
        if (node is ScrollViewer scroll) return scroll;
        for (int i=0;i<Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node);i++)
            if (FindScrollViewer(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node,i)) is { } found) return found;
        return null;
    }

    void CommentsViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (!ReferenceEquals(sender,commentScroll) || discussion==null || SideTabs.SelectedIndex!=0) return;
        account.ReadingComments();
        if (commentScroll is { } viewer &&
            viewer.ScrollableHeight-viewer.VerticalOffset < Math.Max(100,viewer.ViewportHeight*.25))
            LoadNextCommentPage();
    }

    void EnsureCommentsFill()
    {
        if (commentScroll is not { ViewportHeight: > 1 } viewer || commentLoading ||
            !commentHasMore || SideTabs.SelectedIndex!=0) return;
        if (viewer.ScrollableHeight<=1 ||
            viewer.ScrollableHeight-viewer.VerticalOffset < Math.Max(100,viewer.ViewportHeight*.25))
            LoadNextCommentPage();
    }

    void LoadNextCommentPage()
    {
        if (authActive || waitingForCommentPanel || pendingReplyLoads!=0 || SideTabs.SelectedIndex!=0 ||
            commentLoading || !commentHasMore || Thread.Footer is Button || discussion is not { } request ||
            current is not { Live:null } video) return;
        Run(()=>MoreComments(video,request.Token));
    }

    async Task MoreComments(Video v, CancellationToken ct, bool resumed=false)
    {
        if (commentLoading || !commentHasMore) return;
        ct.ThrowIfCancellationRequested();
        commentLoading=true;
        if(commentPage>0 && activeComments!=null)activeComments.CanReturn=false;
        try
        {
            var start=Environment.TickCount64;
            DiagnosticsLog.Log($"comments.begin play={playbackId} page={commentPage}");
            var preload=commentPage==0 && activeComments?.ID==v.ID ? activeComments.Rows : null;
            var pending=ReadSidePage<Comment[]>("Comments", new { v.ID, page = commentPage }, ct,preload);
            if (!pending.IsCompleted) UpdateCommentProgress();
            if (commentPage == 0) _ = LoadSmiles(CancellationToken.None);
            Comment[] list;
            try { list=await pending; }
            catch (ApiException ex) when (preload?.IsFaulted==true && !ct.IsCancellationRequested)
            {
                // Observe a failed preload once. Only a deferred, empty account
                // read may be completed automatically when the pane is visible.
                activeComments?.Dispose();
                activeComments=null;
                if (!ex.Deferred || ex.Verify || ex.NeedLogin || !signedIn || authActive || SideTabs.SelectedIndex!=0)
                {
                    Thread.Footer=CommentPager(v,ct,retry:true);
                    return;
                }
                list=await ReadSidePage<Comment[]>("Comments",new {v.ID,page=commentPage},ct);
            }
            var received=Environment.TickCount64;
            ct.ThrowIfCancellationRequested();
            if (commentPage==0 && (activeComments==null || !activeComments.Rows.IsCompletedSuccessfully))
            {
                activeComments?.Dispose();
                activeComments=new FirstComments(v.ID) {Rows=Task.FromResult(list)};
            }
            commentPage++;
            int added = 0;
            foreach (var c in list)
            {
                if (!commentIds.Add(c.ID)) continue;
                Thread.Items.Add(CommentSlot(c, ct, images:commentPage==1 ? activeComments : null, eager:commentPage==1 && added<2));
                added++;
            }
            hasReplyThreads |= list.Any(c => c.Replies>(c.IncludedReplies?.Length ?? 0));
            UpdateReplyInterest();
            commentHasMore = added > 0 && list.Length > 0;
            Thread.Footer = commentHasMore ? null :
                new TextBlock { Text = Thread.Items.Count == 0 ? "还没有评论" : "已显示全部评论", Opacity = .68, Margin = new(6) };
            DiagnosticsLog.Log($"comments.added play={playbackId} page={commentPage-1} received={list.Length} added={added} wait_ms={received-start} insert_ms={Environment.TickCount64-received}");
            DispatcherQueue.TryEnqueue(EnsureCommentsFill);
        }
        catch (ApiException ex) when (ex.Verify)
        {
            if (ct.IsCancellationRequested || current!=v) return;
            deferWarmupUntil=Environment.TickCount64+300_000;
            int blockedPage=commentPage;
            void RetryRead()
            {
                if (!ct.IsCancellationRequested && current==v && SideTabs.SelectedIndex==0 && commentPage==blockedPage)
                    Run(()=>MoreComments(v,ct,resumed:true));
            }
            var verify=ActionButton("验证后加载评论",()=>ShowAccountOverlay(true,null,RetryRead));
            verify.HorizontalAlignment=HorizontalAlignment.Center;
            Thread.Footer=verify;
            if (SideTabs.SelectedIndex==0)
                Toast("加载评论需要完成验证。",InfoBarSeverity.Warning,verify:true,
                    automatic:signedIn && !resumed && !inheritedComments && commentPage==0 && Thread.Items.Count==0,retryRead:RetryRead);
        }
        catch
        {
            if (!ct.IsCancellationRequested)
                Thread.Footer = CommentPager(v, ct, retry: true);
            throw;
        }
        finally
        {
            if (discussion?.Token==ct)
            {
                commentLoading=false;
                UpdateCommentProgress();
            }
        }
    }

    // Build just the leading rows before the first layout pass; virtualize the rest.
    ContentControl CommentSlot(Comment c, CancellationToken ct, Video? preview=null, FirstComments? images=null, bool eager=false)
    {
        var slot = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Action<int>? refresh = null;
        bool loading = false;

        void InsertReply(Comment target, Comment sent)
        {
            if (ct.IsCancellationRequested) return;
            int index = (c.ThreadState ??= new(c)).InsertSent(target, sent);
            if (refresh != null) refresh(index);
            else if (slot.Content is StackPanel body) BuildReplies(body, index);
        }

        void Materialize()
        {
            if (ct.IsCancellationRequested || slot.Content != null) return;
            var body = new StackPanel { Spacing = 1 };
            slot.Content = body;
            body.Children.Add(CommentLine(c, ct, InsertReply, preview, images));
            if (c.Replies > 0) BuildReplies(body, -1);
        }

        void BuildReplies(StackPanel body, int inserted)
        {
            var state = c.ThreadState ??= new(c);
            var replies = state.Items;
            var nested = new StackPanel { Spacing = 6, Margin = new(28, 5, 0, 0) };
            var bar = new Grid { Margin = new(34, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var toggle = new Button { Style = (Style)Aside.Resources["DiscussionButton"] };
            var more = new Button { Style = (Style)Aside.Resources["DiscussionButton"], Margin = new(0, 0, 3, 0) };
            Grid.SetColumn(toggle, 1);
            bar.Children.Add(more);
            bar.Children.Add(toggle);
            body.Children.Add(nested);
            body.Children.Add(bar);

            void RefreshReplies(int addedIndex = -1)
            {
                bool expanded = state.Expanded;
                int nextPage = state.NextPage;
                var label = expanded ? "收起回复" : $"展开{c.Replies}条回复";
                SetDiscussionIcon(toggle, expanded ? "\uE70E" : "\uE70D", label, label);
                more.Visibility = Show(expanded && nextPage >= 0 && replies.Count < c.Replies);
                if (more.Visibility == Visibility.Visible)
                {
                    var moreLabel = nextPage==0 && c.IncludedReplies is {Length:>0}
                        ? $"展开剩余{c.Replies - replies.Count}条回复"
                        : $"展开{c.Replies - replies.Count}条回复";
                    SetDiscussionIcon(more, "\uE70D", moreLabel, moreLabel);
                }
                bar.Visibility = Show(nextPage >= 0 || replies.Count > 0);
                nested.Visibility = Show(expanded);
                if (!expanded) { nested.Children.Clear(); return; }

                // If a page won the race with publication, the sent ID already had a
                // row at the server's position. Only rebuild for that rare reorder.
                if (addedIndex >= 0 && nested.Children.Count == replies.Count)
                    nested.Children.Clear();
                if (addedIndex >= 0 && addedIndex < nested.Children.Count)
                    nested.Children.Insert(addedIndex, CommentLine(replies[addedIndex], ct, InsertReply));
                for (int i = nested.Children.Count; i < replies.Count; i++)
                    nested.Children.Add(CommentLine(replies[i], ct, InsertReply));
                if (addedIndex >= 0 && nested.Children[addedIndex] is FrameworkElement row)
                {
                    if (row.IsLoaded) Reveal(row, null);
                    else row.Loaded += Reveal;
                }
            }

            void Reveal(object sender, RoutedEventArgs? args)
            {
                var row = (FrameworkElement)sender;
                row.Loaded -= Reveal;
                if (!ct.IsCancellationRequested && SideTabs.SelectedIndex == 0 && state.Expanded)
                    row.StartBringIntoView();
            }

            Task LoadReplies() => ReadReplies(false);

            async Task ReadReplies(bool resumed)
            {
                if (current == null || ct.IsCancellationRequested || SideTabs.SelectedIndex!=0 ||
                    authActive || waitingForCommentPanel || state.NextPage < 0 || loading) return;
                var pageIndex=state.NextPage;
                void RetryRead()
                {
                    if (!ct.IsCancellationRequested && SideTabs.SelectedIndex==0 &&
                        state.NextPage==pageIndex && (replies.Count==0 || state.Expanded))
                        Run(()=>ReadReplies(true));
                }

                // Closing a challenge does not complete it. While it is pending,
                // offer the existing verification action instead of issuing the
                // same failed request for every click. Cached rows stay usable.
                if (!resumed && state.VerificationRevision==accountRevision &&
                    Environment.TickCount64<state.VerificationUntil)
                {
                    DiagnosticsLog.Log($"replies.paused play={playbackId} page={pageIndex}");
                    Toast("展开更多回复前，请先完成验证。",InfoBarSeverity.Warning,
                        verify:true,automatic:false,retryRead:RetryRead);
                    return;
                }
                state.VerificationUntil=0;
                loading = true;
                toggle.IsEnabled = replies.Count>0;
                more.IsEnabled = false;
                pendingReplyLoads++;
                account.ReadingComments();
                UpdateCommentProgress();
                try
                {
                    var start=Environment.TickCount64;
                    var trace=playbackId;
                    int added;
                    long received;
                    // Inline and posted replies can cover an entire page. Skip
                    // an overlap without requiring another click, but stay bounded.
                    for (int overlap=0;;overlap++)
                    {
                        pageIndex=state.NextPage;
                        var batch = await ReadSidePage<Comment[]>("Replies",
                            new { current.ID, commentID = c.ID, page = pageIndex }, ct);
                        ct.ThrowIfCancellationRequested();
                        received=Environment.TickCount64;
                        bool collapsed=replies.Count>0 && !state.Expanded;
                        added=state.MergePage(batch);
                        // Keep the arriving data, but respect a collapse during I/O.
                        if (collapsed) { state.Expanded=false; break; }
                        if (added!=0 || state.NextPage<0 || overlap>=2 || SideTabs.SelectedIndex!=0 ||
                            authActive || waitingForCommentPanel) break;
                    }
                    if (added == 0 && state.NextPage < 0 && replies.Count==0) Toast("暂无更多回复");
                    refresh?.Invoke(-1);
                    DiagnosticsLog.Log($"replies.added play={trace} page={pageIndex} added={added} wait_ms={received-start} insert_ms={Environment.TickCount64-received}");
                }
                catch (ApiException ex) when (ex.Verify)
                {
                    if (ct.IsCancellationRequested || SideTabs.SelectedIndex!=0 || (replies.Count>0 && !state.Expanded)) return;
                    deferWarmupUntil=Environment.TickCount64+300_000;
                    state.VerificationRevision=accountRevision;
                    state.VerificationUntil=deferWarmupUntil;
                    if (resumed)
                    {
                        Toast("验证后仍未能加载回复，请稍后再点展开。", InfoBarSeverity.Warning);
                        return;
                    }
                    if (JoinCommentVerification(state,RetryRead)) return;
                    // A challenged thread must not open a modal over the playing
                    // video. Keep its cursor and let the user decide when to verify.
                    Toast("抖音要求验证后才能查看这组回复。",InfoBarSeverity.Warning,verify:true,automatic:false,retryRead:RetryRead);
                }
                finally
                {
                    loading = false;
                    if (discussion?.Token == ct)
                    {
                        pendingReplyLoads--;
                        UpdateCommentProgress();
                        toggle.IsEnabled = more.IsEnabled = true;
                        if (pendingReplyLoads==0 && !authActive && !waitingForCommentPanel && SideTabs.SelectedIndex==0)
                        {
                            DispatcherQueue.TryEnqueue(EnsureCommentsFill);
                            PrimeComments();
                            WarmSideData();
                        }
                    }
                }
            }

            toggle.Click += (_, _) =>
            {
                if (replies.Count == 0) Run(LoadReplies);
                else
                {
                    state.Expanded = !state.Expanded;
                    if (state.Expanded)
                        DiagnosticsLog.Log($"replies.cached play={playbackId} rows={replies.Count} more={state.NextPage>=0}");
                    RefreshReplies();
                }
            };
            more.Click += (_, _) => Run(LoadReplies);
            refresh = RefreshReplies;
            RefreshReplies(inserted);
        }
        slot.Loaded += (_, _) => Materialize();
        if(eager) Materialize();
        // Prepending a comment can reattach a slot before its old Unloaded event fires.
        // Release rich text and images only if the row is still off the visual tree.
        slot.Unloaded += (_, _) => slot.DispatcherQueue.TryEnqueue(() =>
        {
            if (!slot.IsLoaded) { refresh = null; slot.Content = null; }
        });
        return slot;
    }

    Grid CommentLine(Comment c, CancellationToken ct, Action<Comment, Comment> insertReply, Video? preview=null, FirstComments? images=null)
    {
        bool reply = c.ParentID.Length != 0;
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        double size = reply ? 24 : 32;
        var avatar = new PersonPicture
        {
            DisplayName = c.Author, ProfilePicture = images==null ? Card.Image(c.Avatar,64) : images.Image(c.Avatar,64),
            VerticalAlignment = VerticalAlignment.Top, Width = size, Height = size
        };
        avatar.Tapped += (_, _) => OpenCommentUser(c.AuthorID);
        grid.Children.Add(avatar);
        var body = new StackPanel { Spacing = 3 };
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);

        var header = new RichTextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
        var name = new Paragraph();
        header.Blocks.Add(name);
        void Person(string label, string id)
        {
            var user = AccentLink(bold: false);
            user.Inlines.Add(new TextRun { Text = label });
            user.Click += (_, _) => OpenCommentUser(id);
            name.Inlines.Add(user);
            if (id.Length != 0 && id == (preview ?? current)?.AuthorID)
            {
                var badge = (Border)((DataTemplate)Application.Current.Resources["CommentAuthorBadge"]).LoadContent();
                badge.Tapped += (_, _) => OpenCommentUser(id);
                name.Inlines.Add(new InlineUIContainer { Child = badge });
                // Keep normal text descent when the badge wraps onto a line of its own.
                name.Inlines.Add(new TextRun { Text = "\u202F" });
            }
        }
        Person(c.Author, c.AuthorID);
        if (c.ReplyTo.Length > 0)
        {
            name.Inlines.Add(new TextRun { Text = " 回复 " });
            Person(c.ReplyTo, c.ReplyToID);
        }
        body.Children.Add(header);
        if (c.Text.Length > 0) body.Children.Add(CommentText(c, ct,preview));
        for (int i = 0; i < c.Pics.Length; i++)
        {
            var pic = c.Pics[i];
            var index = i;
            var img = new Image
            {
                Source = images==null ? Card.Image(pic.Thumb,360) : images.Image(pic.Thumb,360), Stretch = Stretch.Uniform,
                MaxWidth = pic.Sticker ? 80 : 180, MaxHeight = pic.Sticker ? 80 : 160,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            img.Tapped += (_, _) => Run(() => ViewCommentImage(c.Pics, index));
            if (signedIn && pic.Sticker && pic.StickerID != "")
            {
                var context = new MenuFlyout();
                var save = new MenuFlyoutItem { Text = "收藏表情", Icon = new SymbolIcon(Symbol.Favorite) };
                save.Click += (_, _) => Run(async () =>
                {
                    if (!signedIn) { ShowLogin(false); return; }
                    await Api.Call<bool>("CollectCommentSticker", new { pic }, ct);
                    Toast("已收藏表情");
                });
                context.Items.Add(save);
                img.ContextFlyout = context;
            }
            body.Children.Add(new Border
            {
                Child = img, CornerRadius = new(8),
                HorizontalAlignment = HorizontalAlignment.Left
            });
        }
        var row = new Grid { ColumnSpacing = 2 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        string date = c.Time.Year <= 1 ? "" : c.Time.ToLocalTime().ToString("MM-dd");
        row.Children.Add(new TextBlock
        {
            Text = $"{date} {c.Place}".Trim(), FontSize = 11, Opacity = .68,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        });
        if (!signedIn)
        {
            if (c.Likes > 0)
            {
                var count = new StackPanel { Orientation=Orientation.Horizontal, Spacing=5, VerticalAlignment=VerticalAlignment.Center };
                count.Children.Add(new FontIcon { Glyph="\uEB51", FontSize=15 });
                count.Children.Add(new TextBlock { Text=Card.Count(c.Likes), FontSize=12 });
                AutomationProperties.SetName(count, $"{c.Likes} 个赞");
                Grid.SetColumn(count,2);
                row.Children.Add(count);
            }
            body.Children.Add(row);
            return grid;
        }
        var respond = DiscussionActionButton("\uE97A", $"回复 @{c.Author}", caption: "回复");
        Grid.SetColumn(respond, 1);
        respond.Click += (_, _) =>
        {
            if (sending) return;
            Bullet.IsChecked = false;
            ComposerMode();
            replying = (c, insertReply);
            ReplyAuthor.Text = $"@{c.Author}";
            DiscussionHint(ReplyTo, $"取消回复 @{c.Author}");
            ReplyTo.Visibility = Visibility.Visible;
            Input.Focus(FocusState.Programmatic);
        };
        var like = new Button { Style = (Style)Aside.Resources["DiscussionButton"] };
        Grid.SetColumn(like, 2);
        void RefreshLike() => SetDiscussionIcon(like, c.Liked ? "\uEB52" : "\uEB51",
            $"{(c.Liked ? "取消点赞" : "点赞")}，{c.Likes} 个赞", c.Likes > 0 ? Card.Count(c.Likes) : null, c.Liked);
        RefreshLike();
        like.Click += (_, _) => Run(async () =>
        {
            if (!signedIn) { ShowLogin(false); return; }
            if (current == null) return;
            like.IsEnabled = false;
            try
            {
                await Api.Call<bool>("SetCommentLiked", new { current.ID, commentID = c.ID, reply, on = !c.Liked }, ct);
                c.Liked = !c.Liked;
                c.Likes = Math.Max(0, c.Likes + (c.Liked ? 1 : -1));
                RefreshLike();
            }
            finally { like.IsEnabled = true; }
        });
        row.Children.Add(respond);
        row.Children.Add(like);
        body.Children.Add(row);
        return grid;
    }

    // Keep malformed times such as 1:75:02 from matching a shorter suffix.
    [GeneratedRegex(@"(?<![0-9])(?<![0-9][:：])(?:(?<h>[0-9]{1,2})[:：](?<m>[0-5][0-9])|(?<m>[0-9]{1,3}))[:：](?<s>[0-5][0-9])(?![0-9]|[:：][0-9])")]
    private static partial Regex CommentTimePattern();

    RichTextBlock CommentText(Comment c, CancellationToken ct,Video? preview=null)
    {
        var text = new RichTextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        EnableCopy(text, query =>
        {
            if (ct.IsCancellationRequested || query.Length == 0) return;
            RememberTerm(query);
            Navigate(new("SearchGeneralElseVideos", "搜索结果", query));
        });
        var paragraph = new Paragraph();
        text.Blocks.Add(paragraph);
        bool CanSeekTo(int seconds) => !ct.IsCancellationRequested &&
            (preview ?? current) is { Live:null, Album:null } && player != null &&
            seconds < (preview!=null ? preview.Duration/1e9 : player.DurationSeconds);

        void AddText(string value)
        {
            int start = 0;
            foreach (Match match in CommentTimePattern().Matches(value))
            {
                var parts = match.Groups;
                int hours = parts["h"].Success ? int.Parse(parts["h"].ValueSpan) : 0;
                int seconds = hours * 3600 + int.Parse(parts["m"].ValueSpan) * 60 + int.Parse(parts["s"].ValueSpan);
                if (!CanSeekTo(seconds)) continue;
                if (match.Index > start) paragraph.Inlines.Add(new TextRun { Text = value[start..match.Index] });
                var timestamp = AccentLink(bold: false);
                timestamp.Inlines.Add(new TextRun { Text = match.Value });
                timestamp.Click += (_, _) => { if (CanSeekTo(seconds)) player!.Seek(seconds); };
                paragraph.Inlines.Add(timestamp);
                start = match.Index + match.Length;
            }
            if (start < value.Length) paragraph.Inlines.Add(new TextRun { Text = value[start..] });
        }

        foreach(var part in WebAddresses.Split(c.Text,c.Links))
        {
            if(part.Address is {} uri)
            {
                AddWebLink(paragraph.Inlines,part.Text,uri);
                continue;
            }
            if(part.Extra is not {} link)
            {
                AppendSmiles(paragraph,part.Text,AddText);
                continue;
            }
            string label=part.Text;
            var item = AccentLink(bold: false);
            item.Inlines.Add(new TextRun { Text = label });
            item.Click += (_, _) =>
            {
                if (link.Kind == 1) GoUser(link.Target);
                else Run(() => Search(link.Target));
            };
            paragraph.Inlines.Add(item);
            if (link.Kind == 4)
            {
                var icon = new FontIcon
                {
                    Glyph="\uE721", FontSize=10, Margin=new(1,0,2,0),
                    RenderTransform=new TranslateTransform { Y=-4 },
                    Foreground=(Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
                };
                icon.Tapped += (_,e) => { e.Handled=true; Run(() => Search(link.Target)); };
                paragraph.Inlines.Add(new InlineUIContainer { Child=icon });
            }
        }
        return text;
    }

    Task ViewCommentImage(CommentPic[] pics, int index)
    {
        if (pics.Length == 0) return Task.CompletedTask;
        if (imagePreview == null)
        {
            imagePreview = new ImagePreviewWindow(Root.RequestedTheme);
            Closed += ClosePreview;
            imagePreview.Closed += (_, _) =>
            {
                Closed -= ClosePreview;
                imagePreview = null;
            };
        }
        imagePreview.Replace(pics, index);
        return Task.CompletedTask;
    }

    private void ClosePreview(object sender, WindowEventArgs args) => imagePreview?.Close();
    void CancelReply(object sender, RoutedEventArgs args)
    {
        replying = null;
        ReplyTo.Visibility = Visibility.Collapsed;
    }

    void RemovePicture(object sender, RoutedEventArgs args)
    {
        picturePath = null;
        pictureBytes = null;
        Attachment.Visibility = Visibility.Collapsed;
    }

    void ResetInput()
    {
        Input.Text = "";
        CancelReply(ReplyTo, new());
        RemovePicture(Attachment, new());
        Bullet.IsChecked = false;
        Picture.IsEnabled = true;
    }

    void ComposerMode()
    {
        var bullet = Bullet.IsChecked == true;
        Picture.IsEnabled = !bullet;
        Input.MaxLength = bullet ? 40 : 1000;
        Input.PlaceholderText = bullet ? "发送到当前播放位置" : "写下你的评论";
        if (bullet) CancelReply(ReplyTo, new());
    }

    void BulletChanged(object sender, RoutedEventArgs args)
    {
        if (Attachment.Visibility == Visibility.Visible && Bullet.IsChecked == true)
        {
            Bullet.IsChecked = false;
            Toast("弹幕不支持图片，请先移除图片。");
        }
        ComposerMode();
    }

    void DiscussionAction(string action)
    {
        if (discussion == null) return;
        var ct = discussion.Token;
        switch (action)
        {
            case "picture": Run(() => PickImage(ct)); break;
            case "emoji": Run(() => InsertSmile(ct)); break;
        }
    }

    async Task PickImage(CancellationToken ct)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".gif" }) picker.FileTypeFilter.Add(ext);
        if (await picker.PickSingleFileAsync() is { } file) AttachComment(file, null, ct);
    }

    void AttachComment(StorageFile? file, byte[]? bytes, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || sending || current?.Live != null || Bullet.IsChecked == true) return;
        if (file != null && file.FileType.ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif"))
        {
            Toast("请选择 JPG、PNG 或 GIF 图片");
            return;
        }
        picturePath = file?.Path;
        pictureBytes = bytes;
        Attachment.Visibility = Visibility.Visible;
        DiscussionHint(Attachment, $"移除图片 · {file?.Name ?? "粘贴的截图"}");
        Input.Focus(FocusState.Programmatic);
    }

    bool AcceptPicture(DataPackageView data) => signedIn && discussion != null && current?.Live == null
        && Bullet.IsChecked != true && (data.Contains(StandardDataFormats.StorageItems) || data.Contains(StandardDataFormats.Bitmap));

    void DragPicture(object sender, DragEventArgs args)
    {
        if (AcceptPicture(args.DataView)) args.AcceptedOperation = DataPackageOperation.Copy;
    }

    async void DropPicture(object sender, DragEventArgs args)
    {
        if (!AcceptPicture(args.DataView)) return;
        args.Handled = true;
        var deferral = args.GetDeferral();
        try { await ReadPicture(args.DataView, discussion!.Token); }
        catch (Exception e) { Error(e); }
        finally { deferral.Complete(); }
    }

    void PastePicture(object sender, TextControlPasteEventArgs args)
    {
        try
        {
            var data = Clipboard.GetContent();
            if (!AcceptPicture(data)) return;
            args.Handled = true;
            Run(() => ReadPicture(data, discussion!.Token));
        }
        catch (Exception e) { Error(e); }
    }

    async Task ReadPicture(DataPackageView data, CancellationToken ct)
    {
        if (data.Contains(StandardDataFormats.StorageItems))
        {
            var files = await data.GetStorageItemsAsync();
            if (files.FirstOrDefault() is StorageFile file) AttachComment(file, null, ct);
            return;
        }
        var reference = await data.GetBitmapAsync();
        using var input = await reference.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(input);
        if ((long)decoder.PixelHeight * decoder.PixelWidth > 36_000_000)
            throw new ApiException("图片分辨率过高，请先缩小图片。");
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        if (output.Size > 10 * 1024 * 1024) throw new ApiException("图片不能超过 10 MB");
        output.Seek(0);
        using var reader = new DataReader(output);
        var bytes = new byte[await reader.LoadAsync((uint)output.Size)];
        reader.ReadBytes(bytes);
        AttachComment(null, bytes, ct);
    }

    private Task? smileLoad;
    private long nextBulletSmileLoad;
    private readonly Dictionary<string, BitmapImage> bulletSmiles = new();

    private BitmapImage? BulletSmile(string word)
    {
        if (!emojiUrls.TryGetValue(word, out var url)) return null;
        if (bulletSmiles.TryGetValue(word, out var cached)) return cached;
        var image = Card.Image(url, 96);
        if (image != null)
        {
            image.ImageFailed += (_, _) => bulletSmiles.Remove(word);
            bulletSmiles[word] = image;
        }
        return image;
    }

    Task LoadSmiles(CancellationToken ct)
    {
        if (emojis != null) return Task.CompletedTask;
        if (smileLoad == null || smileLoad.IsCompleted) smileLoad = FetchSmiles();
        return smileLoad.WaitAsync(ct);
    }

    async Task FetchSmiles()
    {
        try
        {
            var results = await Api.Call<DyEmoji[]>("EmojiList");
            foreach (var emoji in results)
            {
                emoji.Name = "[" + emoji.Name.Trim().Trim('[', ']') + "]";
                emojiUrls[emoji.Name] = emoji.URL;
            }
            if (results.Length > 0) emojis = results;
        }
        catch (Exception) { /* Comments can still use Unicode emoji offline. */ }
    }

    private long nextMessageSmileLoad;
    async Task<DyEmoji[]> MessageSmiles()
    {
        if (emojis == null && Environment.TickCount64 >= nextMessageSmileLoad)
        {
            nextMessageSmileLoad = Environment.TickCount64 + 30_000;
            await LoadSmiles(CancellationToken.None);
        }
        else if (smileLoad != null) await smileLoad;
        return emojis ?? [];
    }

    void FormatMessage(Paragraph paragraph, string value, double size, bool interactive=true)
    {
        void Text(string part) => paragraph.Inlines.Add(new TextRun { Text=part });
        bool smiles=value.Contains('[') && value.Contains(']');
        if (smiles) _ = MessageSmiles();
        if (!interactive)
        {
            if (smiles) AppendSmiles(paragraph,value,Text,size); else Text(value);
            return;
        }
        foreach(var part in WebAddresses.Split(value))
        {
            if(part.Address is {} uri) AddWebLink(paragraph.Inlines,part.Text,uri);
            else if(smiles) AppendSmiles(paragraph,part.Text,Text,size);
            else Text(part.Text);
        }
    }

    void AppendSmiles(Paragraph paragraph, string part, Action<string> addText, double size=19)
    {
        foreach (var word in Regex.Split(part, @"(\[[^\[\]\r\n]{1,20}\])"))
        {
            if (word.StartsWith('[') && word.EndsWith(']') && !CommentTimePattern().IsMatch(word))
            {
                var slot = new InlineUIContainer();
                paragraph.Inlines.Add(slot);
                RenderSmile(slot, word, size);
            }
            else if (word.Length > 0) addText(word);
        }
    }

    async void RenderSmile(InlineUIContainer slot, string word, double size)
    {
        var fallback = new TextBlock { Text = SmileFallback(word) };
        slot.Child = fallback;
        if (smileLoad != null) await smileLoad;
        if (BulletSmile(word) is not { } source) return;
        var icon = new Image { Width = size, Height = size };
        icon.ImageFailed += (_, _) => slot.Child = fallback;
        AutomationProperties.SetName(icon, word);
        slot.Child = icon;
        icon.Source = source;
    }

    internal static string SmileFallback(string word) => word switch
        {
            "[微笑]" => "🙂", "[捂脸]" => "🤦", "[笑哭]" => "😂", "[大笑]" => "😄",
            "[呲牙]" => "😁", "[流泪]" => "😢", "[大哭]" => "😭", "[爱心]" => "❤️",
            "[赞]" or "[强]" => "👍", "[比心]" => "🫶", "[玫瑰]" => "🌹", "[鼓掌]" => "👏",
            "[偷笑]" => "🤭", "[发怒]" => "😡", "[色]" => "😍", "[惊讶]" => "😮",
            "[害羞]" => "☺️", "[抱抱你]" => "🤗", "[思考]" => "🤔", "[祈祷]" => "🙏",
            "[捂嘴笑]" => "🤭", "[调皮]" => "😜", "[酷]" => "😎", _ => word
        };

    Flyout? smilePopup;
    CancellationToken smileToken;

    Flyout CreateSmilePopup(DyEmoji[] items)
    {
        var panel = new GridView
        {
            Width=256, Height=232, IsItemClickEnabled=true, SelectionMode=ListViewSelectionMode.None,
            ItemsPanel=(ItemsPanelTemplate)Aside.Resources["SmileLayout"],
            ItemTemplate=(DataTemplate)Aside.Resources["SmileTile"], ItemsSource=items
        };
        var popup=new Flyout { Content=panel };
        // Realize only visible tiles. Recycled containers must not retain their old bitmap.
        panel.ContainerContentChanging+=(_,args)=>
        {
            if (args.ItemContainer.ContentTemplateRoot is not Image icon) return;
            var name=args.InRecycleQueue ? null : (args.Item as DyEmoji)?.Name;
            icon.Source=name==null ? null : BulletSmile(name);
            ToolTipService.SetToolTip(icon,name);
        };
        panel.ItemClick += (_, e) =>
        {
            if (smileToken.IsCancellationRequested || e.ClickedItem is not DyEmoji { Name: string token }) return;
            if (Input.Text.Length - Input.SelectionLength + token.Length > Input.MaxLength) return;
            var pos = Input.SelectionStart;
            Input.SelectedText = token;
            Input.Select(pos + token.Length, 0);
            popup.Hide();
            Input.Focus(FocusState.Programmatic);
        };
        return popup;
    }

    async Task InsertSmile(CancellationToken ct)
    {
        await LoadSmiles(ct);
        ct.ThrowIfCancellationRequested();
        if (emojis is not { Length: > 0 }) { Toast("暂时无法获取表情"); return; }
        if (SideTabs.SelectedIndex!=0) return;
        smileToken=ct;
        smilePopup??=CreateSmilePopup(emojis);
        if (!smilePopup.IsOpen) smilePopup.ShowAt(Smiles);
    }

    void InputKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || args.Handled) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown) Run(Publish);
    }
    void SendClicked(object sender, RoutedEventArgs args) => Run(Publish);

    void PrependComment(ListView list, Comment sent, CancellationToken ct)
    {
        // Finish recycling the old viewport before shifting the indices of visible rows.
        if (FindScrollViewer(list) is { VerticalOffset: > 0 } viewer)
        {
            viewer.ChangeView(null, 0, null, true);
            list.UpdateLayout();
        }
        var slot = CommentSlot(sent, ct);
        list.Items.Insert(0, slot);
        list.ScrollIntoView(slot);
    }

    async Task Publish()
    {
        if (sending || discussion == null || current is not { } v || v.Live!=null && livePreviewOnly) return;
        string text = Input.Text.Trim();
        if (text == "" && picturePath == null && pictureBytes == null) return;
        if (!signedIn) { ShowLogin(false); return; }
        var ct = discussion.Token;
        sending = true;
        Input.IsEnabled = Send.IsEnabled = Smiles.IsEnabled = Bullet.IsEnabled = Attachment.IsEnabled = ReplyTo.IsEnabled = false;
        try
        {
            if (v.Live != null)
            {
                var message = await Api.Call<LiveMessage>("SendLiveComment", new { room = v.Live, text }, ct);
                ct.ThrowIfCancellationRequested();
                if (message != null) AppendLiveBatch([message]);
            }
            else if (Bullet.IsChecked == true)
            {
                var at = (long)((player?.PositionSeconds ?? 0) * 1e9);
                await Api.Call<bool>("SendDanmaku", new { v.ID, text, at, uid = self?.UID ?? "" }, ct);
                ct.ThrowIfCancellationRequested();
                var start = at / BulletInterval * BulletInterval;
                if (bulletWindows.TryGetValue(start, out var window))
                {
                    var updated = window.Append(new Danmaku { At = at, Text = text }).OrderBy(x => x.At).ToArray();
                    bulletWindows[start] = updated;
                    player?.SetHeatWindow(start, updated);
                }
                player?.ShowDanmaku(text);
            }
            else
            {
                var reply = replying;
                var target = reply?.Target;
                var replyID = target == null ? "" : target.ParentID.Length > 0 ? target.ParentID : target.ID;
                var replyToReplyID = target?.ParentID.Length > 0 ? target.ID : "";
                var sent = await Api.Call<Comment>("PublishComment",
                    new { v.ID, text, replyID, replyToReplyID, path = picturePath ?? "", data = pictureBytes }, ct);
                ct.ThrowIfCancellationRequested();
                if (sent != null)
                {
                    if (activeComments != null) activeComments.CanReturn = false;
                    if (reply is { } destination)
                        destination.Insert(destination.Target, sent);
                    else if (commentIds.Add(sent.ID))
                    {
                        PrependComment(Thread, sent, ct);
                        if (Thread.Footer is TextBlock) Thread.Footer = null;
                    }
                    DiscussText.Text = Card.Count(++v.Comments);
                }
            }
            Input.Text = "";
            CancelReply(ReplyTo, new());
            RemovePicture(Attachment, new());
            Toast("已发送");
        }
        finally { sending = false; Input.IsEnabled = Send.IsEnabled = Smiles.IsEnabled = Bullet.IsEnabled = Attachment.IsEnabled = ReplyTo.IsEnabled = true; }
    }

    CancellationTokenSource? giftSession;

    void ResetGifts()
    {
        giftSession?.Cancel();
        giftSession?.Dispose();
        giftSession=null;
        var view=ActivePage;
        view.GiftBar.Visibility=view.ShowGiftBar.Visibility=Visibility.Collapsed;
        view.GiftList.ItemClick-=GiftClicked;
        view.GiftList.ItemsSource=null;
        view.GiftList.Visibility=Visibility.Collapsed;
    }

    void UpdateGiftBar(Video v)
    {
        ResetGifts();
        if (current!=v || livePreviewOnly || v.Live is not { } room || videoToken.IsCancellationRequested) return;
        var view=ActivePage;
        if(!signedIn)return;
        giftSession=CancellationTokenSource.CreateLinkedTokenSource(videoToken.Token);
        Run(()=>LoadGifts(v,room,view,giftSession.Token));
    }

    async Task LoadGifts(Video v,Live room,SwipePreview view,CancellationToken ct)
    {
        bool Active()=>!ct.IsCancellationRequested && current==v && !livePreviewOnly &&
            v.Live?.RoomID==room.RoomID && ActivePage==view && signedIn;
        try
        {
            await Task.Delay(450,ct);
            if(!Active())return;
            var gifts=await Api.Call<RoomGift[]>("ReadLiveGifts",new {room},ct);
            if(!Active())return;
            var items=gifts.Where(x=>x.ID>0 && x.Price>0).ToArray();
            if(items.Length==0)return;
            var list=view.GiftList;
            list.ItemsSource=items;
            list.ItemClick+=GiftClicked;
            list.Visibility=view.GiftBar.Visibility=Visibility.Visible;
            list.ScrollIntoView(items[0]);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) {}
        catch(Exception ex)
        {
            if(!Active())return;
            DiagnosticsLog.Log($"live.gifts result={DiagnosticsLog.Outcome(ex)}");
        }
    }

    void GiftClicked(object sender,ItemClickEventArgs args)
    {
        if (giftSession is {IsCancellationRequested:false} session && args.ClickedItem is RoomGift gift &&
            ReferenceEquals(sender,ActivePage.GiftList) && ActivePage.GiftList.Items.Contains(gift))
            Run(()=>ChooseGift(gift,session.Token));
    }

    async Task ChooseGift(RoomGift gift,CancellationToken ct)
    {
        if (gifting || livePreviewOnly || current is not { Live: { } room } v) return;
        if (!signedIn) { ShowLogin(false); return; }
        gifting = true;
        try
        {
            var confirm = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = $"确认支付 {gift.Price} 钻？",
                Content = $"主播　{v.Author}\n直播间　{room.WebRID}\n礼物　{gift.Name} × 1\n\n将从当前抖音账号扣除 {gift.Price} 钻。赠送后无法撤销。",
                PrimaryButtonText = $"支付 {gift.Price} 钻并赠送", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            ct.ThrowIfCancellationRequested();
            if (current != v || v.Live?.RoomID!=room.RoomID || !signedIn || livePreviewOnly) return;
            // Do not retry or suppress the receipt after a paid request has been dispatched.
            await Api.Call<bool>("SendLiveGift", new { room, gift, confirm = true });
            Toast($"已向 {v.Author} 赠送 {gift.Name} × 1，支付 {gift.Price} 钻。");
        }
        finally { gifting = false; }
    }

    sealed record Draw(ulong ID,DateTimeOffset DrawAt,string Prize);
    async Task Lottery(Video v)
    {
        if(v.Live==null || livePreviewOnly) return;
        var draw=await Api.Call<Draw>("LiveLottery",new {room=v.Live},videoToken.Token);
        Toast(draw.ID==0 || draw.DrawAt<=DateTimeOffset.Now ? "暂时没有福袋" : $"{draw.Prize}   {draw.DrawAt.LocalDateTime:HH:mm:ss} 开奖");
    }
    async Task MyBullets(Video v)
    {
        if(!signedIn){ShowLogin(false);return;}
        var ct=videoToken.Token;
        var owner=self??await Api.Call<Profile>("Self",null,ct);
        var bullets=await Api.Call<UserBullet[]>("MyDanmaku",new {v.ID,uid=owner.UID,length=v.Duration},ct);
        if (bullets.Length==0) { Toast("你还没有发送弹幕");return; }
        var list=new ListView{MaxHeight=400,ItemsSource=bullets.Select(x=>Card.FormatTime(x.At)+"   "+x.Text).ToArray()};
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="我的弹幕",Content=list,CloseButtonText="关闭",PrimaryButtonText="跳转到此处",SecondaryButtonText="删除",IsPrimaryButtonEnabled=false,IsSecondaryButtonEnabled=false};
        list.SelectionChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=dialog.IsSecondaryButtonEnabled=list.SelectedIndex>=0;
        var result=await dialog.ShowAsync();
        if(result==ContentDialogResult.None || list.SelectedIndex<0 || ct.IsCancellationRequested) return;
        var selectedLine=bullets[list.SelectedIndex];
        if (result==ContentDialogResult.Primary){player?.Seek(selectedLine.At/1e9);return;}
        var ask=new ContentDialog{XamlRoot=Root.XamlRoot,Title="删除这条弹幕？",Content=selectedLine.Text,CloseButtonText="取消",PrimaryButtonText="删除",DefaultButton=ContentDialogButton.Close};
        if(await ask.ShowAsync()!=ContentDialogResult.Primary || ct.IsCancellationRequested)return;
        await Api.Call<bool>("DeleteDanmaku",new{selectedLine.ID},ct);
        ct.ThrowIfCancellationRequested();
        var start = selectedLine.At / BulletInterval * BulletInterval;
        if (bulletWindows.Remove(start, out var window))
        {
            var removed = Array.FindIndex(window, line => line.At == selectedLine.At && line.Text == selectedLine.Text);
            player?.SetHeatWindow(start, window.Where((_, index) => index != removed).ToArray());
        }
        BeginBullets();
        Toast("弹幕已删除");
    }

    const long BulletInterval = 32_000_000_000L;
    readonly Dictionary<long, Danmaku[]> bulletWindows = new();
    long nextBackgroundVerification;
    void BeginBullets()
    {
        bulletSession?.Cancel();
        bulletSession?.Dispose();
        bulletSession = null;
        if (current is not { Local: false, Album: null } v || player == null || videoToken.IsCancellationRequested) return;
        if (v.Live == null && !player.DanmakuEnabled && !player.ShowDanmakuHeat) return;
        if (!player.DanmakuEnabled && v.Live != null && discussion == null) return;
        if (Environment.TickCount64 < nextBackgroundVerification && discussion == null) return;
        if ((player.DanmakuEnabled || v.Live!=null && discussion!=null) && emojis == null && Environment.TickCount64 >= nextBulletSmileLoad)
        {
            nextBulletSmileLoad = Environment.TickCount64 + 60_000;
            _ = LoadSmiles(CancellationToken.None);
        }
        bulletSession = CancellationTokenSource.CreateLinkedTokenSource(videoToken.Token);
        var ct = bulletSession.Token;
        Run(async () =>
        {
            try
            {
                if (v.Live != null) await LiveLoop(v.Live,ct);
                else await BulletLoop(v,player,ct);
            }
            catch (ApiException ex) when (ex.Verify)
            {
                if (ct.IsCancellationRequested || authActive || closing) return;
                nextBackgroundVerification=Environment.TickCount64+300_000;
                if (v.Live == null && !player.DanmakuEnabled) return;
                Toast("弹幕或直播互动需要验证，视频可继续播放。",InfoBarSeverity.Warning,verify:true,automatic:false);
            }
            catch (Exception ex) when (v.Live == null && !player.DanmakuEnabled && ex is ApiException or TimeoutException)
            {
                DiagnosticsLog.Log($"heat.load result={DiagnosticsLog.Outcome(ex)}");
            }
        });
    }

    async Task BulletLoop(Video video, PlayerView view, CancellationToken ct)
    {
        // Give quick swipes a chance to cancel before starting background requests.
        long started = Environment.TickCount64;
        if (!view.DanmakuEnabled && bulletWindows.Count == 0) await Task.Delay(450, ct);
        long Length() => video.Duration > 0 ? video.Duration : (long)(view.DurationSeconds * 1e9);
        async Task<Danmaku[]> Load(long from)
        {
            if (bulletWindows.TryGetValue(from, out var cached)) return cached;
            var warm=from==0 ? Usable(playingWarmup?.Bullets) : null;
            var list = warm!=null ? await warm.WaitAsync(ct) : await Api.Call<Danmaku[]>("Danmaku",
                new { video.ID, length = Length(), from, to = from + BulletInterval }, ct);
            if (warm!=null && playingWarmup?.Bullets==warm)
            {
                playingWarmup.Bullets=null;
                DiagnosticsLog.Log($"warm.use play={playbackId} method=Danmaku");
            }
            ct.ThrowIfCancellationRequested();
            var sorted = list.OrderBy(x => x.At).ToArray();
            // Keep text for ordinary videos. Eviction on very long videos never
            // removes their heat data or causes the background scan to repeat.
            if (bulletWindows.Count >= 128) bulletWindows.Remove(bulletWindows.Keys.First());
            bulletWindows[from] = sorted;
            view.SetHeatWindow(from, sorted);
            return sorted;
        }

        // Current playback has priority, including after a seek. Scan the rest
        // independently of the playback clock, even while the video is paused.
        var pending = new Dictionary<long, Task<Danmaku[]>>();
        long cursor = 0, nextScan = started + 450;
        int failures = 0;
        bool scanStopped = !view.ShowDanmakuHeat;
        long previous = -1, loaded = -1;
        Danmaku[] lines = [];
        int next = 0;
        while (!ct.IsCancellationRequested)
        {
            long at = (long)(view.PositionSeconds * 1e9);
            long start = at / BulletInterval * BulletInterval;
            if (loaded != start)
            {
                lines = await (pending.Remove(start, out var shared) ? shared : Load(start));
                ct.ThrowIfCancellationRequested();
                loaded = start;
                previous = -1;
                at = (long)(view.PositionSeconds * 1e9);
                if (at / BulletInterval * BulletInterval != loaded) continue;
            }
            foreach (var (from, request) in pending)
            {
                if (!request.IsCompleted) continue;
                pending.Remove(from);
                if (request.Exception?.GetBaseException() is { } error)
                {
                    DiagnosticsLog.Log($"heat.prefetch result={DiagnosticsLog.Outcome(error)}");
                    if (error is ApiException { Verify: true })
                        nextBackgroundVerification = Environment.TickCount64 + 300_000;
                    if (++failures >= 2 || error is ApiException { Verify: true } or ApiException { NeedLogin: true }
                        || error.Message.Contains("403") || error.Message.Contains("429"))
                        scanStopped = true;
                }
            }
            long length = Length();
            if (!scanStopped && length > 0 && Environment.TickCount64 >= nextScan)
            {
                while (cursor < length && pending.Count < 2)
                {
                    long from = cursor;
                    cursor += BulletInterval;
                    if (view.HasHeatWindow(from)) continue;
                    pending.Add(from, Load(from));
                }
                nextScan = Environment.TickCount64 + 300;
                if (cursor >= length && pending.Count == 0)
                {
                    scanStopped = true;
                    DiagnosticsLog.Log($"heat.scan windows={cursor / BulletInterval} failures={failures} ms={Environment.TickCount64-started}");
                }
            }
            if (previous == -1 || at < previous || at - previous > 1_500_000_000)
            {
                next = 0;
                while (next < lines.Length && lines[next].At < at - 350_000_000) next++;
            }
            if (view.IsPlaying && view.DanmakuEnabled)
                while (next < lines.Length && lines[next].At <= at) view.ShowDanmaku(lines[next++].Text);
            previous = at;
            await Task.Delay(!scanStopped || view.IsPlaying && view.DanmakuEnabled ? 165 : 500, ct);
        }
    }

    async Task LiveLoop(Live room, CancellationToken ct)
    {
        // Live cards can retain the ID of an earlier broadcast. Refresh chat
        // metadata independently, leaving the native video stream running.
        bool guest=livePreviewOnly || !signedIn;
        if (livePreviewOnly && room.RoomID.Length==0)
        {
            LiveStatusText("此预览不提供公开互动");
            return;
        }
        if (!livePreviewOnly && room.WebRID.Length>0)
        {
            try
            {
                var fresh=await Api.Call<Video>("LiveRoom",new{id=room.WebRID},ct);
                ct.ThrowIfCancellationRequested();
                if(fresh.Live is {RoomID.Length:>0} updated)
                {
                    room=updated;
                    if(current?.Live is { } previous)
                    {
                        current.Live=room;
                        if (discussion!=null && SideTabs.SelectedIndex==1 && previous.WebRID!=room.WebRID)
                            StartRoster(room);
                        if(previous.RoomID!=room.RoomID) UpdateGiftBar(current);
                    }
                }
            }
            catch(ApiException ex) when (IsOffAir(ex))
            {
                if (!ct.IsCancellationRequested && current is { } video && video.Live==room)
                    Run(() => AdvanceEndedLive(video,videoToken.Token));
                return;
            }
            catch(ApiException ex) when (!ex.Verify && room.RoomID.Length>0) { }
        }
        int failures = 0;
        while (!ct.IsCancellationRequested && (discussion != null || player?.DanmakuEnabled == true))
        {
            try
            {
                var messages = await Api.Call<LiveMessage[]>(guest ? "LiveGuestPoll" : "LivePoll", new { room=new {room.RoomID,room.WebRID} }, ct);
                ct.ThrowIfCancellationRequested();
                failures = 0;
                AppendLiveBatch(messages);
            }
            catch (ApiException ex) when (!ex.Verify && failures++ < 3)
            {
                if (discussion != null) LiveStatusText("正在重连直播消息…");
            }
            await Task.Delay(1200 * (failures + 1), ct);
        }
        if (!ct.IsCancellationRequested) { bulletSession?.Dispose(); bulletSession = null; }
    }

}
