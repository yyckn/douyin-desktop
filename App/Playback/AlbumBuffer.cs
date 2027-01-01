using System.Buffers;

namespace MyDouyin;

// Keep compressed images in one temporary file. Only the sliding viewport is decoded.
internal sealed class AlbumBuffer : IDisposable
{
    const int WriteChunk = 256 * 1024; // Six workers, at most 1.5 MiB of pooled scratch.
    const int ImageLimit = 24 * 1024 * 1024;
    const long FileLimit = 512L * 1024 * 1024;
    private static readonly HttpClient Client=new(new SocketsHttpHandler
    {
        UseCookies=false, MaxConnectionsPerServer=6
    }) { Timeout=TimeSpan.FromSeconds(10), MaxResponseContentBufferSize=ImageLimit };

    private readonly Photo[] photos;
    private readonly CancellationTokenSource lifetime=new();
    private readonly FileStream file;
    private readonly TaskCompletionSource<(long Offset,int Size)>[] entries;
    private readonly bool[] started;
    private readonly HttpClient http;
    private long end;
    private int focus, step=1, scan, disposed;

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
        lock (started)
        {
            if ((uint)index >= photos.Length || focus == index && step == direction) return;
            focus = index;
            step = direction < 0 ? -1 : 1;
            scan = 0;
        }
    }

    private int Next()
    {
        lock(started)
        {
            // Re-evaluate priority after each transfer, including after a large scrub.
            while (scan < photos.Length)
            {
                int n = scan++;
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
        byte[] buffer = ArrayPool<byte>.Shared.Rent(WriteChunk);
        try
        {
            while (!token.IsCancellationRequested)
            {
                int index = Next();
                if (index < 0) return;
                try
                {
                    if (!Uri.TryCreate(photos[index].URL, UriKind.Absolute, out var uri) ||
                        uri.Scheme is not ("https" or "http")) continue;
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                    request.CancelAfter(TimeSpan.FromSeconds(10));
                    await Store(index, uri, buffer, request.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
                    IOException or ObjectDisposedException or InvalidDataException or NotSupportedException) { }
                // The UI retries the original image URL when this entry is unavailable.
                finally { entries[index].TrySetResult(default); }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task Store(int index, Uri uri, byte[] buffer, CancellationToken token)
    {
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var content = response.Content;
        long? length = content.Headers.ContentLength;
        if (length is <= 0 or > ImageLimit) return;
        // With a chunked response the length is only known after the bounded read.
        // For normal images reserve a slice and stream straight to the backing file.
        if (!length.HasValue)
            await content.LoadIntoBufferAsync(ImageLimit, token).ConfigureAwait(false);
        using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        int size = checked((int)(length ?? input.Length));
        if (size <= 0 || size > ImageLimit) return;
        long offset = Interlocked.Add(ref end, size) - size;
        if (offset + size > FileLimit)
        {
            lock (started)
            {
                for (int i = 0; i < entries.Length; i++)
                    if (!started[i]) { started[i] = true; entries[i].TrySetResult(default); }
            }
            return;
        }
        for (int pos = 0; pos < size;)
        {
            // A CDN stream often yields only a few KiB per read. Coalesce them
            // before entering the kernel; never publish a short or partial file.
            var block = buffer.AsMemory(0, Math.Min(size - pos, WriteChunk));
            await input.ReadExactlyAsync(block, token).ConfigureAwait(false);
            await RandomAccess.WriteAsync(file.SafeFileHandle, block, offset + pos, token).ConfigureAwait(false);
            pos += block.Length;
        }
        entries[index].TrySetResult((offset, size));
    }

    // A frame is borrowed only for SetSourceAsync. A private bounded pool keeps
    // compressed image data out of the shared application pool; images above
    // 1 MiB are not retained. The stream exposes only the exact payload length.
    private static readonly ArrayPool<byte> Images = ArrayPool<byte>.Create(1024 * 1024, 4);

    private sealed class ImageStream(byte[] bytes, int size) : MemoryStream(bytes, 0, size, writable: false)
    {
        private byte[]? leased = bytes;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref leased, null) is { } data) Images.Return(data);
        }
    }

    internal async Task<MemoryStream?> Read(int index, CancellationToken token)
    {
        var (offset, size) = await entries[index].Task.WaitAsync(token).ConfigureAwait(false);
        if (size == 0) return null;
        byte[]? bytes = Images.Rent(size);
        try
        {
            for (int pos = 0; pos < size;)
            {
                int n = await RandomAccess.ReadAsync(file.SafeFileHandle, bytes.AsMemory(pos, size - pos),
                    offset + pos, token).ConfigureAwait(false);
                if (n == 0) return null;
                pos += n;
            }
            var image = new ImageStream(bytes, size);
            bytes = null; // The decoder now owns the lease.
            return image;
        }
        finally
        {
            if (bytes != null) Images.Return(bytes);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        foreach (var entry in entries) entry.TrySetResult(default);
        file.Dispose();
        lifetime.Dispose();
    }
}
