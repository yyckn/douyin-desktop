using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;

namespace MyDouyin;

public sealed partial class PlayerView : UserControl
{
    private const double Nanoseconds = 1_000_000_000.0;
    private const double PhotoSeconds = 4;
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly Queue<string> remaining = new();
    private readonly List<(string Name, string[] Urls)> definitions = [];
    private Video? current;
    private MediaPlayer? player, audio;
    private MediaSource? source, soundSource;
    private Windows.Web.Http.HttpClient? liveClient;
    private Uri? direct;
    private CancellationTokenSource? retry;
    private int quality, photo = -1, replayTrack;
    private double duration, position, resumeAt, watchTime, speed = 1, volume = .65;
    private long previousTick, bufferStart;
    private bool paused, ready, recordedLocally, watched, listening, muted, fast, failed;
    private bool Album => current?.Album?.Photos.Length is > 0;
    private bool LiveNow => current?.Live != null;
    private double EffectiveRate => LiveNow ? 1 : fast ? 2 : speed;
    private static long Now => Environment.TickCount64;
    public event Action<string>? Command;
    private bool autoNext;
    public bool AutoNext { get => Reverse || autoNext; private set => autoNext = value; }
    public bool DanmakuEnabled { get; private set; }
    internal bool LoudnessBalance { get; set; } = true;
    public bool IsPlaying => current != null && !paused && !failed;
    internal bool OpeningBuffered => watchTime>0 && !failed && (Album || ready && firstPlaying && bufferingSince==0);
    internal bool CanPreload => watchTime>=.35 && OpeningBuffered;
    public double PositionSeconds => position;
    internal double DurationSeconds => duration;

    public PlayerView() : this(false) { }

    private readonly bool previewOnly;
    internal PlayerView(bool previewOnly)
    {
        this.previewOnly=previewOnly;
        InitializeComponent();
        if(previewOnly)return;
        InitializeTimeline();
        // The two off-screen pages only need a poster and the transport controls.
        _=FindName("VideoLayers");
        OverlayBack.SizeChanged += (_,_) => PositionNotices();
        OverlaySearch.SizeChanged += (_,_) => PositionNotices();
        InitializeDrawerInset();
        pulse.Tick += Tick;
        Unloaded += (_, _) => Stop();
        RestorePreferences();
        ApplyVolume();
        UpdateButtons();
    }

    public void Play(Video video, BitmapImage? preview = null, string? prefetched = null, bool feed = false, string preference = "智能", long trace = 0,
        double startPosition = 0, int quarterTurns = 0)
    {
        Stop();
        current = video;
        QuarterTurns = quarterTurns & 3;
        playbackTrace = trace;
        mpvSelected=UseMpv && !Album && video.ReplayAudioURLs.Length==0 && MpvBridge.Available;
        DiagnosticsLog.Log($"play.engine play={trace} selected={(UseMpv?"libmpv":"windows")} actual={(mpvSelected?"libmpv":"windows")}");
        sourceAttempt = 0;
        playbackStarted=Now;
        PublishMedia(video);
        retriedStall = false;
        // Size the video surface to the picture so live streams also expose the chosen backdrop.
        stableScreen = feed && video.Album == null;
        videoAspect = stableScreen && video.W > 0 && video.H > 0 ? (double)video.W / video.H : 0;
        duration = video.Duration / Nanoseconds;
        if (Album)
        {
            var album = video.Album!;
            duration = album.Photos.Length * PhotoSeconds;
            Still.Source = preview;
            ShowPhoto(0);
            if (!string.IsNullOrEmpty(album.MusicURL))
                remaining.Enqueue(album.MusicURL);
            resumeAt = album.MusicStart / Nanoseconds;
            OpenNext();
        }
        else
        {
            Still.Source = preview ?? Bitmap(string.IsNullOrEmpty(video.Poster) ? video.Cover : video.Poster);
            if (video.Live is { } live)
                BuildLiveDefinitions(live);
            else
            {
                var main = new List<string> { video.PlayURL };
                main.AddRange(video.PlayBackupURLs);
                foreach (var q in video.Qualities)
                {
                    if (string.IsNullOrWhiteSpace(q.URL)) continue;
                    definitions.Add((q.Name, [q.URL, .. q.BackupURLs]));
                    main.AddRange((string[])[q.URL, .. q.BackupURLs]);
                }

                smartLabel = Resolution.Automatic(video);
                definitions.Insert(0, ("智能", main.ToArray()));
                if (prefetched!=null)
                {
                    int initial=Resolution.Resolve(preference, definitions.Select(d=>d.Name).ToArray());
                    var stream=definitions[initial];
                    definitions[initial]=(stream.Name,[prefetched,..stream.Urls]);
                }
            }
            if (!LiveNow && startPosition > 0 && (duration <= 0 || startPosition < duration))
                position = startPosition;
            SelectResolution(preference);
        }

        ApplyListening();
        ApplyScale();
        ShowChrome();
        RedrawChapters();
        UpdateButtons();
        Progress();
        previousTick = Now;
        pulse.Start();
    }

