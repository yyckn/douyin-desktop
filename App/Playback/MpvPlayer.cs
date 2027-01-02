using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

namespace MyDouyin;

// One native handle per source. The dispatcher owns the handle after creation.
// Only initialization and final destruction run on the thread pool.
internal static partial class MpvBridge
{
    // mpv and the MSVC bridge both export C functions; x86 requires explicit cdecl.
    const string Library="DouyinMpv.dll";
    internal static bool Available => File.Exists(Path.Combine(AppContext.BaseDirectory,Library)) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory,"libmpv-2.dll"));

    internal enum HdrRenderer { None, GpuNext, GpuScaled }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Snapshot
    {
        internal double Position, Duration, Cache, AvSync;
        internal int Width, Height, Loaded, Buffering, Ended, Error, Frames, Hardware;
        internal long FirstMs, LastFrameMs;
        internal int Transfer, Bt2020, DolbyProfile, Seeking, CacheKnown;
        internal int OutputPeak, OutputError;
        internal HdrRenderer Renderer;
    }

    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int engine_create(int w,int h,out nint handle);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int engine_attach(nint handle,nint panel);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int engine_load_at(nint handle,[MarshalAs(UnmanagedType.LPUTF8Str)] string url,long startMs);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void engine_set(nint handle,string name,double value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void engine_pause(nint handle,int paused);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl,EntryPoint="engine_poll_v2")] internal static extern void engine_poll(nint handle,out Snapshot state);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void engine_destroy(nint handle);
}

public sealed partial class PlayerView
{
    internal bool UseMpv { get; set; }
    private bool mpvSelected, mpvStarting, mpvEndHandled, mpvLiveFlv;
    private nint mpv;
    private int mpvGeneration;
    private (int Width,int Height) mpvSize;
    private long mpvIgnoreStallUntil;
    private nint PanelPointer => ((WinRT.IWinRTObject)MpvScreen).NativeObject.ThisPtr;
    private static readonly SemaphoreSlim CreationGate=new(1);

