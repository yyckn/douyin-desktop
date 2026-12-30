using Microsoft.Web.WebView2.Core;

namespace MyDouyin;

internal static class BackgroundWeb
{
    // A hint, not a hard cap. Older WebView2 runtimes can still use timed cleanup.
    internal static bool SetLowMemory(CoreWebView2 web, bool low)
    {
        try
        {
            web.MemoryUsageTargetLevel=low ? CoreWebView2MemoryUsageTargetLevel.Low
                                           : CoreWebView2MemoryUsageTargetLevel.Normal;
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Log($"browser.memory result={DiagnosticsLog.Outcome(ex)}");
            return false;
        }
    }

    internal static void FilterHiddenMedia(CoreWebView2 web, CoreWebView2Environment env,
        Func<bool> hidden, bool skipCovers=true)
    {
        web.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.Media);
        if (skipCovers)
            web.AddWebResourceRequestedFilter("https://*.douyinpic.com/*tos-cn-i-*",CoreWebView2WebResourceContext.Image);
        web.WebResourceRequested+=(_,e)=>
        {
            // Only skip previews in a noninteractive view. Never store a synthetic
            // response in the profile used later for login or interactive pages.
            if (e.Request.Method=="GET" && hidden())
                e.Response=env.CreateWebResourceResponse(null,204,"No Content","Cache-Control: no-store");
        };
    }
}