    public void Stop()
    {
        pictureFlyout?.Hide();
        QuarterTurns = 0;
        Chrome.IsHitTestVisible=true;
        pulse.Stop();
        liveRetryPending=false;
        activeAddress=null;
        if(current!=null) PlaybackDiagnostic("stop");
        CloseMediaControls();
        PrepareNeighbors(null, null);
        CancelGestures();
        CloseMotion();
        ClearPhotos();
        ClearHeat();
        current = null;
        ReleasePlayer();
        definitions.Clear();
        liveVariants=[];
        smartLabel = decodedLabel = decodedRange = null;
        remaining.Clear();
        photo = -1;
        earlyEnds = 0;
        recoveryPoint = 0;
        replayTrack = quality = 0;
        duration = position = watchTime = resumeAt = 0;
        bufferStart = 0;
        paused = ready = failed = recordedLocally = watched = false;
        Spinner.IsActive = false;
        Failure.Visibility = Preview.Visibility = Feedback.Visibility =
            PhotoBadge.Visibility = PhotoBar.Visibility = Listening.Visibility = Visibility.Collapsed;
        Still.Source = CoverArt.ImageSource = Sheet.Source = null;
        ClearBullets();
    }

    private string? smartLabel, decodedLabel, decodedRange;
    private string selectedResolution="智能";

    // 智能 is the default route, not a second rendition. Some HDR posts
    // advertise only that route, or repeat its one tier in the quality list.
    private bool FixedHdr => !LiveNow && !Album && decodedRange != null &&
        (definitions.Count == 1 || definitions.Count == 2 && (smartLabel == null || smartLabel == definitions[1].Name));
    private bool ShowDefinition => !Album && (definitions.Count > 1 || FixedHdr);

    private string ResolutionLabel(string choice, int index, bool toolbar=false)
    {
        // Format only the active stream. Never append HDR to the selection
        // keys: preferences, preloading and fallback all use the original names.
        if (index==quality && !LiveNow && decodedRange is { } range)
        {
            var size=decodedLabel ?? (index==0 ? smartLabel : definitions[index].Name);
            var value=size==null ? range : $"{size} {range}";
            if (FixedHdr || choice is not ("智能" or "最高")) return value;
            return toolbar ? $"{choice}({value})" : $"{choice}（{value}）";
        }
        if (choice is not ("智能" or "最高"))
        {
            // Keep resolution/bitrate keys for selection; the room supplies the display tier.
            if (!LiveNow || index<=0 || index>liveVariants.Length) return choice;
            var tier=liveVariants[index-1].Name.Trim();
            var size=BaseLiveLabel(choice);
            if (tier.Length==0 || tier==size) return choice;
            return size.StartsWith("线路 ") ? tier : $"{tier}({size})";
        }
        var actual = LiveNow && choice=="最高" && index>0 ? definitions[index].Name
            : index==quality ? decodedLabel : null;
        actual ??= index==0 ? smartLabel : definitions[index].Name;
        if (string.IsNullOrEmpty(actual) || actual==choice || actual=="智能" || actual.StartsWith("线路 ")) return choice;
        if (LiveNow) return $"{choice}({BaseLiveLabel(actual)})";
        return toolbar ? $"{choice}({actual})" : $"{choice}（{actual}）";
    }

    private void UpdateResolutionLabel(int width=0,int height=0,string? range=null)
    {
        if (Album || (uint)quality>=definitions.Count) return;
        decodedRange=range;
        decodedLabel=LiveNow ? LiveSize(width,height) : Resolution.FromSize(width,height);
        if (LiveNow && decodedLabel!=null) UpdateLiveSize(decodedLabel);
        if (quality==0 && decodedLabel!=null) smartLabel=decodedLabel;
        var text=ResolutionLabel(selectedResolution,quality,true);
        if (DefinitionText.Text==text) return;
        DefinitionText.Text=text;
        UpdateButtons();
    }

