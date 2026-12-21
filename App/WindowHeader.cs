using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;

namespace MyDouyin;

public sealed partial class MainWindow
{
    private bool hitTestPending;

    private void DescribeAccount()
    {
        var label = signedIn ? $"管理账号 · {AccountName.Text}" : "登录抖音";
        ToolTipService.SetToolTip(AccountButton, label);
        AutomationProperties.SetName(AccountButton, label);
    }

    private void ToggleNavigation(object sender, RoutedEventArgs args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    private void UpdateNavigationLabel()
    {
        var label = Nav.IsPaneOpen ? "关闭导航" : "打开导航";
        ToolTipService.SetToolTip(TitleMenu, label);
        AutomationProperties.SetName(TitleMenu, label);
    }

    private void LayoutHeader()
    {
        if (closing || Root.XamlRoot is not { } root || Root.ActualWidth <= 0) return;
        bool immersive = Bar.Visibility != Visibility.Visible;
        bool minimal = Nav.DisplayMode == NavigationViewDisplayMode.Minimal;
        bool hasSideRail = !immersive && !minimal;
        Nav.IsPaneToggleButtonVisible = hasSideRail && !prefs.StackedNavigation;
        TitleMenu.Visibility = Show(!immersive && minimal);
        Workspace.CornerRadius = hasSideRail ? new(12,0,0,0) : new(0);
        Workspace.BorderThickness = new(hasSideRail ? 1 : 0, immersive ? 0 : 1, 0, 0);
        // SystemBackdropElement clips independently inside the workspace border.
        VideoMica.CornerRadius = new(Workspace.CornerRadius.TopLeft - Workspace.BorderThickness.Left,0,0,0);
        if (immersive) return;
        var width = Root.ActualWidth;
        // Caption insets are physical pixels. All WinUI layout is in DIPs.
        var caption = Math.Ceiling(AppWindow.TitleBar.RightInset / root.RasterizationScale);
        if (caption == 0) caption = 138;
        var compact = width < 720;
        AccountName.Visibility = Show(!compact);
        TitleName.Visibility = Show(width >= 640);
        TitleLogo.Visibility = Show(width >= 500);
        AccountButton.Margin = new(0, 0, caption + (compact ? 6 : 12), 0);
        var end = AccountButton.Margin.Right + (compact ? 46 : signedIn ? 148 : 82);
        // Balance both sides to keep search centered. Yield the spare space on
        // the left first when the window is too narrow for a full-size box.
        var minBrand = width >= 640 ? 190 : width >= 500 ? 78 : 44;
        if (minimal) minBrand += 38; // Menu button and spacing before Back.
        BrandColumn.Width = new(Math.Clamp(width - end - 278, minBrand, Math.Max(minBrand, end)));
        AccountColumn.Width = new(end);
        QueueHeaderHitTest();
    }

    private void MoveSearch(Grid host)
    {
        if (SearchSurface.Parent != host)
        {
            SearchBox.IsSuggestionListOpen = false;
            SearchSurface.Visibility = Show(host == TitleSearchHost);
            OverlayListTitle.Visibility = Visibility.Visible;
            player?.PinSearch(false);
            if (SearchSurface.Parent is Panel old) old.Children.Remove(SearchSurface);
            SearchSurface.Background = host == TitleSearchHost ? null :
                new SolidColorBrush(Windows.UI.Color.FromArgb(180, 18, 18, 22));
            host.Children.Add(SearchSurface);
        }
        QueueHeaderHitTest();
    }

    private void ExpandSearch(object sender, RoutedEventArgs e)
    {
        if (player == null || SearchSurface.Parent != player.SearchHost) return;
        SearchSurface.Visibility = Visibility.Visible;
        OverlayListTitle.Visibility = Visibility.Collapsed;
        player.PinSearch(true);
        QueueHeaderHitTest();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (SearchSurface.Visibility != Visibility.Visible || SearchSurface.Parent != player.SearchHost) return;
            SearchBox.ApplyTemplate();
            SearchBox.Focus(FocusState.Programmatic);
            if (FocusManager.FindFirstFocusableElement(SearchBox) is TextBox input)
            {
                input.Focus(FocusState.Programmatic);
                input.SelectAll();
            }
        });
    }

    private void HeaderControlSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ReferenceEquals(sender, SearchSurface))
            SearchBox.PlaceholderText = e.NewSize.Width < 330 ? "搜索抖音" : "搜索视频、用户、直播或粘贴分享链接";
        QueueHeaderHitTest();
    }

    // Allow pointer input on the controls inside the native drag region.
    // Wait for WinUI to arrange the new host and coalesce resize notifications.
    private void QueueHeaderHitTest()
    {
        if (closing || hitTestPending || !Root.IsLoaded) return;
        hitTestPending = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            hitTestPending = false;
            if (closing || Root.XamlRoot is not { } root) return;
            Root.UpdateLayout();
            var input = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var scale = root.RasterizationScale;
            RectInt32 Bounds(FrameworkElement element)
            {
                var p = element.TransformToVisual(Root).TransformPoint(new(0, 0));
                return new((int)Math.Floor(p.X * scale), (int)Math.Floor(p.Y * scale),
                    (int)Math.Ceiling(element.ActualWidth * scale), (int)Math.Ceiling(element.ActualHeight * scale));
            }

            var regions = new List<RectInt32>(4);
            if (Bar.Visibility == Visibility.Visible)
            {
                if (TitleMenu.Visibility == Visibility.Visible) regions.Add(Bounds(TitleMenu));
                regions.Add(Bounds(TitleBack));
                regions.Add(Bounds(AccountButton));
                regions.Add(Bounds(SearchSurface));
            }
            else if (PlayerDragRegion.Visibility == Visibility.Visible && player?.SearchVisible == true)
            {
                regions.Add(Bounds(ReturnButton));
                regions.Add(Bounds(OpenSearch));
                if (SearchSurface.Visibility == Visibility.Visible) regions.Add(Bounds(SearchSurface));
            }
            regions.RemoveAll(r => r.Width <= 0 || r.Height <= 0);
            if (regions.Count == 0) input.ClearRegionRects(NonClientRegionKind.Passthrough);
            else input.SetRegionRects(NonClientRegionKind.Passthrough, regions.ToArray());
        });
    }
}
