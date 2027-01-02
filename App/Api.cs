using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MyDouyin;

public sealed class ApiException(string message, bool verify = false, bool needLogin = false, bool guestRestricted = false, bool guestEmpty = false) : Exception(message)
{
    public bool Verify { get; } = verify;
    public bool NeedLogin { get; } = needLogin;
    public bool GuestRestricted { get; } = guestRestricted;
    public bool GuestEmpty { get; } = guestEmpty;
    internal bool StopGuestPreload => GuestRestricted || GuestEmpty;
}

// One private, inherited pair of pipes. Only media uses an on-demand loopback endpoint.
internal static class Api
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> Pending = new();
    private static readonly SemaphoreSlim Writer = new(1, 1);
    private static readonly object Gate = new();
    private static long sequence;
    private static Process? process;
    private static bool closed;
    public static Func<string, JsonElement, Task<object?>>? Browser { get; set; }

    public static string Profile { get; private set; } = "";
    public static void Switch(string key)
    {
        lock (Gate)
        {
            Profile = Guid.TryParseExact(key, "N", out var id) ? id.ToString("N") : "";
            if (process is not { } worker) return;
            process = null;
            foreach (var item in Pending)
                if (Pending.TryRemove(item.Key, out var t)) t.TrySetCanceled();
            try { worker.StandardInput.Close(); } catch (IOException) { }
        }
    }
    // Caller holds Gate so the worker cannot change between Start and registration.
    private static Process StartLocked()
    {
        if (closed) throw new OperationCanceledException();
        if (process is { HasExited: false }) return process;
        // The process may have exited before its reader noticed EOF. Do not
        // strand old waiters when replacing it with a new process.
        if (process != null)
        {
            process = null;
            FailPending();
        }
        var path = Path.Combine(AppContext.BaseDirectory, "core.exe");
        if (!File.Exists(path)) throw new ApiException("找不到抖音服务，请运行 build.ps1 重新构建。");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.Environment["MYDOUYIN_PROFILE"] = Profile;
        start.Environment["MYDOUYIN_DIAGNOSTICS"]="1";
        var p = Process.Start(start) ?? throw new ApiException("无法启动抖音服务");
        p.ErrorDataReceived += (_,e) => DiagnosticsLog.Worker(e.Data);
        p.BeginErrorReadLine();
        DiagnosticsLog.Log($"core.start version={typeof(App).Assembly.GetName().Version} os={Environment.OSVersion.Version}");
        process = p;
        _ = Task.Run(() => Read(p));
        return p;
    }

    private static void FailPending()
    {
        foreach (var id in Pending.Keys)
            if (Pending.TryRemove(id, out var waiter))
                waiter.TrySetException(new ApiException("抖音服务意外中断，请重试。"));
    }

    private static async Task Read(Process p)
    {
        try
        {
            await foreach (var msg in JsonFrames.Read(p.StandardOutput.BaseStream).ConfigureAwait(false))
            {
                if (msg.TryGetProperty("callback", out var key))
                {
                    _ = Reply(p, key.GetInt64(), msg.GetProperty("method").GetString()!, msg.GetProperty("args"));
                    continue;
                }
                if (!msg.TryGetProperty("id", out var id) || !Pending.TryRemove(id.GetInt64(), out var promise)) continue;
                if (msg.TryGetProperty("workMs",out var work))
                    DiagnosticsLog.Log($"core.done req={id.GetInt64()} queue_ms={msg.GetProperty("queueMs").GetInt64()} work_ms={work.GetInt64()}");
                if (msg.TryGetProperty("commentsTiming", out var timing))
                {
                    long Ms(string key) => timing.TryGetProperty(key,out var n) && n.TryGetInt64(out var ms) ? ms : 0;
                    bool guest = timing.TryGetProperty("Guest",out var role) && role.ValueKind==JsonValueKind.True;
                    string source = timing.TryGetProperty("GuestReplies",out var app) && app.ValueKind==JsonValueKind.True ? "guest-replies" : "guest-http";
                    DiagnosticsLog.Log($"comments.read req={id.GetInt64()} guest={guest} source={source} direct={Ms("Direct")} direct_ms={Ms("DirectMs")} decode_ms={Ms("DecodeMs")}");
                }
                if (msg.TryGetProperty("error", out var err) && err.GetString() is { Length: > 0 } detail)
                    promise.TrySetException(new ApiException(detail,
                        msg.TryGetProperty("verify", out var v) && v.ValueKind == JsonValueKind.True,
                        msg.TryGetProperty("needLogin", out var login) && login.ValueKind == JsonValueKind.True,
                        msg.TryGetProperty("guestRestricted", out var restricted) && restricted.ValueKind == JsonValueKind.True,
                        msg.TryGetProperty("guestEmpty", out var empty) && empty.ValueKind == JsonValueKind.True));
                else promise.TrySetResult(msg.TryGetProperty("result", out var data) ? data : default);
            }
        }
        catch (Exception e) when (e is JsonException or IOException or ObjectDisposedException or InvalidOperationException or InvalidDataException)
        { if (!closed) App.Report(e); }
        finally
        {
            lock (Gate)
            {
                if (p == process)
                {
                    process = null;
                    FailPending();
                }
            }
            p.Dispose();
        }
    }

    private static async Task Reply(Process p, long callback, string method, JsonElement args)
    {
        long started=Environment.TickCount64;
        string outcome="ok";
        object? result = null;
        string error = "";
        try
        {
            if (p != process) return;
            var handler = Browser ?? throw new ApiException("请先登录");
            result = await handler(method, args);
        }
        catch (Exception ex) { outcome=DiagnosticsLog.Outcome(ex); error = ex.Message; }
        finally { DiagnosticsLog.Log($"browser callback={callback} method={DiagnosticsLog.Name(method)} result={outcome} ms={Environment.TickCount64-started}"); }
        try { await Write(p, new { callback, result, error }); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    private static async Task Write(Process p, object message)
    {
        string line = JsonSerializer.Serialize(message, Json);
        await Writer.WaitAsync().ConfigureAwait(false);
        try { await p.StandardInput.WriteLineAsync(line).ConfigureAwait(false); }
        finally { Writer.Release(); }
    }

    public static async Task<T> Call<T>(string method, object? args = null, CancellationToken ct = default, long playId = 0)
    {
        ct.ThrowIfCancellationRequested();
        long id = Interlocked.Increment(ref sequence);
        long started=Environment.TickCount64;
        string label=$"req={id} play={playId} method={DiagnosticsLog.Name(method)}";
        string outcome="ok";
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Process p;
        // Register atomically with respect to account switches and worker exit.
        lock (Gate)
        {
            p = StartLocked();
            Pending.TryAdd(id, waiter);
        }
        DiagnosticsLog.Log($"api.begin {label}");
        try
        {
            await Write(p, new { id, method, args = args ?? new { } }).ConfigureAwait(false);
            var value = await waiter.Task.WaitAsync(TimeSpan.FromSeconds(65), ct).ConfigureAwait(false);
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return typeof(T).IsArray ? (T)(object)Array.CreateInstance(typeof(T).GetElementType()!, 0) : default!;
            return value.Deserialize<T>(Json)!;
        }
        catch (TimeoutException) { outcome="timeout"; throw new ApiException("请求超时，请检查网络后重试。"); }
        catch (JsonException) { outcome="invalid_json"; throw new ApiException("抖音返回的数据格式有变，请更新客户端。"); }
        catch (Exception ex) { outcome=DiagnosticsLog.Outcome(ex); throw; }
        finally
        {
            DiagnosticsLog.Log($"api.end {label} result={outcome} ms={Environment.TickCount64-started}");
            if (Pending.TryRemove(id, out _) && !closed)
                try { await Write(p, new { method = "cancel", args = new { request = id } }).ConfigureAwait(false); }
                catch (Exception e) when (e is InvalidOperationException or IOException) { }
        }
    }

    internal static async Task LogoutInactive(string key)
    {
        if (key==Profile || key!="" && !Guid.TryParseExact(key,"N",out _))
            throw new ApiException("账号不可用");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"core.exe"))
        {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true,
            RedirectStandardOutput=true, StandardInputEncoding=new UTF8Encoding(false), StandardOutputEncoding=Encoding.UTF8
        };
        start.Environment["MYDOUYIN_PROFILE"]=key;
        using var worker=Process.Start(start) ?? throw new ApiException("无法启动账号服务");
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new {id=1,method="logout"}));
            var line=await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if(line==null || JsonSerializer.Deserialize<JsonElement>(line).GetProperty("result").ValueKind!=JsonValueKind.True)
                throw new ApiException("未能退出所选账号，请重试。");
        }
        finally { worker.StandardInput.Close(); }
    }

    public static void Close()
    {
        lock (Gate)
        {
            closed = true;
            Browser = null;
            try { process?.StandardInput.Close(); } catch (IOException) { }
        }
    }
}