    private void SelectResolution(string preference)
    {
        int index=Resolution.Resolve(preference,definitions.Select(d=>d.Name).ToArray(),LiveNow);
        selectedResolution = preference is "智能" or "最高" ? preference : definitions[index].Name;
        if (index==quality && (player!=null || mpvStarting || mpv!=0) && !failed)
        {
            DefinitionText.Text=ResolutionLabel(selectedResolution,index,true);
            UpdateButtons();
            return;
        }
        SetDefinition(index);
    }

    private void SetDefinition(int index)
    {
        if ((uint)index >= definitions.Count) return;
        earlyEnds=0;
        recoveryPoint=0;
        quality = index;
        if (LiveNow) mpvSelected=UseMpv && MpvBridge.Available;
        failed = false;
        Failure.Visibility = Visibility.Collapsed;
        resumeAt = LiveNow ? 0 : position;
        remaining.Clear();
        // Keep backup addresses for the selected rendition ahead of lower qualities.
        var urls = definitions[index].Urls.AsEnumerable();
        if (LiveNow && index > 0)
            urls = urls.Concat(definitions.Skip(index+1).SelectMany(d=>d.Urls));
        else if (index > 0 && definitions[index].Name is not ("4K" or "2K"))
        {
            var lower = definitions.Skip(index+1).Where(d => d.Name is "1080P" or "720P" or "540P");
            urls = urls.Concat(lower.SelectMany(d => d.Urls));
        }
        foreach (var url in urls.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct())
            remaining.Enqueue(url);
        OpenNext();
    }

