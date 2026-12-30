using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

public sealed partial class MainWindow
{
    readonly HistoryStore historyStore=new(Path.Combine(App.Folder,"LocalHistory"));
    readonly DispatcherTimer historyCleanup=new(){Interval=TimeSpan.FromHours(1)};
    readonly Dictionary<string,(Video Video,long Until)> recentHistory=new();
    readonly SemaphoreSlim historyDetails=new(2);
    HistoryTimeline? timeline;
    Card[] historySearchCards=[];

    void ClearHistoryClick(object sender,RoutedEventArgs e)
    {
        if(page.Method=="History" && current==null) Run(ClearLocalHistory);
    }
    Task historyWrite=Task.CompletedTask;
    TaskCompletionSource<string> historyOwner=new(TaskCreationOptions.RunContinuationsAsynchronously);

    void BindHistoryOwner(string owner)
    {
        if(historyOwner.Task.IsCompleted)historyOwner=new(TaskCreationOptions.RunContinuationsAsynchronously);
        historyOwner.TrySetResult(owner);
    }

    async Task ClearLocalHistory()
    {
        var token=pageToken.Token;
        var owner=await historyOwner.Task.WaitAsync(TimeSpan.FromSeconds(15),token);
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="清空历史记录？",
            Content="仅清空当前账号或游客在这台电脑上的观看记录，不删除抖音云端记录或播放进度。云端记录仍会显示在列表中。",
            PrimaryButtonText="清空本机记录",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary || token.IsCancellationRequested)return;
        await historyWrite.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        await Task.Run(()=>historyStore.Clear(owner),token);
        if(token.IsCancellationRequested)return;
        recentHistory.Clear();
        historySearchCards=[];
        // A saved player return path must not restore a cleared timeline.
        var keep=origins.Where(o=>o.Page.Method!="History").Reverse().ToArray();
        origins.Clear();
        foreach(var origin in keep)origins.Push(origin);
        personal.Remove("History");
        listExpires=0;
        Navigate(page with {Keyword=""},false,true);
    }

    void CleanHistory()
    {
        string retention=prefs.HistoryRetention;
        Run(()=>Task.Run(()=>historyStore.Clean(retention,DateTimeOffset.UtcNow)));
    }

    async Task RememberWatched(Video v)
    {
        if(v.Local || v.Live!=null || v.ID.Length==0 || !v.ID.All(char.IsAsciiDigit))return;
        string id=v.ID, retention=prefs.HistoryRetention;
        var identity=historyOwner;
        string owner;
        try {owner=await identity.Task.WaitAsync(TimeSpan.FromSeconds(15));}
        catch(TimeoutException){return;}
        if(identity!=historyOwner || closing)return;
        var now=DateTimeOffset.UtcNow;
        personal.Remove("History");
        if(page.Method=="History") listExpires=0;
        recentHistory.Remove(id);
        recentHistory[id]=(v,Environment.TickCount64+120_000);
        if(recentHistory.Count>120)recentHistory.Remove(recentHistory.Keys.First());
        historyWrite=historyWrite.ContinueWith(_=>
        {
            try { historyStore.Record(owner,id,retention,now); }
            catch(Exception e){App.Report(e);}
        },TaskScheduler.Default);
    }

    async Task<Card[]> HistoryPage(object query,CancellationToken ct)
    {
        if(pageNo==0)
        {
            string owner=await historyOwner.Task.WaitAsync(TimeSpan.FromSeconds(15),ct), retention=prefs.HistoryRetention;
            await historyWrite.WaitAsync(ct);
            string[] ids;
            try { ids=await Task.Run(()=>historyStore.Read(owner,retention,DateTimeOffset.UtcNow),ct); }
            catch(Exception ex) when(signedIn && ex is IOException or UnauthorizedAccessException)
            {
                ct.ThrowIfCancellationRequested();
                ids=[];
                listExpires=0;
                Toast("本机历史暂时无法读取，已改为显示云端记录。");
            }
            ct.ThrowIfCancellationRequested();
            timeline=new HistoryTimeline(ids,signedIn);
        }
        var feed=timeline ?? throw new ApiException("请刷新观看历史。");
        Video[] cloud=[];
        if(feed.Cloud)
        {
            try { cloud=await Api.Call<Video[]>("History",query,ct); }
            catch(ApiException ex) when(!ex.NeedLogin && !ex.Verify && feed.HasLocal)
            {
                ct.ThrowIfCancellationRequested();
                listExpires=0;
                Toast("云端历史暂时不可用，已保留本机记录。可刷新重试。");
            }
        }
        ct.ThrowIfCancellationRequested();
        var details=new Dictionary<string,Video>();
        foreach(var v in cloud)
        {
            if(v.ID.Length==0 || !details.TryAdd(v.ID,v))continue;
            if(!seen.Contains(v.ID) || current!=null)continue;
            // A later cloud page can provide details for an earlier local ID.
            var row=items.FirstOrDefault(c=>c.Key==v.ID && c.Video is {PlayURL.Length:0,Album:null});
            if(row!=null)items[items.IndexOf(row)]=new Card{Video=v,Landscape=row.Landscape};
        }
        return feed.Take(details.Keys,seen).Select(id=>new Card{
            Video=details.GetValueOrDefault(id) ??
                (recentHistory.TryGetValue(id,out var hit) && hit.Until>Environment.TickCount64 ? hit.Video : new Video{ID=id,Desc="作品 "+id,Likes=-1})
        }).ToArray();
    }

    // Render IDs immediately; only resolve missing cards for the displayed page.
    async Task FillHistoryCards(Card[] rows,CancellationToken ct)
    {
        var pending=rows.Where(r=>r.Video is {PlayURL.Length:0,Album:null}).ToArray();
        foreach(var pair in pending.Chunk(2))
        {
            if(ct.IsCancellationRequested || current!=null)return;
            var results=await Task.WhenAll(pair.Select(async row=>
            {
                await historyDetails.WaitAsync(ct);
                try
                {
                    var detail=await Api.Call<Video>("Video",new {id=row.Key},ct);
                    if(ct.IsCancellationRequested || detail.ID!=row.Key)return false;
                    int i=items.IndexOf(row);
                    if(i>=0 && current==null)
                    {
                        items[i]=new Card{Video=detail};
                        if(recentHistory.Count<120)recentHistory[detail.ID]=(detail,Environment.TickCount64+120_000);
                    }
                    return true;
                }
                catch(ApiException e) when(!e.Verify && !e.NeedLogin){return false;}
                finally {historyDetails.Release();}
            }));
            if(ct.IsCancellationRequested)return;
            if(FilteringCards)FilterTiles();
            if(!results.Any(ok=>ok))return;
            await Task.Delay(250,ct);
        }
    }
}
