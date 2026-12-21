using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Text;
using System.Text.RegularExpressions;

namespace MyDouyin;

public sealed partial class PlayerView
{
    internal Func<string, BitmapImage?>? DanmakuEmoji { get; init; }
    private readonly record struct EmojiSlot(int Index, string Name, BitmapImage Source);

    [GeneratedRegex(@"\[[^\[\]\r\n]{1,20}\]")]
    private static partial Regex EmojiToken();

    private List<EmojiSlot>? ExtractDanmakuEmoji(ref string text)
    {
        if (DanmakuEmoji == null || !text.Contains('[')) return null;
        List<EmojiSlot>? slots = null;
        StringBuilder? content = null;
        int start = 0;
        foreach (Match match in EmojiToken().Matches(text))
        {
            if (DanmakuEmoji(match.Value) is not { } source) continue;
            content ??= new StringBuilder(text.Length);
            content.Append(text, start, match.Index - start);
            (slots ??= []).Add(new(content.Length, match.Value, source));
            // A single space with a fixed advance reserves a stable position while the image loads.
            content.Append('\u00a0');
            start = match.Index + match.Length;
        }
        if (content != null) text = content.Append(text, start, text.Length - start).ToString();
        return slots;
    }

    private static Canvas AddDanmakuEmoji(Image text, CanvasTextLayout layout, List<EmojiSlot> icons,
        double originX, double size)
    {
        var line = new Canvas { Width = text.Width, Height = text.Height, Children = { text } };
        foreach (var icon in icons)
        {
            layout.GetCaretPosition(icon.Index, false, out var region);
            var bounds = region.LayoutBounds;
            // Trimmed text maps to the ellipsis instead of an individual character.
            if (region.CharacterIndex != icon.Index || region.CharacterCount != 1 || bounds.Width < size ||
                originX + bounds.Right > line.Width) continue;
            var slot = new Grid { Width = size, Height = size };
            Canvas.SetLeft(slot, originX + bounds.X + (bounds.Width - size) / 2);
            Canvas.SetTop(slot, (line.Height - size) / 2);
            var image = new Image();
            if (icon.Source.PixelWidth == 0)
            {
                var fallback = new Viewbox { Child = new TextBlock
                {
                    Text = MainWindow.SmileFallback(icon.Name),
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White)
                }};
                slot.Children.Add(fallback);
                image.ImageOpened += (_, _) => slot.Children.Remove(fallback);
            }
            slot.Children.Add(image);
            image.Source = icon.Source;
            line.Children.Add(slot);
        }
        return line;
    }
}
