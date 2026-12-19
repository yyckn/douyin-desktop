using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;

namespace MyDouyin;

// Only the official account/verification flow and operations that require the
// platform's own page use this component. Playback and navigation never use it.
internal sealed class OfficialAccount(Grid host, Grid Overlay, string? profileKey=null)
{
    private const string LoginUrl = "https://www.douyin.com/user/self";
    // Bind the existing user-data folder once, before any asynchronous work.
    private readonly string userDataFolder = Path.Combine(App.Folder, "Official" + (profileKey ?? Api.Profile));
    private WebView2? view;
    private readonly SemaphoreSlim gate = new(1, 1);
    private CancellationTokenSource? idle;
    private bool visible, retired, repliesActive, preparingReplies;
    private long retryPreparationAt;
    private bool recentlyUsedForReplies;
    private int generation;
    private string loaded = "";

    public Task<object?> Invoke(string method, JsonElement args)
    {
        var t = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!host.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var queued=Environment.TickCount64;
                await gate.WaitAsync();
                try
                {
                    if (retired) throw new OperationCanceledException();
                    var wait=Environment.TickCount64-queued;
                    if (wait>=100) DiagnosticsLog.Log($"browser.queue method={DiagnosticsLog.Name(method)} ms={wait}");
                    t.TrySetResult(await Execute(method, args));
                }
                finally { gate.Release(); ScheduleClose(); }
            }
            catch (Exception ex) { t.TrySetException(ex); }
        })) t.TrySetCanceled();
        return t.Task;
    }

    private static bool Official(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Scheme == "https" && u.IsDefaultPort && (u.Host == "douyin.com" || u.Host.EndsWith(".douyin.com", StringComparison.OrdinalIgnoreCase));

    private async Task<CoreWebView2> Ensure()
    {
        idle?.Cancel();
        if (view?.CoreWebView2 is { } existing) return existing;
        Directory.CreateDirectory(userDataFolder);
        var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, userDataFolder, null);
        if (retired) throw new OperationCanceledException();
        var options = env.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = false;
        var control = new WebView2();
        host.Children.Add(control);
        view = control;
        try
        {
            await control.EnsureCoreWebView2Async(env, options);
            if (view != control || retired) throw new OperationCanceledException();
        }
        catch
        {
            if (view == control) Close();
            throw;
        }
        var web = control.CoreWebView2;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.IsMuted = true;
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.DownloadStarting += (_, e) => e.Cancel = true;
        web.NavigationStarting += (_, e) => { if (!Official(e.Uri)) e.Cancel = true; };
        return web;
    }

    private async Task Load(CoreWebView2 web, string url, bool force = false)
    {
        if (!Official(url)) throw new ApiException("仅允许打开抖音官方账户页");
        if (!force && loaded == url && Official(web.Source)) return;
        loaded = "";
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigation = null;
        void Started(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (Official(e.Uri)) navigation = e.NavigationId;
        }
        void Finished(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (e.NavigationId != navigation) return;
            if (e.IsSuccess && Official(sender.Source)) done.TrySetResult();
            else done.TrySetException(new ApiException("无法加载抖音官方页面，请检查网络。（" + e.WebErrorStatus + "）"));
        }
        web.NavigationStarting += Started;
        web.NavigationCompleted += Finished;
        try
        {
            web.Navigate(url);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(29));
            loaded = url;
        }
        finally { web.NavigationStarting -= Started; web.NavigationCompleted -= Finished; }
    }

    // The platform guest SDK authorizes the public push stream once. No
    // account profile or media is loaded here. The socket belongs to Go.
    private async Task<string> LiveSDK(string stub)
    {
        if (stub.Length!=32 || !stub.All(Uri.IsHexDigit)) throw new ApiException("直播间信息无效");
        var sdk=new WebView2{Width=2,Height=2,Opacity=0,IsHitTestVisible=false};
        host.Children.Add(sdk);
        try
        {
            var env=await CoreWebView2Environment.CreateWithOptionsAsync(null,Path.Combine(App.Folder,"GuestLive"),null);
            var options=env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled=true;
            await sdk.EnsureCoreWebView2Async(env,options);
            var web=sdk.CoreWebView2;
            web.IsMuted=true;
            web.NewWindowRequested+=(_,e)=>e.Handled=true;
            web.DownloadStarting+=(_,e)=>e.Cancel=true;
            web.NavigationStarting+=(_,e)=>{if(!Official(e.Uri))e.Cancel=true;};
            // Load the official SDK from its own origin. Media stays in MediaPlayerElement.
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Media);
            web.WebResourceRequested+=(_,e)=>e.Response=env.CreateWebResourceResponse(null,204,"No Content","");
            web.Navigate("https://live.douyin.com/");
            var deadline=Environment.TickCount64+16000;
            while(Environment.TickCount64<deadline)
            {
                await Task.Delay(240);
                if(!Official(web.Source))continue;
                string result=await web.ExecuteScriptAsync(GuestSign.Replace("STUB_VALUE",stub));
                if(result.StartsWith('"') && JsonSerializer.Deserialize<string>(result) is { Length:>0 and <1024 } value)return value;
            }
            throw new ApiException("直播消息组件加载超时");
        }
        finally {sdk.Close();host.Children.Remove(sdk);}
    }

    // Adapted from signGuestLiveStub in MyDouyin internal/app/live_room_web.go.
    const string GuestSign="""
        (() => {
            if(location.origin!=="https://live.douyin.com")return "";
            const sdk=window.byted_acrawler || window.BDMS;
            if(!sdk?.frontierSign)return "";
            return sdk.frontierSign({"X-MS-STUB":"STUB_VALUE"})?.["X-Bogus"] || "";
        })()
        """;
    private async Task<object?> Execute(string method, JsonElement args)
    {
        if (method=="LiveSDK") return await LiveSDK(args.GetProperty("stub").GetString()!);
        var web = await Ensure();
        switch (method)
        {
            case "Load":
                var url = args.GetProperty("url").GetString() ?? "";
                if (!visible)
                {
                    Overlay.IsHitTestVisible=false;
                    Overlay.Opacity=0;
                    Overlay.Visibility=args.TryGetProperty("layout",out var layout) && layout.ValueKind==JsonValueKind.True ? Visibility.Visible : Visibility.Collapsed;
                }
                if (url.Length > 0) await Load(web, url);
                return null;
            case "Cookies":
                var cookies = await web.CookieManager.GetCookiesAsync("https://www.douyin.com/");
                return cookies.Select(c => new
                {
                    name = c.Name, value = c.Value, domain = c.Domain, path = c.Path,
                    expires = c.IsSession ? -1L : (long)c.Expires,
                    secure = c.IsSecure, httpOnly = c.IsHttpOnly
                }).ToArray();
            case "Eval":
                var cold=loaded=="";
                if (cold) await Load(web, LoginUrl);
                if (!Official(web.Source)) throw new ApiException("请重新登录抖音。");
                var started=Environment.TickCount64;
                try { return await Evaluate(web, args.GetProperty("js").GetString()!); }
                finally { DiagnosticsLog.Log($"browser.eval cold={cold} script_ms={Environment.TickCount64-started}"); }
            default: throw new ApiException("不支持的账户操作");
        }
    }

    private static async Task<JsonElement> Evaluate(CoreWebView2 web, string body)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (!Official(e.Source)) return;
            try
            {
                var msg = JsonSerializer.Deserialize<JsonElement>(e.WebMessageAsJson);
                if (msg.ValueKind != JsonValueKind.Object || !msg.TryGetProperty("request", out var key) || key.ToString() != nonce) return;
                if (msg.TryGetProperty("value", out var value)) pending.TrySetResult(value);
                else pending.TrySetException(new ApiException("抖音未完成操作，请确认登录或验证状态。"));
            }
            catch (JsonException) { }
        }
        web.WebMessageReceived += Receive;
        try
        {
            await web.ExecuteScriptAsync("(async()=>{\n" + body + "\n})().then(v=>chrome.webview.postMessage({request:'" + nonce +
                "',value:v??null})).catch(()=>chrome.webview.postMessage({request:'" + nonce + "',error:true}))");
            return await pending.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { web.WebMessageReceived -= Receive; }
    }

    private static string AuthorUrl(string id) => "https://www.douyin.com/user/"+Uri.EscapeDataString(id);

    public async Task ShowAuthor(string id)
    {
        var attempt=++generation;
        visible=true;
        await gate.WaitAsync();
        try
        {
            if (!visible || generation!=attempt || retired) return;
            var web=await Ensure();
            if (visible && generation==attempt && !retired) await Load(web,AuthorUrl(id),force:true);
        }
        finally { gate.Release(); }
    }

    private static readonly Lazy<string> BlockScript=new(() =>
    {
        using var reader=new StreamReader(typeof(OfficialAccount).Assembly.GetManifestResourceStream("MyDouyin.BlockAuthor")!);
        return reader.ReadToEnd();
    });

    // A separate control keeps the account page available for comments and login.
    // One invocation owns one author page and can submit at most one confirmation.
    public static async Task<string> BlockAuthor(Grid root,string profile,string id,Func<bool> stillActive)
    {
        var panel=new Grid { Width=1100, Height=760, Opacity=0, IsHitTestVisible=false,
            HorizontalAlignment=HorizontalAlignment.Left, VerticalAlignment=VerticalAlignment.Top };
        Grid.SetRowSpan(panel,2);
        root.Children.Insert(0,panel);
        var owner=new OfficialAccount(panel,panel,profile);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var started=Environment.TickCount64;
        void Trace(string phase) => DiagnosticsLog.Log($"author.block phase={phase} ms={Environment.TickCount64-started}");
        try
        {
            Trace("init");
            var web=await owner.Ensure().WaitAsync(timeout.Token);
            owner.view!.IsTabStop=false;
            web.PermissionRequested+=(_,args)=>args.State=CoreWebView2PermissionState.Deny;
            var url=AuthorUrl(id);
            Trace("load");
            await owner.Load(web,url).WaitAsync(timeout.Token);
            var state="find";
            Trace(state);
            var since=Environment.TickCount64;
            long retryAt=700;
            while (stillActive())
            {
                var elapsed=Environment.TickCount64-since;
                if (elapsed>7000)
                {
                    Trace("timeout");
                    return state switch
                    {
                        "find" => "noTrigger",
                        "hover" or "menu" => "noMenu",
                        "confirm" => "noConfirm",
                        _ => "unknown"
                    };
                }
                // Only retry menu discovery. A slow page may replace the original
                // trigger after navigation completes. Never replay a write action.
                bool retryMenu=(state is "menu" or "checking") && elapsed>=retryAt;
                if (retryMenu)
                {
                    retryAt=elapsed+700;
                    Trace("menuRetry");
                }
                var script=$"({BlockScript.Value})({JsonSerializer.Serialize(url)},{JsonSerializer.Serialize(state)},{elapsed},{JsonSerializer.Serialize(retryMenu)})";
                var json=await web.ExecuteScriptAsync(script).AsTask().WaitAsync(timeout.Token);
                var next=JsonSerializer.Deserialize<string>(json);
                if (next is not ("find" or "hover" or "menu" or "confirm" or "result" or "recheck" or "checking"))
                    return next ?? "unknown";
                if (next!=state) { state=next; Trace(state); since=Environment.TickCount64; retryAt=700; }
                await Task.Delay(180,timeout.Token);
            }
            return "cancelled";
        }
        finally
        {
            owner.retired=true;
            owner.Close();
            root.Children.Remove(panel);
        }
    }

    public async Task<bool> Show(bool verify)
    {
        var attempt = ++generation;
        visible = true;
        await gate.WaitAsync();
        try
        {
            if (!visible || generation != attempt || retired) return false;
            var web = await Ensure();
            if (!verify || loaded == "") await Load(web, LoginUrl, force: !verify);
        }
        finally { gate.Release(); }
        if (!verify || !visible || generation != attempt) return false;
        return await Api.Call<bool>("RequestVerify");
    }

    public void Hide()
    {
        generation++;
        visible = false;
        ScheduleClose();
    }

    // Prepare the existing official page, never the reply lists. All navigation
    // shares the account gate with login, verification and browser callbacks.
    public void SetRepliesActive(bool active)
    {
        if (retired || repliesActive==active) return;
        repliesActive=active;
        if (!active) { ScheduleClose(); return; }
        recentlyUsedForReplies=true;
        idle?.Cancel();
        if (preparingReplies || visible || loaded!="" || Environment.TickCount64<retryPreparationAt) return;
        preparingReplies=true;
        _=PrepareReplies();
    }

    private async Task PrepareReplies()
    {
        await Task.Yield();
        await gate.WaitAsync();
        try
        {
            if (!repliesActive || retired || visible || loaded!="") return;
            var started=Environment.TickCount64;
            var web=await Ensure();
            if (retired || visible || !repliesActive) return;
            await Load(web,LoginUrl);
            DiagnosticsLog.Log($"browser.prepare_replies result=ok ms={Environment.TickCount64-started}");
        }
        catch (Exception ex)
        {
            retryPreparationAt=Environment.TickCount64+60000;
            DiagnosticsLog.Log($"browser.prepare_replies result={DiagnosticsLog.Outcome(ex)}");
        }
        finally
        {
            preparingReplies=false;
            gate.Release();
            ScheduleClose();
        }
    }

    private async void ScheduleClose()
    {
        idle?.Cancel();
        if (visible || retired || repliesActive || view==null) return;
        idle = new();
        var token = idle.Token;
        try
        {
            await Task.Delay(recentlyUsedForReplies ? 90000 : 15000, token);
            await gate.WaitAsync(token);
            try { if (!token.IsCancellationRequested && !visible && !repliesActive) Close(); }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    public async Task Forget()
    {
        await gate.WaitAsync();
        try
        {
            var web = await Ensure();
            await web.Profile.ClearBrowsingDataAsync();
            Close();
        }
        finally { gate.Release(); }
    }

    public async Task Retire()
    {
        retired=true;
        await gate.WaitAsync();
        try { Close(); }
        finally { gate.Release(); }
    }

    public void Close()
    {
        idle?.Cancel();
        view?.Close();
        host.Children.Clear();
        if (!visible) Overlay.Visibility=Visibility.Collapsed;
        view = null;
        recentlyUsedForReplies=false;
        loaded = "";
    }
}

