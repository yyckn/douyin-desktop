using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace MyDouyin;

public sealed partial class MainWindow
{
    async Task CheckPictureRotation(Video[] rows)
    {
        var view = player!;
        view.SetOrderContext(false, false);
        await view.CheckPictureMenu(Snapshot);
        view.Seek(2);
        await Step(1);
        if (current != rows[2] || view.QuarterTurns != 0 ||
            !swipePositions.TryGetValue(rows[1].ID, out var saved) || saved.QuarterTurns != 1 ||
            PreviewTurns(rows[1], saved.LeftAt + 5000) != 1 || PreviewTurns(rows[1], saved.LeftAt + 5001) != 0)
            throw new Exception("Swipe rotation isolation or five-second boundary");
        if (!StartSwipe(false) || PreviousPage?.PreviewPlayer?.QuarterTurns != 1)
            throw new Exception("Previous poster lost rotation");
        ResetSwipe();
        await Step(-1);
        if (current != rows[1] || view.QuarterTurns != 1 || Math.Abs(view.PositionSeconds - 2) > .25 ||
            swipePositions.ContainsKey(rows[1].ID))
            throw new Exception("Swipe did not restore both position and rotation");
        await view.CheckRotatedReturn();

        // The angle is valid even if the video was paused on its first frame.
        await Step(1);
        if (!swipePositions.TryGetValue(rows[1].ID, out saved) || saved.QuarterTurns != 1)
            throw new Exception("Lost rotation on paused first frame");
        // Age the actual bookmark rather than making the test sleep for five seconds.
        swipePositions[rows[1].ID] = saved with { LeftAt=Environment.TickCount64-5_001 };
        await Step(-1);
        if (current != rows[1] || view.QuarterTurns != 0 || swipePositions.ContainsKey(rows[1].ID))
            throw new Exception("Expired rotation restored");
        Measurement.Mark("rotationExpired", 1);

        static string ImageUrl(string name) => new Uri(Path.Combine(AppContext.BaseDirectory, name)).AbsoluteUri;
        OpenVideo(new Video { Local = true, ID = "turn-album", Album = new PhotoAlbum { Photos = [
            new Photo { URL=ImageUrl("landscape.png"), W=320, H=180 },
            new Photo { URL=ImageUrl("portrait.png"), W=180, H=320 }
        ] } }, -1);
        await view.CheckPhotoRotation(Snapshot);
        OpenVideo(rows[1], 1);
        if (view.QuarterTurns != 0 || swipePositions.Count != 0)
            throw new Exception("Rotation escaped the swipe session");
        await Measurement.Until(() => view.FrameWidth == 320, "Reopened rotated video");
        Measurement.Mark("rotationRestored", 1);
    }
}

public sealed partial class PlayerView
{
    internal async Task CheckPhotoRotation(Func<string,UIElement?,Task> snapshot)
    {
        Width = 560;
        Height = 360;
        UpdateLayout();
        Pause(true);
        await Measurement.Until(() => visiblePhoto == 0 && photoFrames[1].Ready, "Album rotation images");
        if (QuarterTurns != 0) throw new Exception("Rotation leaked to another item");
        await snapshot("album-default", Surface);
        TurnPicture(1);
        UpdateLayout();
        await snapshot("album-right", Surface);
        if (!BeginPhotoDrag()) throw new Exception("Album drag after rotation");
        double w = Stage.ActualWidth, drag = -w * .56;
        DragPhoto(drag);
        UpdateLayout();
        Point Origin(int i) => photoFrames[i].View.TransformToVisual(Stage).TransformPoint(new Point());
        var a = Origin(0);
        var b = Origin(1);
        if (Math.Abs(a.X-w-drag)>1 || Math.Abs(a.Y)>1 || Math.Abs(b.X-a.X-w)>1 ||
            Math.Abs(b.Y-a.Y)>1 || VisiblePhotoIndex()!=1)
            throw new Exception($"Rotated swipe not horizontal: {a}, {b}, width={w}");
        await snapshot("album-drag", Reel);
        EndPhotoDrag(drag, 0);
        await Measurement.Until(() => visiblePhoto == 1 && photoSlide == null, "Rotated album drag");
        if (QuarterTurns != 1) throw new Exception("Album rotation lost between photos");
        await snapshot("album-next", Surface);
        ClearValue(WidthProperty);
        ClearValue(HeightProperty);
        UpdateLayout();
        Measurement.Mark("albumTurn", 1);
    }

    internal async Task CheckRotatedReturn()
    {
        await Measurement.Until(() => ready && FrameWidth == 320, "Resumed video");
        CheckPictureBounds(1);
        Pause(true);
        Seek(0);
    }

