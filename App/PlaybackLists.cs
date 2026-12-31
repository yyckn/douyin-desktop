namespace MyDouyin;

public sealed partial class MainWindow
{
    // The sidebar and the player share a cursor, independent of the page underneath.
    sealed class VideoList(Video owner, int tab)
    {
        public readonly int Tab = tab;
        public readonly string Key = tab switch { 1 => owner.AuthorID, 2 => owner.Mix.ID, _ => owner.ID };
        public readonly string Title = tab switch
        {
            0 => "", // Conversation shares form the root playlist.
            1 => $"@{owner.Author.TrimStart('@')} 的视频列表",
            2 => $"合集 {owner.Mix.Name}",
            _ => "相关推荐"
        };
        public readonly List<Video> Videos = [];
        readonly HashSet<string> ids = [];
        readonly string target = Guid.NewGuid().ToString("N");
        public bool More = true;
        int number;
        Task? pending;

        public void Append(Video video)
        {
            if (video.ID.Length == 0 || !ids.Add(video.ID)) return;
            if (Tab == 2 && video.Mix.ID.Length == 0)
                video.Mix = new Mix { ID = Key, Name = owner.Mix.Name, Updated = owner.Mix.Updated };
            Videos.Add(video);
        }

        public Task Load(CancellationToken token)
        {
            if (pending is { IsCompleted: false }) return pending;
            return pending = Read(token);
        }

        async Task Read(CancellationToken token)
        {
            var before = Videos.Count;
            for (int attempt = 0; More && attempt < 3 && Videos.Count == before; attempt++)
            {
                var batch = Tab == 1
                    ? await Api.Call<Video[]>("Posts", new { SecUID = Key, page = number, target }, token)
                    : await Api.Call<Video[]>(Tab == 2 ? "MixVideos" : "Related", new { ID = Key, page = number, target }, token);
                token.ThrowIfCancellationRequested();
                number++;
                More = batch.Length != 0;
                foreach (var video in batch) Append(video);
            }
        }
    }

    void OpenConversationList(Messaging.SharedWork[] works, int index)
    {
        if ((uint)index >= works.Length || page.Method != "Messages" || current != null) return;
        var videos = works.Select(s => new Video { ID=s.ID, Cover=s.Cover, Desc=s.Title }).ToArray();
        var clicked = works[index];
        inner = new VideoList(videos[index], 0) { More=false };
        inner.Videos.AddRange(videos);
        OpenVideo(videos[index], index, preview:clicked.Photo, openComments:clicked.Comment.Length>0);
    }

    sealed record PlaybackPoint(VideoList? List, Video Video, int Index, int Tab, double Position, bool Reversed);
    readonly Stack<PlaybackPoint> parents = new();
    VideoList? inner;
    int PlaybackCount => inner?.Videos.Count ?? items.Count;
    bool PlaybackMore => inner?.More ?? hasMore;
    Video? VideoAt(int index) => inner != null ? inner.Videos[index] : items[index].Video;
    string PlaybackTitle
    {
        get
        {
            if (current == null) return "";
            if (inner != null) return inner.Title;
            if (!origins.TryPeek(out var saved) || saved.Depth != history.Count) return "";
            return page.Method switch
            {
                "Posts" => $"@{current.Author.TrimStart('@')} 的视频列表",
                "MixVideos" => $"合集 {page.Title}",
                _ => ""
            };
        }
    }

    PlaybackPoint CapturePoint() => new(inner, current!, selected, discussion == null ? -1 : SideTabs.SelectedIndex,
        player?.PositionSeconds ?? 0, player?.Reverse == true);

    // Keep source indices stable for paging, Back and resuming the current frame.
    // Only the sidebar representing this queue follows its playback order.
    bool MirrorsPlayback(VideoList list) => inner != null ? inner == list :
        list.Tab == 1 && (page.Method is "Posts" or "MyPosts") ||
        list.Tab == 2 && page.Method == "MixVideos";

    void EnterList(VideoList list, Video video)
    {
        int index = list.Videos.FindIndex(v => v.ID == video.ID);
        if (index < 0 || current == null) return;
        if (inner != list)
        {
            parents.Push(CapturePoint());
            if (!MirrorsPlayback(list)) player?.SetOrderContext(true, false);
        }
        inner = list;
        OpenVideo(video, index, sideTab:list.Tab);
    }

    void RestorePoint(PlaybackPoint point)
    {
        inner = point.List;
        // The feed may have been cached before a mute in a different page or nested list.
        // Only change root indices when returning to that root, never the nested cursors.
        if (page.Method == "Feed" && inner == null && point.Index >= 0 && prefs.MutedAuthors.Count > 0)
        {
            if (FilterFeedPoint(point) is not { } filtered)
            {
                savedFeed = null;
                LeavePlayer();
                Run(() => Fetch());
                return;
            }
            point = filtered;
        }
        OpenVideo(point.Video, point.Index, sideTab:Math.Max(0, point.Tab), resumePoint:point);
    }

    PlaybackPoint? FilterFeedPoint(PlaybackPoint point)
    {
        int index = point.Index;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i].Video is not { } video || !IsMutedAuthor(video)) continue;
            if (i < point.Index) index--;
            seen.Remove(items[i].Key);
            items.RemoveAt(i);
        }
        if (items.Count == 0) return null;
        index = Math.Min(index, items.Count - 1);
        var next = items[index].Video!;
        return next == point.Video || next.ID.Length > 0 && next.ID == point.Video.ID
            ? point with { Index = index }
            : point with { Index = index, Video = next, Position = 0 };
    }

    async Task ExtendList(VideoList list)
    {
        await list.Load(pageToken.Token);
        if (inner != list || current == null) return;
        refreshSideOrder?.Invoke();
        UpdateNavigationButtons();
        WarmNeighbors();
    }

    // A full author/collection page replaces the browse grid. Preserve the actual
    // parent cards so Back never issues a fresh recommendation request.
    sealed record Origin(Route Page, Card[] Cards, int Number, bool More, string Cursor,
        PlaybackPoint Point, PlaybackPoint[] Parents, int Depth, HistoryTimeline? Timeline=null);
    readonly Stack<Origin> origins = new();
    Origin? savedFeed;

    void RememberFeed()
    {
        if (page.Method != "Feed" || current == null || items.Count == 0) return;
        var point = parents.Count == 0 ? CapturePoint() : parents.Last();
        if (point.Index < 0 || point.Index >= items.Count) return;
        savedFeed = new(page, items.ToArray(), pageNo, hasMore, browseCursor, point, [], 0);
    }

    bool CanReverse => inner != null || page.Method is "Posts" or "MixVideos" or "MyPosts";
    string browseCursor = "";

    bool RestoreOrigin()
    {
        if (!origins.TryPeek(out var origin) || history.Count != origin.Depth || !history.TryPeek(out var previous) || previous != origin.Page)
            return false;
        history.Pop();
        origins.Pop();
        Navigate(origin.Page, false, restore:origin);
        return true;
    }
}
