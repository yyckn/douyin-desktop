using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using System.Text.Json.Serialization;

namespace MyDouyin;

public sealed record ShareRecipient(string ID, string UID, string Name, string Avatar, string Nickname, bool Group)
{
    [JsonIgnore] public BitmapImage? Photo => Card.Image(Avatar, 88);
    [JsonIgnore] public string Subtitle => Group ? "群聊" : Nickname.Length > 0 && Nickname != Name ? Nickname : "好友";
}

public sealed partial class SharePanel : UserControl
{
    private ShareRecipient[]? people;
    internal event Action<ShareRecipient>? Chosen;
    internal event Action? LoginRequested, RetryRequested, BrowserRequested;
    internal event Action<bool>? CopyRequested;

    public SharePanel() => InitializeComponent();

    internal void Configure(double width, double height, bool signedIn)
    {
        Width = Math.Clamp(width - 52, 248, 312);
        PanelScroll.MaxHeight = Math.Max(120,height - 56);
        var size = Math.Min((Width - 12) / 2, Math.Clamp(height * .26, 104, 144));
        DouyinBox.Width = DouyinBox.Height = LinkBox.Width = LinkBox.Height = size;
        Contacts.MaxHeight = Math.Clamp(height - size - 278, 68, 206);
        if (signedIn) return;
        Search.Visibility = People.Visibility = ContactsProgress.Visibility = Visibility.Collapsed;
        Login.Visibility = Visibility.Visible;
    }

    internal void Populate(ShareRecipient[]? recipients)
    {
        ContactsProgress.Visibility = Visibility.Collapsed;
        if (recipients == null)
        {
            Status.Text = "好友和群聊加载失败";
            return;
        }
        people = recipients;
        Filter();
    }

    private void FilterChanged(object sender, TextChangedEventArgs e) => Filter();
    private void Filter()
    {
        if (people == null) return;
        var term = Search.Text.Trim();
        var matches = term.Length == 0 ? people : people.Where(p =>
            (p.Name + " " + p.Nickname).Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        People.ItemsSource = matches;
        Status.Text = matches.Length > 0 ? "" : people.Length == 0 ? "暂无好友或群聊" : "没有匹配的好友或群聊";
        Status.IsHitTestVisible = false;
    }

    internal async Task SetLink(string link, CancellationToken ct)
    {
        var png = await Task.Run(() => PngByteQRCodeHelper.GetQRCode(link, QRCodeGenerator.ECCLevel.M, 10), ct);
        ct.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(png, writable:false).AsRandomAccessStream();
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        if (!ct.IsCancellationRequested) LinkImage.Source = bitmap;
    }

    internal void SetDouyinCode(string url, bool retry)
    {
        Retry.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            NoCode();
            return;
        }
        DouyinImage.Source = new BitmapImage(uri);
    }

    private void NoCode()
    {
        CodeProgress.IsActive = false;
        Unavailable.Visibility = Visibility.Visible;
    }
    private void RetryClick(object sender, RoutedEventArgs e)
    {
        Unavailable.Visibility = Visibility.Collapsed;
        CodeProgress.IsActive = true;
        RetryRequested?.Invoke();
    }
    private void CodeFailed(object sender, ExceptionRoutedEventArgs e) => NoCode();
    private void CodeReady(object sender, RoutedEventArgs e) => CodeProgress.IsActive = false;
    private void Pick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ShareRecipient recipient) Chosen?.Invoke(recipient);
    }
    private void LoginClick(object sender, RoutedEventArgs e) => LoginRequested?.Invoke();
    private void CopyLink(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(false);
    private void CopyCaption(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(true);
    private void OpenBrowser(object sender, RoutedEventArgs e) => BrowserRequested?.Invoke();
}
