using System.Text.Json;

namespace MyDouyin;

public sealed partial class MainWindow
{
    // Only the current playback owns these requests. Closing the pane
    // cancels its waiter without cancelling an in-flight page fetch.
    private CancellationToken sidePageOwner;
    private readonly Dictionary<int, VideoList> sideLists = new();
    private VideoList CurrentSideList(Video owner, int tab)
    {
        if (!sideLists.TryGetValue(tab, out var list))
            sideLists[tab] = list = new VideoList(owner, tab);
        return list;
    }
    private readonly Dictionary<(Type,string,string),Task> sidePages = new();

    private async Task<T> ReadSidePage<T>(string method, object? args = null, CancellationToken ct = default, Task<T>? preload=null, bool retry=false)
    {
        ct.ThrowIfCancellationRequested();
        var owner = videoToken.Token;
        owner.ThrowIfCancellationRequested();
        if (sidePageOwner != owner)
        {
            sidePages.Clear();
            sidePageOwner = owner;
            owner.Register(() => DispatcherQueue.TryEnqueue(() =>
            {
                if (sidePageOwner == owner) sidePages.Clear();
            }));
        }
        var key = (typeof(T), method, JsonSerializer.Serialize(args));
        var start=Environment.TickCount64;
        var trace=playbackId;
        // A restricted root page is not a reason to poll each time the panel
        // reopens. Only the inline retry action can repeat it for this video.
        bool miss=!sidePages.TryGetValue(key, out var request) || request.IsCanceled ||
            (request.IsFaulted && (retry || method!="Comments" ||
                request.Exception?.InnerException is not ApiException {StopGuestPreload:true}));
        var cache=miss?"miss":request!.IsFaulted?"restricted":request.IsCompletedSuccessfully?"hit":"pending";
        if (miss)
        {
            // Observe speculative failures once as well. Dropping a completed
            // failure here silently repeated the request on every swipe.
            if (preload is { IsCanceled:false } warmed)
            {
                request=warmed;
                cache=warmed.IsFaulted ? "preload_failed" : warmed.IsCompletedSuccessfully ? "preloaded" : "preloading";
            }
            else request = Api.Call<T>(method, args, owner, trace);
            sidePages[key] = request;
        }
        var result="ok";
        try
        {
            var data = await ((Task<T>)request!).WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            owner.ThrowIfCancellationRequested();
            return data;
        }
        catch(Exception ex) { result=DiagnosticsLog.Outcome(ex); throw; }
        finally
        {
            DiagnosticsLog.Log($"side.wait play={trace} method={DiagnosticsLog.Name(method)} cache={cache} result={result} ms={Environment.TickCount64-start}");
        }
    }
}
