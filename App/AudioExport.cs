using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;

namespace MyDouyin;

internal static class AudioExport
{
    internal const string Extension=".mp3";

    // Keep the source intact until the MP3 is complete, so pausing extraction
    // never requires downloading the original video again.
    internal static async Task SaveAsync(string source,string destination,IProgress<double> progress,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input=File.OpenRead(source);
        using var from=input.AsRandomAccessStream();
        var original=await MediaEncodingProfile.CreateFromStreamAsync(from).AsTask(ct);
        if (original.Audio is not { } audio) throw new InvalidDataException("此作品没有可提取的音轨。");
        from.Seek(0);

        using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        // An MP3 track in a video container still needs to be demuxed.
        static bool IsMp3(string? subtype) => string.Equals(subtype,MediaEncodingSubtypes.Mp3,StringComparison.OrdinalIgnoreCase);
        if (IsMp3(original.Container?.Subtype) && IsMp3(audio.Subtype))
        {
            await input.CopyToAsync(output,ct);
            return;
        }

        using var to=output.AsRandomAccessStream();
        var encoder=new MediaTranscoder { AlwaysReencode=false };
        var profile=MediaEncodingProfile.CreateMp3(AudioEncodingQuality.High);
        // Preserve MPEG-1 sample rates and avoid an intermediate AAC encode.
        uint rate=audio.SampleRate switch
        {
            32000 or 44100 or 48000 => audio.SampleRate,
            11025 or 22050 or 88200 => 44100,
            _ => 48000
        };
        profile.Audio=audio.ChannelCount==1
            ? AudioEncodingProperties.CreateMp3(rate,1,128000)
            : AudioEncodingProperties.CreateMp3(rate,2,320000);
        var operation=await encoder.PrepareStreamTranscodeAsync(from,to,profile).AsTask(ct);
        if (!operation.CanTranscode)
            throw new InvalidDataException("Windows 无法将此作品的音频转换为 MP3，请检查媒体编码支持。");
        await operation.TranscodeAsync().AsTask(ct,progress);
        if (to.Size==0) throw new InvalidDataException("此作品未生成有效音频。");
    }
}