    private static BitmapImage? Bitmap(string? value, int width = 0)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        return new BitmapImage { DecodePixelWidth = width, UriSource = uri };
    }

    // Keep only one decoder active. Events queued by the previous source are
    // ignored even when a rapid wheel gesture selects another item mid-open.
    private void ReleasePlayer()
    {
        StopBuffer();
        ReleaseMpv();
        retry?.Cancel();
        retry?.Dispose();
        retry = null;
        direct = null;
        Screen.SizeChanged -= StartAfterLayout;
        if (player is { } old)
        {
            player = null;
            old.MediaOpened -= Opened;
            old.MediaFailed -= Failed;
            old.MediaEnded -= Ended;
            old.PlaybackSession.NaturalVideoSizeChanged -= ScreenSizeChanged;
            // Album music has no surface and can fail independently of a live photo.
            if (Screen.MediaPlayer == old) Screen.SetMediaPlayer(null);
            old.Dispose();
        }
        source?.Dispose();
        source = null;
        liveClient?.Dispose();
        liveClient = null;
        ReleaseAudio();
    }

    private void ReleaseAudio()
    {
        if (audio != null)
        {
            audio.MediaFailed -= AudioFailed;
            audio.Dispose();
            audio = null;
        }
        soundSource?.Dispose();
        soundSource = null;
    }

    private void StartSource(MediaSource media)
    {
        source = media;
        sourceStarted=Now;
        sourceAttempt++;
        firstPlaying=false;
        bufferingSince=0;
        PlaybackDiagnostic("source_open engine=windows");
        player = new MediaPlayer { AutoPlay = false, RealTimePlayback = LiveNow };
        player.CommandManager.IsEnabled = false;
        player.MediaOpened += Opened;
        player.MediaFailed += Failed;
        player.MediaEnded += Ended;
        if (stableScreen) player.PlaybackSession.NaturalVideoSizeChanged += ScreenSizeChanged;
        ApplyVolume();
        if (!Album) Screen.SetMediaPlayer(player);
        player.Source = new MediaPlaybackItem(media);
        // MediaOpened applies the initial seek and track selection before the clock starts.
    }

    private void OpenNext(bool preferHls=false)
    {
        if (LiveNow && activeAddress != null) liveRetryPending=true;
        ReleasePlayer();
        ready = false;
        bufferStart = Now;
        activeAddress = null;
        while (remaining.TryDequeue(out var address))
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                !(uri.Scheme is "https" or "http" || uri.IsFile && current?.Local == true)) continue;
            try
            {
                activeAddress = address;
                PlaybackDiagnostic($"route kind={(uri.IsFile?"file":uri.IsLoopback?"loopback":"remote")}");
                if (!Album && quality>0 && !definitions[quality].Urls.Contains(address))
                {
                    int fallback=definitions.FindIndex(1, d=>d.Urls.Contains(address));
                    if(fallback>0)
                    {
                        quality=fallback;
                        if (selectedResolution!="最高") selectedResolution=definitions[fallback].Name;
                    }
                }
                UpdateResolutionLabel();
                if (earlyEnds==0 && !LiveNow && !Album && current is {Local:false,ReplayAudioURLs.Length:0} && !uri.IsFile)
                {
                    _=OpenBuffered(uri,preferHls);
                    return;
                }
                if (mpvSelected)
                {
                    _=OpenMpv(uri,preferHls);
                    return;
                }
                if (!LiveNow && !Album && uri.Host == "www.douyin.com" &&
                    uri.AbsolutePath.StartsWith("/aweme/", StringComparison.Ordinal))
                {
                    _ = WithReferrer(uri);
                    return;
                }
                if (!uri.IsFile && !uri.IsLoopback && !Album) direct = uri;
                StartSource(MediaSource.CreateFromUri(uri));
                return;
            }
            catch (Exception ex) { PlaybackDiagnostic($"source_error type={DiagnosticsLog.Outcome(ex)}"); ReleasePlayer(); }
        }
        if (earlyEnds>0 && current!=null && !LiveNow && !Album)
        {
            _=RecoverEarlyEnd(current);
            return;
        }
        if (FallbackFromUhd()) return;
        if (Album) return; // A silent photo carousel is still usable.
        failed = true;
        SyncMediaControls();
        Spinner.IsActive = false;
        Still.Source = null;
        FailureText.Text = LiveNow ? "直播已结束或暂无可用线路" : "播放失败，请检查网络或刷新播放地址。";
        Failure.Visibility = Visibility.Visible;
        ShowChrome();
    }

    private void Opened(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (player != sender || current == null) return;
        ready = true;
        var session=sender.PlaybackSession;
        PlaybackDiagnostic($"opened ms={Now-sourceStarted} width={session.NaturalVideoWidth} height={session.NaturalVideoHeight}");
        ResetClockWatch();
        failed = false;
        SyncMediaControls();
        bufferStart = 0;
        Spinner.IsActive = false;
        if (!Album)
        {
            RefreshVideoAspect(sender.PlaybackSession);
            Still.Source = null;
            if (!LiveNow && sender.PlaybackSession.NaturalDuration.TotalSeconds is > 0 and var length)
                duration = length;
            RedrawHeat();
            RedrawChapters();
        }
        if (resumeAt > 0 && sender.PlaybackSession.CanSeek)
            sender.PlaybackSession.Position = TimeSpan.FromSeconds(resumeAt);
        resumeAt = 0;
        ApplyRate();
        ApplyListening();
        if (current.ReplayAudioURLs.Length > 0) OpenReplayTrack();
        if (paused) return;
        // MediaOpened may run before the first layout of the video element.
        // A delayed size event must never start a replaced or paused source.
        if (!Album && !listening && (Screen.ActualWidth <= 0 || Screen.ActualHeight <= 0))
            Screen.SizeChanged += StartAfterLayout;
        else StartVideo(sender);
    });

    // Let Media Foundation schedule the first sample on its own clock.
    // Stepping a paused network source before Play can leave video waiting for a seek.
    private void StartVideo(MediaPlayer sender)
    {
        if (sender == player && ready && !paused) sender.Play();
    }

    private long lastAdvance;
    private double lastMediaTime;
    private bool retriedStall;
    private string? activeAddress;

    private void ResetClockWatch()
    {
        lastAdvance = Now;
        lastMediaTime = position;
    }

    private long playbackTrace, playbackStarted, sourceStarted, bufferingSince;
    private int sourceAttempt;
    private bool firstPlaying;

    private void PlaybackDiagnostic(string reason) =>
        DiagnosticsLog.Log($"play.{reason} play={playbackTrace} attempt={sourceAttempt} position_ms={(long)(position*1000)} quality_index={quality} remaining={remaining.Count} elapsed_ms={Now-playbackStarted}");

    private bool RecoverStall(MediaPlaybackState state)
    {
        if (paused || dragging || !ready || Album || LiveNow || failed || player == null)
        {
            ResetClockWatch();
            return false;
        }
        var session = player.PlaybackSession;
        var time = session.Position.TotalSeconds;
        if (Math.Abs(time - lastMediaTime) >= .05)
        {
            lastMediaTime = time;
            lastAdvance = Now;
            return false;
        }
        if (Now - lastAdvance < (state == MediaPlaybackState.Buffering ? 8000 : 5500)) return false;
        PlaybackDiagnostic($"stalled state={state} idle_ms={Now-lastAdvance}");
        resumeAt = Math.Max(position,time);
        if (!retriedStall && activeAddress != null && remaining.Count == 0)
        {
            retriedStall = true;
            remaining.Enqueue(activeAddress);
        }
        OpenNext();
        return true;
    }

    private void StartAfterLayout(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width <= 0 || args.NewSize.Height <= 0) return;
        Screen.SizeChanged -= StartAfterLayout;
        if (ready && !paused) player?.Play();
    }

    private bool FallbackFromUhd()
    {
        if (LiveNow || Album || quality <= 0 || quality >= definitions.Count ||
            definitions[quality].Name is not ("4K" or "2K")) return false;
        string target = definitions[quality].Name == "4K" ? "2K" : "1080P";
        int next = Resolution.Resolve(target, definitions.Select(d => d.Name).ToArray());
        if (next == 0 && string.IsNullOrEmpty(current?.PlayURL)) return false;
        PlaybackDiagnostic($"quality_fallback target_index={next}");
        if (selectedResolution!="最高") selectedResolution=definitions[next].Name;
        Hint($"当前清晰度播放失败，已切换到{definitions[next].Name}");
        SetDefinition(next);
        return true;
    }

    private void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (player != sender) return;
        PlaybackDiagnostic($"error type={args.Error} hresult={args.ExtendedErrorCode?.HResult:X8}");
        if (!LiveNow && !Album && ready) resumeAt = position;
        if (args.ExtendedErrorCode?.HResult == unchecked((int)0xC00D5212) && FallbackFromUhd()) return;
        if (direct != null) _ = WithReferrer(direct);
        else OpenNext();
    });

    // The www.douyin.com/aweme redirector requires a Referer. Other CDNs
    // can generally play directly, with this path used on failure only.
    private async Task WithReferrer(Uri uri)
    {
        ReleasePlayer();
        ready = false;
        bufferStart = Now;
        retry = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var attempt = retry;
        PlaybackDiagnostic("proxy_retry");
        try
        {
            if (LiveNow)
            {
                liveClient = new Windows.Web.Http.HttpClient();
                liveClient.DefaultRequestHeaders.Referer = new Uri("https://live.douyin.com/");
                var result = await AdaptiveMediaSource.CreateFromUriAsync(uri, liveClient).AsTask(attempt.Token);
                if (retry != attempt) return;
                if (result.Status == AdaptiveMediaSourceCreationStatus.Success)
                {
                    StartSource(MediaSource.CreateFromAdaptiveMediaSource(result.MediaSource));
                    return;
                }
            }
            else
            {
                var proxy = await Api.Call<string>("MediaProxy", new { url = uri.AbsoluteUri }, attempt.Token, playbackTrace);
                if (retry != attempt) return;
                if (Uri.TryCreate(proxy, UriKind.Absolute, out var local) && local.IsLoopback && local.Scheme == "http")
                {
                    StartSource(MediaSource.CreateFromUri(local));
                    return;
                }
            }
        }
        catch (Exception ex) { if (retry != attempt) return; PlaybackDiagnostic($"proxy_error type={DiagnosticsLog.Outcome(ex)}"); }
        OpenNext();
    }

    private void Ended(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (player != sender) return;
        if (Album) RestartMusic();
        else if (LiveNow) OpenNext();
        else EndOfVideo(sender.PlaybackSession.Position.TotalSeconds);
    });

    private int earlyEnds;
    private double recoveryPoint;

    private void EndOfVideo(double sample)
    {
        if (current == null) return;
        // Some engines reset the last sample to zero before notifying us.
        double last = double.IsFinite(sample) ? Math.Max(position, sample) : position;
        double expected = duration > 0 ? duration : current.Duration / Nanoseconds;
        PlaybackDiagnostic($"eof engine={(mpvSelected?"libmpv":"windows")} last_ms={(long)(last*1000)} duration_ms={(long)(expected*1000)} metadata_ms={current.Duration/1000000}");
        double tolerance = Math.Clamp(expected * .03, .35, 1.5);
        if (!current.Local && !current.ID.StartsWith("replay:") && current.ReplayAudioURLs.Length==0 && expected>0 && last+tolerance<expected)
        {
            recoveryPoint=Math.Max(recoveryPoint,last);
            PlaybackDiagnostic($"early_eof recovery={earlyEnds+1}");
            _=RecoverEarlyEnd(current);
            return;
        }
        earlyEnds=0;
        recoveryPoint=0;
        Finish();
    }

    private async Task RecoverEarlyEnd(Video video)
    {
        string? prior=activeAddress;
        string name=definitions[quality].Name;
        static bool Remote(string url) => Uri.TryCreate(url,UriKind.Absolute,out var u)
            && !u.IsLoopback && u.Scheme is "https" or "http";
        var urls=definitions[quality].Urls.Where(Remote).Distinct().ToList();
        if (prior!=null && Remote(prior) && !urls.Contains(prior)) urls.Insert(0,prior);
        int step=++earlyEnds;
        if(step==2)
        {
            ReleasePlayer();
            ready=false;
            Spinner.IsActive=true;
            int generation=bufferGeneration;
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var fresh=await Api.Call<Video>("Video",new {id=video.ID,refresh=true},timeout.Token,playbackTrace);
                if(generation!=bufferGeneration || current!=video)return;
                if(fresh.ID==video.ID)
                {
                    for(int i=1;i<definitions.Count;i++)
                    {
                        var q=fresh.Qualities.FirstOrDefault(item=>item.Name==definitions[i].Name && Remote(item.URL));
                        if(q!=null) definitions[i]=(q.Name,[q.URL,..q.BackupURLs]);
                    }
                    var updated=fresh.Qualities.Where(q=>q.Name==name)
                        .SelectMany(q=>q.BackupURLs.Prepend(q.URL))
                        .Concat(fresh.PlayBackupURLs.Prepend(fresh.PlayURL)).Where(Remote).Distinct().ToList();
                    if(updated.Count>0)
                    {
                        urls=updated;
                        definitions[quality]=(name,updated.ToArray());
                    }
                }
            }
            catch(Exception ex)
            {
                if(generation!=bufferGeneration || current!=video)return;
                PlaybackDiagnostic($"refresh_failed type={DiagnosticsLog.Outcome(ex)}");
            }
        }
        if(step==3)
        {
            int rank=Resolution.Rank(quality==0 ? smartLabel ?? "" : name);
            int lower=definitions.FindIndex(1,d=>Resolution.Rank(d.Name) is >0 and var candidate &&
                candidate<rank && d.Urls.Any(Remote));
            if(lower>0)
            {
                quality=lower;
                selectedResolution=definitions[quality].Name;
                urls=definitions[quality].Urls.Where(Remote).Distinct().ToList();
                PlaybackDiagnostic($"quality_fallback target_index={quality}");
                Hint($"当前线路不可用，已切换至{selectedResolution}");
            }
            else step=++earlyEnds;
        }
        if(urls.Count==0 || step>4 || (step==4 && !mpvSelected))
        {
            PlaybackDiagnostic("recover result=exhausted");
            ReleasePlayer();
            ready=false;
            failed=true;
            Spinner.IsActive=false;
            FailureText.Text="视频加载失败，请重试。";
            Failure.Visibility=Visibility.Visible;
            SyncMediaControls();
            ShowChrome();
            return;
        }
        if(step==4)
        {
            mpvSelected=false;
            PlaybackDiagnostic("fallback from=libmpv to=windows reason=sources_exhausted");
            Hint("已切换至兼容播放模式");
        }
        position=resumeAt=Math.Max(0,recoveryPoint-.25);
        PlaybackDiagnostic($"recover step={step} engine={(mpvSelected?"libmpv":"windows")} bypass_cache=True");
        remaining.Clear();
        foreach(var url in urls.Take(3)) remaining.Enqueue(url);
        OpenNext();
    }

    private void Finish()
    {
        if (AutoNext && !SwipeActive)
        {
            // The last engine sample can still point just before the end.
            position = duration;
            Pause(true);
            Command?.Invoke("next");
        }
        else
        {
            PlaybackDiagnostic("loop");
            Seek(0, Album ? 1 : 0);
            Pause(false);
        }
    }

    private void OpenReplayTrack()
    {
        ReleaseAudio();
        while (current != null && replayTrack < current.ReplayAudioURLs.Length)
        {
            if (!Uri.TryCreate(current.ReplayAudioURLs[replayTrack], UriKind.Absolute, out var uri)
                || uri.Scheme is not ("https" or "http")) { replayTrack++; continue; }
            try
            {
                audio = new MediaPlayer { AutoPlay = false };
                audio.CommandManager.IsEnabled = false;
                audio.MediaFailed += AudioFailed;
                audio.MediaOpened += (sender, _) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (sender != audio) return;
                    SyncAudio(true);
                    ApplyRate();
                    ApplyVolume();
                });
                soundSource = MediaSource.CreateFromUri(uri);
                audio.Source = soundSource;
                return;
            }
            catch (Exception) { ReleaseAudio(); replayTrack++; }
        }
    }

    private void AudioFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (sender != audio) return;
        replayTrack++;
        OpenReplayTrack();
    });

    private void SyncAudio(bool force = false)
    {
        if (audio == null || player == null) return;
        var session = audio.PlaybackSession;
        if (session.PlaybackState is MediaPlaybackState.Opening or MediaPlaybackState.None) return;
        var playing = !paused && player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        if (session.CanSeek && (force || Math.Abs(session.Position.TotalSeconds - position) > .35))
            session.Position = TimeSpan.FromSeconds(position);
        if (!playing && session.PlaybackState == MediaPlaybackState.Playing) audio.Pause();
        if (playing && session.PlaybackState == MediaPlaybackState.Paused) audio.Play();
    }

    private void Tick(object? sender, object e)
    {
        if (current == null) return;
        var now = Now;
        if(!paused && now-previousTick>1000) PlaybackDiagnostic($"ui_gap ms={now-previousTick}");
        var delta = Math.Clamp((now - previousTick) / 1000d, 0, 1);
        previousTick = now;
        ChromeTick(now);
        TickMotion(delta);
        if (failed || paused) return;
        if (retry != null && player == null)
        {
            Spinner.IsActive = now - bufferStart > 300;
            return;
        }

        if (Album)
        {
            var next = position + (horizontalDrag || dragging ? 0 : delta * EffectiveRate);
            // Keep the current slide until its single motion clip finishes.
            position = motionAttempt == null ? next : Math.Min(next, (photo + 1) * PhotoSeconds - .001);
            if (position >= duration) { Finish(); return; }
            ShowPhoto((int)(position / PhotoSeconds), 1);
            if (ready && player != null && current.Album!.MusicEnd > current.Album.MusicStart &&
                player.PlaybackSession.Position.TotalSeconds >= current.Album.MusicEnd / Nanoseconds)
                RestartMusic();
        }
        else if (mpvSelected)
        {
            if (!TickMpv(now)) return;
        }
        else if (player != null)
        {
            var state = player.PlaybackSession.PlaybackState;
            SyncAudio();
            if (ready && state==MediaPlaybackState.Buffering && bufferingSince==0)
            {
                bufferingSince=now;
                PlaybackDiagnostic("buffer_start");
            }
            if (RecoverStall(state)) return;
            if (!ready || state == MediaPlaybackState.Buffering)
            {
                if (bufferStart == 0) bufferStart = now;
                Spinner.IsActive = now - bufferStart > 300;
                if (now - bufferStart > (remaining.Count > 0 ? 12_000 : 24_000))
                {
                    PlaybackDiagnostic($"timeout state={state} ms={now-bufferStart}");
                    if (!LiveNow) resumeAt = position;
                    OpenNext();
                }
                return;
            }
            Spinner.IsActive = false;
            bufferStart = 0;
            if (state != MediaPlaybackState.Playing) return;
            position = player.PlaybackSession.Position.TotalSeconds;
            if (!firstPlaying)
            {
                firstPlaying=true;
                PlaybackDiagnostic($"playing ms={now-sourceStarted}");
            }
            if (bufferingSince!=0)
            {
                PlaybackDiagnostic($"buffer_end ms={now-bufferingSince}");
                bufferingSince=0;
            }
        }
        if(earlyEnds>0 && recoveryPoint>0 && position>recoveryPoint+3)
        {
            PlaybackDiagnostic("recover result=progress");
            recoveryPoint=0;
        }
        if (!dragging) Progress();
        if (!Album && !ready) return;
        // Tick reaches this point only after startup buffering has ended.
        bool opening=watchTime==0;
        bool warming=CanPreload;
        watchTime += delta;
        if (opening && OpeningBuffered) Command?.Invoke("warmComments");
        if (!warming && CanPreload) Command?.Invoke("warmNext");
        if (!recordedLocally && watchTime>=1)
        {
            recordedLocally=true;
            Command?.Invoke("localWatched");
        }
        if (!watched && watchTime >= 2)
        {
            watched = true;
            Command?.Invoke("watched");
        }
    }

    private void RestartMusic()
    {
        if (player == null || current?.Album == null) return;
        player.PlaybackSession.Position = TimeSpan.FromSeconds(current.Album.MusicStart / Nanoseconds);
        if (!paused) player.Play();
    }

    private void Pause(bool pause)
    {
        paused = pause;
        SetMpvPause(pause);
        SyncMediaControls();
        ResetClockWatch();
        FreezeBullets(pause);
        previousTick = Now;
        if (pause) { player?.Pause(); audio?.Pause(); Spinner.IsActive = false; }
        else if (ready) player?.Play();
        SyncMotionPlayback();
        UpdateButtons();
        ShowChrome();
    }

    public void Seek(double seconds) => Seek(seconds, 0);

    private void Seek(double seconds, int photoDirection)
    {
        ResetClockWatch();
        if (LiveNow || current == null || !double.IsFinite(seconds)) return;
        if (!Album) PlaybackDiagnostic($"seek target_ms={(long)(seconds*1000)}");
        recoveryPoint=0;
        position = Math.Clamp(seconds, 0, Math.Max(0, duration - .001));
        if (Album) ShowPhoto((int)(position / PhotoSeconds), photoDirection);
        else if (ready && mpv!=0)
        {
            mpvIgnoreStallUntil=Now+1500;
            MpvBridge.engine_set(mpv,"time-pos",position);
        }
        else if (ready && player?.PlaybackSession.CanSeek == true)
        {
            player.PlaybackSession.Position = TimeSpan.FromSeconds(position);
            SyncAudio(true);
        }
        else resumeAt = position;
        ClearBullets();
        Progress();
    }

    private void ApplyRate()
    {
        SetMotionRate();
        RefreshBulletRate();
        if (!ready || LiveNow) return;
        try
        {
            if (mpv!=0) MpvBridge.engine_set(mpv,"speed",EffectiveRate);
            if (player != null && player.PlaybackSession.PlaybackRate != EffectiveRate)
                player.PlaybackSession.PlaybackRate = EffectiveRate;
            if (audio != null) audio.PlaybackSession.PlaybackRate = EffectiveRate;
        }
        catch (Exception) { Hint("此视频暂不支持该倍速"); }
    }

    // One gain per video preserves dynamics and avoids analysing audio on the playback path.
    internal static double LoudnessGainDb(LoudnessMeta meta)
    {
        const double targetLufs = -14, maxBoostDb = 6;
        if (!meta.Valid || meta.LUFS is not (>= -60 and <= 0)) return 0;
        double correction = targetLufs - meta.LUFS;
        if (correction <= 0) return correction;
        // Only boost with a known peak, leaving 1 dB of headroom for decoding.
        if (meta.Peak is not (> 0 and <= 2)) return 0;
        double headroom = Math.Max(0, -1 - 20 * Math.Log10(meta.Peak));
        return Math.Min(correction, Math.Min(maxBoostDb, headroom));
    }

    private void ApplyVolume()
    {
        double db = LoudnessBalance && current is { Live:null, Album:null } video
            ? LoudnessGainDb(video.Loudness) : 0;
        if (mpv!=0)
        {
            // mpv's volume slider is cubic. Apply dB separately from the user's setting.
            MpvBridge.engine_set(mpv,"volume-gain",db);
            MpvBridge.engine_set(mpv,"volume",muted?0:volume*100);
        }
        if (player != null || audio != null)
        {
            double level = Math.Min(1, volume * Math.Pow(10, db / 20));
            double music = current?.Album?.MusicVolume is > 0 and < 100 and var percent ? percent / 100d : 1d;
            if (player != null) { player.Volume = level * music; player.IsMuted = muted; }
            if (audio != null) { audio.Volume = level; audio.IsMuted = muted; }
        }
        var icon = muted || volume <= 0 ? "\uE74F" : "\uE767";
        Speaker.Glyph = MuteIcon.Glyph = icon;
    }

    private void ApplyListening()
    {
        if (current == null) return;
        if (ready && player?.Source is MediaPlaybackItem item && item.VideoTracks.Count > 0)
        {
            try
            {
                // Keep the decoder's automatically selected track. Re-selecting it
                // while starting playback can force an unnecessary decoder flush.
                int active = item.VideoTracks.SelectedIndex;
                if (listening && active >= 0) item.VideoTracks.SelectedIndex = -1;
                else if (!listening && active < 0) item.VideoTracks.SelectedIndex = 0;
            }
            catch (Exception) { /* Some adaptive media forces a video track. */ }
        }
        Surface.Visibility = Visible(!listening);
        Listening.Visibility = Visible(listening);
        if (listening) CloseMotion();
        else if (Album) StartVisibleMotion();
        if (listening)
        {
            Song.Text = current.Desc;
            Artist.Text = current.Author;
            CoverArt.ImageSource = Bitmap(current.Cover, 256);
        }
        else CoverArt.ImageSource = null;
    }
}
