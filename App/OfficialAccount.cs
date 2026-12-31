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
    private bool visible, retired, minimized;
    private bool lowMemory;
    private bool readingReplies;
    private long lastCommentPage, lastScrollRenewal;
    private bool RecentCommentPage => lastCommentPage!=0 && Environment.TickCount64-lastCommentPage<120_000;
    private bool KeepCommentPage => readingReplies && !minimized && RecentCommentPage && !UnderMemoryPressure();

    private int IdleDelay(bool needsLayout) => minimized || UnderMemoryPressure() ? 2000 :
        readingReplies && RecentCommentPage ? 45000 : needsLayout ? 15000 : 9000;

    private static bool UnderMemoryPressure()
    {
        var info=GC.GetGCMemoryInfo();
        return info.HighMemoryLoadThresholdBytes>0 && info.MemoryLoadBytes>=info.HighMemoryLoadThresholdBytes;
    }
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
                    long request=method=="Eval" && args.TryGetProperty("commentRequest",out var r) ? r.GetInt64() : 0;
                    if (request!=0)
                    {
                        if (!Api.IsPending(request)) throw new OperationCanceledException();
                        lastCommentPage=Environment.TickCount64;
                    }
                    t.TrySetResult(await Execute(method, args, request, wait));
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
        if (view?.CoreWebView2 is { } existing)
        {
            if (lowMemory && BackgroundWeb.SetLowMemory(existing,false)) lowMemory=false;
            return existing;
        }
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
        // A visible login, verification or page requiring layout must remain intact.
        BackgroundWeb.FilterHiddenMedia(web,env,()=>!visible && Overlay.Visibility==Visibility.Collapsed);
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.IsMuted = true;
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.DownloadStarting += (_, e) => e.Cancel = true;
        web.NavigationStarting += (_, e) => { if (!Official(e.Uri)) e.Cancel = true; };
        return web;
    }

    private async Task Load(CoreWebView2 web, string url, bool force = false, bool waitForDomOnly = false)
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
        void DomReady(CoreWebView2 sender,CoreWebView2DOMContentLoadedEventArgs e)
        {
            if (e.NavigationId==navigation && Official(sender.Source)) done.TrySetResult();
        }
        void Finished(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (e.NavigationId != navigation) return;
            if (e.IsSuccess && Official(sender.Source)) done.TrySetResult();
            else done.TrySetException(new ApiException("无法加载抖音官方页面，请检查网络。（" + e.WebErrorStatus + "）"));
        }
        web.NavigationStarting += Started;
        web.NavigationCompleted += Finished;
        if (waitForDomOnly) web.DOMContentLoaded+=DomReady;
        try
        {
            web.Navigate(url);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(29));
            loaded = url;
        }
        finally
        {
            web.NavigationStarting -= Started;
            web.NavigationCompleted -= Finished;
            if (waitForDomOnly) web.DOMContentLoaded-=DomReady;
        }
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
    private async Task<object?> Execute(string method, JsonElement args, long request, long wait)
    {
        if (method=="LiveSDK") return await LiveSDK(args.GetProperty("stub").GetString()!);
        long beginning=Environment.TickCount64;
        var web = await Ensure();
        long ready=Environment.TickCount64;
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
                if (request!=0 && !Api.IsPending(request)) throw new OperationCanceledException();
                if (cold) await Load(web, LoginUrl);
                if (request!=0 && !Api.IsPending(request)) throw new OperationCanceledException();
                if (!Official(web.Source)) throw new ApiException("请重新登录抖音。");
                var started=Environment.TickCount64;
                try { return await Evaluate(web, args.GetProperty("js").GetString()!, verificationWait?.Token ?? default); }
                finally { DiagnosticsLog.Log($"browser.eval cold={cold} script_ms={Environment.TickCount64-started} req={request} queue_ms={wait} setup_ms={ready-beginning} load_ms={started-ready}"); }
            default: throw new ApiException("不支持的账户操作");
        }
    }

    private static async Task<JsonElement> Evaluate(CoreWebView2 web, string body, CancellationToken verificationToken)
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
            return await pending.Task.WaitAsync(TimeSpan.FromSeconds(verificationToken.CanBeCanceled ? 55 : 30),verificationToken);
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

    // A positive relation on the requested author's profile is enough to finish.
    // Missing/false can be stale immediately after the write, so keep checking the UI.
    static async Task<bool> CheckBlocked(string id,CancellationToken token)
    {
        try
        {
            var user=await Api.Call<Profile>("Profile",new {secUID=id},token);
            return user is { Blocked:true } && user.ID==id;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                DiagnosticsLog.Log($"author.block profile={DiagnosticsLog.Outcome(ex)}");
            return false;
        }
    }

    internal static bool IsBlockWrite(string method,Uri uri) =>
        method=="POST" && uri.Scheme=="https" && uri.IsDefaultPort &&
        uri.Host is "www.douyin.com" or "www-hj.douyin.com" &&
        uri.AbsolutePath.TrimEnd('/') is "/aweme/v1/web/commit/block/user" or
            "/aweme/v1/web/user/block" or "/aweme/v1/web/block/user";

    internal static bool BlockAccepted(JsonElement reply) =>
        reply.ValueKind==JsonValueKind.Object &&
        reply.TryGetProperty("status_code",out var status) && status.ValueKind==JsonValueKind.Number &&
        status.TryGetInt32(out var value) && value==0 &&
        (!reply.TryGetProperty("is_block",out var flag) || flag.ValueKind==JsonValueKind.True ||
            flag.ValueKind==JsonValueKind.Number && flag.TryGetInt32(out var bit) && bit==1);

    // A separate control keeps the account page available for comments and login.
    // One invocation owns one author page and can submit at most one confirmation.
    public static async Task<string> BlockAuthor(Grid root,string profile,string id,Func<bool> stillActive)
    {
        var panel=new Grid { Width=1100, Height=760, Opacity=0, IsHitTestVisible=false,
            HorizontalAlignment=HorizontalAlignment.Left, VerticalAlignment=VerticalAlignment.Top };
        Grid.SetRowSpan(panel,2);
        root.Children.Insert(0,panel);
        var owner=new OfficialAccount(panel,panel,profile);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(18));
        Action? unsubscribe=null;
        var started=Environment.TickCount64;
        void Trace(string phase) => DiagnosticsLog.Log($"author.block phase={phase} ms={Environment.TickCount64-started}");
        try
        {
            Trace("init");
            var web=await owner.Ensure().WaitAsync(timeout.Token);
            owner.view!.IsTabStop=false;
            web.PermissionRequested+=(_,args)=>args.State=CoreWebView2PermissionState.Deny;
            var url=AuthorUrl(id);
            var accepted=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var state="find";
            long submittedAt=0;
            Task<bool>? profileCheck=null;
            // Observe the official page's own response only. Never reconstruct or
            // replay a write. Other requests, including login, are ignored.
            async void OnResponse(CoreWebView2 sender,CoreWebView2WebResourceResponseReceivedEventArgs args)
            {
                if (owner.retired || accepted.Task.IsCompleted || (state!="confirm" && submittedAt==0)) return;
                try
                {
                    if (!Uri.TryCreate(args.Request.Uri,UriKind.Absolute,out var uri) ||
                        !IsBlockWrite(args.Request.Method,uri) ||
                        !Uri.TryCreate(sender.Source,UriKind.Absolute,out var page) ||
                        page.GetLeftPart(UriPartial.Path).TrimEnd('/')!=url || args.Response.StatusCode!=200) return;
                    using var content=await args.Response.GetContentAsync();
                    if (content==null || owner.retired || content.Size>65536) return;
                    using var stream=content.AsStreamForRead();
                    using var body=await JsonDocument.ParseAsync(stream,cancellationToken:timeout.Token);
                    if (BlockAccepted(body.RootElement)) accepted.TrySetResult(true);
                }
                catch(Exception ex)
                {
                    if (!owner.retired) DiagnosticsLog.Log($"author.block response={DiagnosticsLog.Outcome(ex)}");
                }
            }
            web.WebResourceResponseReceived+=OnResponse;
            unsubscribe=()=>web.WebResourceResponseReceived-=OnResponse;
            Trace("load");
            await owner.Load(web,url,waitForDomOnly:true).WaitAsync(timeout.Token);
            Trace(state);
            var since=Environment.TickCount64;
            long retryAt=400;
            while (stillActive())
            {
                long now=Environment.TickCount64;
                var elapsed=now-since;
                if (submittedAt!=0)
                {
                    if (accepted.Task.IsCompletedSuccessfully) { Trace("accepted"); return "blocked"; }
                    if (profileCheck is { IsCompletedSuccessfully:true, Result:true }) { Trace("profileConfirmed"); return "blocked"; }
                    if (now-submittedAt>=550) profileCheck??=CheckBlocked(id,timeout.Token);
                    if (now-submittedAt>=4000) { Trace("unconfirmed"); return "unknown"; }
                }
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
                    retryAt=elapsed+450;
                    Trace("menuRetry");
                }
                var script=$"({BlockScript.Value})({JsonSerializer.Serialize(url)},{JsonSerializer.Serialize(state)},{elapsed},{JsonSerializer.Serialize(retryMenu)})";
                var json=await web.ExecuteScriptAsync(script).AsTask().WaitAsync(timeout.Token);
                var next=JsonSerializer.Deserialize<string>(json);
                if (next is not ("find" or "hover" or "menu" or "confirm" or "result" or "recheck" or "checking"))
                    return next ?? "unknown";
                if (next!=state)
                {
                    state=next;
                    Trace(state);
                    since=Environment.TickCount64;
                    retryAt=400;
                    if (state=="result") submittedAt=since;
                }
                var pause=Task.Delay(state=="confirm" ? 90 : 140,timeout.Token);
                if (submittedAt!=0) await Task.WhenAny(accepted.Task,pause);
                else await pause;
            }
            return "cancelled";
        }
        finally
        {
            owner.retired=true;
            timeout.Cancel();
            unsubscribe?.Invoke();
            owner.Close();
            root.Children.Remove(panel);
        }
    }

    private CancellationTokenSource? verificationWait;
    public void StopVerificationWait() => verificationWait?.Cancel();

    // Read only the visible status of the official verification UI. Page navigation,
    // disappearing prompts, login state and timeouts are not indicators of success.
    private const string VerificationStatus = """
        (() => {
          const visible = el => {
            const r = el.getBoundingClientRect();
            if (r.width <= 0 || r.height <= 0 || r.bottom <= 0 || r.right <= 0 ||
                r.top >= innerHeight || r.left >= innerWidth ||
                el.closest('[hidden],[aria-hidden="true"]')) return false;
            return el.checkVisibility ? el.checkVisibility({checkOpacity:true,checkVisibilityCSS:true})
                : getComputedStyle(el).visibility === 'visible' && getComputedStyle(el).opacity !== '0';
          };
          // Exclude profile verification badges and empty SDK mount points.
          const panel = '#captcha_container, .captcha_verify_container, .vc-captcha-verify-container, ' +
              '#secsdk-captcha-drag-wrapper, #vc_captcha_wrapper, #uc-second-verify, .second-verify-mask, ' +
              '[class*="second_verify_mask"], [class*="face_auth_mask"], .vc-second-valid-container, ' +
              'iframe[src*="/verifycenter/"], [role="dialog"][class*="verify" i], [role="dialog"][class*="captcha" i]';
          const success = /^(?:安全|身份|人机|扫码)?验证(?:已)?(?:成功|通过)[！!。]?$/;
          let shown = false;
          for (const box of document.querySelectorAll(panel)) {
            if (!visible(box)) continue;
            const r = box.getBoundingClientRect();
            const content = box.matches('iframe') ||
                [...box.querySelectorAll('iframe,canvas,img,svg,input,button,[role="slider"]')].some(visible) ||
                /滑动|滑块|拖动|按顺序|点击下图|扫码|验证码|人脸验证|安全验证/.test(box.innerText || '');
            if (r.width >= 100 && r.height >= 32 && content) shown = true;
            for (const status of box.querySelectorAll('[role="status"],[role="alert"],[class*="success" i],span,p'))
              if (visible(status) && success.test(status.innerText?.trim())) return "passed";
            if (success.test(box.innerText?.trim())) return "passed";
          }
          return shown ? "shown" : "pending";
        })()
        """;

    public async Task<bool> Show(bool verify, Action ready, bool waitForPanel=false)
    {
        var attempt = ++generation;
        visible = true;
        await gate.WaitAsync();
        try
        {
            if (!visible || generation != attempt || retired) return false;
            var web = await Ensure();
            if (!visible || generation != attempt || retired) return false;
            if (!verify || loaded == "") await Load(web, LoginUrl, force: !verify);
        }
        finally { gate.Release(); }
        if (!verify || !visible || generation != attempt) return false;
        using var wait = new CancellationTokenSource();
        verificationWait = wait;
        var token = wait.Token;
        try
        {
            // Only the platform can approve a challenge. Monitor the visible UI while
            // the official callback is pending, including after a callback timeout.
            async Task<bool> Callback()
            {
                try { return await Api.Call<bool>("RequestVerify",ct:token); }
                catch (Exception ex) when (ex is ApiException or OperationCanceledException)
                {
                    DiagnosticsLog.Log($"verification.callback result={DiagnosticsLog.Outcome(ex)}");
                    return false;
                }
            }
            // A page-originated read may already have displayed the real
            // prompt. Do not relaunch it or navigate away from that prompt.
            bool existing = waitForPanel && view?.CoreWebView2 is { } opened && Official(opened.Source) &&
                await opened.ExecuteScriptAsync(VerificationStatus)=="\"shown\"";
            token.ThrowIfCancellationRequested();
            var request = existing ? Task.FromResult(false) : Callback();
            if (existing || !waitForPanel) ready();
            long panelDeadline=Environment.TickCount64+6000;
            bool seenPanel=existing, callbackRead=false;
            long until = Environment.TickCount64 + 180_000;
            while (visible && attempt==generation && !retired && Environment.TickCount64<until)
            {
                token.ThrowIfCancellationRequested();
                if (!callbackRead && request.IsCompleted)
                {
                    callbackRead=true;
                    if (await request)
                    {
                        DiagnosticsLog.Log("verification.completed source=callback");
                        return true;
                    }
                }
                if (view?.CoreWebView2 is not {} web) break;
                if (Official(web.Source))
                {
                    var status = await web.ExecuteScriptAsync(VerificationStatus);
                    token.ThrowIfCancellationRequested();
                    if (!visible || attempt!=generation || retired || !Official(web.Source)) return false;
                    if (!seenPanel && status=="\"shown\"")
                    {
                        seenPanel=true;
                        if (waitForPanel) ready();
                    }
                    if (seenPanel && status=="\"passed\"" && Official(web.Source) && visible && attempt==generation)
                    {
                        DiagnosticsLog.Log("verification.completed source=visibleStatus");
                        return true;
                    }
                }
                if (waitForPanel && !seenPanel && Environment.TickCount64>=panelDeadline)
                    return false;
                var delay = Task.Delay(350,token);
                if (callbackRead) await delay;
                else await Task.WhenAny(request,delay);
            }
            return false;
        }
        finally
        {
            wait.Cancel();
            if (verificationWait==wait) verificationWait=null;
        }
    }

    public void Hide()
    {
        StopVerificationWait();
        generation++;
        visible = false;
        ScheduleClose();
    }

    // Don't launch a browser speculatively for each video: a normal comment
    // read needs none. Only extend the lease of a recently used comment page.
    public void SetReplyInterest(bool active)
    {
        if (readingReplies==active) return;
        readingReplies=active;
        if (!visible && view!=null && gate.CurrentCount!=0 && RecentCommentPage) ScheduleClose();
    }

    public void ReadingComments()
    {
        if (!readingReplies || minimized || visible || view==null || gate.CurrentCount==0 ||
            lastCommentPage==0 || Environment.TickCount64-lastScrollRenewal<5000) return;
        lastScrollRenewal=Environment.TickCount64;
        if (KeepCommentPage) ScheduleClose();
    }

    public void SetMinimized(bool value)
    {
        minimized=value;
        if (!visible && view!=null && gate.CurrentCount!=0) ScheduleClose();
    }

    // Only the account gate owns the web control. A new call invalidates both
    // idle deadlines; never close the view under a pending page operation.
    private async void ScheduleClose()
    {
        idle?.Cancel();
        if (visible || retired || view==null) return;
        using var timer = new CancellationTokenSource();
        idle=timer;
        var token=timer.Token;
        try
        {
            bool needsLayout=Overlay.Visibility==Visibility.Visible && Overlay.Opacity==0;
            int closeAfter=IdleDelay(needsLayout);
            await Task.Delay(1000,token);
            await gate.WaitAsync(token);
            try
            {
                if (token.IsCancellationRequested || visible || retired || view==null) return;
                if (!needsLayout && !lowMemory && view.CoreWebView2 is {} web)
                {
                    lowMemory=BackgroundWeb.SetLowMemory(web,true);
                    if (lowMemory) DiagnosticsLog.Log("browser.idle target=low");
                }
            }
            finally { gate.Release(); }
            // Recheck pressure without keeping the page alive indefinitely.
            if (closeAfter==45000)
            {
                await Task.Delay(8000,token);
                if (KeepCommentPage) await Task.Delay(closeAfter-9000,token);
                else closeAfter=9000;
            }
            else await Task.Delay(closeAfter-1000,token);
            await gate.WaitAsync(token);
            try
            {
                if (token.IsCancellationRequested || visible || retired || view==null) return;
                idle=null;
                Close();
                DiagnosticsLog.Log($"browser.idle closed_ms={closeAfter}");
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when(timer.IsCancellationRequested) {}
        catch (Exception ex) { DiagnosticsLog.Log($"browser.idle error={DiagnosticsLog.Outcome(ex)}"); }
        finally { if (idle==timer) idle=null; }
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
        StopVerificationWait();
        idle?.Cancel();
        if (view is {} control)
        {
            control.Close();
            host.Children.Remove(control);
        }
        if (!visible) Overlay.Visibility=Visibility.Collapsed;
        view = null;
        lastCommentPage=0;
        lowMemory=false;
        loaded = "";
    }
}

