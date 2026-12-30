using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Text.Json;
namespace MyDouyin;

public sealed class Card
{
    public Video? Video { get; init; }
    public Profile? User { get; init; }
    public Mix? Series { get; init; }
    public string Key => Video?.ID ?? User?.ID ?? Series?.ID ?? "";
    public string Title => Video is { Desc.Length: > 0 } v ? v.Desc.Trim() : Video?.Author ?? User?.Name ?? Series?.Name ?? "";
    public string Subtitle => Video is { } v
        ? v.Local ? "本地视频" : v.Author
        : User is { } u ? $"{Count(u.Followers)} 粉丝   ·   {Count(u.Works)} 作品" : Series?.Author ?? "";
    public Visibility LikesVisible => Video is { Local:false, Live:null, Likes:>=0 } ? Visibility.Visible : Visibility.Collapsed;
    public string LikesLabel => Video is { } v ? Count(v.Likes) : "";
    public string PublishDate => Video is { Created.Year: > 1971, Live:null } v ? $"  {v.Created.LocalDateTime:M月d日}" : "";
    public string Badge => Video?.Live is { } live ? "直播中  " + live.Viewers :
        Video?.Album is { } a ? $"图文  {a.Photos.Length}" :
        Video is { Duration: > 0 } v ? FormatTime(v.Duration) :
        Series is { } m ? $"更新至 {m.Updated} 集" : "";
    public string Glyph => User != null ? "\uE77B" : "\uE768";
    public Visibility BadgeVisibility => Badge == "" ? Visibility.Collapsed : Visibility.Visible;
    public Visibility FaceVisibility => Video is { Local: false } ? Visibility.Visible : Visibility.Collapsed;
    internal bool Landscape { get; set; }
    public BitmapImage? TilePoster => !Landscape && Video is { } clip ? Image(clip.Cover.Length>0 ? clip.Cover : clip.Poster.Length>0 ? clip.Poster : clip.WideCover,490) : Poster;
    public BitmapImage? Poster => Image(Video is { } v ? v.WideCover.Length > 0 ? v.WideCover : v.Cover.Length > 0 ? v.Cover : v.Poster : User?.Avatar ?? Series?.Cover, 490);
    public BitmapImage? Portrait => Image(Video?.Avatar, 72);
    public static string FormatTime(long ns)
    {
        var duration = TimeSpan.FromTicks(ns / 100);
        return duration.TotalHours >= 1 ? duration.ToString(@"h\:mm\:ss") : duration.ToString(@"mm\:ss");
    }
    public static string Count(long n) => n >= 100000000 ? $"{n / 100000000d:0.#}亿" : n >= 10000 ? $"{n / 10000d:0.#}万" : n.ToString();
    public static BitmapImage? Image(string? url, int size)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;
        return new BitmapImage { DecodePixelWidth = size, UriSource = uri };
    }
}

internal record Route(string Method, string Title, string Keyword = "", string ID = "", string SecUID = "", int Tab = 0, JsonElement? Parent = null, JsonElement? Sub = null)
{
    public bool LocalHistory => Method=="History" && Tab==1;
    public bool IsSearch => Method.StartsWith("Search", StringComparison.Ordinal);
    public bool IsInbox => Method is "Messages" or "Notices";
    public bool IsSpecial => IsInbox || Method == "Settings";
    public string NavigationKey => Method switch {
        "CollectedMixes" or "Collected" or "Liked" or "LiveReplays" when SecUID=="" => "MyPosts", "LivePartitionRooms" or "FollowLive" => "LiveRooms", _ => Method
    };
    public bool NeedsLogin => IsInbox || Method is "FollowFeed" or "FriendFeed" or "FollowLive" or "MyPosts" or "Collected" or "CollectedMixes" or "WatchLater" || (SecUID == "" && Method is "Liked" or "Following" or "Followers");
}

internal sealed record MutedAuthor(string SecUID, string UID, string Name)
{
    public bool Matches(Video video) =>
        SecUID.Length > 0 && SecUID == video.AuthorID || UID.Length > 0 && UID == video.AuthorUID;
}

internal sealed class Preferences
{
    public Dictionary<string,string> Accounts { get; set; } = new() { [""] = "默认账号" };
    public Dictionary<string,string> AccountAvatars { get; set; } = [];
    public bool UseMpv { get; set; } = true;
    public int PlayerBackground { get; set; }
    public string DoubleTapAction { get; set; } = "点赞";
    public double SpeedShortcutStep { get; set; }
    public string DefaultQuality { get; set; } = "智能";
    public bool ShowDanmakuHeat { get; set; } = true;
    public bool LoudnessBalance { get; set; } = true;
    public string Active { get; set; } = "";
    public string StartPage { get; set; } = "Feed";
    public int StartPageVersion { get; set; }
    public Dictionary<string,string> DisabledKeys { get; set; } = [];
    public Dictionary<string,string> Shortcuts { get; set; } = [];
    public string UiFont {get;set;} = "";
    public int Theme { get; set; }
    public bool StackedNavigation { get; set; } = true;
    public bool ClassicPaneOpen { get; set; } = true;
    public bool FullStartTile { get; set; } = true;
    public bool CheckUpdates { get; set; } = true;
    public UpdateOrigin UpdateSource { get; set; } = UpdateOrigin.Cnb;
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public bool PreviewUpdates { get; set; }
    public bool SilentUpdates { get; set; } = true;
    public int UpdateSettingsVersion { get; set; }
    public bool SilentUpdatesCustomized { get; set; }
    public bool SkipLive { get; set; }
    public List<MutedAuthor> MutedAuthors { get; set; } = [];
    public string HistoryRetention {get;set;} = "30天";
    public bool Record { get; set; } = true;
    public bool Resume { get; set; } = true;
    public Dictionary<string,List<string>> SearchHistory {get;set;} = new();
    public List<string> Downloads {get;set;} = [];
    public string Folder { get; set; } = "";
    public List<string> Hidden { get; set; } = [];
    public Dictionary<string,double> Positions { get; set; } = [];
    public Dictionary<string,int[]> Categories { get; set; } = [];
    private static string FileName => Path.Combine(App.Folder, "settings.json");
    public static Preferences Read()
    {
        Preferences prefs;
        try
        {
            prefs = File.Exists(FileName)
                ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FileName)) ?? new()
                : new();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            App.Report(e);
            return new() { CheckUpdates=false, SilentUpdates=false, UpdateSettingsVersion=1 };
        }
        if (prefs.UpdateSource != UpdateOrigin.Github) prefs.UpdateSource=UpdateOrigin.Cnb;
        // Older builds saved the default false without tracking an explicit choice.
        if (prefs.UpdateSettingsVersion < 1)
        {
            if (!prefs.SilentUpdatesCustomized) prefs.SilentUpdates=prefs.CheckUpdates;
            prefs.UpdateSettingsVersion=1;
            prefs.Save();
        }
        return prefs;
    }
    public void Save()
    {
        try
        {
            File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(this));
            File.Move(FileName + ".tmp", FileName, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Report(e); }
    }
}
