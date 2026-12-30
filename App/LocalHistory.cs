using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

public sealed partial class MainWindow
{
    readonly HistoryStore historyStore=new(Path.Combine(App.Folder,"LocalHistory"));
    readonly DispatcherTimer historyCleanup=new(){Interval=TimeSpan.FromHours(1)};
    readonly Dictionary<string,(Video Video,long Until)> recentHistory=new();
    readonly SemaphoreSlim historyDetails=new(2);
    string[] historyIds=[];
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
        var owner=await historyOwner.Task.WaitAsync(token);
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="清空本地历史？",
            Content="仅清空当前账号或游客在本机的观看记录，不影响云端历史和播放进度。",
            PrimaryButtonText="清空",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary || token.IsCancellationRequested)return;
        await historyWrite.WaitAsync(token);
        await Task.Run(()=>historyStore.Clear(owner),token);
        if(token.IsCancellationRequested)return;
        recentHistory.Clear();
        Navigate(page,false,true);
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
        recentHistory.Remove(id);
        recentHistory[id]=(v,Environment.TickCount64+120_000);
        if(recentHistory.Count>120)recentHistory.Remove(recentHistory.Keys.First());
        historyWrite=historyWrite.ContinueWith(_=>
        {
            try { historyStore.Record(owner,id,retention,now); }
            catch(Exception e){App.Report(e);}
        },TaskScheduler.Default);
    }

    async Task<Card[]> LocalHistoryPage(CancellationToken ct)
    {
        if(pageNo==0)
        {
            string owner=await historyOwner.Task.WaitAsync(TimeSpan.FromSeconds(15),ct), retention=prefs.HistoryRetention;
            await historyWrite.WaitAsync(ct);
            var ids=await Task.Run(()=>historyStore.Read(owner,retention,DateTimeOffset.UtcNow),ct);
            ct.ThrowIfCancellationRequested();
            historyIds=ids;
        }
        return historyIds.Skip(pageNo*20).Take(20).Select(id=>new Card{
            Video=recentHistory.TryGetValue(id,out var hit) && hit.Until>Environment.TickCount64 ? hit.Video : new Video{ID=id,Desc="作品 "+id,Likes=-1}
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
