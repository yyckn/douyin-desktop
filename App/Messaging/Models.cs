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

    public static string When(DateTimeOffset at, TimestampStyle style = TimestampStyle.Notice, DateTimeOffset? now = null)
    {
        if (at == default) return "";
        var clock = now ?? DateTimeOffset.Now;
        if (style == TimestampStyle.Message)
        {
            var age = clock - at;
            if (age < TimeSpan.FromMinutes(1)) return "刚刚";
            if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes}分钟前";
        }
        var local = at.LocalDateTime;
        var today = clock.LocalDateTime.Date;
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
    public string ID { get; init; } = "";
    public string Name { get; init; } = "";
    public string Avatar { get; init; } = "";
    public string Label => string.IsNullOrWhiteSpace(Name) ? "抖音用户" : Name;
    private BitmapImage? _photo;
    public BitmapImage? Photo => _photo ??= Presentation.Thumb(Avatar);
}

public sealed class Conversation : System.ComponentModel.INotifyPropertyChanged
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

    internal bool MissingFromSync { get; set; }
    public ChatSpark? Spark { get; set; }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private (int State, int Days, bool Progress, bool Exchanged, bool Pending) _badge;

    internal void UpdateSparkBadge(string day, bool pending)
    {
        var s = Spark?.Day == day ? Spark : null;
        var next = (s?.State ?? 0, s?.Days ?? 0, s?.Progress == true, s?.ExchangedToday(this,day) == true, pending);
        if (next == _badge) return;
        _badge = next;
        PropertyChanged?.Invoke(this, new(nameof(SparkVisible)));
        PropertyChanged?.Invoke(this, new(nameof(SparkDays)));
        PropertyChanged?.Invoke(this, new(nameof(SparkBrush)));
        PropertyChanged?.Invoke(this, new(nameof(SparkLabel)));
    }

    public Visibility SparkVisible => Presentation.Show(!Group && (_badge.State > 0 || _badge.Pending));
    public string SparkDays => _badge.Pending ? "?" : _badge.Days > 0 ? _badge.Days.ToString() : "";
    public Microsoft.UI.Xaml.Media.SolidColorBrush SparkBrush => new(_badge.State == 1 || _badge.Exchanged
        ? Microsoft.UI.Colors.OrangeRed : Microsoft.UI.Colors.Gray);
    public string SparkLabel => "火花" + (_badge.Days > 0 ? $" {_badge.Days} 天" : "") +
        (_badge.State switch
        {
            1 => " · 今日已点亮",
            3 => " · 待重燃",
            _ when _badge.Exchanged => " · 今日已互发消息" + (_badge.Progress ? "，点亮中" : "，等待抖音同步"),
            4 => " · 仅有连续互动天数，今日状态待同步",
            2 when _badge.Progress => " · 点亮中",
            2 => " · 今日未点亮",
            _ => " · 今日状态待同步，不影响自动续火花"
        });

    // Presentation-only fields that can change without replacing the row.
    public bool Pinned
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(PinVisible)));
        }
    }
    public ulong PinnedAt { get; set; }
    public Visibility PinVisible => Presentation.Show(Pinned);
    public int Unread
    {
        get;
        set
        {
            if (field == value) return;
            bool visibilityChanged = (field > 0) != (value > 0);
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Count)));
            if (visibilityChanged) PropertyChanged?.Invoke(this, new(nameof(Badge)));
        }
    }

    // A timestamp/count alone misses edits, recalls and changes to shared cards.
    internal bool SameThread(Conversation other)
    {
        if (Group != other.Group || Peer.ID != other.Peer.ID || Peer.Name != other.Peer.Name ||
            Peer.Avatar != other.Peer.Avatar || Msgs?.Count != other.Msgs?.Count) return false;
        if (Msgs != null)
            for (int i = 0; i < Msgs.Count; i++)
                if (!Msgs[i].SameContent(other.Msgs![i])) return false;
        return true;
    }

    internal Conversation Append(ChatMessage message) => new()
    {
        ID = ID, Peer = Peer, Group = Group, Spark = Spark, Pinned = Pinned,
        PinnedAt = PinnedAt, Unread = Unread, MissingFromSync = MissingFromSync,
        Msgs = [.. Msgs ?? [], message]
    };
    public string Count => Unread > 99 ? "99+" : Unread.ToString();
    public Visibility Badge => Presentation.Show(Unread > 0);
    public bool Contains(string query) => Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
        || Msgs?.Any(m => m.Summary.Contains(query, StringComparison.CurrentCultureIgnoreCase)) == true;
}

