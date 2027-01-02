using Windows.Media.Core;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private int bufferGeneration;
    private string? bufferRoute;
    private double bufferedFraction;
    private sealed record BufferProgress(double Fraction, bool Sequential);
    private long bufferAdvanced;
    private bool sequentialBuffer;
    private bool WaitingForIndex => sequentialBuffer && Now-bufferAdvanced<6000 && bufferedFraction<1;

    private void DrawBuffer()
    {
        // The painted rail spans the full control; only the thumb center is inset.
        BufferTrack.Width=Track.ActualWidth*bufferedFraction;
    }

    private static async Task DropBuffer(string url)
    {
        try { await Api.Call<double>("BufferStatus",new {url,on=true}); }
        catch(Exception) { /* The media process also discards its files on exit. */ }
    }

    private void StopBuffer()
    {
        bufferGeneration++;
        if(bufferRoute is {} route) _=DropBuffer(route);
        bufferRoute=null;
        bufferedFraction=bufferAdvanced=0;
        sequentialBuffer=false;
        BufferTrack.Width=0;
    }

    private async Task MonitorBuffer(string url,int generation)
    {
        try
        {
            while(generation==bufferGeneration)
            {
                var status=await Api.Call<BufferProgress>("BufferProgress",new {url});
                if(generation!=bufferGeneration)return;
                sequentialBuffer=status.Sequential;
                double value=status.Fraction;
                if(value<0)return;
                if(value>bufferedFraction)bufferAdvanced=Now;
                bufferedFraction=Math.Clamp(value,0,1);
                DrawBuffer();
                if(value>=1)return;
                await Task.Delay(500);
            }
        }
        catch(Exception ex){if(generation==bufferGeneration)PlaybackDiagnostic($"cache_progress_error type={ex.GetType().Name}");}
    }

    // An unseekable CDN cannot supply a tail index early. Switch entire
    // representations, never splice bytes from a different mirror into a file.
    private bool TrySeekableBackup()
    {
        string? source=MediaAddress(activeAddress);
        if (source==null || current==null || remaining.Count==0) return false;
        var urls=definitions.Skip(1).FirstOrDefault(d=>d.Urls.Contains(source)).Urls;
        if (urls==null && source==current.PlayURL) urls=current.PlayBackupURLs;
        while (remaining.TryPeek(out var alias) && MediaAddress(alias)==source) remaining.Dequeue();
        if (urls==null || !remaining.TryPeek(out var backup) || !urls.Contains(backup)) return false;
        PlaybackDiagnostic("unseekable action=try_mirror");
        OpenNext();
        return true;
    }

    // If this was the last mirror keep downloading, instead of repeatedly
    // restarting at byte zero. Only reopen a completely buffered local file.
    private async Task WaitForIndex(Uri uri)
    {
        int generation=bufferGeneration;
        PlaybackDiagnostic("unseekable action=wait_for_index");
        ReleaseMpv();
        mpvStarting=true;
        Spinner.IsActive=true;
        long deadline=Now+90000;
        while(generation==bufferGeneration && WaitingForIndex && Now<deadline)
            await Task.Delay(100);
        if(generation!=bufferGeneration)return;
        if(bufferedFraction<1) {FallbackMpv(-105,true); return;}
        PlaybackDiagnostic("unseekable action=play_buffer");
        await OpenMpv(uri,false);
    }

    private async Task OpenBuffered(Uri original,bool preferHls)
    {
        int generation=bufferGeneration;
        var uri=original;
        try
        {
            var route=await Api.Call<string>("BufferVideo",new {url=original.AbsoluteUri, play=playbackTrace},playId:playbackTrace);
            if(generation!=bufferGeneration){_=DropBuffer(route);return;}
            if(Uri.TryCreate(route,UriKind.Absolute,out var local) && local.IsLoopback && local.Scheme=="http")
            {
                bufferRoute=route;
                uri=local;
                _=MonitorBuffer(route,generation);
            }
        }
        catch(Exception ex)
        {
            if(generation!=bufferGeneration)return;
            PlaybackDiagnostic($"cache_unavailable type={ex.GetType().Name}");
        }
        try
        {
            if(mpvSelected) await OpenMpv(uri,preferHls);
            else if(bufferRoute==null && uri.Host=="www.douyin.com") await WithReferrer(uri);
            else
            {
                if(!original.IsLoopback)direct=original;
                StartSource(MediaSource.CreateFromUri(uri));
            }
        }
        catch(Exception ex)
        {
            if(generation!=bufferGeneration)return;
            PlaybackDiagnostic($"cache_open_error type={ex.GetType().Name}");
            OpenNext();
        }
    }
}
