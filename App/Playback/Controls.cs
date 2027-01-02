using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Text.Json;
using Windows.Foundation;
using Windows.System;
using Path = System.IO.Path;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private static readonly string[] Modes = ["适应窗口", "铺满裁切", "拉伸", "125%", "150%", "175%", "200%"];
    private static readonly double[] Rates = [.1, .25, .5, .75, .9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3];
    private static readonly string PreferencesPath = Path.Combine(App.Folder, "playback.json");
    private sealed record Preferences(int Mode, double Rate, double Volume, bool Auto, bool Bullet, bool Mute, int Area=1, int Alpha=100, int Size=15, int Motion=2, bool Sync=true, double Alternate=1.5, string? BulletFont=null);
    private int mode;
    private bool clean, systemFull, hasOverlay, hovering, prepped, editingSearch;
    private bool miniMode;
    private int ChromeHideDelayMs => miniMode ? 1000 : 1500;
    private long chromeUntil, hintUntil, saveAt, tapAt, spaceAt, boostAt, lastWheel;
    private int wheelDelta;
    private bool hasPrevious, hasNext = true;
    private bool canReverse, reverse;
    internal bool Reverse => canReverse && reverse;
    private string OrderLabel => Reverse ? "倒序播放" : AutoNext ? "顺序播放" : "单条循环";
    private void SetOrder(bool auto, bool descending)
    {
        reverse = descending && canReverse;
        if (!reverse) AutoNext = auto;
        saveAt = Now + 400;
        Hint(OrderLabel);
        Command?.Invoke("orderChanged");
        UpdateButtons();
    }
    private void OrderMenu(object sender, RoutedEventArgs e) => Menu(sender, OrderItems());
    private IEnumerable<MenuFlyoutItem> OrderItems()
    {
        yield return Entry("单条循环", () => SetOrder(false, false), !AutoNext);
        yield return Entry("顺序播放", () => SetOrder(true, false), AutoNext && !Reverse);
        if (canReverse) yield return Entry("倒序播放", () => SetOrder(true, true), Reverse);
    }
    internal void SetOrderContext(bool enabled, bool? restored)
    {
        canReverse = enabled;
        reverse = enabled && (restored ?? reverse);
    }
    internal void SetNavigation(bool previous, bool next)
    {
        hasPrevious = previous;
        hasNext = next;
        SyncMediaControls();
        UpdateButtons();
    }
    private void VolumeWheel(object sender, PointerRoutedEventArgs e)
    {
        var wheel = e.GetCurrentPoint((UIElement)sender).Properties;
        if (wheel.IsHorizontalMouseWheel || wheel.MouseWheelDelta == 0) return;
        e.Handled = true;
        var target = Math.Clamp(Volume.Value + Math.Sign(wheel.MouseWheelDelta) * 5, 0, 100);
        if (target != Volume.Value) Volume.Value = target;
        else if (muted && target > 0) Handle("mute");
        ShowChrome();
        Hint($"音量 {Volume.Value:0}%");
    }

    private void RestorePreferences()
    {
        try
        {
            if (File.Exists(PreferencesPath) &&
                JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PreferencesPath)) is { } p)
            {
                AutoNext = p.Auto;
                DanmakuEnabled = p.Bullet;
                bulletArea=Math.Clamp(p.Area,0,4);
                SetBulletOpacity(p.Alpha);
                bulletSize=Math.Clamp(p.Size,12,36);
                bulletMotion=Math.Clamp(p.Motion,0,4);
                syncBullets=p.Sync;
                bulletFont=string.IsNullOrWhiteSpace(p.BulletFont) ? null : new FontFamily(p.BulletFont);
                alternateRate=RestoreRate(p.Alternate);
                if (alternateRate==1) alternateRate=1.5;
                mode = Math.Clamp(p.Mode, 0, Modes.Length - 1);
                speed = RestoreRate(p.Rate);
                Volume.Value = (volume = Math.Clamp(p.Volume, 0, 1)) * 100;
                muted = p.Mute;
            }
        }
        catch (Exception) { /* An unreadable preference file must not block playback. */ }
        prepped = true;
    }

    private void SavePreferences()
    {
        saveAt = 0;
        try
        {
            File.WriteAllText(PreferencesPath, JsonSerializer.Serialize(
                new Preferences(mode, speed, volume, autoNext, DanmakuEnabled, muted,bulletArea,bulletOpacity,bulletSize,bulletMotion,syncBullets,alternateRate,bulletFont?.Source)));
        }
        catch (Exception) { Hint("播放设置无法保存"); }
    }

    private static Visibility Visible(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    internal Grid CaptionHost => OverlayCaption;
    private void TransportResized(object sender, SizeChangedEventArgs args)
    {
        UpdateRailInset();
    }
    private void UpdateRailInset()
    {
        if (OverlayRail == null || TransportRow == null || TransportRow.ActualHeight <= 0) return;
        var margin = OverlayRail.Margin;
        var bottom = Chrome.Padding.Bottom + TransportRow.ActualHeight + Chrome.RowSpacing + Track.Height + 4;
        if (HeatCurve.Visibility == Visibility.Visible) bottom += HeatCurve.Height + HeatCurve.Margin.Bottom;
        if (margin.Bottom == bottom) return;
        OverlayRail.Margin = new(0, margin.Top, 6, bottom);
        RailSpaceChanged?.Invoke();
    }
    private void RailResized(object sender, SizeChangedEventArgs args)
    {
        if (OverlayCaption == null) return;
        OverlayCaption.Margin = new(0, 0, args.NewSize.Width, 0);
    }
    internal event Action? RailSpaceChanged;
    internal Grid RailHost => OverlayRail;
    internal Grid BackHost => OverlayBack;
    internal Grid SearchHost => OverlaySearch;
    internal bool SearchVisible => clean && OverlayTools.Visibility == Visibility.Visible;
    internal event Action? SearchVisibilityChanged;

    internal void PinSearch(bool active)
    {
        editingSearch = clean && active;
        if (editingSearch) ShowChrome();
        else chromeUntil = Now + ChromeHideDelayMs;
    }

    internal void SetPresentation(bool windowFull, bool fullScreen, bool overlay, double topInset, bool mini)
    {
        MiniText.Text = mini ? "退出小窗" : "切换小窗";
        ToolTipService.SetToolTip(Mini, hints.Text(MiniText.Text,"compact"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Mini, MiniText.Text);
        var header = windowFull ? Math.Max(48, topInset) : 0;
        Comments.Margin = new(0, header, 0, 0);
        PhotoBadge.Margin = new(14, 14 + header, 14, 14);
        TopNotices.Margin = new(0, 20 + Math.Max(header, mini ? 30 : 0), 0, 0);
        PositionNotices();
        if (clean == windowFull && systemFull == fullScreen && hasOverlay == overlay && miniMode == mini) return;
        clean = windowFull;
        systemFull = fullScreen;
        hasOverlay = overlay;
        miniMode = mini;
        PhotoBar.Margin = hasOverlay ? new(12,0,96,0) : new(12,0,12,0);
        hovering = editingSearch = false;
        ShowChrome();
        UpdateButtons();
    }
    private void PositionNotices()
    {
        TopNotices.Padding = new(0, Math.Max(0, Math.Max(OverlayBack.ActualHeight + 6,
            OverlaySearch.ActualHeight > 0 ? OverlaySearch.Margin.Top + OverlaySearch.ActualHeight + 8 : 0)
            - TopNotices.Margin.Top), 0, 0);
    }
    private void StageChanged(object sender, SizeChangedEventArgs args)
    {
        var size = args.NewSize;
        // Leave room for the back arrow and the Windows caption buttons.
        var left = Math.Clamp(size.Width - 390, 108, 150);
        OverlaySearch.Margin = new(left, size.Width < 370 ? 40 : 12, size.Width < 370 ? 62 : 150, 0);
        PositionNotices();
        if (SearchVisible) SearchVisibilityChanged?.Invoke();
        StageClip.Rect = new Rect(0, 0, size.Width, size.Height);
        if (size.Width != args.PreviousSize.Width && Album) ResetPhotoSlide();
        Reel.Clip = new RectangleGeometry { Rect = StageClip.Rect };
        UpdateVideoSurface();
        UpdateButtons();
        Progress();
    }

    private bool guestLive;
    internal void SetLiveMode(bool guest,bool mini)
    {
        EnterLive.Visibility=Visible(guest && !mini);
        if(guestLive==guest)return;
        guestLive=guest;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var width = Stage.ActualWidth;
        PlayIcon.Glyph = paused ? "\uE768" : "\uE769";
        RateText.Text = $"{speed:0.##}x";
        Clean.Tag = clean ? "restore" : "clean";
        ExpandArrows.Visibility = Visible(!clean);
        ShrinkArrows.Visibility = Visible(clean);
        FullScreenIcon.Glyph = systemFull ? "\uE73F" : "\uE740";
        var windowLabel = clean ? "退出窗口全屏" : "窗口全屏";
        var screenLabel = systemFull ? "退出全屏" : "全屏";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Clean, windowLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FullScreenButton, screenLabel);
        ToolTipService.SetToolTip(Clean, hints.Text(windowLabel,"clean"));
        ToolTipService.SetToolTip(FullScreenButton, hints.Text(screenLabel,"fullscreen"));
        CleanText.Text = windowLabel;
        FullScreenText.Text = screenLabel;
        Track.Visibility = Visible(!LiveNow);
        TransportNext.IsEnabled = hasNext;

        // Reserve play, three window actions, footer padding and a possible overflow button.
        const int slot = 35;
        var available = width - 40 - 5 * slot;
        var overflow = false;
        var shortWindow = Stage.ActualHeight < 240;
        void Place(Button button, bool enabled, int cost = slot, bool secondary = false)
        {
            var fits = enabled && available >= cost && !(secondary && shortWindow);
            button.Visibility = Visible(fits);
            if (fits) available -= cost;
            else if (enabled) overflow = true;
        }
        RateText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var rateSlot = Math.Max(slot, (int)Math.Ceiling(RateText.DesiredSize.Width) + 18);
        DefinitionText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var definitionSlot = Math.Max(slot, (int)Math.Ceiling(DefinitionText.DesiredSize.Width) + 18);
        Place(RefreshLive, LiveNow);
        Place(Definition, ShowDefinition, definitionSlot);
        Place(Rate, !LiveNow, rateSlot);
        Place(Sound, true);
        Place(TransportNext, hasNext);
        Place(TransportPrev, hasPrevious);
        Place(GuestMode, LiveNow && !guestLive);
        Place(Bullets, current?.Local != true);
        Place(Loop, !LiveNow);
        Place(ModeButton, true, secondary:true);
        Place(AudioButton, true, secondary:true);
        Place(Chapters, current?.Chapters.Length > 0, secondary:true);
        OptionsButton.Visibility = Visible(overflow);
        Clock.Visibility = Visible(!LiveNow && available >= 110);
        LoopText.Text = OrderLabel;
        // Measure only the labels needed by this video. The compact budget already
        // includes icon slots and a spare slot for overflow.
        double extra = 0;
        void Include(Button action, TextBlock label)
        {
            if (action.Visibility != Visibility.Visible) return;
            label.Visibility = Visibility.Visible;
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            extra += Math.Ceiling(label.DesiredSize.Width) + 5;
        }
        if (!overflow)
        {
            Include(Chapters, ChaptersText);
            Include(GuestMode, GuestModeText);
            Include(Bullets, BulletText);
            Include(Loop, LoopText);
            if (!LiveNow) extra += 21;
            Include(ModeButton, ModeText);
            Include(AudioButton, AudioText);
            Include(Mini, MiniText);
            Include(Clean, CleanText);
            Include(FullScreenButton, FullScreenText);
            if (Definition.Visibility == Visibility.Visible) extra += 22;
        }
        var labels = Visible(!overflow && available + slot >= extra + (LiveNow ? 0 : 110));
        GuestModeText.Visibility = ChaptersText.Visibility = BulletText.Visibility = LoopText.Visibility = RateIcon.Visibility =
            ModeText.Visibility = AudioText.Visibility = OptionsText.Visibility = MiniText.Visibility =
            CleanText.Visibility = FullScreenText.Visibility = DefinitionIcon.Visibility = labels;
        ToolTipService.SetToolTip(Rate, hints.Text($"播放速度 {RateText.Text}","rate"));
        SequenceIcon.Visibility = Visible(AutoNext);
        SequenceIcon.RenderTransformOrigin = new(.5, .5);
        if (SequenceIcon.RenderTransform is not ScaleTransform flip)
        {
            flip = new ScaleTransform();
            SequenceIcon.RenderTransform = flip;
        }
        flip.ScaleY = Reverse ? -1 : 1;
        LoopIcon.Visibility = Visible(!AutoNext);
        BulletIcon.Opacity = DanmakuEnabled ? 1 : .6;
        ToolTipService.SetToolTip(Loop, hints.Text("播放顺序 · " + OrderLabel,"auto"));
        ToolTipService.SetToolTip(Bullets, hints.Text("弹幕设置","danmaku"));
        AudioButton.Opacity = listening ? 1 : .9;
        ToolTipService.SetToolTip(AudioButton, listening ? "退出听抖音" : "听抖音");
    }

    private double PresetZoom => mode < 3 ? 1 : 1 + .25 * (mode - 2);
    private void ApplyScale()
    {
        Still.Stretch = mode switch
        {
            1 => Stretch.UniformToFill,
            2 => Stretch.Fill,
            _ => Stretch.Uniform
        };
        Zoom.ScaleX = Zoom.ScaleY = PresetZoom;
        foreach (var frame in photoFrames.Values) frame.View.Stretch = Still.Stretch;
        UpdateVideoSurface();
    }

    public void Handle(string command)
    {
        switch (command)
        {
            case "slower": case "faster": case "normalRate":
                if(LiveNow) break;
                SetSpeed(command=="normalRate" ? (speed==1?alternateRate:1) : NextRate(command=="faster"));
                Hint($"{speed:0.##}x");
                break;
            case "toggle":
                if (failed) Command?.Invoke("retry");
                else Pause(!paused);
                break;
            case "play": Pause(false); break;
            case "pause": Pause(true); break;
            case "mute":
                muted = !muted;
                if (!muted && volume == 0) Volume.Value = 50;
                ApplyVolume();
                saveAt = Now + 400;
                break;
            case "auto":
                if (canReverse) SetOrder(!Reverse, AutoNext && !Reverse);
                else SetOrder(!AutoNext, false);
                break;
            case "audio":
                if(freeMove) SetFreeMove(false);
                listening = !listening;
                ApplyListening();
                ShowChrome();
                Hint(listening ? "听抖音" : "已恢复画面");
                break;
            case "danmaku":
                DanmakuEnabled = !DanmakuEnabled;
                if (!DanmakuEnabled) ClearBullets();
                Hint(DanmakuEnabled ? "弹幕已开启" : "弹幕已关闭");
                saveAt = Now + 400;
                Command?.Invoke("danmaku");
                break;
            case "forward" when !Album: Seek(position + 5); ShowChrome(); break;
            case "back" when !Album: Seek(position - 5); ShowChrome(); break;
            case "forward": case "nextPhoto": case "back": case "previousPhoto":
                if (Album)
                {
                    StepPhoto(command is "forward" or "nextPhoto" ? 1 : -1);
                    ShowChrome();
                }
                break;
            default: Command?.Invoke(command); break;
        }
        UpdateButtons();
    }

    private void Dispatch(string action) => Handle(action);

    private void Act(object sender, RoutedEventArgs e) => Dispatch((string)((Button)sender).Tag);
    private void Retry(object sender, RoutedEventArgs e) => Command?.Invoke("retry");
    private void VolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!prepped) return;
        volume = e.NewValue / 100;
        muted = false;
        ApplyVolume();
        saveAt = Now + 500;
    }

    internal event Action<bool>? ChromeChanged;
    internal bool ChromeShowing => Chrome.Visibility == Visibility.Visible;
    private void ShowChrome()
    {
        chromeUntil = Now + ChromeHideDelayMs;
        var reveal = clean && OverlayTools.Visibility != Visibility.Visible;
        bool wasHidden = !ChromeShowing;
        Chrome.Visibility = Visibility.Visible;
        MoveNotice.Visibility = Visible(freeMove);
        if (wasHidden) ChromeChanged?.Invoke(true);
        OverlayTools.Visibility = Visible(hasOverlay);
        if (reveal) SearchVisibilityChanged?.Invoke();
        ThinProgress.Visibility = Visibility.Collapsed;
        PhotoBadge.Visibility = PhotoBar.Visibility = Visible(Album && !listening);
        if (wasHidden || hidingChrome) AnimateChrome(true,wasHidden);
    }

    private void Hint(string text)
    {
        if(fast && boostAt!=0) return;
        FeedbackText.Text = text;
        Feedback.Visibility = Visibility.Visible;
        hintUntil = Now + 1150;
    }

    private void ChromeTick(long now)
    {
        if (now > chromeUntil && !hovering && !dragging && !editingSearch && (!paused || hasOverlay || miniMode) &&
            pictureFlyout?.IsOpen != true && !failed && !hidingChrome && Chrome.Visibility == Visibility.Visible)
        {
            AnimateChrome(false);
        }
        if (hintUntil != 0 && now >= hintUntil)
        {
            Feedback.Visibility = Visibility.Collapsed;
            hintUntil = 0;
        }
        if (saveAt != 0 && now >= saveAt) SavePreferences();
        if (tapAt != 0 && now >= tapAt) { tapAt = 0; Handle("toggle"); }
        if (spaceAt != 0 && now >= spaceAt) { spaceAt = 0; Handle("toggle"); }
        if (boostAt != 0 && now >= boostAt && !fast)
        {
            fast = true;
            ApplyRate();
            hintUntil=0;
            FeedbackText.Text="2× 快进中";
            Feedback.Visibility=Visibility.Visible;
        }
    }

    private void PointerActive(object sender, PointerRoutedEventArgs args) => ShowChrome();
    private void HoverChrome(object sender, PointerRoutedEventArgs args)
    {
        hovering = true;
        ShowChrome();
    }
    private void LeaveChrome(object sender, PointerRoutedEventArgs args)
    {
        hovering = false;
        chromeUntil = Now + ChromeHideDelayMs;
    }

    private void Tap(object sender, TappedRoutedEventArgs e)
    {
        if (suppressVideoTap) { e.Handled=true; return; }
        if (editingSearch)
        {
            Focus(FocusState.Programmatic);
            e.Handled = true;
            return;
        }
        tapAt = Now + 280;
        e.Handled = true;
    }

    internal string DoubleTapAction { get; set; } = "点赞";

    private void DoubleTap(object sender, DoubleTappedRoutedEventArgs e)
    {
        tapAt = 0;
        e.Handled = true;
        if (suppressVideoTap) return;
        switch(DoubleTapAction)
        {
            case "全屏": Command?.Invoke("fullscreen"); break;
            case "窗口全屏": Command?.Invoke("clean"); break;
            default: Like(e.GetPosition(Gestures)); break;
        }
    }

    private void Like(Point? at = null)
    {
        if (current == null || current.Local || LiveNow) return;
        Heart.RenderTransform = at is Point p ? new TranslateTransform
        {
            X = p.X - Gestures.ActualWidth / 2,
            Y = p.Y - Gestures.ActualHeight / 2
        } : null;
        var visual = ElementCompositionPreview.GetElementVisual(Heart);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(.16f, 1);
        fade.InsertKeyFrame(.66f, 1);
        fade.InsertKeyFrame(1, 0);
        fade.Duration = TimeSpan.FromMilliseconds(700);
        visual.StartAnimation("Opacity", fade);
        if (!current.Liked) Command?.Invoke("like");
    }

    private void Wheel(object sender, PointerRoutedEventArgs e)
    {
        var wheel = e.GetCurrentPoint(Stage).Properties;
        e.Handled = true;
        if (freeMove)
        {
            if (!wheel.IsHorizontalMouseWheel)
                TransformPicture(e.GetCurrentPoint(Gestures).Position, Math.Pow(1.12,wheel.MouseWheelDelta/120d),0,0);
            return;
        }
        if (wheel.IsHorizontalMouseWheel || Now - lastWheel < 270) return;
        if (Math.Sign(wheelDelta) != Math.Sign(wheel.MouseWheelDelta)) wheelDelta = 0;
        wheelDelta += wheel.MouseWheelDelta;
        if (Math.Abs(wheelDelta) < 90) return;
        var action = wheelDelta < 0 ? "next" : "prev";
        wheelDelta = 0;
        lastWheel = Now;
        Command?.Invoke(action);
    }

    private void CancelGestures()
    {
        CancelVideoDrag();
        if (freeMove) SetFreeMove(false);
        if (saveAt != 0) SavePreferences();
        tapAt = spaceAt = hintUntil = boostAt = 0;
        hovering = fast = false;
        timelinePointer = null;
        seekPending = false;
        SeekSlider.ReleasePointerCaptures();
        Track.ReleasePointerCaptures();
    }

    private static MenuFlyoutItem Entry(string text, Action action, bool selected = false)
    {
        var item = new MenuFlyoutItem { Text = text };
        if (selected) item.Icon = new SymbolIcon(Symbol.Accept);
        item.Click += (_, _) => action();
        return item;
    }

    private static void Menu(object sender, IEnumerable<MenuFlyoutItemBase> entries)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top };
        foreach (var item in entries) menu.Items.Add(item);
        menu.ShowAt((FrameworkElement)sender);
    }

    private static MenuFlyoutSubItem Sub(string label, IEnumerable<MenuFlyoutItemBase> entries)
    {
        var menu = new MenuFlyoutSubItem { Text = label };
        foreach (var item in entries) menu.Items.Add(item);
        return menu;
    }

    private IEnumerable<MenuFlyoutItem> ChapterItems() =>
        (current?.Chapters ?? []).Select(c => Entry($"{Time(c.At / Nanoseconds)}   {c.Title}",
            () => Seek(c.At / Nanoseconds)));
    private IEnumerable<MenuFlyoutItem> QualityItems()
    {
        if (FixedHdr)
        {
            yield return new MenuFlyoutItem {
                Text=ResolutionLabel(selectedResolution,quality), Icon=new SymbolIcon(Symbol.Accept), IsEnabled=false
            };
            yield break;
        }
        var labels=definitions.Select(d=>d.Name).ToArray();
        foreach (var choice in new[] { "智能", "最高" })
        {
            var index=Resolution.Resolve(choice,labels,LiveNow);
            yield return Entry(ResolutionLabel(choice,index),()=>SelectResolution(choice),selectedResolution==choice);
        }
        for (int i=1;i<labels.Length;i++)
        {
            int index=i;
            var choice=labels[i];
            yield return Entry(ResolutionLabel(choice,index),()=>SelectResolution(choice,index),
                selectedResolution==choice && quality==index);
        }
    }
    internal double SpeedShortcutStep { get; set; }
    static double RestoreRate(double rate) =>
        rate >= Rates[0] && rate <= Rates[^1] ? Math.Round(rate,2) : 1;

    double NextRate(bool faster)
    {
        if (SpeedShortcutStep is 0.1 or 0.05 or 0.01)
        {
            double value = speed + (faster ? SpeedShortcutStep : -SpeedShortcutStep);
            return Math.Clamp(Math.Round(value,2), Rates[0], Rates[^1]);
        }
        // A previous fixed step can leave the current rate between menu presets.
        return faster ? Rates.FirstOrDefault(rate => rate > speed, Rates[^1])
                      : Rates.LastOrDefault(rate => rate < speed, Rates[0]);
    }

    double alternateRate=1.5;
    void SetSpeed(double value)
    {
        if(speed!=1) alternateRate=speed;
        speed=value;
        UpdateButtons();
        ApplyRate();
        saveAt=Now+300;
    }
    private IEnumerable<MenuFlyoutItem> RateItems() =>
        Rates.Select(value => Entry($"{value:0.##}x", () => SetSpeed(value), value==speed));

    private void ChapterMenu(object sender, RoutedEventArgs e) => Menu(sender, ChapterItems());
    private void QualityMenu(object sender, RoutedEventArgs e) => Menu(sender, QualityItems());
    private void SpeedMenu(object sender, RoutedEventArgs e) => Menu(sender, RateItems());
    private MenuFlyout? pictureFlyout;

    private void AddPictureItems(MenuFlyout menu, bool nested)
    {
        var sub = nested ? new MenuFlyoutSubItem { Text = ModeText.Text } : null;
        if (sub != null) menu.Items.Add(sub);
        var items = sub?.Items ?? menu.Items;
        MenuFlyoutItem? rotating = null;

        void AddTurn(string text, int step)
        {
            var icon = new FontIcon { Glyph = "\uE7AD" };
            if (step < 0)
            {
                icon.RenderTransformOrigin = new(.5, .5);
                icon.RenderTransform = new ScaleTransform { ScaleX = -1 };
            }
            var item = new MenuFlyoutItem { Text = text, Icon = icon };
            item.Click += (sender, _) =>
            {
                rotating = (MenuFlyoutItem)sender;
                TurnPicture(step);
            };
            items.Add(item);
        }

        items.Add(Entry("自由移动视频", () => SetFreeMove(!freeMove), freeMove));
        items.Add(new MenuFlyoutSeparator());
        AddTurn("向左旋转", -1);
        AddTurn("向右旋转", 1);
        items.Add(new MenuFlyoutSeparator());
        foreach (var (name,index) in Modes.Select((name,i)=>(name,i)))
            items.Add(Entry(name, () => {
                mode=index;
                SetFreeMove(false);
                saveAt=Now+300;
            }, !freeMove && mode==index));

        // Cancel only the automatic dismissal caused by a rotation, never
        // Escape, an outside click, a mode change or a new video.
        menu.Closing += (flyout, args) =>
        {
            if (rotating is not { } item) return;
            rotating = null;
            args.Cancel = true;
            if (sub == null) return;
            // WinUI collapses a submenu before the parent raises Closing.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!flyout.IsOpen || !sub.IsLoaded) return;
                // An item can stay loaded during the submenu's closing animation.
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(sub);
                if (peer?.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider branch &&
                    branch.ExpandCollapseState == ExpandCollapseState.Collapsed)
                {
                    branch.Expand();
                    item.Focus(FocusState.Programmatic);
                }
            });
        };
    }

    private void ShowPictureMenu(object sender, MenuFlyout menu)
    {
        pictureFlyout = menu;
        menu.Closed += (flyout, _) =>
        {
            if (!ReferenceEquals(pictureFlyout, flyout)) return;
            pictureFlyout = null;
            chromeUntil = Now + ChromeHideDelayMs;
        };
        menu.ShowAt((FrameworkElement)sender);
    }

    private void ModeMenu(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top };
        AddPictureItems(menu, nested:false);
        ShowPictureMenu(sender, menu);
    }

    private void Options(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top };
        var options = menu.Items;
        if (LiveNow && RefreshLive.Visibility == Visibility.Collapsed)
            options.Add(Entry("刷新直播", () => Dispatch("refreshLive")));
        if (Chapters.Visibility == Visibility.Collapsed && current?.Chapters.Length > 0)
            options.Add(Sub("章节", ChapterItems()));
        if (Rate.Visibility == Visibility.Collapsed && !LiveNow)
            options.Add(Sub(hints.Text("播放速度","rate"), RateItems()));
        if (Definition.Visibility == Visibility.Collapsed && ShowDefinition)
            options.Add(Sub($"清晰度 · {DefinitionText.Text}", QualityItems()));
        if (ModeButton.Visibility == Visibility.Collapsed)
            AddPictureItems(menu, nested:true);
        if (AudioButton.Visibility == Visibility.Collapsed)
            options.Add(Entry("听抖音", () => Handle("audio"), listening));
        if (Loop.Visibility == Visibility.Collapsed && !LiveNow)
            options.Add(Sub(hints.Text("播放顺序","auto"), OrderItems()));
        if (LiveNow && !guestLive && GuestMode.Visibility == Visibility.Collapsed)
        {
            var guest=Entry("游客模式",()=>Dispatch("guestLive"));
            guest.Icon=new FontIcon{Glyph="\uE7B3"};
            options.Add(guest);
        }
        if (Bullets.Visibility == Visibility.Collapsed && current?.Local != true)
            options.Add(Entry(hints.Text("弹幕设置","danmaku"), () => DispatcherQueue.TryEnqueue(()=>OpenBulletSettings(sender,e))));
        if (TransportPrev.Visibility == Visibility.Collapsed && hasPrevious)
            options.Add(Entry(hints.Text("上一条","prev"), () => Dispatch("prev")));
        if (TransportNext.Visibility == Visibility.Collapsed && hasNext)
            options.Add(Entry(hints.Text("下一条","next"), () => Dispatch("next")));
        if (Sound.Visibility == Visibility.Collapsed)
            options.Add(Sub("音量", new[] { Entry("静音", () => Handle("mute"), muted),
                Entry("增加音量", () => Volume.Value = Math.Min(100,Volume.Value+10)),
                Entry("降低音量", () => Volume.Value = Math.Max(0,Volume.Value-10)) }));
        if (options.Count > 0) ShowPictureMenu(sender, menu);
    }
}
