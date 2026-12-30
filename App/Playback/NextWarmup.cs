namespace MyDouyin;

public sealed partial class MainWindow
{
    // Only one speculative set. It can be transferred, including unfinished
    // requests, to the matching play before the old video's token is cancelled.
    sealed class NeighborWarmup(string id) : IDisposable
    {
        public readonly string ID=id;
        public readonly CancellationTokenSource Lifetime=new();
        public CancellationTokenSource? CommentLifetime;
        public Task<Video>? Detail;
        public Task<Comment[]>? Comments;
        public Task<Danmaku[]>? Bullets;
        public void CancelComments()
        {
            if (CommentLifetime==null || Comments?.IsCompletedSuccessfully==true) return;
            CommentLifetime.Cancel();
            CommentLifetime.Dispose();
            CommentLifetime=null;
            Comments=null;
        }
        public void Dispose()
        {
            Lifetime.Cancel();
            CommentLifetime?.Dispose();
            Lifetime.Dispose();
        }
    }

    NeighborWarmup? upcoming, playingWarmup;
    long deferWarmupUntil;
    static Task<T>? Usable<T>(Task<T>? task) => task is {IsCanceled:false,IsFaulted:false} ? task : null;

    NeighborWarmup? TakeUpcoming(Video next)
    {
        if (upcoming==null || next.ID!=upcoming.ID || next.Local || next.Live!=null) return null;
        var match=upcoming;
        upcoming=null;
        return match;
    }

    bool CanWarmSide => !closing && !authActive && player?.CanPreload==true &&
        Environment.TickCount64>=Math.Max(deferWarmupUntil,nextBackgroundVerification);

    Video? PlanUpcoming()
    {
        int index=selected+(player?.Reverse==true ? -1 : 1);
        var next=current!=null && selected>=0 && (uint)index<PlaybackCount ? VideoAt(index) : null;
        if (next is not { Local:false,Live:null,ID.Length:>0 } || next.ID==current?.ID)
            next=null;
        if (upcoming!=null && upcoming.ID!=next?.ID)
        {
            upcoming.Dispose();
            upcoming=null;
        }
        if (next==null || !CanWarmSide) return next;
        var plan=upcoming ??= new(next.ID);
        if (next.Album==null && next.PlayURL.Length==0 &&
            (inner is {Tab:0} || (inner==null && (page.Method=="History" || PersonalQuery(page)))))
        {
            if (plan.Detail==null)
            {
                plan.Detail=(inner is {Tab:0} ? Usable(ConversationPreview(next.ID)?.Detail) : null)
                    ?? Api.Call<Video>("Video",new {id=next.ID},plan.Lifetime.Token);
                _=ObserveWarmup(plan,plan.Detail,"Video");
            }
            if (plan.Detail.IsCompletedSuccessfully && plan.Detail.Result?.ID==next.ID)
                return plan.Detail.Result;
        }
        return next;
    }

    void WarmSideData()
    {
        if (upcoming is not {} plan || !CanWarmSide) return;
        int index=selected+(player?.Reverse==true ? -1 : 1);
        if ((uint)index>=PlaybackCount || VideoAt(index) is not {} next || next.ID!=plan.ID) return;
        if (plan.Detail?.IsCompletedSuccessfully==true && plan.Detail.Result?.ID==plan.ID)
            next=plan.Detail.Result;
        // Only warm top-level comments, never reply lists.
        if (next.Live!=null) return;
        if (plan.Comments==null && discussion!=null && current?.Live==null &&
            SideTabs.SelectedIndex==0 && commentPage>0)
        {
            plan.CommentLifetime=CancellationTokenSource.CreateLinkedTokenSource(plan.Lifetime.Token);
            plan.Comments=Api.Call<Comment[]>("Comments",new {next.ID,page=0},plan.CommentLifetime.Token);
            _=ObserveWarmup(plan,plan.Comments,"Comments");
        }
        if (plan.Bullets==null && next is {Album:null,Live:null,Duration:>0} &&
            (player!.DanmakuEnabled || player.ShowDanmakuHeat))
        {
            plan.Bullets=Api.Call<Danmaku[]>("Danmaku",new {next.ID,length=next.Duration,from=0L,to=BulletInterval},plan.Lifetime.Token);
            _=ObserveWarmup(plan,plan.Bullets,"Danmaku");
        }
    }

    async Task ObserveWarmup(NeighborWarmup plan,Task request,string method)
    {
        var trace=playbackId;
        try
        {
            await request;
            DiagnosticsLog.Log($"warm.ready play={trace} method={method}");
            if (method=="Video" && plan==upcoming) PrepareFeed();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (plan!=upcoming && plan!=playingWarmup) return;
            if (ex is ApiException { Verify:true } or ApiException { NeedLogin:true } ||
                ex.Message.Contains("403") || ex.Message.Contains("429"))
                deferWarmupUntil=Environment.TickCount64+300_000;
            DiagnosticsLog.Log($"warm.failed play={trace} method={method} result={DiagnosticsLog.Outcome(ex)}");
        }
    }
}
