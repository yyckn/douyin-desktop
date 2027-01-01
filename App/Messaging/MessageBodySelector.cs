using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin.Messaging;

// Materialize only the visual used by the current message, including on recycle.
public sealed partial class MessageBodySelector : DataTemplateSelector
{
    public DataTemplate Text { get; set; } = null!;
    public DataTemplate Picture { get; set; } = null!;
    public DataTemplate Sticker { get; set; } = null!;
    public DataTemplate Share { get; set; } = null!;

    protected override DataTemplate SelectTemplateCore(object item) => item switch
    {
        ChatMessage { Share.IsCard: true } => Share,
        ChatMessage { HasSticker: true } => Sticker,
        ChatMessage { Picture: not null } => Picture,
        _ => Text
    };

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
