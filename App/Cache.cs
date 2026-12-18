namespace MyDouyin;

public sealed partial class MainWindow
{
    sealed class WarmClip
    {
        public readonly CancellationTokenSource Cancel = new();
        public string? Local;
    }

    readonly Dictionary<string,WarmClip> clips = new();

    void PrepareFeed()
    {
        var wanted = new List<string>(2);
        if ((page.Method == "Feed" || inner != null) && selected >= 0 && current != null)
        {
            int step = player?.Reverse == true ? -1 : 1;
            for (int i = selected + step; i >= 0 && i < PlaybackCount && Math.Abs(i-selected) <= 2; i += step)
                if (VideoAt(i) is { Local:false, Live:null, Album:null, PlayURL.Length:>0 } v)
                    wanted.Add(Resolution.Source(v,prefs.DefaultQuality));
        }
        foreach (var url in clips.Keys.Except(wanted).ToArray())
        {
            clips[url].Cancel.Cancel();
            clips[url].Cancel.Dispose();
            clips.Remove(url);
        }
        for (int i = 0; i < wanted.Count; i++)
        {
            var url = wanted[i];
            if (clips.ContainsKey(url)) continue;
            var clip = clips[url] = new();
            _ = WarmClipAsync(url,clip,i);
        }
    }

    async Task WarmClipAsync(string url, WarmClip clip, int index)
    {
        var token = clip.Cancel.Token;
        try
        {
            // Avoid competing with first-frame buffering or a fast swipe.
            await Task.Delay(450 + 850 * index,token);
            for (int i=0; i<40 && player?.PositionSeconds < .2 && current?.Live==null; i++)
                await Task.Delay(100,token);
            var local = await Api.Call<string>("PrefetchVideo",new { url },token);
            if (!token.IsCancellationRequested && Uri.TryCreate(local,UriKind.Absolute,out var uri)
                && uri.IsLoopback && uri.Scheme=="http") clip.Local=local;
        }
        catch (Exception) { /* Speculative requests must never interrupt playback. */ }
    }

    sealed record SavedList(Card[] Rows, int Page, bool More, long Expires, string Account);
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
        personal[page.Method]=new(items.ToArray(),pageNo,hasMore,listExpires,Api.Profile);
    }
}
