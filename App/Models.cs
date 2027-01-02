namespace MyDouyin;

// Match the Douyin DTOs in Core/internal/dy. Durations are in nanoseconds.
public sealed partial class Video
{
    public string ID { get; set; } = "";
    public string Desc { get; set; } = "";
    public string AuthorDeclaration { get; set; } = "";
    public string Author { get; set; } = "";
    public string AuthorID { get; set; } = "";
    public string AuthorUID { get; set; } = "";
    public string PlayURL { get; set; } = "";
    public string Cover { get; set; } = "";
    public string Poster { get; set; } = "";
    public string WideCover { get; set; } = "";
    public string Avatar { get; set; } = "";
    public bool Public { get; set; }
    public bool Pinned { get; set; }
    public bool Liked { get; set; }
    public bool Saved { get; set; }
    public bool Recommended { get; set; }
    public long? RecommendCount { get; set; }
    public bool Ad { get; set; }
    public bool Local { get; set; }
    public bool Later { get; set; }
    public int AuthorFollow { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public int Likes { get; set; }
    public int Comments { get; set; }
    public int Collects { get; set; }
    public int Shares { get; set; }
    public int AwemeType { get; set; }
    public long Duration { get; set; }
    public LoudnessMeta Loudness { get; set; }
    public long Size { get; set; }
    public DateTimeOffset Created { get; set; }
    public string[] PlayBackupURLs { get; set => field = value ?? []; } = [];
    public string[] ReplayAudioURLs { get; set => field = value ?? []; } = [];
    public Mix Mix { get; set; } = new();
    public Live? Live { get; set; }
    public PhotoAlbum? Album { get; set; }
    public Quality[] Qualities { get; set => field = value ?? []; } = [];
    public Chapter[] Chapters { get; set => field = value ?? []; } = [];
    public Frames? Thumbs { get; set; }
    public Mention[] Mentions { get; set => field = value ?? []; } = [];
    public CoCreator[] CoCreators { get; set => field = value ?? []; } = [];
    internal long CreatorsCheckedUntil { get; set; }
    public SearchPrompt CommentSearch { get; set; } = new();
}

public readonly record struct LoudnessMeta(bool Valid, double LUFS, double Peak);

public sealed record CoCreator(string ID, string Name, string Avatar, string Role);

public sealed partial class Mix
{
    public string ID { get; set; } = "";
    public string Name { get; set; } = "";
    public string Cover { get; set; } = "";
    public string Author { get; set; } = "";
    public string AuthorID { get; set; } = "";
    public int Episode { get; set; }
    public int Updated { get; set; }
    public int Total { get; set; }
}

public sealed partial class Live
{
    public string ShareCode { get; set; } = "";
    public string RoomID { get; set; } = "";
    public string WebRID { get; set; } = "";
    public string OwnerID { get; set; } = "";
    public string HLS { get; set; } = "";
    public string H264HLS { get; set; } = "";
    public string DefaultQuality { get; set; } = "";
    public string Viewers { get; set; } = "";
    public bool Ended { get; set; }
    public LiveStream[] Streams { get; set => field = value ?? []; } = [];
}

public sealed partial class LiveStream
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int Bitrate { get; set; }
    public string Name { get; set; } = "";
    public string SDKKey { get; set; } = "";
    public string URL { get; set; } = "";
    public string BackupURL { get; set; } = "";
    public string FLV { get; set; } = "";
    public string BackupFLV { get; set; } = "";
    public string Codec { get; set; } = "";
    public bool H264 { get; set; }
    public int Level { get; set; }
}

public sealed partial class PhotoAlbum
{
    public Photo[] Photos { get; set => field = value ?? []; } = [];
    public string MusicURL { get; set; } = "";
    public string MusicTitle { get; set; } = "";
    public long MusicStart { get; set; }
    public long MusicEnd { get; set; }
    public int MusicVolume { get; set; }
}

public sealed partial class Photo
{
    public string URL { get; set; } = "";
    public string FallbackURL { get; set; } = "";
    public string DownloadURL { get; set; } = "";
    public string LiveVideoURL { get; set; } = "";
    public int W { get; set; }
    public int H { get; set; }
    public long LiveDuration { get; set; }
}

public sealed partial class Chapter
{
    public long At { get; set; }
    public string Title { get; set; } = "";
}

public sealed partial class Quality
{
    public string DynamicRange { get; set; } = "";
    public string Name { get; set; } = "";
    public string URL { get; set; } = "";
    public long Size { get; set; }
    public string[] BackupURLs { get; set => field = value ?? []; } = [];
}

public sealed partial class Frames
{
    public string[] URLs { get; set => field = value ?? []; } = [];
    public int N { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public long Interval { get; set; }
    public long[] Times { get; set => field = value ?? []; } = [];
}

public sealed partial class Mention
{
    public int Start { get; set; }
    public int End { get; set; }
    public string SecUID { get; set; } = "";
}

public sealed partial class SearchPrompt
{
    public string Hint { get; set; } = "";
    public string Word { get; set; } = "";
}

public sealed partial class Profile
{
    public string Cover { get; set; } = "";
    public string ID { get; set; } = "";
    public string Name { get; set; } = "";
    public string Signature { get; set; } = "";
    public string Avatar { get; set; } = "";
    public string UID { get; set; } = "";
    public string Handle { get; set; } = "";
    public string Place { get; set; } = "";
    public int Following { get; set; }
    public int Followers { get; set; }
    public long Liked { get; set; }
    public int Works { get; set; }
    public int Saves { get; set; }
    public int FollowStatus { get; set; }
    public bool Blocked { get; set; }
    public Video? Live { get; set; }
}

public sealed partial class Comment
{
    public string ID { get; set; } = "";
    public string Author { get; set; } = "";
    public string Text { get; set; } = "";
    public string Place { get; set; } = "";
    public string AuthorID { get; set; } = "";
    public string Avatar { get; set; } = "";
    public string ReplyTo { get; set; } = "";
    public string ReplyToID { get; set; } = "";
    public string ParentID { get; set; } = "";
    public int Likes { get; set; }
    public int Replies { get; set; }
    public bool Liked { get; set; }
    public DateTimeOffset Time { get; set; }
    public CommentPic[] Pics { get; set => field = value ?? []; } = [];
}

public sealed partial class CommentPic
{
    public string Thumb { get; set; } = "";
    public string Origin { get; set; } = "";
    public bool Sticker { get; set; }
}

public sealed partial class Hot
{
    public string Word { get; set; } = "";
    public int Value { get; set; }
}

public sealed partial class Danmaku
{
    public long At { get; set; }
    public string Text { get; set; } = "";
}

public sealed partial class LiveMessage
{
    public LiveAudience? Audience { get; set; }
    public ulong ID { get; set; }
    public ulong GiftCount { get; set; }
    public string User { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed record LiveViewer(string Name, string Avatar, string? Rank=null, string? Badge=null);
public sealed record LiveAudience(ulong Total, LiveViewer[]? Viewers);

public sealed partial class Category
{
    public int ID { get; set; }
    public string Name { get; set; } = "";
}

public sealed partial class DyEmoji
{
    public string Name { get; set; } = "";
    public string URL { get; set; } = "";
}