    private async Task OpenMpv(Uri uri, bool preferHls)
    {
        int generation=mpvGeneration;
        mpvStarting=true;
        mpvSize=default;
        var monitor=ProbeDisplay(generation);
        mpvLiveFlv=false;
        mpvEndHandled=false;
        sourceStarted=Now;
        sourceAttempt++;
        firstPlaying=false;
        bufferingSince=0;
        PlaybackDiagnostic("source_open engine=libmpv");
        nint handle=0;
        try
        {
            int w=current!.W, h=current.H;
            var variant=LiveNow ? liveVariants.FirstOrDefault(s=>s.URL==activeAddress || s.BackupURL==activeAddress) : null;
            if (variant is { Width:>0, Height:>0 }) (w,h)=(variant.Width,variant.Height);
            if(w<1 || h<1) {w=1920;h=1080;}
            var tier=quality==0 && !LiveNow ? smartLabel : definitions[quality].Name;
            int target=tier switch
            {
                "4K"=>2160,"2K"=>1440,"1080P"=>1080,"720P"=>720,"540P"=>540,_=>Math.Min(w,h)
            };
            double scale=Math.Min((double)target/Math.Min(w,h),3840d/Math.Max(w,h));
            w=Math.Max(1,(int)Math.Round(w*scale));
            h=Math.Max(1,(int)Math.Round(h*scale));
            await CreationGate.WaitAsync();
            try
            {
                if(generation!=mpvGeneration) return;
                int rc=await Task.Run(()=>MpvBridge.engine_create(w,h,out handle));
                if(generation!=mpvGeneration) return;
                if(rc!=0) { FallbackMpv(rc); return; }
            }
            finally { CreationGate.Release(); }
            Screen.Visibility=Visibility.Collapsed;
            // SwapChainPanel maps a buffer pixel to one local XAML unit. Keep
            // that mapping fixed and scale the whole visual into the viewport.
            MpvScreen.Width=w;
            MpvScreen.Height=h;
            if(videoAspect<=0) videoAspect=(double)w/h;
            MpvScreen.Visibility=Visibility.Visible;
            UpdateVideoSurface();
            // Prime only a known HDR rendition. The decoder still decides
            // the final output, before the surface becomes visible.
            if (decodedRange!=null && HdrPlayback!=HdrPolicy.ToneMap)
            {
                await monitor;
                if (generation!=mpvGeneration) return;
                if (display?.Target is >0 and var peak) MpvBridge.engine_output(handle,peak);
            }
            mpv=handle;
            handle=0;
            ApplyVolume();
            // Keep activeAddress as HLS so both engines have a compatible fallback.
            if (!preferHls && variant!=null &&
                Uri.TryCreate(variant.URL==activeAddress ? variant.FLV : variant.BackupFLV,UriKind.Absolute,out var flv)
                && flv.Scheme=="https")
            {
                uri=flv;
                mpvLiveFlv=true;
            }
            if (LiveNow) PlaybackDiagnostic($"live_transport engine=libmpv format={(mpvLiveFlv?"flv":"hls")}");
            double initialResume=resumeAt;
            long startMs=!LiveNow && double.IsFinite(initialResume) && initialResume>0 ? (long)(initialResume*1000) : 0;
            int load=MpvBridge.engine_load_at(mpv,uri.IsFile?uri.LocalPath:uri.AbsoluteUri,startMs);
            if(load<0) { FallbackMpv(load); return; }
            // Start audio only once a video frame has been submitted to DXGI.
            while (generation==mpvGeneration && !ready)
            {
                MpvBridge.engine_poll(mpv,out var snapshot);
                bool waiting=bufferRoute!=null && snapshot.Frames==0 &&
                    (snapshot.Loaded==0 || snapshot.CacheKnown!=0 && snapshot.Cache<.15);
                if (waiting && WaitingForIndex && Now-sourceStarted>500)
                {
                    if (TrySeekableBackup()) return;
                    if (snapshot.Error!=0 || Now-sourceStarted>=4000)
                    {
                        await WaitForIndex(uri);
                        return;
                    }
                }
                if (snapshot.Ended!=0 && snapshot.Frames==0 && snapshot.Error==0)
                {
                    FallbackMpv(-17);
                    return;
                }
                if(snapshot.Error!=0 || Now-sourceStarted>(waiting ? 4500 : 8000))
                {
                    FallbackMpv(snapshot.Error!=0?snapshot.Error:-105,waiting);
                    return;
                }
                if (snapshot.Loaded!=0 && (snapshot.Frames>0 || snapshot.Transfer is 2 or 3))
                {
                    UpdateMpvSize(snapshot);
                    if (!UpdateMpvColor(snapshot)) { await Task.Delay(12); continue; }
                    mpvStarting=false;
                    ready=true;
                    if(!LiveNow && snapshot.Duration>0) duration=snapshot.Duration;
                    Still.Source=null;
                    Spinner.IsActive=false;
                    // Only a seek explicitly made while opening needs a
                    // second command. A swipe resume already used start=.
                    if (!LiveNow && resumeAt!=initialResume)
                        MpvBridge.engine_set(mpv,"time-pos",resumeAt);
                    resumeAt=0;
                    ApplyRate();
                    ApplyListening();
                    SyncMediaControls();
                    RedrawHeat();
                    RedrawChapters();
                    SetMpvPause(paused);
                    PlaybackDiagnostic($"first_frame engine=libmpv submit_ms={snapshot.FirstMs} source_ms={Now-sourceStarted} hwdec={Hardware(snapshot)} width={snapshot.Width} height={snapshot.Height} start_ms={startMs} output_nits={outputPeak}");
                    return;
                }
                await Task.Delay(16);
            }
        }
        catch(Exception ex)
        {
            if(generation==mpvGeneration) FallbackMpv(ex.HResult);
        }
        finally
        {
            if(handle!=0) _=Task.Run(()=>MpvBridge.engine_destroy(handle));
        }
    }

    private static string Hardware(MpvBridge.Snapshot s) => s.Hardware switch {1=>"d3d11va",2=>"other",_=>"software"};
    private void UpdateMpvSize(MpvBridge.Snapshot state)
    {
        if (state.Width<=0 || state.Height<=0 || mpvSize==(state.Width,state.Height)) return;
        mpvSize=(state.Width,state.Height);
        videoAspect=(double)state.Width/state.Height;
        UpdateResolutionLabel(state.Width,state.Height);
        UpdateVideoSurface();
    }

    private void SetMpvPause(bool pause)
    {
        if(mpv==0 || !ready) return;
        mpvIgnoreStallUntil=Now+1500;
        previousMpvTick=mpvClockAdvanced=Now;
        MpvBridge.engine_pause(mpv,pause?1:0);
    }

    private void ReleaseMpv()
    {
        mpvGeneration++;
        ResetColor();
        mpvStarting=false;
        var old=mpv;
        mpv=0;
        if(old!=0)
        {
            MpvBridge.engine_pause(old,1);
            MpvBridge.engine_attach(0,PanelPointer);
            _=Task.Run(()=>MpvBridge.engine_destroy(old));
        }
        MpvScreen.Visibility=Visibility.Collapsed;
        Screen.Visibility=Visibility.Visible;
    }

