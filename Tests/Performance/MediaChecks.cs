using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MyDouyin.Messaging;

namespace MyDouyin;

public sealed partial class MessagesView
{
    // Check the actual rendered children. Even an empty text template can have
    // the right Content, width and height for a share.
    private static IEnumerable<FrameworkElement> BodyVisuals(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement element) yield return element;
            foreach (var descendant in BodyVisuals(child)) yield return descendant;
        }
    }

    private async Task<Button?> CheckMessageAt(int index)
    {
        var message = (ChatMessage)Thread.Items[index];
        Thread.ScrollIntoView(message, ScrollIntoViewAlignment.Leading);
        await Task.Delay(80);
        Thread.UpdateLayout();
        if (Thread.ContainerFromIndex(index) is not ListViewItem { ContentTemplateRoot: FrameworkElement row } ||
            row.FindName("MessageBody") is not FrameworkElement host || !host.IsLoaded)
            throw new Exception($"Missing message row {index}");
        var nodes = BodyVisuals(host).Where(v => v.Visibility == Visibility.Visible && v.IsLoaded).ToArray();
        var button = nodes.OfType<Button>().SingleOrDefault();
        var block = nodes.OfType<RichTextBlock>().SingleOrDefault();
        var text = block == null ? "" : string.Concat(block.Blocks.OfType<Paragraph>()
            .SelectMany(p => p.Inlines.OfType<Run>()).Select(r => r.Text));
        if (message.Share.IsCard)
        {
            var work = message.Share;
            if (button?.DataContext != message || button.IsEnabled != work.CanPlay || button.ActualHeight < 88 ||
                Math.Abs(button.ActualWidth - Math.Min(300, row.ActualWidth - 50)) > 1 ||
                !nodes.OfType<TextBlock>().Any(t => t.Text == work.Type && t.ActualWidth > 0) ||
                block?.ActualHeight is not > 0 || text != work.Label)
                throw new Exception($"Missing or stale share {index}: button={button != null}, title={text}");
            var cover = nodes.OfType<PreviewCover>().Single();
            if (cover.ActualWidth < 1 || cover.Source != work.Photo)
                throw new Exception($"Wrong cover for message {index}");
            if (work.Cover != "")
                await Measurement.Until(() => cover.Source?.PixelWidth > 0, $"Share cover {index}");
        }
        else if (message.HasSticker || message.Picture != null)
        {
            var image = nodes.OfType<Image>().Single();
            if (button?.DataContext != message || !button.IsEnabled ||
                message.HasSticker && Math.Abs(button.ActualWidth - button.ActualHeight) > 1)
                throw new Exception($"Missing or stale media button {index}");
            await Measurement.Until(() => image.Source is BitmapImage { PixelWidth: > 0 } && image.ActualWidth > 0, $"Image {index}");
        }
        else if (button != null || block?.DataContext != message || text != message.Text)
            throw new Exception($"Missing or stale message text {index}");
        return button;
    }

    private static void InvokeMessage(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private async Task CheckMessageBodies()
    {
        _poll.Stop();
        var peer = _rows[0];
        var messages = await Api.Call<ChatMessage[]>("PerfMedia");
        var chat = new Conversation { ID = peer.ID, Peer = peer.Peer, Msgs = [..messages] };
        if (messages.Length != 8 || messages.Count(m => m.Share.IsCard) != 5)
            throw new Exception("Incomplete media fixture");
        SetCurrent(chat);
        await Task.Delay(250);
        for (int i = 0; i < messages.Length; i++) await CheckMessageAt(i);
        Measurement.Mark("messageTemplates", 4);

        var play = PlayShare;
        var preview = PreviewSticker;
        try
        {
            int opened = -1;
            PlayShare = (works, index) => opened = works.Length == 4 ? index : -2;
            InvokeMessage((await CheckMessageAt(3))!);
            await Measurement.Until(() => opened == 3, "Duplicate video must open at its shared comment");
            bool sticker = false;
            PreviewSticker = pic => sticker = pic.Sticker && pic.Origin == messages[6].Sticker!.URLs![0];
            InvokeMessage((await CheckMessageAt(6))!);
            await Measurement.Until(() => sticker, "Sticker preview");
        }
        finally { PlayShare = play; PreviewSticker = preview; }

        var longChat = new Conversation { ID = peer.ID, Peer = peer.Peer, Msgs = [] };
        for (int i = 0; i < 16; i++)
            longChat.Msgs.AddRange(await Api.Call<ChatMessage[]>("PerfMedia"));
        SetCurrent(longChat);
        await Task.Delay(250);
        int[] jumps = [0, 23, 48, 8, 66, 0, 127, 46, 21, 12, 1, 75];
        foreach (int index in jumps) await CheckMessageAt(index);
        Measurement.Mark("messageScrollChecks", jumps.Length);
        SetCurrent(_rows[1]);
        await Task.Delay(120);
        SetCurrent(chat);
        await Measurement.Until(() =>
            Thread.ContainerFromIndex(7) is ListViewItem { ContentTemplateRoot: FrameworkElement last } &&
            BodyVisuals(last).OfType<Image>().Any(i => i.Source is BitmapImage { PixelWidth: > 0 } && i.ActualHeight > 0) &&
            MainWindow.FindScrollViewer(Thread) is { } viewer && viewer.ScrollableHeight - viewer.VerticalOffset < 2,
            "Last photo must stay visible after decoding");
        Measurement.Mark("messageBottom", 1);
        var card = await CheckMessageAt(2);
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "test.mp4")))
        {
            InvokeMessage(card!);
            await App.Main.CheckConversationPlayback();
            await CheckMessageAt(2);
        }
        Measurement.Mark("messageBodies", messages.Length);
    }
}

public sealed partial class MainWindow
{
    internal async Task CheckConversationPlayback()
    {
        await Measurement.Until(() => current?.Local == true && player?.FrameWidth == 320 && player.FrameHeight == 180,
            "Playback from message");
        if (current!.ID != "13" || selected != 2 || inner == null ||
            !inner.Videos.Select(v => v.ID).SequenceEqual(new[] { "11", "12", "13", "11" }))
            throw new Exception("Wrong message playlist or starting video");
        Measurement.Mark("messagePlayback", 1);
        LeavePlayer();
        await Task.Delay(150);
    }
}
