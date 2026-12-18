using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyDouyin;

// Only the active page owns a player and a discussion session.
public sealed partial class SwipePreview : UserControl
{
    public SwipePreview() => InitializeComponent();
    internal PreviewCover? Blur;
    internal Grid Host => Picture;
    internal SystemBackdropElement Mica => BackdropLayer;
    internal Video? Item { get; private set; }
    internal BitmapImage? Poster => Cover.Source as BitmapImage;

    private void PictureSized(object sender, SizeChangedEventArgs args) =>
        BoundsClip.Rect = new(0, 0, args.NewSize.Width, args.NewSize.Height);

    internal void Prepare(PlayerView player, Video item, int direction, double height, string published,
        bool mini, Border? aside, bool drawer, Thickness padding, string tab)
    {
        Placement.Y = direction * height;
        Item = item;
        Cover.Source = player.NeighborCover(item, direction);
        player.MatchPreview(Cover, CoverZoom);
        Author.Text = item.Local ? "本地视频" : "@" + item.Author.TrimStart('@');
        Published.Text = item.Live == null ? published : "直播中";
        Caption.Text = item.Desc;
        Details.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
        Rail.Visibility = !item.Local && !mini && item.Live == null && height >= 420
            ? Visibility.Visible : Visibility.Collapsed;
        Avatar.DisplayName = item.Author;
        Avatar.ProfilePicture = Rail.Visibility == Visibility.Visible ? Card.Image(item.Avatar,96) : null;
        Likes.Text = Card.Count(item.Likes);
        Comments.Text = Card.Count(item.Comments);
        Saves.Text = Card.Count(item.Collects);
        Shares.Text = Card.Count(item.Shares);
        PanelPreview.Visibility = aside == null ? Visibility.Collapsed : Visibility.Visible;
        Cover.Margin = new(0,0,0,drawer && aside != null ? aside.Height : 0);
        if (aside == null) return;
        Grid.SetColumn(PanelPreview, drawer ? 0 : 1);
        PanelPreview.VerticalAlignment = aside.VerticalAlignment;
        PanelPreview.Height = aside.Height;
        PanelPreview.Width = aside.Width;
        PanelPreview.CornerRadius = aside.CornerRadius;
        PanelPreview.BorderThickness = aside.BorderThickness;
        PanelPreview.Background = aside.Background;
        Header.Margin = padding;
        PanelTitle.Text = item.Live != null ? "直播互动" : tab;
    }

    internal void Clear()
    {
        Visibility = Visibility.Collapsed;
        Item = null;
        Cover.Source = Avatar.ProfilePicture = null;
        if (Blur != null) Blur.Source = null;
    }
}
