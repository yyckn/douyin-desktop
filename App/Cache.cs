namespace MyDouyin;

public sealed partial class MainWindow
{
    sealed class WarmClip
    {
        public readonly CancellationTokenSource Cancel = new();
        public string? Local;
    }

    readonly Dictionary<string,WarmClip> clips = new();

    sealed class SharedPreview
    {
        public Task<Video>? Detail;
        public string? Source, Local;
        public long Expires;
    }

    readonly Dictionary<string,SharedPreview> sharedPreviews = [];
    CancellationTokenSource? conversationWarmup;
    string? warmConversationId;

    void WarmConversation(Messaging.Conversation? chat)
    {
        if (chat != null && current != null && warmConversationId == chat.ID) return;
        var ids = chat?.Msgs?.AsEnumerable().Reverse()
            .Where(m => !m.Tip && m.Share.CanPlay).Select(m => m.Share.ID)
            .Distinct().Take(2).ToArray() ?? [];
        if (chat != null && chat.ID == warmConversationId && ids.SequenceEqual(sharedPreviews.Keys) &&
            sharedPreviews.Values.All(p => p.Expires > Environment.TickCount64)) return;

        conversationWarmup?.Cancel();
        conversationWarmup?.Dispose();
        conversationWarmup = null;
        sharedPreviews.Clear();
        warmConversationId = chat?.ID;
        if (ids.Length == 0 || page.Method != "Messages" || current != null) return;

        conversationWarmup = CancellationTokenSource.CreateLinkedTokenSource(pageToken.Token);
        for (int i=0; i<ids.Length; i++)
        {
            var entry = new SharedPreview { Expires=Environment.TickCount64 + 150_000 };
            sharedPreviews.Add(ids[i],entry);
            _ = PreloadShare(ids[i],entry,i,conversationWarmup.Token);
        }
    }

    async Task PreloadShare(string id, SharedPreview entry, int order, CancellationToken ct)
    {
        try
        {
            // Let contact selection settle and never block rendering the conversation.
            await Task.Delay(220 + order * 400,ct);
            if (current != null) { entry.Expires=0; return; }
            entry.Detail = Api.Call<Video>("Video",new { id },ct);
            var video = await entry.Detail;
            if (ct.IsCancellationRequested || current != null || video.ID != id ||
                video.Album != null || video.Live != null || video.PlayURL.Length == 0) return;
            entry.Source = Resolution.Source(video,prefs.DefaultQuality,prefs.HdrPlayback);
            var local = await Api.Call<string>("PrefetchVideo",new { url=entry.Source },ct);
            if (!ct.IsCancellationRequested && Uri.TryCreate(local,UriKind.Absolute,out var uri) &&
                uri.Scheme == "http" && uri.IsLoopback) entry.Local = local;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (entry.Detail?.IsCompletedSuccessfully != true) entry.Detail = null;
            DiagnosticsLog.Log($"messages.preload result={DiagnosticsLog.Outcome(ex)}");
        }
    }

    SharedPreview? ConversationPreview(string id) =>
        sharedPreviews.TryGetValue(id,out var entry) && entry.Expires > Environment.TickCount64 ? entry : null;

    void PrepareFeed()
    {
        var wanted = new List<string>(2);
        PrimeComments();
        var next=PlanUpcoming();
        if (selected >= 0 && current != null)
        {
            int step = player?.Reverse == true ? -1 : 1;
            int count=page.Method=="Feed" || inner!=null ? 2 : 1;
            for (int n=1;n<=count;n++)
            {
                int i=selected+n*step;
                if ((uint)i>=PlaybackCount) break;
                var candidate=n==1 ? next : VideoAt(i);
                if (candidate is not { Local:false, Live:null, Album:null, PlayURL.Length:>0 } v) continue;
                string source=Resolution.Source(v,prefs.DefaultQuality,prefs.HdrPlayback);
                if (inner is {Tab:0} && ConversationPreview(v.ID) is { Local:not null } shared && shared.Source==source) continue;
                wanted.Add(source);
            }
        }
        foreach (var url in clips.Keys.Except(wanted).ToArray())
        {
            clips[url].Cancel.Cancel();
            clips[url].Cancel.Dispose();
            clips.Remove(url);
        }
        if (player?.CanPreload!=true || authActive || closing) return;
        for (int i = 0; i < wanted.Count; i++)
        {
            var url = wanted[i];
            if (clips.ContainsKey(url)) continue;
            var clip = clips[url] = new();
            _ = WarmClipAsync(url,clip,i);
        }
        WarmSideData();
        QueueSwipePreview();
    }

    async Task WarmClipAsync(string url, WarmClip clip, int index)
    {
        var token = clip.Cancel.Token;
        try
        {
            // First frame and some actual playback have already been observed.
            // Stagger the more distant neighbor so the next clip has priority.
            if (index>0) await Task.Delay(900,token);
            if (player?.CanPreload!=true || authActive) return;
            var local = await Api.Call<string>("PrefetchVideo",new { url },token);
            if (!token.IsCancellationRequested && Uri.TryCreate(local,UriKind.Absolute,out var uri)
                && uri.IsLoopback && uri.Scheme=="http")
            {
                clip.Local=local;
                DiagnosticsLog.Log($"warm.video play={playbackId} rank={index+1} result=ok");
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                DiagnosticsLog.Log($"warm.video play={playbackId} rank={index+1} result={DiagnosticsLog.Outcome(ex)}");
        }
        finally
        {
            if (clip.Local==null && clips.GetValueOrDefault(url)==clip)
            {
                clips.Remove(url);
                clip.Cancel.Dispose();
            }
        }
    }

    sealed record SavedList(Card[] Rows, int Page, bool More, long Expires, string Account, HistoryTimeline? Timeline, string Cursor);
    readonly Dictionary<string,SavedList> personal = new();
    long listExpires;
    int listRevision, activeListRevision;

    // The account cache is keyed by section only. A keyword has its own paging cursor.
    static bool Personal(Route p) => p.SecUID=="" && string.IsNullOrWhiteSpace(p.Keyword) && p.Method is
        "MyPosts" or "Liked" or "Collected" or "CollectedMixes" or "WatchLater" or "History" or "Following" or "Followers";

    void InvalidateLists()
    {
        listRevision++;
        personal.Clear();
    }

    bool RestoreList(Route target, bool refresh)
    {
        activeListRevision = listRevision;
        listExpires = Environment.TickCount64 + 120_000;
        if (!signedIn || !Personal(target)) return false;
        if (!personal.Remove(target.Method,out var saved) || refresh ||
            saved.Account!=Api.Profile || saved.Expires<=Environment.TickCount64) return false;
        listExpires = saved.Expires;
        timeline=saved.Timeline;
        browseCursor=saved.Cursor;
        busy=true;
        foreach(var row in saved.Rows)
        {
            if (row.Key.Length>0) seen.Add(row.Key);
            items.Add(row);
        }
        pageNo=saved.Page;
        hasMore=saved.More;
        busy=false;
        More.Visibility=Show(hasMore && target.Method!="History");
        Tiles.ScrollIntoView(items[0]);
        return true;
    }

    void RememberList()
    {
        // A cancelled append may have advanced the server cursor. Never restore
        // an incomplete list or a truncated snapshot with the wrong page number.
        if (!signedIn || !Personal(page) || busy || pageNo==0 || items.Count is 0 or > 120 ||
            activeListRevision!=listRevision || Environment.TickCount64>=listExpires) return;
        personal[page.Method]=new(items.ToArray(),pageNo,hasMore,listExpires,Api.Profile,timeline,browseCursor);
    }
}
