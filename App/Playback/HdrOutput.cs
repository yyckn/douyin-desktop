using System.Runtime.InteropServices;

namespace MyDouyin;

internal static partial class MpvBridge
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayInfo
    {
        internal int Hdr, Bits;
        internal float MaxNits, FullFrameNits, MinNits;

        // Some drivers advertise HDR without usable mastering limits.
        internal readonly int Target => Hdr==0 ? 0
            : MaxNits is >=100 and <=10000 ? (int)Math.Round(MaxNits) : 1000;
    }

    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern int engine_display(nint hwnd, out DisplayInfo display);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int engine_output(nint engine, int peakNits);

    internal static DisplayInfo? Display(nint hwnd)
    {
        try { return engine_display(hwnd,out var info)>=0 ? info : null; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return null; }
    }
}

public sealed partial class PlayerView
{
    internal static int OutputTarget(HdrPolicy mode, MpvBridge.DisplayInfo? display, MpvBridge.Snapshot s) =>
        mode!=HdrPolicy.ToneMap && s.Renderer!=MpvBridge.HdrRenderer.None && s.Transfer is 2 or 3 && s.OutputError==0
            ? display?.Target ?? 0 : 0;

    private MpvBridge.DisplayInfo? display;
    private long displayCheck, outputPending;
    private int outputPeak, colorError;
    private string? sourceRange;

    // Refresh the current monitor only on HDR tracks. A new DXGI
    // factory observes HDR toggles and crossings even when playback is paused.
    private async Task ProbeDisplay(int generation)
    {
        displayCheck=long.MaxValue;
        var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(App.Main);
        var info=await Task.Run(()=>MpvBridge.Display(hwnd));
        if (generation!=mpvGeneration) return;
        display=info;
        displayCheck=Now+2000;
    }

    private void ResetColor()
    {
        display=null;
        outputPeak=colorError=0;
        outputPending=displayCheck=0;
        sourceRange=null;
    }

    // Called on the XAML dispatcher after polling. Only attach a replacement
    // surface after mpv has acknowledged both options and submitted a frame.
    private bool UpdateMpvColor(MpvBridge.Snapshot s)
    {
        if (MediaInfo.MpvRange(s) is { } range && range!=sourceRange)
        {
            sourceRange=range;
            if (!LiveNow) UpdateResolutionLabel(mpvSize.Width,mpvSize.Height,range);
            PlaybackDiagnostic($"color source={range.Replace(' ','_')} transfer={s.Transfer} bt2020={s.Bt2020} dv={s.DolbyProfile} gpu_next={(s.Renderer==MpvBridge.HdrRenderer.GpuNext?1:0)} renderer={s.Renderer} monitor_hdr={display?.Hdr} peak={display?.MaxNits:0}");
        }
        if (s.Transfer is 2 or 3 && Now>=displayCheck) _=ProbeDisplay(mpvGeneration);
        if (s.OutputError!=0 && colorError!=s.OutputError)
        {
            colorError=s.OutputError;
            PlaybackDiagnostic($"color_error hresult={s.OutputError:X8}");
        }
        if (s.OutputPeak<0)
        {
            // A slow initial download is not a failed color transition.
            // Until there is a frame, OpenMpv owns the network timeout.
            if (s.Frames==0) { outputPending=0; return false; }
            if (outputPending==0) outputPending=Now;
            if (Now-outputPending>3000) FallbackMpv(-108);
            return false;
        }
        int target=OutputTarget(HdrPlayback,display,s);
        if (target!=s.OutputPeak && (target==0 || colorError==0))
        {
            int hr=MpvBridge.engine_output(mpv,target);
            if (hr>=0) { outputPending=Now; return false; }
            colorError=hr;
            PlaybackDiagnostic($"output_unsupported hresult={hr:X8}");
            if (target==0) { FallbackMpv(hr); return false; }
        }
        if (s.Frames==0) return false;
        if (!ready || outputPeak!=s.OutputPeak)
        {
            int hr=MpvBridge.engine_attach(mpv,PanelPointer);
            if (hr<0) { FallbackMpv(hr); return false; }
            outputPeak=s.OutputPeak;
            long elapsed=outputPending!=0 ? Now-outputPending : 0;
            PlaybackDiagnostic($"output mode={(outputPeak>0?"scRGB_FP16":"SDR_BGRA8")} target_nits={outputPeak} switch_ms={elapsed}");
            mpvIgnoreStallUntil=Now+1500;
        }
        outputPending=0;
        return true;
    }

    private void AddColorInfo(MediaInfo info)
    {
        if (Album) return;
        string? source=mpvSelected ? sourceRange : decodedRange;
        info.Add("播放","片源动态范围",source ?? decodedRange);
        info.Add("播放","视频输出",!mpvSelected ? "由 Windows 原生引擎管理"
            : outputPending!=0 ? "正在切换颜色空间"
            : outputPeak>0 ? "HDR · scRGB（FP16）"
            : source is not (null or "SDR") ? "SDR · 已进行色调映射" : "SDR · BGRA8");
        if (outputPeak>0) info.Add("播放","HDR 映射目标",$"{outputPeak} 尼特");
        if (display is not { } screen) return;
        info.Add("显示器","Windows HDR",screen.Hdr!=0?"已开启":"未开启");
        if (screen.Bits>0) info.Add("显示器","输出位深",$"{screen.Bits} 位");
        if (screen.Hdr!=0 && screen.MaxNits>0)
            info.Add("显示器","系统报告峰值亮度",$"{screen.MaxNits:0.##} 尼特");
    }
}
