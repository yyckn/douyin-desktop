using System.Threading.Channels;
using System.Text.RegularExpressions;

namespace MyDouyin;

// Pass only fixed event names, counters and timings. Never serialize API arguments,
// media addresses, exception messages or browser results into the log.
internal static class DiagnosticsLog
{
    internal static readonly string Folder = Path.Combine(App.Folder, "Diagnostics");
    private static readonly string Session = Guid.NewGuid().ToString("N")[..8];
    private static readonly Channel<string> Lines = Channel.CreateBounded<string>(
        new BoundedChannelOptions(2048) { SingleReader=true, FullMode=BoundedChannelFullMode.DropOldest });
    private static readonly Task Writer = Task.Run(Drain);
    private static readonly Regex WorkerLine = new(
        @"\Adylog (api|page|write|media|range) ([a-z_]{1,32}) ([0-9]{1,3}) ([0-9]{1,12}) (-?[0-9]{1,16})\z",
        RegexOptions.CultureInvariant);

    internal static void Worker(string? line)
    {
        if (line is not {Length: < 120} || !line.StartsWith("dylog ",StringComparison.Ordinal)) return;
        if(line.StartsWith("dylog stream ",StringComparison.Ordinal))
        {
            var stream=Regex.Match(line,@"\Adylog stream (cache\.incomplete|cache\.read_error|media\.interrupted|media\.resume|media\.full_retry|cache\.(?:range_invalid|tag_changed|size_invalid|prefix_changed|suffix|sequential)) (\d{1,19}) (-?\d{1,19})(?: (\d{1,19}))?\z");
            if(stream.Success) Log($"{stream.Groups[1]} bytes={stream.Groups[2]} expected={stream.Groups[3]}" + (stream.Groups[4].Success ? $" play={stream.Groups[4]}" : ""));
            return;
        }
        var match=WorkerLine.Match(line);
        if (!match.Success) return;
        var g=match.Groups;
        Log($"http source={g[1]} route={g[2]} status={g[3]} ms={g[4]} bytes={g[5]}");
    }

    internal static string Name(string? name) =>
        name is {Length: >0 and <=48} && name.All(char.IsAsciiLetterOrDigit) ? name : "other";

    internal static string Outcome(Exception error) => error switch
    {
        OperationCanceledException => "cancelled",
        TimeoutException => "timeout",
        ApiException { GuestEmpty:true } => "guest_empty",
        ApiException { GuestRestricted:true } => "guest_restricted",
        ApiException { Verify:true } => "verification",
        ApiException { NeedLogin:true } => "login_required",
        ApiException api when api.Message.Contains("403",StringComparison.Ordinal) => "forbidden",
        _ => Name(error.GetType().Name)
    };

    internal static void Log(string entry) =>
        Lines.Writer.TryWrite($"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffzzz} session={Session} {entry}");

    private static async Task Drain()
    {
        var file=Path.Combine(Folder,"diagnostics.log");
        var previous=Path.Combine(Folder,"diagnostics.previous.log");
        while (await Lines.Reader.WaitToReadAsync())
        {
            var batch=new System.Text.StringBuilder();
            while (batch.Length<32768 && Lines.Reader.TryRead(out var line)) batch.AppendLine(line);
            try
            {
                Directory.CreateDirectory(Folder);
                if (File.Exists(file) && new FileInfo(file).Length >= 2*1024*1024)
                    File.Move(file,previous,true);
                await File.AppendAllTextAsync(file,batch.ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void Close()
    {
        Lines.Writer.TryComplete();
        try { Writer.Wait(300); } catch (AggregateException) { }
    }
}
