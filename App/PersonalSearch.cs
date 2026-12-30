using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;

namespace MyDouyin;

public sealed partial class MainWindow
{
    WebView2? searchView;
    bool resettingFind;
    string SearchTab(Route route) => (!signedIn && route.Method=="History") || route.SecUID!="" ? "" : route.Method switch
    {
        "MyPosts"=>"post", "Liked"=>"like", "Collected"=>"favorite_collection", "History"=>"record", _=>""
    };
    bool PersonalQuery(Route route)=>SearchTab(route)!="" && route.Keyword.Length>0;
    string SearchHint(Route route)=>SearchTab(route) switch
    {
        "post"=>"搜索你发布的作品", "like"=>"搜索你赞过的作品",
        "favorite_collection"=>"搜索你收藏的作品", "record"=>"搜索你观看的作品",
        _=>"搜索本页已加载的内容"
    };
    void CloseSearchView()
    {
        if(searchView is not { } view) return;
        searchView=null;
        view.Close();
        Root.Children.Remove(view);
    }

    static readonly Lazy<string> SearchScript=new(()=>File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"PersonalSearch.js")));
    sealed record SearchState(string Status, bool Searching, bool Changed, Video[] Rows);
    static readonly JsonSerializerOptions SearchJson=new(){ PropertyNameCaseInsensitive=true };

    async Task<Card[]> SearchPage(Route route,CancellationToken ct)
    {
        // Keep the page cursor for the next batch, but not a hot renderer
        // while the user is browsing previously returned cards.
        ct.ThrowIfCancellationRequested();
        if (searchView?.CoreWebView2 is {} active) BackgroundWeb.SetLowMemory(active,false);
        try
        {
            var rows=await ReadSearchPage(route,ct);
            if(route.Method!="History" || pageNo!=0)return rows;
            var matches=historySearchCards.Where(c=>string.Join(" ",c.Title,c.Subtitle,c.Key)
                .Contains(route.Keyword,StringComparison.OrdinalIgnoreCase));
            return rows.Concat(matches).ToArray();
        }
        finally
        {
            if (!ct.IsCancellationRequested && searchView?.CoreWebView2 is {} idle)
                BackgroundWeb.SetLowMemory(idle,true);
        }
    }

    async Task<Card[]> ReadSearchPage(Route route,CancellationToken ct)
    {
        var tab=SearchTab(route);
        var first=searchView==null;
        var view=searchView;
        if(view==null)
        {
            view=new WebView2 { Width=880, Height=500, Opacity=0, IsHitTestVisible=false, IsTabStop=false,
                HorizontalAlignment=HorizontalAlignment.Left, VerticalAlignment=VerticalAlignment.Top };
            searchView=view;
            Grid.SetRowSpan(view,2);
            Root.Children.Insert(0,view);
            var env=await CoreWebView2Environment.CreateWithOptionsAsync(null,Path.Combine(App.Folder,"Official"+Api.Profile),null);
            ct.ThrowIfCancellationRequested();
            await view.EnsureCoreWebView2Async(env,env.CreateCoreWebView2ControllerOptions());
            ct.ThrowIfCancellationRequested();
            var core=view.CoreWebView2;
            core.IsMuted=true;
            BackgroundWeb.FilterHiddenMedia(core,env,static ()=>true,skipCovers:false);
            core.NewWindowRequested+=(_,e)=>e.Handled=true;
            core.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            core.NavigationStarting+=(_,e)=>{
                if(!Uri.TryCreate(e.Uri,UriKind.Absolute,out var uri) || uri.Scheme!="https" ||
                    uri.Host!="www.douyin.com" || !uri.IsDefaultPort) e.Cancel=true;
            };
            core.Navigate("https://www.douyin.com/user/self?showTab="+tab);
        }
        async Task<SearchState> Read(string action)
        {
            ct.ThrowIfCancellationRequested();
            var json=await view.CoreWebView2.ExecuteScriptAsync($"({SearchScript.Value})('{action}','{tab}',{JsonSerializer.Serialize(route.Keyword)})");
            ct.ThrowIfCancellationRequested();
            var state=JsonSerializer.Deserialize<SearchState>(json,SearchJson) ?? throw new ApiException("无法读取个人页，请重试。");
            if(state.Status=="verify") throw new ApiException("请完成抖音验证。",verify:true);
            if(state.Status=="login") throw new ApiException("请重新登录抖音。",needLogin:true);
            return state;
        }

        if(first)
        {
            for(int n=0;;n++)
            {
                await Task.Delay(400,ct);
                var state=await Read("read");
                if(state.Status=="ready" && (state.Rows.Length>0 || n>=8)) break;
                if(n>=34) throw new ApiException("未找到当前栏目的搜索框，请检查登录状态或重试。");
            }
            if((await Read("search")).Status!="submitted") throw new ApiException("搜索未提交，请重试。");
        }
        else if(!(await Read("next")).Searching) throw new ApiException("网页搜索已失效，请重新搜索。");

        var batch=new Dictionary<string,Video>();
        int stable=0;
        for(int n=0;n<(first?36:16);n++)
        {
            await Task.Delay(350,ct);
            var state=await Read("read");
            if(state.Status=="empty" && n>=3 && batch.Count==0) return [];
            if(!state.Searching || !state.Changed || state.Rows.Length==0) continue;
            var prior=batch.Count;
            foreach(var v in state.Rows)
                if(v.ID.Length>0 && !seen.Contains(v.ID)) batch[v.ID]=v;
            if(batch.Count==0) continue;
            stable=batch.Count==prior ? stable+1 : 0;
            if(stable>=2) break;
        }
        if(first && batch.Count==0) throw new ApiException("未能确认搜索结果，请更换关键词或重新加载。");
        return batch.Values.Select(v=>new Card {Video=v}).ToArray();
    }
}
