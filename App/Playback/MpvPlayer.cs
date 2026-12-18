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
    private bool mpvSelected, mpvStarting, mpvEndHandled;
    private nint mpv;
    private int mpvGeneration;
    private long mpvIgnoreStallUntil;
    private nint PanelPointer => ((WinRT.IWinRTObject)MpvScreen).NativeObject.ThisPtr;
    private static readonly SemaphoreSlim CreationGate=new(1);

    private async Task OpenMpv(Uri uri)
    {
        int generation=mpvGeneration;
        mpvStarting=true;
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
                    if(snapshot.Duration>0) duration=snapshot.Duration;
                    if(snapshot.Width>0 && snapshot.Height>0)
                    {
                        videoAspect=(double)snapshot.Width/snapshot.Height;
                        UpdateResolutionLabel(snapshot.Width,snapshot.Height);
                    }
                    UpdateVideoSurface();
                    Still.Source=null;
                    Spinner.IsActive=false;
                    if(resumeAt>0) MpvBridge.engine_set(mpv,"time-pos",resumeAt);
                    resumeAt=0;
                    ApplyRate();
                    ApplyListening();
                    SyncMediaControls();
                    RedrawHeat();
                    RedrawChapters();
                    SetMpvPause(paused);
                    PlaybackDiagnostic($"first_frame engine=libmpv submit_ms={snapshot.FirstMs} source_ms={Now-sourceStarted} hwdec={Hardware(snapshot)} width={snapshot.Width} height={snapshot.Height}");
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
        PlaybackDiagnostic($"fallback from=libmpv to=windows code={code}");
        mpvSelected=false;
        if(ready) resumeAt=position;
        if(activeAddress!=null)
        {
            var rest=remaining.ToArray();
            remaining.Clear();
            remaining.Enqueue(activeAddress);
            foreach(var url in rest) remaining.Enqueue(url);
        }
        Hint("libmpv 播放异常，本条已切换到 Windows 原生引擎");
        OpenNext();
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
                Finish();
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
