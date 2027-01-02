using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

namespace MyDouyin;

// One native handle per source. The dispatcher owns the handle after creation.
// Only initialization and final destruction run on the thread pool.
internal static class MpvBridge
{
    const string Library="DouyinMpv.dll";
    internal static bool Available => File.Exists(Path.Combine(AppContext.BaseDirectory,Library)) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory,"libmpv-2.dll"));

    [StructLayout(LayoutKind.Sequential)]
    internal struct Snapshot
    {
        internal double Position, Duration, Cache, AvSync;
        internal int Width, Height, Loaded, Buffering, Ended, Error, Frames, Hardware;
        internal long FirstMs, LastFrameMs;
    }

    [DllImport(Library)] internal static extern int engine_create(int w,int h,out nint handle);
    [DllImport(Library)] internal static extern int engine_attach(nint handle,nint panel);
    [DllImport(Library)] internal static extern int engine_load(nint handle,[MarshalAs(UnmanagedType.LPUTF8Str)] string url);
    [DllImport(Library)] internal static extern void engine_set(nint handle,string name,double value);
    [DllImport(Library)] internal static extern void engine_pause(nint handle,int paused);
    [DllImport(Library)] internal static extern void engine_poll(nint handle,out Snapshot state);
    [DllImport(Library)] internal static extern void engine_destroy(nint handle);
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
            int target=definitions[quality].Name switch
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
            int attach=MpvBridge.engine_attach(handle,PanelPointer);
            if(attach<0) { FallbackMpv(attach); return; }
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
            int load=MpvBridge.engine_load(mpv,uri.IsFile?uri.LocalPath:uri.AbsoluteUri);
            if(load<0) { FallbackMpv(load); return; }
            // Start audio only once a video frame has been submitted to DXGI.
            while (generation==mpvGeneration && !ready)
            {
                MpvBridge.engine_poll(mpv,out var snapshot);
                if(snapshot.Error!=0 || Now-sourceStarted>8000)
                {
                    FallbackMpv(snapshot.Error!=0?snapshot.Error:-105);
                    return;
                }
                if(snapshot.Loaded!=0 && snapshot.Frames>0)
                {
                    mpvStarting=false;
                    ready=true;
                    if(!LiveNow && snapshot.Duration>0) duration=snapshot.Duration;
                    UpdateMpvSize(snapshot);
                    Still.Source=null;
                    Spinner.IsActive=false;
                    if(!LiveNow && resumeAt>0) MpvBridge.engine_set(mpv,"time-pos",resumeAt);
                    resumeAt=0;
                    ApplyRate();
                    ApplyListening();
                    SyncMediaControls();
                    RedrawHeat();
                    RedrawChapters();
                    SetMpvPause(paused);
                    PlaybackDiagnostic($"first_frame engine=libmpv submit_ms={snapshot.FirstMs} source_ms={Now-sourceStarted} hwdec={Hardware(snapshot)} width={snapshot.Width} height={snapshot.Height}");
                    if (!LiveNow) _=ReadMpvRange(generation);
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
    private async Task ReadMpvRange(int generation)
    {
        // Probe once after first frame, not on the playback timer. The previous
        // clip's metadata can arrive after a swipe or a change of rendition.
        try
        {
            var range=await MediaInfo.MpvRangeAsync(mpv);
            if (generation==mpvGeneration && ready && range!=null)
                UpdateResolutionLabel(mpvSize.Width,mpvSize.Height,range);
        }
        catch (Exception ex)
        {
            if (generation==mpvGeneration) PlaybackDiagnostic($"range_unavailable type={DiagnosticsLog.Outcome(ex)}");
        }
    }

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
        MpvBridge.engine_pause(mpv,pause?1:0);
    }

    private void ReleaseMpv()
    {
        mpvGeneration++;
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

    private void FallbackMpv(int code)
    {
        // Source failures are not decoder failures. Keep mpv while trying
        // a direct stream, alternate CDNs, fresh addresses and lower quality.
        if (current is { Local:false, ReplayAudioURLs.Length:0 } video && !Album && !LiveNow &&
            !video.ID.StartsWith("replay:") && (code is -13 or -17 || code==-106 && bufferingSince!=0))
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
        if (LiveNow) UpdateMpvSize(state);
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
        Spinner.IsActive=bufferingSince!=0 && now-bufferingSince>300;
        if(!dragging && now>mpvIgnoreStallUntil && now-state.LastFrameMs>4000 && now-previousMpvTick<1000)
        {
            PlaybackDiagnostic($"frame_stall idle_ms={now-state.LastFrameMs} frames={state.Frames} cache_ms={(long)(state.Cache*1000)} avsync_ms={(long)(state.AvSync*1000)}");
            FallbackMpv(-106);
            return false;
        }
        previousMpvTick=now;
        if(!dragging && double.IsFinite(state.Position)) position=Math.Max(0,state.Position);
        if(!firstPlaying)
        {
            firstPlaying=true;
            PlaybackDiagnostic($"playing engine=libmpv ms={now-sourceStarted} hwdec={Hardware(state)}");
        }
        return state.Buffering==0;
    }
    private long previousMpvTick;
}
