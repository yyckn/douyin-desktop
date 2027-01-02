using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Windows.UI.Core;
using System.Text.RegularExpressions;

namespace MyDouyin;

public sealed partial class MainWindow
{
    Video? current;
    long playbackId;
    PlayerView? player;
    int selected = -1;
    bool clean, stepping;
    bool mini, wasMaximized;
    Windows.Graphics.RectInt32 previousBounds;
    TitleBarHeightOption? normalTitle;

    void ApplyCaptionTheme()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        if (normalTitle != null && (mini || bottomDrawer || Aside.Visibility != Visibility.Visible))
        {
            SetOverlayButtons(!mini || player?.ChromeShowing == true);
            return;
        }
        var title = AppWindow.TitleBar;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        title.ButtonBackgroundColor = title.ButtonInactiveBackgroundColor = Colors.Transparent;
        title.ButtonForegroundColor = title.ButtonHoverForegroundColor = title.ButtonPressedForegroundColor =
            dark ? Colors.White : Colors.Black;
        title.ButtonInactiveForegroundColor = dark ? Colors.LightGray : Colors.DimGray;
        byte tint = dark ? (byte)255 : (byte)0;
        title.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(24,tint,tint,tint);
        title.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(40,tint,tint,tint);
    }
    CancellationTokenSource videoToken = new();
    readonly HashSet<string> writing = [];

    PreviewCover? playbackBlur;
    void SetPlaybackBackground(Grid host, ref PreviewCover? blur, BitmapImage? image, SystemBackdropElement? mica = null)
    {
        mica ??= VideoMica;
        bool useMica = prefs.PlayerBackground == 1 && PlayerMicaBackdrop.IsSupported;
        host.Background = useMica ? null : new SolidColorBrush(Colors.Black);
        // Keep the backdrop attached for the lifetime of this stage. Detaching it
        // during a mode switch can tear down the controller while WinUI still uses it.
        if (useMica)
            mica.SystemBackdrop ??= new PlayerMicaBackdrop();
        mica.Visibility = Show(useMica);
        if (prefs.PlayerBackground == 2 && image != null)
        {
            if (blur == null)
            {
                blur = new PreviewCover(true);
                host.Children.Insert(0,blur);
            }
            blur.Source=image;
        }
        else if (blur != null)
        {
            blur.Source=null;
            host.Children.Remove(blur);
            blur=null;
        }
    }

    static FontIcon GuestModeIcon() => new() { Glyph="\uE7B3" };
    void LiveCardMenu(object sender,RightTappedRoutedEventArgs args)
    {
        if (args.OriginalSource is not FrameworkElement { DataContext: Card { Video: { Live: not null } video } card }) return;
        args.Handled=true;
        var menu=new MenuFlyout();
        void Choice(string title,bool preview)
        {
            var item=new MenuFlyoutItem{Text=title,Icon=preview ? GuestModeIcon() : new FontIcon{Glyph="\uE768"}};
            item.Click+=(_,_)=>{
                int index=items.IndexOf(card);
                if(index<0 || current!=null)return;
                if(preview && !HasLivePreview(video)){Toast("此卡片没有可用的预览流，未进入直播间");return;}
                OpenVideo(video,index,guest:preview);
            };
            menu.Items.Add(item);
        }
        Choice("游客模式",true);
        Choice("正常播放",false);
        menu.ShowAt(Tiles,args.GetPosition(Tiles));
    }

    void OpenOne(string id, bool live, bool comments = false)
    {
        var token = pageToken.Token;
        Run(async () =>
        {
            var v = await Api.Call<Video>(live ? "LiveRoom" : "Video", new { id }, token);
            if (token.IsCancellationRequested) return;
            OpenVideo(v,-1);
            if (comments) ShowThread();
        });
    }

    // Live chat belongs to a different stream and never overwrites video comments.
    bool videoCommentsOpen;
    bool ShouldOpenThread(Video target)
    {
        if (target.Local || current == null || mini) return false;
        if (page.Method=="Feed" && inner==null) return discussion!=null;
        if (target.Live != null) return current.Live != null && discussion != null;
        return current.Live == null ? discussion != null : videoCommentsOpen;
    }

    // Valid only for a short return through the current swipe list. Never
    // copy the rotation into Preferences, history or the underlying Video.
    readonly record struct SwipeState(double Position, int QuarterTurns, long LeftAt)
    {
        public bool Expired(long requestedAt) => requestedAt - LeftAt > 5_000;
    }
    readonly Dictionary<string, SwipeState> swipePositions = new();

    int PreviewTurns(Video next, long now) =>
        swipePositions.TryGetValue(next.ID, out var saved) && !saved.Expired(now) ? saved.QuarterTurns : 0;

    SwipeState TakeSwipeState(Video next, long requestedAt)
    {
        // Judge the return before the transition, but save the outgoing frame after it.
        foreach (var entry in swipePositions)
            if (entry.Value.Expired(requestedAt)) swipePositions.Remove(entry.Key);

        swipePositions.Remove(next.ID, out var saved);
        if (current is { ID.Length:>0 } previous && player != null)
        {
            double position = previous.Live == null && previous.Album == null ? player.PositionSeconds : 0;
            if (player.DurationSeconds > 0 && position >= player.DurationSeconds) position = 0;
            // A paused first frame can be rotated even before the clock starts.
            if (position > 0 || player.QuarterTurns != 0)
                swipePositions[previous.ID] = new(position, player.QuarterTurns, Environment.TickCount64);
        }
        return saved;
    }

    void OpenVideo(Video v, int index, BitmapImage? preview = null, int sideTab = 0, PlaybackPoint? resumePoint = null,
        long? swipeRequestedAt = null, bool? guest = null, bool openComments = false)
    {
        SwipeState returning = default;
        if (swipeRequestedAt is long requestedAt) returning = TakeSwipeState(v, requestedAt);
        else swipePositions.Clear();
        double startPosition = returning.Position;
        bool entering = current == null;
        if (entering) videoCommentsOpen = false;
        else if (current is { Live:null, Local:false }) videoCommentsOpen = discussion != null;
        bool reopen = resumePoint == null ? ShouldOpenThread(v) : resumePoint.Tab >= 0 && !mini;
        var incoming=TakeUpcoming(v);
        bool carry=swipeRequestedAt.HasValue && reopen && sideTab==0;
        if(carry) AdvanceComments(v,index);
        StopWatching(carry);
        playingWarmup=incoming;
        livePreviewOnly=v.Live!=null && (guest ?? FeedLive(index));
        videoToken = new();
        var ct = videoToken.Token;
        var trace=++playbackId;
        var started=Environment.TickCount64;
        DiagnosticsLog.Log($"play.select play={trace} type={(v.Live!=null?"live":v.Album!=null?"album":v.Local?"local":"video")}");
        current = v;
        if(prefs.PlayerBackground==2) preview ??= PlayerView.PrepareCover(v,null);
        SetPlaybackBackground(Stage,ref playbackBlur,preview);
        selected = index;
        if (entering && page.IsInbox) inbox?.SetPlaybackActive(true);
        if (player == null)
        {
            player = new PlayerView { DanmakuEmoji = BulletSmile };
            player.SetShortcutHints(hints);
            player.Command += Command;
            player.StartSwipe = StartSwipe;
            player.DragSwipe += DragSwipe;
            player.EndSwipe += EndSwipe;
            player.VideoMenuRequested += (target,point) =>
            {
                if (!authActive && current is { } video) OptionsMenu(video,target,point);
            };
            player.ChromeChanged += visible => { if (mini) SetOverlayButtons(visible); };
            player.SearchVisibilityChanged += QueueHeaderHitTest;
            player.RailSpaceChanged += FitRail;
            PlayerSlot.SizeChanged += (_, _) => SizePlaybackTitle();
            PlayerSlot.Content = player;
        }
        player.UseMpv=useMpvAtStartup;
        player.HdrPlayback=prefs.HdrPlayback;
        player.ShowDanmakuHeat=prefs.ShowDanmakuHeat;
        player.LoudnessBalance=prefs.LoudnessBalance;
        player.DoubleTapAction=prefs.DoubleTapAction;
        player.SpeedShortcutStep=prefs.SpeedShortcutStep;
        player.SetOrderContext(CanReverse, entering && resumePoint == null ? false : resumePoint?.Reversed);
        TitleBack.IsEnabled = true;
        Watch.Visibility = Visibility.Visible;
        Browse.Visibility = Inbox.Visibility = SettingsPage.Visibility = Visibility.Collapsed;
        if (entering && Nav.DisplayMode != NavigationViewDisplayMode.Expanded) Nav.IsPaneOpen = false;
        LayoutPlayer();
        RenderInfo(v);
        player.Focus(FocusState.Programmatic);
        var conversation = inner is { Tab:0 } ? inner : null;
        bool needsDetail=index>=0 && v.Live==null && v.PlayURL.Length==0 && v.Album==null &&
            (conversation!=null || ((PersonalQuery(page) || page.Method=="History") && inner==null));
        bool needsLive=v.Live is { WebRID.Length: > 0, HLS.Length: 0, H264HLS.Length: 0, Streams.Length: 0 };
        if(v.Live!=null && livePreviewOnly)
        {
            needsLive=!HasLivePreview(v);
        }
        if(needsDetail || needsLive)
        {
            preview??=PlayerView.PrepareCover(v,null);
            player.ShowPreview(v,preview,player,prefs.DefaultQuality,Prev.IsEnabled,Next.IsEnabled,
                reopen && bottomDrawer ? Aside.Height : 0,mini,returning.QuarterTurns);
            if(conversation!=null) ActivePage.AuthorButton.Content="正在加载…";
            if(needsLive && livePreviewOnly)
            {
                player.EnablePreviewControls();
                if(reopen) ShowThread(tab:0);
                Toast("此直播没有预览流，点击进入直播间即可观看。");
                return;
            }
            if(reopen)ShowThread(tab:sideTab,waitForLive:needsLive);
        }
        Run(async () =>
        {
            if (needsDetail)
            {
                try
                {
                    var pending=Usable(playingWarmup?.Detail) ?? (conversation!=null ? Usable(ConversationPreview(v.ID)?.Detail) : null);
                    var detail=pending!=null ? await pending.WaitAsync(ct) : await Api.Call<Video>("Video",new {id=v.ID},ct,trace);
                    ct.ThrowIfCancellationRequested();
                    if(detail.ID!=v.ID) throw new ApiException("未能获取该作品的播放信息。");
                    current=v=detail;
                    if(conversation!=null) conversation.Videos[index]=v;
                    else items[index]=new Card{Video=v};
                    RenderInfo(v);
                }
                catch
                {
                    if(!ct.IsCancellationRequested) LeavePlayer();
                    throw;
                }
            }
            if (!livePreviewOnly && v.Live is { WebRID.Length: > 0, HLS.Length: 0, H264HLS.Length: 0, Streams.Length: 0 } live)
            {
                try
                {
                    v = await Api.Call<Video>("LiveRoom", new { id=live.WebRID },ct,trace);
                    ct.ThrowIfCancellationRequested();
                    current = v;
                    RenderInfo(v);
                }
                catch (ApiException ex) when (IsOffAir(ex))
                {
                    await AdvanceEndedLive(v,ct);
                    return;
                }
                catch
                {
                    if(!ct.IsCancellationRequested)LeavePlayer();
                    throw;
                }
            }
            if (prefs.PlayerBackground==2 && preview==null)
            {
                preview=PlayerView.PrepareCover(v,null);
                SetPlaybackBackground(Stage,ref playbackBlur,preview);
            }
            player.SetFullViewportWidth(SwipeViewport.ActualWidth);
            var source=Resolution.Source(v,prefs.DefaultQuality,prefs.HdrPlayback);
            var warm=clips.GetValueOrDefault(source);
            var share=conversation!=null ? ConversationPreview(v.ID) : null;
            var local=warm?.Local ?? (share?.Source==source ? share?.Local : null);
            DiagnosticsLog.Log($"play.resolved play={trace} cache={(local!=null?"hit":warm!=null||share?.Source!=null?"pending":"miss")} ms={Environment.TickCount64-started}");
            player.Play(v, preview, local, feed: true, preference: prefs.DefaultQuality, trace:trace,
                startPosition:startPosition, quarterTurns:returning.QuarterTurns);
            if (v.Live==null && !v.Local && v.CoCreators.Length==0 && v.AuthorID.Length>0 &&
                v.ID.Length>0 && v.ID.All(char.IsAsciiDigit) && inner==null &&
                (index<0 || page.Method is "Liked" or "Collected" or "History" or "WatchLater" or "Search" or "SearchGeneral"))
                Run(() => CompleteCreators(v,ct,trace,index>=0 && !needsDetail));
            if (v.Live != null)
            {
                Run(() => MonitorLive(v,ct));
                UpdateGiftBar(v);
            }
            if (authActive) { authResume=true; player.Handle("pause"); }
            WarmNeighbors();
            if (startPosition==0 && page.Method=="History" && inner==null && index>=0 && v.Live==null && prefs.Resume)
            {
                if (resumePoint!=null) player.Seek(resumePoint.Position);
                else if (prefs.Positions.TryGetValue(v.ID,out double position)) player.Seek(position);
            }
            BeginBullets();
            if (openComments || (reopen && !needsDetail && !needsLive)) ShowThread(tab:sideTab);
            else if(discussion!=null && (needsDetail || needsLive))
                SetPanelContent(ActivePage,v,Math.Max(SideTabs.SelectedIndex,0));
        });
        if (index>=0 && index>=PlaybackCount-3 && PlaybackMore)
        {
            if (inner is { } list) Run(() => ExtendList(list));
            else Run(Fetch);
        }
    }

    void WarmNeighbors()
    {
        PrepareFeed();
        if (current == null || player == null || selected < 0) return;
        var before = selected > 0 ? VideoAt(selected-1) : null;
        var after = selected + 1 < PlaybackCount ? VideoAt(selected+1) : null;
        player.PrepareNeighbors(player.Reverse ? after : before, player.Reverse ? before : after);
        if (swipeTracking) PrepareSwipePages();
    }

    void StopWatching(bool carryComments=false)
    {
        if (current is {Live:null} v && player != null && prefs.Resume)
        {
            double pos=player.PositionSeconds;
            prefs.Positions.Remove(v.ID);
            if (pos>4 && (v.Duration==0 || v.Duration/1e9-pos>3)) prefs.Positions[v.ID]=pos;
            while (prefs.Positions.Count>200) prefs.Positions.Remove(prefs.Positions.Keys.First());
        }
        videoToken.Cancel();
        upcoming?.Dispose();
        playingWarmup?.Dispose();
        upcoming=playingWarmup=null;
        ResetGifts();
        audience=null;
        bulletWindows.Clear();
        ActivePage.SetCaptionExpanded(false);
        CloseShare();
        sideLists.Clear();
        sidePages.Clear();
        ResetSwipe();
        if (!carryComments)
        {
            activeComments?.Dispose();
            activeComments=null;
            commentDirection=1;
        }
        EndThread(carryComments:carryComments);
        player?.Stop();
        if(playbackBlur!=null) playbackBlur.Source=null;
        current=null;
        livePreviewOnly=false;
        ToolTipService.SetToolTip(TitleBack,"返回");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitleBack,"返回");
    }
    void LeavePlayer()
    {
        if (current == null) return;
        if (parents.Count > 0) selected = parents.Last().Index;
        parents.Clear();
        inner = null;
        swipePositions.Clear();
        StopWatching();
        PrepareFeed();
        clean = false;
        RestorePresenter();
        LayoutPlayer();
        Watch.Visibility=Visibility.Collapsed;
        TitleBack.IsEnabled = history.Count>0;
        Browse.Visibility=Show(!page.IsSpecial);
        Inbox.Visibility=Show(page.IsInbox);
        if (page.IsInbox) inbox?.SetPlaybackActive(false);
        SettingsPage.Visibility=Show(page.Method=="Settings");
        if (page.Method != "Feed" && (uint)selected < items.Count)
        {
            Tiles.ScrollIntoView(items[selected]);
        }
        selected=-1;
    }
    double LayoutWindowButtons(bool windowFull)
    {
        PlayerDragRegion.Visibility = Show(windowFull);
        if (!AppWindowTitleBar.IsCustomizationSupported()) return windowFull ? 32 : 0;
        var title = AppWindow.TitleBar;
        if (AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped || !title.ExtendsContentIntoTitleBar)
            return 0;

        if (windowFull && normalTitle == null)
        {
            normalTitle = title.PreferredHeightOption;

            // Retain the native caption controls over the player, even when its own tools fade.
            SetTitleBar(PlayerDragRegion);
            title.PreferredHeightOption = TitleBarHeightOption.Standard;
        }
        else if (!windowFull && normalTitle is { } original)
        {
            normalTitle = null;
            SetTitleBar(Bar);
            title.PreferredHeightOption = original;
            ApplyCaptionTheme();
        }
        if (!windowFull) return 0;
        var height = Math.Max(32, Math.Ceiling(title.Height / Root.XamlRoot.RasterizationScale));
        PlayerDragRegion.Height = height;
        return height;
    }
    void SetOverlayButtons(bool visible)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var title = AppWindow.TitleBar;
        title.ButtonPressedForegroundColor = title.ButtonHoverForegroundColor = Colors.White;
        title.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(220,65,65,70);
        title.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(220,54,54,60);
        title.ButtonForegroundColor = title.ButtonInactiveForegroundColor =
            visible ? Colors.White : Colors.Transparent;
        title.ButtonBackgroundColor = title.ButtonInactiveBackgroundColor =
            visible ? Windows.UI.Color.FromArgb(145,12,12,16) : Colors.Transparent;
    }

    bool FeedLive(int index)=>page.Method=="Feed" && inner==null && index>=0;
    bool ExitLiveFirst=>current?.Live!=null && FeedLive(selected) && !livePreviewOnly;
    bool GuestFor(SwipePreview view, Video v)=>v.Live!=null &&
        (ReferenceEquals(view,ActivePage) ? livePreviewOnly : FeedLive(selected));

    string PlaybackBackLabel(bool leavingRoom)
    {
        if(leavingRoom)return "退出直播间";
        if(PlaybackTitle.Length>0)
            return (inner?.Tab ?? (page.Method=="Posts" ? 1 : 2)) switch
            {
                1=>"退出此作者的视频",2=>"退出合集",_=>"退出相关推荐"
            };
        if(AppWindow.Presenter.Kind==AppWindowPresenterKind.FullScreen)return "退出全屏";
        return clean ? "退出窗口全屏" : "返回";
    }

    void SizePlaybackTitle()
    {
        var reserved = 24 + (ReturnButton.Visibility == Visibility.Visible ? ReturnButton.ActualWidth+8 : 0)
            + (OpenSearch.Visibility == Visibility.Visible ? 202 : 0);
        OverlayListTitle.MaxWidth = Math.Max(0, PlayerSlot.ActualWidth - reserved);
    }

    void LayoutPlayer()
    {
        bool full = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        bool fillContent = current != null;
        bool immersive = mini || full || clean;
        bool overlay = !mini && (fillContent || full || clean);
        if (immersive && Nav.IsPaneVisible)
        {
            trackClassicPane=false;
            Nav.CompactPaneLength = 0;
            Nav.IsPaneVisible = false;
        }
        else if (!immersive && !Nav.IsPaneVisible)
        {
            Nav.IsPaneVisible = true;
            Nav.CompactPaneLength = CompactNavigationWidth;
            if(Nav.DisplayMode!=NavigationViewDisplayMode.Expanded) Nav.IsPaneOpen=false;
            RestoreInlinePane();
        }
        Bar.Visibility = Show(!immersive);
        bool windowFull = clean && !full && !mini;
        double topInset = LayoutWindowButtons(windowFull || mini);
        LayoutHeader();
        AsideContent.Padding = new(12, 3 + topInset, 12, 14);
        Rail.Visibility = Show(!mini);
        Caption.Visibility = Show(!mini);
        var listTitle = PlaybackTitle;
        PlaybackHeader.Visibility = Show(!mini && (immersive || listTitle.Length > 0));
        ReturnButton.Visibility = Show(!mini && immersive);
        OpenSearch.Visibility = Show(windowFull);
        OverlayListTitle.Text = listTitle;
        SizePlaybackTitle();
        var returnLabel=PlaybackBackLabel(ExitLiveFirst);
        ActivePage.ReturnLabel.Text=returnLabel;
        var backTitle=ExitLiveFirst ? "退出直播间" : "返回";
        // Esc dismisses the open panel first in a normal, top-level player.
        bool escapeReturns=current!=null && (discussion==null || parents.Count>0 || PlaybackTitle.Length>0);
        ToolTipService.SetToolTip(TitleBack,escapeReturns ? hints.Text(backTitle,"exit") : backTitle);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitleBack,backTitle);
        player?.SetLiveMode(current?.Live!=null && livePreviewOnly,mini);
        ToolTipService.SetToolTip(ReturnButton,ExitLiveFirst || PlaybackTitle.Length>0
            ? returnLabel : hints.Text(returnLabel,"exit"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ReturnButton, returnLabel);
        if (player != null)
        {
            MoveSearch(windowFull ? player.SearchHost : TitleSearchHost);
            player.SetPresentation(windowFull, full, overlay, topInset, mini);
            var actions = overlay ? player.RailHost : Watch;
            if (!mini && !actions.Children.Contains(Rail))
            {
                if (Rail.Parent is Panel oldActions) oldActions.Children.Remove(Rail);
                Grid.SetColumn(Rail, overlay ? 0 : 1);
                Rail.Margin = overlay ? new(0) : new(6,0,6,0);
                Rail.RequestedTheme = overlay ? ElementTheme.Dark : ElementTheme.Default;
                actions.Children.Add(Rail);
                SetRailAppearance(overlay);
            }
            var backHost = overlay ? player.BackHost : Stage;
            if (!mini && !backHost.Children.Contains(PlaybackHeader))
            {
                if (PlaybackHeader.Parent is Panel oldBack) oldBack.Children.Remove(PlaybackHeader);
                backHost.Children.Add(PlaybackHeader);
            }
            LayoutRail(overlay, immersive, topInset);
            // Reuse the caption across presentation modes.
            var host = overlay ? player.CaptionHost : VideoArea;
            if (!mini && !host.Children.Contains(Caption))
            {
                if (Caption.Parent is Panel panel) panel.Children.Remove(Caption);
                Grid.SetRow(Caption, overlay ? 0 : 1);
                Caption.RequestedTheme = overlay ? ElementTheme.Dark : ElementTheme.Default;
                if (overlay) AuthorButton.Foreground = new SolidColorBrush(Colors.White);
                else AuthorButton.ClearValue(Control.ForegroundProperty);
                host.Children.Add(Caption);
            }
        }
        Stage.CornerRadius = new(immersive || fillContent ? 0 : 9);
        VideoArea.Margin = immersive || fillContent ? new(0) : new(12,12,0,12);
        var viewport = Watch.ActualWidth > 0 ? Watch.ActualWidth : Root.ActualWidth;
        bool drawer = viewport < 680;
        if (drawer != bottomDrawer && panelMotion != null) FinishPanelMotion();
        bottomDrawer = drawer;
        if (mini || windowFull) ApplyCaptionTheme();
        Grid.SetColumn(Aside,drawer ? 0 : 2);
        Grid.SetColumnSpan(Aside,drawer ? 3 : 1);
        Aside.Style=(Style)Aside.Resources[drawer ? "DrawerStyle" : "SideStyle"];
        Aside.VerticalAlignment=drawer ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        Aside.Height=drawer ? Watch.ActualHeight*.8 : double.NaN;
        player?.SetDrawerInset(drawer && Aside.Visibility==Visibility.Visible ? Aside.Height : 0);
        Aside.CornerRadius=drawer ? new(14,14,0,0) : new(0);
        Aside.BorderThickness=drawer ? new(0,1,0,0) : new(1,0,0,0);
        if(drawer) AsideContent.Padding=new(12,6,12,14);
        var panelWidth = drawer ? viewport : Math.Min(Math.Clamp(Root.ActualWidth * .29, 278, 380), Root.ActualWidth * .52);
        Aside.Width = panelWidth;
        AsideContent.Width = Math.Max(0, panelWidth-1);
        Aside.HorizontalAlignment = HorizontalAlignment.Right;
        UpdateAsideBackdrop(Aside.ActualWidth);
        if (current!=null)
        {
            CaptionScroll.MaxHeight=Math.Max(SwipePreview.CaptionLineLimit * Description.LineHeight,Watch.ActualHeight-236);
            var pane = immersive || Nav.DisplayMode==NavigationViewDisplayMode.Minimal ? 0 : Nav.DisplayMode==NavigationViewDisplayMode.Expanded && Nav.IsPaneOpen ? Nav.OpenPaneLength : Nav.CompactPaneLength;
            var available = Root.ActualWidth - (discussion != null && !drawer ? panelWidth : 0) - pane
                - (overlay ? Math.Max(62, Rail.ActualWidth) : 85);
            captionWidth = available;
            UpdateRailAuthor(current);
            Created.Visibility = Show(available >= 420);
            AuthorButton.MaxWidth = Math.Clamp(available-150, 72, 208);
        }
    }
    // Keep the workspace layer behind the player, including while the pane animates.
    void AsideSizeChanged(object sender, SizeChangedEventArgs args) => UpdateAsideBackdrop(args.NewSize.Width);

    void UpdateAsideBackdrop(double width)
    {
        if (AsideBodyFill == null) return;
        bool expose = !bottomDrawer && Aside.Visibility == Visibility.Visible;
        WorkspaceFill.Margin = new(0,0,expose ? width : 0,0);
        AsideBodyFill.Visibility = Show(expose);
    }

    bool bottomDrawer;
    void WatchLayoutChanged(object sender, SizeChangedEventArgs args)
    {
        if(current!=null && !closing && args.NewSize.Width>0)
        {
            FinishPanelMotion();
            LayoutPlayer();
        }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint="SetPropW", ExactSpelling=true, CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    static extern bool SetWindowProperty(nint hwnd, string name, nint value);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint="RemovePropW", ExactSpelling=true, CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    static extern nint RemoveWindowProperty(nint hwnd, string name);

    // Opt out of the shell's fullscreen detection for ordinary, non-topmost windows.
    void KeepTaskbarAboveWindow(bool enabled)
    {
        var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(this);
        if(enabled) SetWindowProperty(hwnd,"NonRudeHWND",1);
        else RemoveWindowProperty(hwnd,"NonRudeHWND");
    }

    bool fullscreenWasMaximized;
    void RestorePresenter(bool dragging = false)
    {
        if (mini)
        {
            if (AppWindow.Presenter is OverlappedPresenter small) small.IsAlwaysOnTop = false;
            mini = false;
            KeepTaskbarAboveWindow(true);
            AppWindow.SetPresenter(AppWindowPresenterKind.Default);
            AppWindow.MoveAndResize(previousBounds);
            if (wasMaximized) ((OverlappedPresenter)AppWindow.Presenter).Maximize();
        }
        else if (AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped)
        {
            KeepTaskbarAboveWindow(true);
            AppWindow.SetPresenter(AppWindowPresenterKind.Default);
            if (fullscreenWasMaximized && !dragging) ((OverlappedPresenter)AppWindow.Presenter).Maximize();
            fullscreenWasMaximized = false;
        }
    }

    void Present(AppWindowPresenterKind kind)
    {
        var entering = kind != AppWindowPresenterKind.Default &&
            (mini ? kind != AppWindowPresenterKind.CompactOverlay : AppWindow.Presenter.Kind != kind);
        RestorePresenter();
        if (entering)
        {
            if (kind == AppWindowPresenterKind.CompactOverlay)
            {
                EndThread();
                var normal = (OverlappedPresenter)AppWindow.Presenter;
                wasMaximized = normal.State == OverlappedPresenterState.Maximized;
                if (wasMaximized) normal.Restore();
                var pos = AppWindow.Position;
                var size = AppWindow.Size;
                previousBounds = new(pos.X,pos.Y,size.Width,size.Height);
                var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
                var scale = Root.XamlRoot.RasterizationScale;
                var small = OverlappedPresenter.Create();
                small.IsAlwaysOnTop = true;
                small.IsResizable = true;
                small.IsMaximizable = false;
                small.PreferredMinimumWidth = (int)(280*scale);
                small.PreferredMinimumHeight = (int)(172*scale);
                KeepTaskbarAboveWindow(false);
                try { AppWindow.SetPresenter(small); }
                catch { KeepTaskbarAboveWindow(true); throw; }
                mini = true;
                var w = Math.Min(area.Width,(int)(440*scale));
                var h = Math.Min(area.Height,(int)(270*scale));
                AppWindow.MoveAndResize(new(area.X+Math.Max(0,area.Width-w-20),area.Y+Math.Max(0,area.Height-h-20),w,h));
            }
            else
            {
                if (kind==AppWindowPresenterKind.FullScreen)
                {
                    // A maximized default presenter would reappear during a drag and
                    // race the native move loop with a second frame change. Leave it
                    // restored behind fullscreen so a drag only moves the window.
                    var normal = (OverlappedPresenter)AppWindow.Presenter;
                    fullscreenWasMaximized = normal.State == OverlappedPresenterState.Maximized;
                    if (fullscreenWasMaximized) normal.Restore();
                    KeepTaskbarAboveWindow(false);
                }
                try { AppWindow.SetPresenter(kind); }
                catch
                {
                    KeepTaskbarAboveWindow(true);
                    if (fullscreenWasMaximized && AppWindow.Presenter is OverlappedPresenter original)
                        original.Maximize();
                    fullscreenWasMaximized = false;
                    throw;
                }
            }
        }
        LayoutPlayer();
    }
    static string PublishedTime(DateTimeOffset created)
    {
        if (created.Year<=1971) return "";
        var local=created.LocalDateTime;
        var day=(DateTime.Today-local.Date).Days switch
        {
            0=>"今天", 1=>"昨天", 2=>"前天", _=>local.ToString("yyyy-MM-dd")
        };
        return $"{day} {local:HH:mm}";
    }
    void RenderInfo(Video v)
    {
        RenderInfo(ActivePage,v);
        UpdateNavigationButtons();
    }

    void MergeCreators(Video video,Video? source)
    {
        if (source==null || source.ID!=video.ID || source.AuthorID!=video.AuthorID || current!=video) return;
        if(video.AuthorDeclaration.Length==0 && source.AuthorDeclaration.Length!=0)
        {
            video.AuthorDeclaration=source.AuthorDeclaration;
            RenderDeclaration(ActivePage,video);
        }
        if(source.CoCreators.Length==0 || video.CoCreators.Length!=0) return;
        video.CoCreators=source.CoCreators;
        RenderSocialCaption(ActivePage,video);
    }

    long nextCreatorCheck;
    async Task CompleteCreators(Video video,CancellationToken token,long trace,bool fromList)
    {
        // A list item can play without containing the full collaboration metadata.
        // Wait until the user settles on it; never replace an active media source.
        await Task.Delay(1500,token);
        if (current!=video || video.CoCreators.Length!=0 || authActive ||
            Environment.TickCount64<Math.Max(nextCreatorCheck,video.CreatorsCheckedUntil)) return;
        try
        {
            var posts=CurrentSideList(video,1);
            if (posts.Videos.Count==0 && posts.More && video.Created>DateTimeOffset.UtcNow.AddDays(-7))
                await posts.Load(token);
            token.ThrowIfCancellationRequested();
            var post=posts.Videos.FirstOrDefault(x=>x.ID==video.ID);
            MergeCreators(video,post);
            if (fromList && current==video && video.CoCreators.Length==0 && !authActive)
            {
                var detail=await Api.Call<Video>("Video",new { id=video.ID,refresh=true },token,trace);
                token.ThrowIfCancellationRequested();
                MergeCreators(video,detail);
            }
            video.CreatorsCheckedUntil=Environment.TickCount64+600000;
            DiagnosticsLog.Log($"play.creators play={trace} count={video.CoCreators.Length}");
        }
        catch (Exception ex) when (ex is ApiException or TimeoutException)
        {
            nextCreatorCheck=Environment.TickCount64+(ex is ApiException {Verify:true} ? 300000 : 30000);
            DiagnosticsLog.Log($"play.creators play={trace} result={DiagnosticsLog.Outcome(ex)}");
        }
    }

    void RenderSocialCaption(SwipePreview view, Video v)
    {
        bool eligible = !v.Local && v.Live==null && v.ID.Length>0 && !v.ID.StartsWith("replay:");
        var recommend=view.CaptionRecommend;
        recommend.Visibility=Show(eligible);
        view.RecommendText.Text=v.Recommended ? "已推荐" :
            v.RecommendCount is > 0 and var count ? $"共{Card.Count(count)}人推荐" : "推荐";
        string action=v.Recommended ? "取消推荐" : "推荐给朋友";
        ToolTipService.SetToolTip(recommend,hints.Text(action,"recommend"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(recommend,action);
        recommend.Style=(Style)Application.Current.Resources[v.Recommended ? "AccentButtonStyle" : "DefaultButtonStyle"];

        var list=view.CreatorList;
        if (ReferenceEquals(list.Tag,v) && (list.Children.Count>0)==(eligible && v.CoCreators.Length>0)) return;
        list.Children.Clear();
        list.Tag=v;
        bool joint=eligible && v.CoCreators.Length>0;
        view.CreatorScroll.Visibility=Show(joint);
        if (!joint) return;
        view.CreatorScroll.ChangeView(null,0,null,true);
        list.Children.Add(new Grid { MinHeight=48, Children={
            new TextBlock { Text=$"{v.CoCreators.Length+1}人共创：",VerticalAlignment=VerticalAlignment.Center }
        }});
        var template=(DataTemplate)view.CreatorScroll.Resources["CreatorButton"];
        void AddCreator(string id,string name,string avatar,string role)
        {
            var button=(Button)template.LoadContent();
            var picture=(PersonPicture)button.FindName("CreatorAvatar");
            picture.DisplayName=name;
            picture.ProfilePicture=Card.Image(avatar,64);
            var nickname="@"+name.TrimStart('@');
            if (string.IsNullOrWhiteSpace(role)) role="共创者";
            ((TextBlock)button.FindName("CreatorNickname")).Text=nickname;
            ((TextBlock)button.FindName("CreatorRole")).Text=role;
            ToolTipService.SetToolTip(button,$"{nickname} · {role}");
            button.Click+=(_,_)=>OpenCommentUser(id);
            list.Children.Add(button);
        }
        AddCreator(v.AuthorID,v.Author,v.Avatar,"作者");
        foreach (var creator in v.CoCreators)
            AddCreator(creator.ID,creator.Name,creator.Avatar,creator.Role);
        view.FinishCreators();
    }

    static void RenderDeclaration(SwipePreview view,Video v)
    {
        var text=v.Local || v.Live!=null ? "" : v.AuthorDeclaration;
        view.DeclarationText.Text=text;
        view.DeclarationRow.Visibility=Show(text.Length>0);
    }

    void RenderInfo(SwipePreview view, Video v)
    {
        RenderSocialCaption(view,v);
        var live = v.Live != null;
        view.RailPicture.ProfilePicture=Card.Image(v.Avatar,96);
        view.RailPicture.DisplayName=v.Author;
        UpdateRailAuthor(v,view);
        view.AuthorButton.Content = v.Local ? "本地视频" : "@" + v.Author.TrimStart('@');
        view.AuthorButton.IsEnabled = !v.Local && v.AuthorID!="";
        view.Follow.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        view.Options.Visibility = Show(!v.Local);
        view.DownloadButton.Visibility = Show(!live && !v.Local);
        view.Created.Text = live ? "直播中  " + v.Live!.Viewers : PublishedTime(v.Created);
        view.CaptionMix.Visibility=Show(v.Mix.ID.Length>0 && !live);
        view.CaptionMixText.Text="查看合集：" + v.Mix.Name;
        FormatCaption(view.Description,v);
        RenderDeclaration(view,v);
        view.UpdateCaptionLimit();
        view.Like.Visibility=view.Save.Visibility=Show(!live && !v.Local);
        view.Share.Visibility=Show(!v.Local);
        view.Discuss.Visibility=Show(!v.Local);
        RenderLike(view,v);
        view.DiscussText.Text=live?"互动":Card.Count(v.Comments);
        var discussionLabel = live ? "互动" : "评论";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(view.Discuss,discussionLabel);
        ToolTipService.SetToolTip(view.Discuss,hints.Text(discussionLabel,"comments"));
        view.SaveText.Text=Card.Count(v.Collects);
        view.ShareText.Text=live?"分享":Card.Count(v.Shares);
        if (v.Saved) view.SaveIcon.Foreground=new SolidColorBrush(Windows.UI.Color.FromArgb(255,255,192,31));
        else view.SaveIcon.ClearValue(PathIcon.ForegroundProperty);
    }

    void RefreshVideoLike(Video v)
    {
        if(current==v)RenderLike(ActivePage,v);
    }

    static void RenderLike(SwipePreview view, Video v)
    {
        view.LikeText.Text=Card.Count(v.Likes);
        if (v.Liked) view.LikeIcon.Foreground=new SolidColorBrush(Windows.UI.Color.FromArgb(255,254,44,85));
        else view.LikeIcon.ClearValue(PathIcon.ForegroundProperty);
    }
    void UpdateNavigationButtons()
    {
        bool before = selected > 0;
        bool after = selected >= 0 && (selected + 1 < PlaybackCount || PlaybackMore);
        Prev.IsEnabled = player?.Reverse == true ? after : before;
        Next.IsEnabled = player?.Reverse == true ? before : after;
        player?.SetNavigation(Prev.IsEnabled, Next.IsEnabled);
    }
    async Task Step(int delta, bool fromDrag = false)
    {
        if (stepping || swipeTracking || player == null || current == null) return;
        stepping = true;
        try
        {
            if (delta != 0 && !authActive) await MoveToNeighbor(delta, fromDrag);
        }
        finally
        {
            try
            {
                if (fromDrag && player.SwipeActive)
                    await SettleSwipe(0, videoToken.Token);
            }
            finally
            {
                ResetSwipe();
                stepping = false;
            }
        }
    }
    async Task MoveToNeighbor(int direction, bool fromDrag)
    {
        long requestedAt = Environment.TickCount64;
        FinishPanelMotion();
        var delta = player?.Reverse == true ? -direction : direction;
        var v=current;
        var token = videoToken.Token;
        if (selected<0 || selected+delta<0) { Toast("没有更多作品"); return; }
        if (selected+delta>=PlaybackCount)
        {
            if (inner != null) await ExtendList(inner);
            else if (busy) { while (busy && current==v) await Task.Delay(70, token); }
            else await Fetch();
        }
        if (current!=v || token.IsCancellationRequested || authActive) return;
        int i=selected+delta;
        if (i>=PlaybackCount || VideoAt(i) is not Video next)
        {
            if (!Notice.IsOpen) Toast(inner == null && page.Method=="Feed" ? "暂时没有新作品，向下再试一次" : "已经是最后一条了");
            return;
        }
        // Animate in source order except when completing a direct drag.
        var preview = await SlideTo(next, direction, fromDrag ? direction : delta, token);
        if (token.IsCancellationRequested || current!=v || authActive) return;
        OpenVideo(next,selected+delta,preview, inner == null ? 0 : Math.Max(0, SideTabs.SelectedIndex),
            swipeRequestedAt:requestedAt);
    }

    void Act(object sender, RoutedEventArgs e) => Command((string)((FrameworkElement)sender).Tag);
    void OpenCaptionMix(object sender, RoutedEventArgs args)
    {
        if (current?.Mix.ID.Length > 0)
        {
            if (discussion == null) ShowThread(true,2);
            else SelectSideTab(2);
        }
    }

    void FormatCaption(RichTextBlock description,Video v)
    {
        var paragraph=new Microsoft.UI.Xaml.Documents.Paragraph();
        WriteCaption(v,paragraph.Inlines);
        description.Blocks.Clear();
        description.Blocks.Add(paragraph);
    }
    void ContextClick(object sender,RoutedEventArgs args) { if (profile!=null) Run(()=>ShowProfile(profile)); }
    void Command(string action)
    {
        try
        {
            switch(action)
            {
                case "folder": LocalAction(action); return;
                case "refresh": Navigate(page,false,refresh:true); return;
                case "back": GoBack(); return;
            }
            if (current is not { } v || authActive) return;
            switch(action)
            {
                case "warmComments": PrimeComments(); break;
                case "warmNext": PrepareFeed(); break;
                case "orderChanged":
                    commentDirection = 1;
                    refreshSideOrder?.Invoke();
                    UpdateNavigationButtons();
                    WarmNeighbors();
                    break;
                case "prev": Run(()=>Step(-1)); break;
                case "next": Run(()=>Step(1)); break;
                case "localWatched": Run(()=>RememberWatched(v)); break;
                case "watched":
                    if (prefs.Record && signedIn && !v.Local && v.Live==null && !v.ID.StartsWith("replay:"))
                        Run(async ()=> {try {await Api.Call<bool>("Watched",new {v.ID,v.AuthorUID,v.AwemeType}); personal.Remove("History"); if(page.Method=="History") listExpires=0;}catch(ApiException){}});
                    break;
                case "guestLive": SetLivePreview(v,true); break;
                case "enterLive": SetLivePreview(v,false); break;
                case "comments":
                    if (discussion == null) ShowThread(true);
                    else if (SideTabs.SelectedIndex > 0) SelectSideTab(0);
                    else EndThread(true);
                    break;
                case "close": EndThread(true); break;
                case "picture": case "emoji": DiscussionAction(action); break;
                case "danmaku": BeginBullets(); WarmSideData(); break;
                case "compact": Present(AppWindowPresenterKind.CompactOverlay); break;
                case "fullscreen": Present(AppWindowPresenterKind.FullScreen); break;
                case "clean": case "restore":
                    clean=action=="clean";
                    RestorePresenter();
                    LayoutPlayer();
                    break;
                case "exit":
                    if (mini || AppWindow.Presenter.Kind==AppWindowPresenterKind.FullScreen) Present(AppWindowPresenterKind.Default);
                    else if (clean) Command("restore");
                    else if (parents.Count > 0 || PlaybackTitle.Length > 0) GoBack();
                    else if (discussion!=null) EndThread(true);
                    else GoBack();
                    break;
                case "refreshLive": Run(() => RefreshLiveRoom(v)); break;
                case "retry":
                    if (v.Live != null) { Run(() => RefreshLiveRoom(v)); break; }
                    if (v.Local) OpenVideo(v,selected);
                    else Run(async ()=>
                    {
                        var fresh=await Api.Call<Video>("Video",new{id=v.ID, refresh=true},videoToken.Token);
                        if (current==v) OpenVideo(fresh,selected);
                    });
                    break;
                case "options": OptionsMenu(v); break;
                case "muteAuthor": ToggleMutedAuthor(v); break;
                case "videoInfo": Run(() => ShowVideoInfo(v,videoToken.Token)); break;
                case "saveMenu": SaveMenu(v); break;
                case "lottery": Run(()=>Lottery(v)); break;
                case "mybullets": Run(()=>MyBullets(v)); break;
                case "author":
                    if (v.Live != null) GoUser(v.AuthorID);
                    else if (discussion == null) ShowThread(true,1);
                    else SelectSideTab(1);
                    break;
                case "followAdd":
                    if (v.AuthorFollow == 0 && CanFollow(v)) Run(()=>Interact(v,"follow"));
                    break;
                case "share": if(!v.Local) ShareMenu(v); break;
                case "downloadMenu":
                    if (v.Local || v.Live != null) break;
                    var downloadsMenu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Left };
                    AddDownloads(downloadsMenu, v);
                    downloadsMenu.ShowAt(DownloadButton);
                    break;
                case "audioDownload": case "coverDownload": case "download": case "delete": case "category": LocalAction(action); break;
                case "audio": player?.Handle(action); break;
                case "related":
                    const int relatedTab = 3;
                    if (discussion == null) ShowThread(true,relatedTab);
                    else SelectSideTab(relatedTab);
                    break;
                case "mix": Navigate(new("MixVideos",v.Mix.Name,ID:v.Mix.ID)); break;
                case "favorites": if (signedIn) Run(()=>FolderMenu(v)); else ShowLogin(false); break;
                case "like": case "save": case "later": case "recommend": case "follow": case "ignore":
                    if (!v.Local) Run(()=>Interact(v,action));
                    break;
            }
        }
        catch (Exception ex) { Error(ex); }
    }
    void SaveMenu(Video v)
    {
        if (v.Local || v.Live!=null) return;
        var menu=new MenuFlyout();
        void Add(string title,string action,string glyph,bool enabled=true)
        {
            var item=new MenuFlyoutItem {Text=title,Icon=new FontIcon{Glyph=glyph},IsEnabled=enabled,
                KeyboardAcceleratorTextOverride=enabled ? hints.Key(action) : "" };
            item.Click+=(_,_)=>{ if(current==v) Command(action); };
            menu.Items.Add(item);
        }
        Add("收藏到默认收藏夹","save","\uE734",!v.Saved);
        Add("收藏到指定收藏夹","favorites","\uE8B7");
        if(v.Saved)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("取消收藏","save","\uE711");
        }
        menu.ShowAt(Save);
    }
    void AddVideoAction(MenuFlyout menu, Video v, string title, string action, string icon)
    {
        var item = new MenuFlyoutItem { Text=title, Icon=new FontIcon {Glyph=icon},
            KeyboardAcceleratorTextOverride=hints.Key(action) };
        item.Click+=(_,_)=>{ if(current==v) Command(action); };
        menu.Items.Add(item);
    }
    void AddDownloads(MenuFlyout menu, Video v, bool contextMenu=false)
    {
        if (v.Album==null)
        {
            AddFrameActions(menu);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        AddVideoAction(menu,v,v.Album==null?"下载视频":contextMenu?"下载全部图片":"下载图片","download","\uE896");
        if (v.Album!=null && contextMenu)
        {
            int index=player?.VisiblePhotoIndex() ?? -1;
            var save=new MenuFlyoutItem
            {
                Text="下载此图片", Icon=new FontIcon{Glyph="\uE74E"},
                IsEnabled=(uint)index<v.Album.Photos.Length
            };
            save.Click+=(_,_)=>{if(current==v) LocalAction("download",index);};
            menu.Items.Add(save);
        }
        if (v.Album==null || !string.IsNullOrWhiteSpace(v.Album.MusicURL))
            AddVideoAction(menu,v,"下载音频","audioDownload","\uE8D6");
        if (v.Album == null) AddVideoAction(menu,v,"下载封面","coverDownload","\uE91B");
    }
    void OptionsMenu(Video v,FrameworkElement? target=null,Windows.Foundation.Point point=default)
    {
        var menu = new MenuFlyout();
        void Add(string title, string action,string icon) => AddVideoAction(menu,v,title,action,icon);
        if (v.Live!=null && !v.Local)
        {
            if(CanMuteAuthor(v))
            {
                bool muted=IsMutedAuthor(v);
                Add(muted?"取消屏蔽该作者":"屏蔽该作者","muteAuthor",muted?"\uE890":"\uED1A");
            }
            var preview=new ToggleMenuFlyoutItem{Text="游客模式",Icon=GuestModeIcon(),IsChecked=livePreviewOnly};
            preview.Click+=(_,_)=>{if(current==v) SetLivePreview(v,preview.IsChecked);};
            menu.Items.Add(preview);
        }
        else if (!v.Local)
        {
            Add(v.Later?"移出稍后再看":"稍后再看","later","\uE823");
            Add(v.Recommended?"取消推荐":"推荐给朋友","recommend","\uE8E1");
            Add("不感兴趣","ignore","\uE711");
            if (CanMuteAuthor(v))
            {
                bool muted = IsMutedAuthor(v);
                Add(muted ? "取消屏蔽该作者" : "屏蔽该作者","muteAuthor",muted ? "\uE890" : "\uED1A");
            }
            if (target!=null)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                AddDownloads(menu, v, contextMenu:true);
            }
        }
        if (target!=null)
        {
            if (menu.Items.Count>0) menu.Items.Add(new MenuFlyoutSeparator());
            Add("视频信息","videoInfo","\uE946");
            menu.ShowAt(target,point);
            return;
        }
        if (v.Local) return;
        if (v.Live==null && v.Album == null) Add("我的弹幕","mybullets","\uE90A");
        menu.Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Left;
        menu.ShowAt(Options);
    }
    async Task Interact(Video v,string action)
    {
        if (action=="follow" && !CanFollow(v)) return;
        if (!signedIn) { ShowLogin(false); return; }
        if (v.Live!=null && action!="follow") return;
        string key=(action=="follow" ? v.AuthorUID : v.ID)+":"+action;
        if (!writing.Add(key)) return;
        try
        {
            switch(action)
            {
                case "like":
                    var previousLiked=v.Liked;
                    var previousCount=v.Likes;
                    v.Liked=!v.Liked;
                    v.Likes=Math.Max(0,v.Likes+(v.Liked?1:-1));
                    RefreshVideoLike(v);
                    try
                    {
                        await Api.Call<bool>("SetLiked",new{v.ID,on=v.Liked});
                    }
                    catch
                    {
                        v.Liked=previousLiked;
                        v.Likes=previousCount;
                        RefreshVideoLike(v);
                        throw;
                    }
                    break;
                case "save":
                    await Api.Call<bool>("SetSaved",new{v.ID,v.AwemeType,on=!v.Saved});
                    v.Saved=!v.Saved;
                    v.Collects=Math.Max(0,v.Collects+(v.Saved?1:-1));
                    break;
                case "later":
                    await Api.Call<bool>("SetWatchLater",new{v.ID,on=!v.Later});
                    v.Later=!v.Later;
                    Toast(v.Later?"已加入稍后再看":"已从稍后再看移除");
                    break;
                case "recommend":
                    await Api.Call<bool>("SetRecommended",new{v.ID,on=!v.Recommended});
                    v.Recommended=!v.Recommended;
                    if (v.RecommendCount is long total)
                        v.RecommendCount=Math.Max(0,total+(v.Recommended?1:-1));
                    Toast(v.Recommended?"已推荐给朋友":"已取消推荐");
                    break;
                case "follow":
                    v.AuthorFollow=await Api.Call<int>("SetFollowed",new{uid=v.AuthorUID,secUID=v.AuthorID,on=v.AuthorFollow==0});
                    foreach (var card in items)
                        if (card.Video?.AuthorUID==v.AuthorUID) card.Video.AuthorFollow=v.AuthorFollow;
                    if (current!=v && current?.AuthorUID==v.AuthorUID)
                    {
                        current.AuthorFollow=v.AuthorFollow;
                        RenderInfo(current);
                    }
                    break;
                case "ignore":
                    await Api.Call<bool>("MarkNotInterested",new{v.ID});
                    if (current==v) await Step(1);
                    break;
            }
            InvalidateLists();
            if (current==v) RenderInfo(v);
        }
        catch (ApiException ex) when (ex.Verify)
        {
            // The write failed (likes have already been rolled back). Never replay a write.
            if (closing || authActive) return;
            deferWarmupUntil=Environment.TickCount64+300_000;
            DiagnosticsLog.Log($"verification.deferred source={DiagnosticsLog.Name(action)}");
            var label=action switch
            {
                "like"=>"点赞操作", "save"=>"收藏操作", "later"=>"稍后再看操作",
                "recommend"=>"推荐操作", "follow"=>"关注操作", _=>"此操作"
            };
            Toast($"{label}未完成，需要验证后重试。视频可继续播放。",InfoBarSeverity.Warning,verify:true,automatic:false);
        }
        finally {writing.Remove(key);}
    }
    static bool Down(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key)&CoreVirtualKeyStates.Down)!=0;
}
