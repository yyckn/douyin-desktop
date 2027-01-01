using System.Buffers;
using System.Text.Json;

namespace MyDouyin;

// The Go encoder always terminates a complete JSON value with LF, including
// callbacks. Scan each incoming byte once: no UTF-16 line or re-parsing partial
// documents when a large conversation arrives in many small pipe writes.
internal static class JsonFrames
{
    internal static async IAsyncEnumerable<JsonElement> Read(Stream stream)
    {
        const int initial = 64 * 1024;
        var pool = ArrayPool<byte>.Shared;
        var bytes = pool.Rent(initial);
        int used = 0;
        try
        {
            for (;;)
            {
                if (used == bytes.Length)
                {
                    if (used == Array.MaxLength) throw new InvalidDataException("JSON frame too large.");
                    var larger = pool.Rent((int)Math.Min(2L * used, Array.MaxLength));
                    bytes.CopyTo(larger, 0);
                    pool.Return(bytes, clearArray: true);
                    bytes = larger;
                }
                int n = await stream.ReadAsync(bytes.AsMemory(used)).ConfigureAwait(false);
                if (n == 0)
                {
                    if (used != 0) throw new EndOfStreamException("Incomplete JSON frame.");
                    yield break;
                }

                int end = used + n, start = 0, scan = used;
                while (scan < end)
                {
                    int lf = Array.IndexOf(bytes, (byte)'\n', scan, end - scan);
                    if (lf < 0) break;
                    // Parse owns its data. The callback or caller can safely outlive this buffer.
                    yield return JsonElement.Parse(bytes.AsSpan(start, lf - start));
                    start = scan = lf + 1;
                }
                used = end - start;
                if (start > 0 && used > 0) Buffer.BlockCopy(bytes, start, bytes, 0, used);
                if (used == 0 && bytes.Length > 1024 * 1024)
                {
                    var smaller = pool.Rent(initial);
                    pool.Return(bytes, clearArray: true);
                    bytes = smaller;
                }
            }
        }
        finally { pool.Return(bytes, clearArray: true); }
    }
}
