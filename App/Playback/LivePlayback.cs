namespace MyDouyin;

public sealed partial class PlayerView
{
    private static string? LiveSize(int width, int height) =>
        Math.Min(width,height) is > 0 and var edge ? $"{edge}P" : null;

    // Preserve service ordering for equal-sized renditions. Each numbered
    // entry owns its own primary and backup addresses.
    private void BuildLiveDefinitions(Live room)
    {
        definitions.Clear();
        definitions.Add(("智能", []));
        foreach (var stream in room.Streams.Where(s => s.URL.Length > 0)
                     .OrderByDescending(s => Math.Min(s.Width,s.Height)))
        {
            var label = LiveSize(stream.Width,stream.Height) ?? $"线路 {definitions.Count}";
            definitions.Add((label, [stream.URL, stream.BackupURL]));
        }
        var automatic = new[] { room.HLS,room.H264HLS }.Concat(
            definitions.Skip(1).SelectMany(d=>d.Urls)).Where(x=>x.Length>0).Distinct().ToArray();
        if (automatic.Length==0 && current is { PlayURL.Length:>0 } video)
            automatic=[video.PlayURL, ..video.PlayBackupURLs];
        definitions[0] = ("智能", automatic);
        if (definitions.Count==1 && automatic.Length>0) definitions.Add(("线路 1",automatic));
        NumberLiveDefinitions();
        smartLabel = definitions.Skip(1).FirstOrDefault(d=>d.Urls.Contains(automatic.FirstOrDefault())).Name;
    }

    private void NumberLiveDefinitions()
    {
        var counts = new Dictionary<string,int>();
        for (int i=1; i<definitions.Count; i++)
        {
            var (name,urls) = definitions[i];
            string label = name.Split('（')[0];
            int n = counts[label] = counts.GetValueOrDefault(label)+1;
            definitions[i] = (n==1 ? label : $"{label}（{n}）",urls);
        }
    }

    private void UpdateLiveSize(string label)
    {
        int index = quality>0 ? quality : definitions.FindIndex(1,d=>d.Urls.Contains(activeAddress));
        if (index<=0 || definitions[index].Name.Split('（')[0]==label) return;
        definitions[index] = (label,definitions[index].Urls);
        NumberLiveDefinitions();
        if (selectedResolution is not ("智能" or "最高")) selectedResolution=definitions[quality].Name;
    }

    internal void ReloadLive(Live room)
    {
        if (!LiveNow) return;
        BuildLiveDefinitions(room);
        quality=-1;
        paused=false;
        SelectResolution(selectedResolution);
        UpdateButtons();
        ShowChrome();
    }
}

public sealed partial class MainWindow
{
    private Video? refreshingLive;

    async Task RefreshLiveRoom(Video video)
    {
        if (video.Live is not { } room || player==null || refreshingLive==video) return;
        var token=videoToken.Token;
        refreshingLive=video;
        try
        {
            if (room.WebRID.Length>0)
            {
                var fresh=await Api.Call<Video>("LiveRoom",new { id=room.WebRID, refresh=true },token);
                if (token.IsCancellationRequested || current!=video || fresh.Live==null) return;
                bool changed=room.RoomID!=fresh.Live.RoomID;
                video.Live=fresh.Live;
                if (changed)
                {
                    audience=null;
                    ClearLiveMessages();
                    BeginBullets();
                }
            }
            if (!authActive && !token.IsCancellationRequested && current==video)
                player.ReloadLive(video.Live);
        }
        finally { if (refreshingLive==video) refreshingLive=null; }
    }
}
