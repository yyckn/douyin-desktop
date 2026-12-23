namespace MyDouyin;

// Keep compressed images in one temporary file. Only the sliding viewport is decoded.
internal sealed class AlbumBuffer : IDisposable
{
    private static readonly HttpClient Client=new(new SocketsHttpHandler
    {
        UseCookies=false, MaxConnectionsPerServer=6
    }) { Timeout=TimeSpan.FromSeconds(10), MaxResponseContentBufferSize=24*1024*1024 };

    private readonly Photo[] photos;
    private readonly CancellationTokenSource lifetime=new();
    private readonly FileStream file;
    private readonly TaskCompletionSource<(long Offset,int Size)>[] entries;
    private readonly bool[] started;
    private readonly HttpClient http;
    private long end;
    private int focus,step=1;

    internal AlbumBuffer(Photo[] photos,HttpClient? client=null)
    {
        this.photos=photos;
        http=client??Client;
        entries=new TaskCompletionSource<(long,int)>[photos.Length];
        started=new bool[photos.Length];
        for(int i=0;i<entries.Length;i++)entries[i]=new(TaskCreationOptions.RunContinuationsAsynchronously);
        file=new FileStream(Path.Combine(Path.GetTempPath(),Path.GetRandomFileName()),FileMode.CreateNew,
            FileAccess.ReadWrite,FileShare.None,1,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
        var token=lifetime.Token;
        for(int i=0;i<Math.Min(6,photos.Length);i++)_=Task.Run(()=>Pump(token));
    }

    internal void Focus(int index,int direction)
    {
        lock(started){focus=index;step=direction;}
    }

    private int Next()
    {
        lock(started)
        {
            // Re-evaluate priority after each transfer, including after a large scrub.
            for(int n=0;n<photos.Length;n++)
            {
                int delta=n%2==0 ? -n/2 : (n+1)/2;
                int index=(focus+photos.Length+step*delta)%photos.Length;
                if(started[index])continue;
                started[index]=true;
                return index;
            }
            return -1;
        }
    }

    private async Task Pump(CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            int index=Next();
            if(index<0)return;
            var photo=photos[index];
            try
            {
                if(!Uri.TryCreate(photo.URL,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http"))continue;
                var bytes=await http.GetByteArrayAsync(uri,token);
                if(bytes.Length==0)continue;
                long offset=Interlocked.Add(ref end,bytes.Length)-bytes.Length;
                if(offset+bytes.Length>512L*1024*1024)
                {
                    lock(started)
                    {
                        for(int i=0;i<entries.Length;i++)
                            if(!started[i]){started[i]=true;entries[i].TrySetResult(default);}
                    }
                    return;
                }
                await RandomAccess.WriteAsync(file.SafeFileHandle,bytes,offset,token);
                entries[index].TrySetResult((offset,bytes.Length));
            }
            catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or IOException or ObjectDisposedException) {}
            finally { entries[index].TrySetResult(default); }
        }
    }

    internal async Task<byte[]?> Read(int index,CancellationToken token)
    {
        var (offset,size)=await entries[index].Task.WaitAsync(token).ConfigureAwait(false);
        if(size==0)return null;
        var bytes=new byte[size];
        for(int pos=0;pos<size;)
        {
            int n=await RandomAccess.ReadAsync(file.SafeFileHandle,bytes.AsMemory(pos),offset+pos,token).ConfigureAwait(false);
            if(n==0)return null;
            pos+=n;
        }
        return bytes;
    }

    public void Dispose()
    {
        lifetime.Cancel();
        file.Dispose();
        lifetime.Dispose();
    }
}
