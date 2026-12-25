using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using System.Numerics;

namespace MyDouyin;

public sealed partial class MainWindow
{
    private bool railOverVideo;

    private void SetRailAppearance(bool overlay)
    {
        railOverVideo = overlay;
        if (overlay)
        {
            StepGroup.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(98, 0, 0, 0));
            StepGroup.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(110, 255, 255, 255));
        }
        else
        {
            StepGroup.ClearValue(Panel.BackgroundProperty);
            StepGroup.BorderBrush = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
        }
        // A reparented visual can receive its old Unloaded notification after
        // insertion. Refresh after layout even if the icon kept the same size.
        QueueRailShadows();
    }

    private void LayoutRail(bool overlay, bool immersive, double inset)
    {
        var height = Root.ActualHeight - (immersive ? 0 : Bar.Height);
        var compact = height < (overlay ? 720 : 550);
        var small = height < 590;
        Prev.Height = Next.Height = small ? 32 : 40;
        RailAuthor.Margin = new(0, 0, 0, small ? 6 : compact ? 10 : 20);
        Options.Height = compact ? 33 : 40;
        Options.Margin = new(0, compact ? 0 : 6, 0, 0);
        if (player != null)
            player.RailHost.Margin = new(0, Math.Max(inset, immersive ? 52 : 4), 6, player.RailHost.Margin.Bottom);
        Caption.Margin = overlay ? new(10, 4, 10, 3) : new(2, 12, 2, 0);
        FitRail();
    }

    private void FitRail()
    {
        if (player == null || current == null || mini) return;
        var margin = player.RailHost.Margin;
        var room = Root.ActualHeight - (Bar.Visibility == Visibility.Visible ? Bar.Height : 0) - margin.Top - margin.Bottom;
        StepGroup.Visibility = Show(room >= 436);
        StepGroup.Margin = new(0, 0, 0, room < 550 ? 8 : 24);
        LikeText.Visibility = DiscussText.Visibility = SaveText.Visibility = ShareText.Visibility =
            ActivePage.DownloadText.Visibility = ActivePage.GiftText.Visibility = Show(room >= 335);
        ActionGroup.Spacing = room < 550 ? 0 : 6;
        Like.Padding = Discuss.Padding = Save.Padding = Share.Padding = DownloadButton.Padding = ActivePage.ShowGiftBar.Padding =
            new(2, room < 550 ? 1 : 6, 2, room < 550 ? 1 : 6);
        UpdateRailAuthor(current);
    }

    private bool CanFollow(Video v) => !v.Local && v.AuthorUID.Length > 0 && v.AuthorID.Length > 0 &&
        v.AuthorUID != self?.UID && v.AuthorID != self?.ID && page.Method != "MyPosts";

    private void UpdateRailAuthor(Video v, SwipePreview? view=null)
    {
        view??=ActivePage;
        var available = Root.ActualHeight - (Bar.Visibility == Visibility.Visible ? Bar.Height : 0);
        var inRail = railOverVideo && !v.Local && v.AuthorID.Length > 0 && available >= 540 && available - (player?.RailHost.Margin.Bottom ?? 0) >= 375;
        view.RailAuthor.Visibility = Show(inRail);
        view.SideFollow.Visibility = Show(v.Live == null && v.AuthorFollow == 0 && CanFollow(v));
        view.FollowPlus.Visibility = Show(inRail && v.AuthorFollow == 0 && CanFollow(v));
        view.Follow.Visibility = Show(CanFollow(v) && !inRail && v.AuthorFollow == 0 && captionWidth > 490);
    }

    private double captionWidth;
    private bool railShadowPending;
    private void RailFaceSized(object sender, SizeChangedEventArgs args) => QueueRailShadows();
    private void QueueRailShadows()
    {
        if (railShadowPending || closing) return;
        railShadowPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            railShadowPending = false;
            if (closing) return;
            foreach (Button action in ActionGroup.Children)
                UpdateRailShadow((Grid)action.Content);
            UpdateRailShadow((Grid)Options.Content);
        });
    }

    private void UpdateRailShadow(Grid face)
    {
        var underlay = face.Children[0];
        if (!railOverVideo || face.ActualWidth <= 0 || face.ActualHeight <= 0)
        {
            ElementCompositionPreview.SetElementChildVisual(underlay, null);
            return;
        }

        var size = new Vector2((float)face.ActualWidth, (float)face.ActualHeight);
        if (ElementCompositionPreview.GetElementChildVisual(underlay) is ContainerVisual current && current.Size == size)
            return;
        // Sample only the glyphs and count, excluding the sibling shadow layer.
        var glyphs = ElementCompositionPreview.GetElementVisual(face.Children[1]);
        var compositor = glyphs.Compositor;
        var surface = compositor.CreateVisualSurface();
        surface.SourceVisual = glyphs;
        surface.SourceSize = size;
        var mask = compositor.CreateSurfaceBrush(surface);
        var layers = compositor.CreateContainerVisual();
        layers.Size = surface.SourceSize;

        void Shade(float blur, float y, float opacity)
        {
            var shadow = compositor.CreateDropShadow();
            shadow.Mask = mask;
            shadow.Color = Windows.UI.Color.FromArgb(255, 65, 65, 70);
            shadow.BlurRadius = blur;
            shadow.Offset = new(0, y, 0);
            shadow.Opacity = opacity;
            var sprite = compositor.CreateSpriteVisual();
            sprite.Size = surface.SourceSize;
            sprite.Shadow = shadow;
            layers.Children.InsertAtTop(sprite);
        }

        Shade(4, 1.2f, .52f);
        Shade(1.5f, .35f, .55f);
        ElementCompositionPreview.SetElementChildVisual(underlay, layers);
    }
}
