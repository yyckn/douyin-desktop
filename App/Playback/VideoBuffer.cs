using Windows.Media.Core;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private int bufferGeneration;
    private string? bufferRoute;
    private double bufferedFraction;

    private void DrawBuffer()
    {
        var width=Math.Max(0,Track.ActualWidth-2*thumbInset);
        BufferTrack.Margin=new(thumbInset,0,0,0);
        BufferTrack.Width=width*bufferedFraction;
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
        bufferedFraction=0;
        BufferTrack.Width=0;
    }

    private async Task MonitorBuffer(string url,int generation)
    {
        try
        {
            while(generation==bufferGeneration)
            {
                double value=await Api.Call<double>("BufferStatus",new {url});
                if(generation!=bufferGeneration || value<0)return;
                bufferedFraction=Math.Clamp(value,0,1);
                DrawBuffer();
                if(value>=1)return;
                await Task.Delay(500);
            }
        }
        catch(Exception ex){if(generation==bufferGeneration)PlaybackDiagnostic($"cache_progress_error type={ex.GetType().Name}");}
    }

    private async Task OpenBuffered(Uri original,bool preferHls)
    {
        int generation=bufferGeneration;
        var uri=original;
        try
        {
            var route=await Api.Call<string>("BufferVideo",new {url=original.AbsoluteUri},playId:playbackTrace);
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
