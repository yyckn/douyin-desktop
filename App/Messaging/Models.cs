using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyDouyin.Messaging;

internal static class Presentation
{
    public static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    public static BitmapImage? Thumb(string? source, int width = 96)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;
        return new BitmapImage { DecodePixelWidth = width, UriSource = uri };
    }

    public enum TimestampStyle { Notice, Contact, Message }

    public static string When(DateTimeOffset at, TimestampStyle style = TimestampStyle.Notice)
    {
        if (at == default) return "";
        var local = at.LocalDateTime;
        var today = DateTime.Today;
        int days = (today - local.Date).Days;
        string time = local.ToString("HH:mm");
        return days switch
        {
            0 => style == TimestampStyle.Message ? $"今天 {time}" : time,
            1 => $"昨天 {time}",
            2 when style != TimestampStyle.Notice => $"前天 {time}",
            _ when style == TimestampStyle.Message => local.ToString(local.Year == today.Year ? "M月d日 HH:mm" : "yyyy年M月d日 HH:mm"),
            _ => local.ToString(local.Year == today.Year ? "M月d日" : "yyyy年M月d日")
        };
    }
}

public sealed class Person
{
    public string ID { get; set; } = "";
    public string Name { get; set; } = "";
    public string Avatar { get; init; } = "";
    public string Label => string.IsNullOrWhiteSpace(Name) ? "抖音用户" : Name;
    private BitmapImage? _photo;
    public BitmapImage? Photo => _photo ??= Presentation.Thumb(Avatar);
}

public sealed class Conversation
{
    public string ID { get; set; } = "";
    public Person Peer { get; set; } = new();
    public bool Group { get; set; }
    public List<ChatMessage>? Msgs { get; set; }
    public string Name => string.IsNullOrWhiteSpace(Peer.Name) && Group ? "群聊" : Peer.Label;
    public DateTimeOffset Last => Msgs?.LastOrDefault()?.Time ?? default;
    public string Stamp => Presentation.When(Last, Presentation.TimestampStyle.Contact);
    public string Summary
    {
        get
        {
            if (Msgs?.LastOrDefault() is not { } m) return "暂无消息";
            string prefix = m.Mine ? "我：" : Group && m.Sender.Name != "" ? m.Sender.Name + "：" : "";
            return prefix + m.Summary.ReplaceLineEndings(" ");
        }
    }

    public int Unread { get; set; }
    public string Count => Unread > 99 ? "99+" : Unread.ToString();
    public Visibility Badge => Presentation.Show(Unread > 0);
    public bool Contains(string query) => Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
        || Msgs?.Any(m => m.Summary.Contains(query, StringComparison.CurrentCultureIgnoreCase)) == true;
}

public sealed class SharedWork
{
    public string ID { get; set; } = "";
    public string Title { get; set; } = "";
    public string Cover { get; set; } = "";
    public bool Album { get; set; }
    public string Comment { get; set; } = "";
    public string Commenter { get; set; } = "";
    public string Type => Comment != "" ? "分享的评论" : Album ? "分享的图文" : "分享的视频";
    public string Label => Comment != "" ? (Commenter == "" ? "" : Commenter + "：") + Comment
        : Title != "" ? Title : "查看作品";
    public BitmapImage? Photo => Presentation.Thumb(Cover, 200);
}

public sealed class ChatPicture
{
    public string ID { get; set; } = "";
    public bool Video { get; set; }
}

public sealed class ChatSticker
{
    public string[]? URLs { get; set; }
}

public sealed class ChatMessage
{
    public bool Mine { get; set; }
    public bool Tip { get; set; }
    public string Text { get; set; } = "";
    public Person Sender { get; set; } = new();
    public DateTimeOffset Time { get; set; }
    public SharedWork Share { get; set; } = new();
    public ChatPicture? Picture { get; set; }
    public ChatSticker? Sticker { get; set; }

    public string Summary => Text != "" ? Text : Share.ID != "" ? Share.Label : Sticker != null ? "[表情]"
        : Picture != null ? Picture.Video ? "[视频]" : "[图片]" : "[消息]";
    public string Stamp => Presentation.When(Time, Presentation.TimestampStyle.Message);
    public Person Portrait { get => field ?? Sender; internal set; }
    public int PortraitColumn => Mine ? 2 : 0;
    public HorizontalAlignment Side => Tip ? HorizontalAlignment.Center : Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public Visibility MyAccent => Presentation.Show(Mine);
    public Visibility Note => Presentation.Show(Tip);
    public Visibility Bubble => Presentation.Show(!Tip);
    public Visibility From => Presentation.Show(!Mine && Sender.Name != "");
    public Visibility Shared => Presentation.Show(Share.ID != "");
    public Visibility ImageVisible => Presentation.Show(Picture != null || Sticker != null);
    public Visibility Body => Presentation.Show(Share.ID == "" && Picture == null && Sticker == null);
    public string ImageLabel => Picture?.Video == true ? "视频封面" : Sticker != null ? "表情" : "图片";
}

public sealed class Notice
{
    public string ID { get; set; } = "";
    public int Kind { get; set; }
    public Person User { get; set; } = new();
    public Person[]? Others { get; set; }
    public string Action { get; set; } = "";
    public string Text { get; set; } = "";
    public string VideoID { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public string Stamp => Presentation.When(Time);
    public string Caption => Others is { Length: > 0 } ? $"等 {Others.Length + 1} 人{Action}" : Action;
    public Visibility Body => Presentation.Show(Text != "");
    public Visibility HasOthers => Presentation.Show(Others is { Length: > 0 });
    public Visibility HasVideo => Presentation.Show(VideoID != "");
    public string OpenLabel => Kind == 1 ? "查看评论" : "查看作品";
}

public sealed class StickerPage
{
    public StickerChoice[]? Items { get; set; }
    public long Next { get; set; }
}

public sealed class StickerChoice
{
    public string ID { get; set; } = "";
    public string Name { get; set; } = "";
    public string URL { get; set; } = "";
    public BitmapImage? Photo => Presentation.Thumb(URL, 120);
}

// Only hashed account/conversation keys and timestamps survive the view.
internal sealed class HiddenConversations
{
    private static readonly string FileName = Path.Combine(App.Folder, "hidden-chats.json");
    private readonly Dictionary<string, long> _dates;
    private string _owner = "";

    public HiddenConversations()
    {
        try { _dates = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(FileName)) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _dates = []; }
    }

    public string Owner { set => _owner = value; }

    private string Key(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_owner + "\0" + id)));

    public bool IsHidden(Conversation chat) => _dates.TryGetValue(Key(chat.ID), out var ms) && chat.Last.ToUnixTimeMilliseconds() <= ms;

    public void Set(Conversation chat, bool hidden)
    {
        if (hidden) _dates[Key(chat.ID)] = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), chat.Last.ToUnixTimeMilliseconds());
        else _dates.Remove(Key(chat.ID));
        Save();
    }

    public void RevealNew(IEnumerable<Conversation> conversations)
    {
        bool changed = false;
        foreach (var chat in conversations)
            if (!IsHidden(chat)) changed |= _dates.Remove(Key(chat.ID));
        if (changed) Save();
    }

    private void Save()
    {
        try { File.WriteAllText(FileName, JsonSerializer.Serialize(_dates)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { App.Report(ex); }
    }
}

