using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;

namespace MyDouyin;

internal sealed class MediaInfo
{
    internal readonly List<(string Group,string Label,string Value)> Rows = [];

    internal void Add(string group,string label,string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) Rows.Add((group,label,value));
    }

    internal static string Dimensions(int w,int h,string? aspect=null)
    {
        if (w<=0 || h<=0) return "";
        int a=w,b=h;
        while (b!=0) (a,b)=(b,a%b);
        aspect ??= Math.Max(w,h)/a>100 ? $"{(double)w/h:0.##}:1" : $"{w/a}:{h/a}";
        return $"{w} × {h}  ({aspect})";
    }

    // SMPTE ST 2084 converts normalized PQ values to absolute luminance.
    static string PqLuminance(double pq)
    {
        var p=Math.Pow(pq,32d/2523);
        var nits=10000*Math.Pow(Math.Max(p-3424d/4096,0)/(2413d/128-2392d/128*p),16384d/2610);
        return $"{nits:0.##} cd/m² ({pq*100:0.##}% PQ)";
    }

    static string? Bitrate(double bps) => bps switch
    {
        >=1_000_000 => $"{bps/1_000_000:0.###} Mbps",
        >0 => $"{bps/1000:0.##} kbps",
        _ => null
    };

    // Read the source track, not the display mode or the renderer's output.
    // Neither a 10-bit pixel format nor BT.2020 primaries alone imply HDR.
    static readonly Guid TransferFunction = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    static readonly Guid Primaries = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    static uint Attribute(VideoEncodingProperties track, Guid key) =>
        track.Properties.TryGetValue(key, out var value) && value is uint n ? n : 0;

    static VideoEncodingProperties? SelectedVideo(MediaPlaybackItem item) =>
        item.VideoTracks.Count == 0 ? null :
            item.VideoTracks[Math.Max(0, item.VideoTracks.SelectedIndex)].GetEncodingProperties();

    internal static string? WindowsRange(MediaPlayer? player)
    {
        if (player?.Source is not MediaPlaybackItem item || SelectedVideo(item) is not { } track)
            return null;
        return Attribute(track, TransferFunction) switch
        {
            15 => Attribute(track, Primaries) == 9 ? "HDR10" : "HDR",
            16 => "HLG",
            5 or 7 or 12 or 13 => "SDR",
            _ => null
        };
    }

    internal void ReadWindows(MediaPlayer? player,MediaPlayer? audio)
    {
        if (player?.Source is not MediaPlaybackItem item) return;
        var session=player.PlaybackSession;
        Add("视频","分辨率",Dimensions((int)session.NaturalVideoWidth,(int)session.NaturalVideoHeight));
        if (SelectedVideo(item) is { } track)
        {
            Add("视频","编解码器",track.Subtype);
            if (track.FrameRate.Denominator>0 && track.FrameRate.Numerator>0)
                Add("视频","帧率",$"{(double)track.FrameRate.Numerator/track.FrameRate.Denominator:0.###} fps");
            Add("视频","比特率",Bitrate(track.Bitrate));
            // Media Foundation attributes on the selected track, if the decoder exposes them.
            Add("视频","色彩矩阵",Attribute(track,new Guid("3e23d450-2c75-4d25-a00e-b91670d12327")) switch
                { 1=>"BT.709", 2=>"BT.601", 4 or 5=>"BT.2020", _=>null });
            Add("视频","原色",Attribute(track,Primaries) switch
                { 2=>"BT.709", 9=>"BT.2020", 11=>"DCI-P3", _=>null });
            Add("视频","传递函数",Attribute(track,TransferFunction) switch
                { 5=>"BT.709", 7=>"sRGB", 12 or 13=>"BT.2020", 15=>"PQ (ST 2084)", 16=>"HLG", _=>null });
        }
        var tracks=(audio?.Source as MediaPlaybackItem ?? item).AudioTracks;
        if (tracks.SelectedIndex>=0)
        {
            var sound=tracks[tracks.SelectedIndex].GetEncodingProperties();
            Add("音频","编解码器",sound.Subtype);
            if (sound.ChannelCount>0) Add("音频","声道",sound.ChannelCount.ToString());
            if (sound.SampleRate>0) Add("音频","采样率",$"{sound.SampleRate} Hz");
            Add("音频","比特率",Bitrate(sound.Bitrate));
        }
        if (tracks.Count>0 || audio!=null)
        {
            var output=audio ?? player;
            Add("音频","输出音量",output.IsMuted ? "静音" : $"{output.Volume*100:0}%");
        }
    }

    [DllImport("DouyinMpv.dll",CallingConvention=CallingConvention.Cdecl)] static extern nint engine_info_client(nint engine);
    [DllImport("libmpv-2.dll",CallingConvention=CallingConvention.Cdecl)] static extern nint mpv_get_property_string(nint handle,string property);
    [DllImport("libmpv-2.dll",CallingConvention=CallingConvention.Cdecl)] static extern void mpv_free(nint data);
    [DllImport("libmpv-2.dll",CallingConvention=CallingConvention.Cdecl)] static extern void mpv_destroy(nint handle);

    static string? Property(nint client, string key)
    {
        var ptr=mpv_get_property_string(client,key);
        if (ptr==0) return null;
        try { return Marshal.PtrToStringUTF8(ptr) is { Length:>0 } s ? s : null; }
        finally { mpv_free(ptr); }
    }

    static Task WithMpvClient(nint engine, Action<nint> read)
    {
        // Acquire on the dispatcher before ReleaseMpv can detach the current source.
        // Never pass the engine pointer to the background reader.
        var client=engine_info_client(engine);
        if (client==0) return Task.CompletedTask;
        return Task.Run(() =>
        {
            try { read(client); }
            finally { mpv_destroy(client); }
        });
    }

    internal Task ReadMpvAsync(nint engine) => WithMpvClient(engine, ReadMpv);

    // Source properties are observed on the normal mpv event queue. A track
    // may announce its transfer function and its primaries on different ticks.
    internal static string? MpvRange(MpvBridge.Snapshot state) => state switch
    {
        { DolbyProfile: >0, Transfer: 2 or 3 } => "Dolby Vision",
        { Transfer: 3 } => "HLG",
        { Transfer: 2, Bt2020: 1 } => "HDR10",
        { Transfer: 2 } => "HDR",
        { Transfer: 1 } => "SDR",
        _ => null
    };

    void ReadMpv(nint client)
    {
        string? Get(string key) => Property(client,key);
        JsonElement Map(string key) => Get(key) is { } json ? JsonSerializer.Deserialize<JsonElement>(json) : default;
        static string? Field(JsonElement map,string name) =>
            map.ValueKind==JsonValueKind.Object && map.TryGetProperty(name,out var field) ? field.ToString() : null;
        static double Number(string? s) => double.TryParse(s,CultureInfo.InvariantCulture,out var n) && double.IsFinite(n) ? n : 0;
        static string? Codec(JsonElement track,string? name)
        {
            name ??= Field(track,"codec-desc") ?? Field(track,"codec");
            return Field(track,"codec-profile") is { } profile ? $"{name} [{profile}]" : name;
        }

        Add("播放","封装格式",Get("file-format"));
        if (Get("demuxer-cache-duration") is { } cache) Add("播放","已缓冲",$"{Number(cache):0.##} 秒");
        if (Get("avsync") is { } sync) Add("播放","音画偏差",$"{Number(sync)*1000:0.#} ms");
        var video=Map("current-tracks/video");
        var parameters=Map("video-params");
        string? V(string key) => Field(parameters,key);
        Add("视频","编解码器",Codec(video,Get("video-codec")));
        Add("视频","硬件解码",Get("hwdec-current") switch { "no"=>"未启用", var hw=>hw });
        var fps=Number(Get("container-fps") ?? Get("estimated-vf-fps"));
        if (fps>0) Add("视频","帧率",$"{fps:0.###} fps");
        Add("视频","分辨率",Dimensions((int)Number(V("w")),(int)Number(V("h")),V("aspect-name")));
        Add("视频","像素格式",V("hw-pixelformat") ?? V("pixelformat"));
        Add("视频","色阶",V("colorlevels"));
        Add("视频","色度位置",V("chroma-location"));
        Add("视频","色彩矩阵",V("colormatrix"));
        Add("视频","原色",V("primaries"));
        Add("视频","传递函数",V("gamma"));
        if (Field(video,"dolby-vision-profile") is { } profile)
        {
            var level=Field(video,"dolby-vision-level");
            Add("视频","Dolby Vision",level==null ? $"Profile {profile}" : $"Profile {profile} · Level {level}");
        }
        Add("视频","比特率",Bitrate(Number(Get("video-bitrate") ?? Field(video,"demux-bitrate"))));
        Add("视频","丢帧数",Get("frame-drop-count"));
        Add("视频","解码丢帧",Get("decoder-frame-drop-count"));
        Add("视频","滤镜",Get("vf") ?? "无");
        if (Number(V("max-luma"))>0)
        {
            var min=V("min-luma") is { } low ? $"{Number(low):0.#####} / " : "";
            Add("HDR10 元数据","母版显示亮度",$"{min}{Number(V("max-luma")):0.##} cd/m²");
        }
        if (Number(V("max-cll")) is >0 and var cll) Add("HDR10 元数据","MaxCLL",$"{cll:0.##} cd/m²");
        if (Number(V("max-fall")) is >0 and var fall) Add("HDR10 元数据","MaxFALL",$"{fall:0.##} cd/m²");
        if (V("scene-max-r") is { } red && V("scene-max-g") is { } green && V("scene-max-b") is { } blue)
        {
            Add("HDR10+ 元数据","MaxRGB",$"{Number(red):0.#} / {Number(green):0.#} / {Number(blue):0.#} cd/m²");
        }
        if (V("scene-avg") is { } avg) Add("HDR10+ 元数据","平均亮度",$"{Number(avg):0.#} cd/m²");
        if (V("max-pq-y") is { } maxPq) Add("PQ(Y)","最大值",PqLuminance(Number(maxPq)));
        if (V("avg-pq-y") is { } avgPq) Add("PQ(Y)","平均值",PqLuminance(Number(avgPq)));

        var audio=Map("current-tracks/audio");
        if (audio.ValueKind!=JsonValueKind.Object) return;
        var input=Map("audio-params");
        var output=Map("audio-out-params");
        string? PathOf(string key,string unit="")
        {
            var from=Field(input,key);
            var to=Field(output,key);
            if (from==null && to==null) return null;
            return (from!=null && to!=null && from!=to ? $"{from} → {to}" : from ?? to)+unit;
        }
        Add("音频","编解码器",Codec(audio,Get("audio-codec")));
        Add("音频","音频输出",Get("current-ao"));
        Add("音频","设备",Get("audio-device") switch { "auto"=>"系统默认设备", var device=>device });
        if (Get("volume") is { } vol) Add("音频","输出音量",Get("mute")=="yes" ? "静音" : $"{Number(vol):0.#}%");
        Add("音频","声道",PathOf("channel-count"));
        Add("音频","声道布局",PathOf("channels"));
        Add("音频","格式",PathOf("format"));
        Add("音频","采样率",PathOf("samplerate"," Hz"));
        Add("音频","比特率",Bitrate(Number(Get("audio-bitrate") ?? Field(audio,"demux-bitrate"))));
    }
}
