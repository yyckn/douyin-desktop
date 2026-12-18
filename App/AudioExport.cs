using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;

namespace MyDouyin;

internal static class AudioExport
{
    // Keep the source intact until the M4A is complete, so pausing extraction
    // never requires downloading the original video again.
    internal static async Task SaveAsync(string source,string destination,IProgress<double> progress,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input=File.OpenRead(source);
        using var from=input.AsRandomAccessStream();
        var original=await MediaEncodingProfile.CreateFromStreamAsync(from).AsTask(ct);
        if (original.Audio==null) throw new InvalidDataException("此作品没有可提取的音轨。");
        from.Seek(0);

        using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        using var to=output.AsRandomAccessStream();
        var encoder=new MediaTranscoder { AlwaysReencode=false };
        var profile=MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High);
        var operation=await encoder.PrepareStreamTranscodeAsync(from,to,profile).AsTask(ct);
        if (!operation.CanTranscode)
            throw new InvalidDataException("Windows 无法提取此作品的音频，请检查媒体编码支持。");
        await operation.TranscodeAsync().AsTask(ct,progress);
        if (to.Size==0) throw new InvalidDataException("此作品未生成有效音频。");
    }
}