public sealed class SharedWork
{
    public string ID { get; init; } = "";
    public string Title { get; init; } = "";
    public string Cover { get; init; } = "";
    public bool Album { get; init; }
    public string Comment { get; init; } = "";
    public string Commenter { get; init; } = "";
    public string Unavailable { get; init; } = "";
    public string Location { get; init; } = "";
    public bool Shopping { get; init; }
    public bool IsCard => ID != "" || Unavailable != "";
    public bool CanPlay => ID != "" && Unavailable == "";
    public string Glyph => CanPlay ? "\uE768" : "\uE711";
    public string Type => Comment != "" ? "分享的评论" : (Album ? "分享的图文" : "分享的视频")
        + (Location == "" ? "" : " · " + Location) + (Shopping ? " · 含商品" : "");
    public string Label => Unavailable != "" ? Unavailable : Comment != "" ? (Commenter == "" ? "" : Commenter + "：") + Comment
        : Title != "" ? Title : "查看作品";
    private BitmapImage? _coverImage;
    public BitmapImage? Photo => _coverImage ??= Presentation.Thumb(Cover, 200);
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

public sealed class ChatMessage : System.ComponentModel.INotifyPropertyChanged
{
    public bool Mine { get; set; }
    public bool Tip { get; set; }
    public string Text { get; set; } = "";
    // Most messages have neither a group sender nor a share. Keep immutable
    // defaults rather than two empty DTOs for every line of every chat.
    static readonly Person NoSender = new();
    static readonly SharedWork NoShare = new();
    public Person Sender { get; init => field = value ?? NoSender; } = NoSender;
    public DateTimeOffset Time { get; set; }
    public SharedWork Share { get; init => field = value ?? NoShare; } = NoShare;
    public ChatPicture? Picture { get; set; }
    public ChatSticker? Sticker { get; set; }

    internal bool SameContent(ChatMessage other) =>
        Mine == other.Mine && Tip == other.Tip && Text == other.Text && Time == other.Time &&
        Sender.ID == other.Sender.ID && Sender.Name == other.Sender.Name && Sender.Avatar == other.Sender.Avatar &&
        Picture?.ID == other.Picture?.ID && Picture?.Video == other.Picture?.Video &&
        (Sticker == null) == (other.Sticker == null) &&
        (Sticker?.URLs ?? []).AsSpan().SequenceEqual(other.Sticker?.URLs ?? []) &&
        Share.ID == other.Share.ID && Share.Title == other.Share.Title && Share.Cover == other.Share.Cover &&
        Share.Album == other.Share.Album && Share.Comment == other.Share.Comment &&
        Share.Commenter == other.Share.Commenter && Share.Unavailable == other.Share.Unavailable &&
        Share.Location == other.Share.Location && Share.Shopping == other.Share.Shopping;

    public string Summary => Text != "" ? Text : Share.IsCard ? Share.Label : Sticker != null ? "[表情]"
        : Picture != null ? Picture.Video ? "[视频]" : "[图片]" : "[消息]";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public string Stamp { get; private set; } = "";
    public Visibility StampVisible => Presentation.Show(Stamp.Length != 0);

    // Always compare adjacent messages, not the last visible timestamp.
    internal static TimeSpan UpdateStamps(IEnumerable<ChatMessage> messages, DateTimeOffset now)
    {
        var minute = TimeSpan.FromMinutes(1);
        var next = now.LocalDateTime.Date.AddDays(1) - now.LocalDateTime;
        if (next > minute) next = minute;
        DateTimeOffset previous = default;
        foreach (var message in messages)
        {
            var at = message.Time;
            bool show = at != default && (previous == default || at - previous >= minute);
            if (at != default) previous = at;
            var label = show ? Presentation.When(at, Presentation.TimestampStyle.Message, now) : "";
            if (message.Stamp != label)
            {
                bool visibilityChanged = (message.Stamp.Length == 0) != (label.Length == 0);
                message.Stamp = label;
                message.PropertyChanged?.Invoke(message, new(nameof(Stamp)));
                if (visibilityChanged) message.PropertyChanged?.Invoke(message, new(nameof(StampVisible)));
            }
            var age = now - at;
            if (!show || age < TimeSpan.Zero || age >= TimeSpan.FromHours(1)) continue;
            var untilChange = minute - TimeSpan.FromTicks(age.Ticks % minute.Ticks);
            if (untilChange < next) next = untilChange;
        }
        return next;
    }

    public Person Portrait { get => field ?? Sender; internal set; }
    public bool CanOpenProfile => !Tip && (Mine || Portrait.ID.Length > 0);
    public int PortraitColumn => Mine ? 2 : 0;
    public HorizontalAlignment Side => Tip ? HorizontalAlignment.Center : Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public Visibility MyAccent => Presentation.Show(Mine && !Share.IsCard);
    public Visibility Note => Presentation.Show(Tip);
    public Visibility Bubble => Presentation.Show(!Tip);
    public Visibility From => Presentation.Show(!Mine && Sender.Name != "");
    public Visibility RegularBubble => Presentation.Show(!Share.IsCard);
    public bool HasSticker => Picture == null && Sticker?.URLs is { Length: > 0 };
    public BitmapImage? StickerThumb => HasSticker ? Presentation.Thumb(Sticker!.URLs![0], 240) : null;
    public Visibility Body => Presentation.Show(!Share.IsCard && Picture == null && !HasSticker);
    public string ImageLabel => Picture?.Video == true ? "视频封面" : "图片";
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
    internal Func<string, BitmapImage?>? Smile { get; init; }
    public double TileSize => ID == "" ? 42 : 58;
    public double IconSize => ID == "" ? 28 : 50;
    public Visibility TextOnly => Presentation.Show(Smile == null && URL.Length == 0);
    private BitmapImage? _preview;
    public BitmapImage? Photo => Smile != null ? Smile(Name) : _preview ??= Presentation.Thumb(URL, 100);
}
