namespace MyDouyin;

public sealed partial class PlayerView
{
    internal void EnablePreviewControls()=>Chrome.IsHitTestVisible=true;
    internal void ClearLiveOverlay()=>ClearBullets();

    bool liveRetryPending;
    internal bool NeedsLiveCheck()
    {
        bool retrying=liveRetryPending;
        liveRetryPending=false;
        return LiveNow && (retrying || failed || (!paused && Spinner.IsActive));
    }

    internal void MarkOffAir()
    {
        failed=true;
        ready=false;
        remaining.Clear();
        ReleasePlayer();
        Spinner.IsActive=false;
        FailureText.Text="主播已下播";
        Failure.Visibility=Microsoft.UI.Xaml.Visibility.Visible;
        ShowChrome();
    }

    private static string? LiveSize(int width, int height) =>
        Math.Min(width,height) is > 0 and var edge ? $"{edge}P" : null;

    private LiveStream[] liveVariants=[];
    private static string BaseLiveLabel(string name) =>
        name.IndexOf('P') is >0 and var p ? name[..(p+1)] : name;

    // Retain the variants that belong to the playing stream, even when chat
    // refreshes the room metadata and its signed stream addresses change.
    private void BuildLiveDefinitions(Live room)
    {
        definitions.Clear();
        definitions.Add(("智能", []));
        liveVariants=room.Streams.Where(s=>s.URL.Length>0)
            .OrderByDescending(s=>Math.Min(s.Width,s.Height))
            .ThenByDescending(s=>s.Bitrate).ToArray();
        foreach (var stream in liveVariants)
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
        LabelLiveDefinitions();
        smartLabel = definitions.Skip(1).FirstOrDefault(d=>d.Urls.Contains(automatic.FirstOrDefault())).Name;
    }

    private void LabelLiveDefinitions()
    {
        var groups=Enumerable.Range(1,definitions.Count-1).GroupBy(i=>BaseLiveLabel(definitions[i].Name));
        foreach (var group in groups)
        {
            var indexes=group.OrderByDescending(i=>liveVariants.ElementAtOrDefault(i-1)?.Bitrate).ToArray();
            for (int n=0;n<indexes.Length;n++)
            {
                int i=indexes[n];
                string suffix=n==indexes.Length-1 ? "" : n==0 ? "高码率" :
                    indexes.Length==3 ? "中码率" : $"中码率 {n}";
                definitions[i]=(group.Key+suffix,definitions[i].Urls);
            }
        }
    }

    private void UpdateLiveSize(string label)
    {
        int index = quality>0 ? quality : definitions.FindIndex(1,d=>d.Urls.Contains(activeAddress));
        if (index<=0 || BaseLiveLabel(definitions[index].Name)==label) return;
        definitions[index] = (label,definitions[index].Urls);
        LabelLiveDefinitions();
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
    private CancellationToken? endedLiveSession;
    static bool IsOffAir(ApiException error) => error.Message=="主播已下播";

    async Task AdvanceEndedLive(Video video,CancellationToken token)
    {
        if (token.IsCancellationRequested || current!=video || endedLiveSession==token) return;
        endedLiveSession=token;
        bulletSession?.Cancel();
        player?.MarkOffAir();
        while (stepping || swipeTracking || authActive) await Task.Delay(120,token);
        if (token.IsCancellationRequested || current!=video) return;
        if (selected<0) { LeavePlayer(); Toast("主播已下播"); return; }
        await Step(1);
        if (!token.IsCancellationRequested && current==video)
        {
            LeavePlayer();
            Toast("主播已下播，暂无下一条");
        }
    }

    async Task MonitorLive(Video video,CancellationToken token)
    {
        // Both engines can keep trying alternate streams after the broadcast ends.
        // A transport failure alone is not proof that the broadcaster went offline.
        long nextCheck=0, routine=Environment.TickCount64+90000;
        while (!token.IsCancellationRequested && current==video && video.Live is { } room)
        {
            await Task.Delay(2000,token);
            long now=Environment.TickCount64;
            if (current!=video || endedLiveSession==token) return;
            if (video.Live!=room || room.WebRID.Length==0 || authActive || refreshingLive!=null ||
                now<nextCheck || player==null) continue;
            if (!player.NeedsLiveCheck() && (livePreviewOnly || now<routine)) continue;
            nextCheck=now+15000;
            routine=now+90000;
            try
            {
                var status=await Api.Call<Video>("LiveRoom",new { id=room.WebRID, refresh=true },token);
                if (status.Live?.Ended!=true) continue;
            }
            catch (ApiException ex) when (IsOffAir(ex)) { }
            catch (Exception ex) when (ex is ApiException or TimeoutException) { continue; }
            if (video.Live==room) await AdvanceEndedLive(video,token);
        }
    }
    bool livePreviewOnly;
    static bool HasLivePreview(Video v)=>v.Live is { } room &&
        (room.HLS.Length>0 || room.H264HLS.Length>0 || v.PlayURL.Length>0 || room.Streams.Any(s=>s.URL.Length>0));

    void SetLivePreview(Video v,bool enabled)
    {
        if (enabled==livePreviewOnly || v.Live==null) return;
        if (!HasLivePreview(v))
        {
            OpenVideo(v,selected,guest:enabled);
            return;
        }
        livePreviewOnly=enabled;
        UpdateGiftBar(v);
        audience=null;
        player?.ClearLiveOverlay();
        bool open=discussion!=null;
        if(open)
        {
            EndThread();
            ShowThread(waitForLive:true);
        }
        LayoutPlayer();
        RenderInfo(v);
        BeginBullets();
    }

    async Task RefreshLiveRoom(Video video)
    {
        if (video.Live is not { } room || player==null || refreshingLive==video) return;
        var token=videoToken.Token;
        refreshingLive=video;
        try
        {
            if (livePreviewOnly && !HasLivePreview(video)) { Toast("此直播没有预览流"); return; }
            if (!livePreviewOnly && room.WebRID.Length>0)
            {
                var fresh=await Api.Call<Video>("LiveRoom",new { id=room.WebRID, refresh=true },token);
                if (livePreviewOnly || token.IsCancellationRequested || current!=video || fresh.Live==null) return;
                bool changed=room.RoomID!=fresh.Live.RoomID;
                video.Live=fresh.Live;
                if (changed)
                {
                    audience=null;
                    ClearLiveMessages();
                    UpdateGiftBar(video);
                    if(discussion!=null && SideTabs.SelectedIndex==1)SelectSideTab(SideTabs.SelectedIndex);
                    BeginBullets();
                }
            }
            if (!authActive && !token.IsCancellationRequested && current==video)
                player.ReloadLive(video.Live);
        }
        catch (ApiException ex) when (IsOffAir(ex))
        {
            if (video.Live==room) await AdvanceEndedLive(video,token);
        }
        finally { if (refreshingLive==video) refreshingLive=null; }
    }
}