    private void FallbackMpv(int code, bool starved=false)
    {
        // Source failures are not decoder failures. Keep mpv while trying
        // a direct stream, alternate CDNs, fresh addresses and lower quality.
        if (current is { Local:false, ReplayAudioURLs.Length:0 } video && !Album && !LiveNow &&
            !video.ID.StartsWith("replay:") && (code is -13 or -17 || starved && code is (-105 or -106)))
        {
            PlaybackDiagnostic($"source_failed engine=libmpv code={code} stage={earlyEnds}");
            recoveryPoint=Math.Max(recoveryPoint,position);
            if(earlyEnds>0 && remaining.Count>0)
            {
                resumeAt=Math.Max(0,recoveryPoint-.25);
                OpenNext();
            }
            else _=RecoverEarlyEnd(video);
            return;
        }
        bool retryHls=LiveNow && mpvLiveFlv;
        PlaybackDiagnostic($"fallback from=libmpv to={(retryHls?"libmpv_hls":"windows")} code={code}");
        mpvSelected=retryHls;
        if(ready && !LiveNow) resumeAt=position;
        if(activeAddress!=null)
        {
            var rest=remaining.ToArray();
            remaining.Clear();
            remaining.Enqueue(activeAddress);
            foreach(var url in rest) remaining.Enqueue(url);
        }
        if (!retryHls) Hint("已切换至兼容播放模式");
        OpenNext(preferHls:retryHls);
    }

    private bool TickMpv(long now)
    {
        if(mpvStarting) { Spinner.IsActive=now-sourceStarted>300; return false; }
        if(mpv==0 || !ready) return false;
        MpvBridge.engine_poll(mpv,out var state);
        if(state.Error!=0) { FallbackMpv(state.Error); return false; }
        if (LiveNow) UpdateMpvSize(state);
        if (!UpdateMpvColor(state) || paused) return false;
        if(state.Ended!=0)
        {
            if(!mpvEndHandled)
            {
                mpvEndHandled=true;
                if (LiveNow) FallbackMpv(-107);
                else EndOfVideo(state.Position);
            }
            return false;
        }
        mpvEndHandled=false;
        if(state.Buffering!=0 && bufferingSince==0)
        {
            bufferingSince=now;
            PlaybackDiagnostic("buffer_start engine=libmpv");
        }
        if(state.Buffering==0 && bufferingSince!=0)
        {
            PlaybackDiagnostic($"buffer_end engine=libmpv ms={now-bufferingSince}");
            bufferingSince=0;
        }
        long idle=now-state.LastFrameMs;
        bool advancing=double.IsFinite(state.Position) && state.Position>position+.015;
        if (advancing) mpvClockAdvanced=now;
        bool waitingForData=Starved(state,now-mpvClockAdvanced,firstPlaying);
        bool early=(!firstPlaying || state.Frames<=2) && waitingForData && bufferRoute!=null;
        bool stalled=!dragging && now>mpvIgnoreStallUntil && now-previousMpvTick<1000;
        previousMpvTick=now;
        Spinner.IsActive=(bufferingSince!=0 && now-bufferingSince>300) || (stalled && idle>1200);
        if(stalled && idle>(early ? 1800 : 4000))
        {
            PlaybackDiagnostic($"frame_stall idle_ms={idle} frames={state.Frames} cache_ms={(state.CacheKnown!=0?(long)(state.Cache*1000):-1)} avsync_ms={(long)(state.AvSync*1000)} seeking={state.Seeking} starved={waitingForData} proxy={bufferRoute!=null}");
            FallbackMpv(-106,waitingForData);
            return false;
        }
        if(!dragging && state.Seeking==0 && double.IsFinite(state.Position)) position=Math.Max(0,state.Position);
        if(!firstPlaying)
        {
            // A paused first frame alone is not evidence of playback. Do
            // not start history counting or preloading while still stalled.
            if (!advancing && state.Frames<=2 || state.Seeking!=0 || state.Buffering!=0) return false;
            firstPlaying=true;
            PlaybackDiagnostic($"playing engine=libmpv ms={now-sourceStarted} hwdec={Hardware(state)}");
        }
        return state.Buffering==0 && state.Seeking==0 && (idle<1000 || advancing);
    }

    internal static bool Starved(MpvBridge.Snapshot s,long clockIdle,bool playing) =>
        s.Buffering!=0 || s.Seeking!=0 ||
        (clockIdle>900 && (s.CacheKnown!=0 ? s.Cache<.15 : !playing && s.Frames<=2));

    private long previousMpvTick,mpvClockAdvanced;
}