    // Test the actual decoder surface, not only the angle property. A 90°
    // change must fit the swapped bounds and leave the toolbar upright.
    private void CheckPictureBounds(int turns)
    {
        UpdateLayout();
        FrameworkElement target = mpvSelected ? MpvScreen : Screen;
        var mapping = target.TransformToVisual(Stage);
        var bounds = mapping.TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
        double width = Stage.ActualWidth, height = Stage.ActualHeight - DrawerInset.Y;
        double aspect = turns % 2 == 0 ? 320d / 180 : 180d / 320;
        double w = mode == 2 ? width : (mode == 1 ? Math.Max(width, height * aspect) : Math.Min(width, height * aspect));
        double h = mode == 2 ? height : w / aspect;
        var origin = mapping.TransformPoint(new Point());
        double top = DrawerInset.Y > 0 ? height - h : (height - h) / 2;
        double x = (width-w)/2 + (turns is 1 or 2 ? w : 0);
        double y = top + (turns >= 2 ? h : 0);
        if (mpvSelected != UseMpv || QuarterTurns != turns || Math.Abs(bounds.Width-w)>1 ||
            Math.Abs(bounds.Height-h)>1 || Math.Abs(origin.X-x)>1 || Math.Abs(origin.Y-y)>1)
            throw new Exception($"Turn {turns}: origin {origin}, bounds {bounds}, expected {x},{y} {w}x{h}");
    }

    internal async Task CheckPictureMenu(Func<string,UIElement?,Task> snapshot)
    {
        await Measurement.Until(() => ready && FrameWidth == 320, "Rotation clip");
        Pause(true);
        var engine = mpv;
        var native = player;
        UpdateLayout();
        if (ModeText.Text != "画面" || ToolTipService.GetToolTip(ModeButton)?.ToString() != "画面")
            throw new Exception("Picture title or tooltip");
        await snapshot("picture-tool", ModeButton);
        int turns = 0, clicks = 0;
        foreach (var compact in new[] { false, true })
        {
            if (compact) { Width=330; UpdateLayout(); }
            var trigger = compact ? OptionsButton : ModeButton;
            if (trigger.Visibility != Visibility.Visible) throw new Exception("Missing picture menu trigger");
            ((IInvokeProvider)new ButtonAutomationPeer(trigger).GetPattern(PatternInterface.Invoke)).Invoke();
            await Measurement.Until(() => pictureFlyout?.IsOpen == true, "Picture flyout");
            var menu = pictureFlyout!;
            var items = menu.Items;
            if (compact)
            {
                var sub = items.OfType<MenuFlyoutSubItem>().Single(b => b.Text=="画面");
                await Measurement.Until(() => sub.IsLoaded, "Picture submenu");
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(sub);
                ((IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse)).Expand();
                items = sub.Items;
            }
            if (items.Count != Modes.Length + 5 || items[0] is not MenuFlyoutItem { Text:"自由移动视频" } ||
                items[1] is not MenuFlyoutSeparator || items[4] is not MenuFlyoutSeparator ||
                items[2] is not MenuFlyoutItem { Text:"向左旋转", Icon:not null } left ||
                items[3] is not MenuFlyoutItem { Text:"向右旋转", Icon:not null } right)
                throw new Exception("Unexpected rotation commands");
            await Measurement.Until(() => left.IsLoaded && right.IsLoaded, "Rotation commands not loaded");
            if (!compact)
            {
                DependencyObject? node=left;
                while (node!=null && node is not MenuFlyoutPresenter) node=VisualTreeHelper.GetParent(node);
                if (node is UIElement presenter) await snapshot("picture-menu", presenter);
            }
            foreach (var step in compact ? new[]{-1,-1} : new[]{-1,1,1,1,1,1})
            {
                new MenuFlyoutItemAutomationPeer(step<0 ? left : right).Invoke();
                turns = (turns+step+4)%4;
                await Measurement.Until(() => QuarterTurns==turns && left.IsLoaded && right.IsLoaded,
                    "Rotation closed the menu or lost a click");
                await Task.Delay(compact ? 150 : 55);
                if (!menu.IsOpen || !left.IsLoaded || !right.IsLoaded || engine!=mpv || native!=player || !paused)
                    throw new Exception($"After rotation {clicks+1}: compact={compact}, menu={menu.IsOpen}, " +
                        $"loaded={left.IsLoaded && right.IsLoaded}, same decoder={engine==mpv && native==player}, paused={paused}");
                CheckPictureBounds(turns);
                clicks++;
            }
            // An ordinary menu command must still close the flyout.
            new MenuFlyoutItemAutomationPeer((MenuFlyoutItem)items[5]).Invoke();
            await Measurement.Until(() => pictureFlyout==null, "Picture menu failed to dismiss");
        }
        ClearValue(WidthProperty);
        UpdateLayout();
        TurnPicture(-1);
        CheckPictureBounds(1);
        SetDrawerInset(Stage.ActualHeight * .8);
        CheckPictureBounds(1);
        SetDrawerInset(0);
        foreach (int scaleMode in new[] { 1, 2, 0 })
        {
            mode = scaleMode;
            ApplyScale();
            CheckPictureBounds(1);
        }
        SetFreeMove(true);
        TransformPicture(new Point(Stage.ActualWidth/2,Stage.ActualHeight/2),1.25,0,0);
        TurnPicture(1);
        if (!freeMove || Zoom.ScaleX!=1.25 || Zoom.ScaleY!=1.25) throw new Exception("Free move reset on turn");
        TurnPicture(-1);
        SetFreeMove(false);
        CheckPictureBounds(1);
        Measurement.Mark("pictureTurns", clicks);
    }
}
