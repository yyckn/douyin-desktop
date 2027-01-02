using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyDouyin;

public sealed partial class MainWindow
{
    // A first page belongs to a work, not to the video that's playing when
    // its request starts. Keep the request alive across adjacent swipes.
    sealed class FirstComments(string id) : IDisposable
    {
        public readonly string ID=id;
        public readonly CancellationTokenSource Lifetime=new();
        public Task<Comment[]> Rows=null!;
        public bool CanReturn=true;
        public long Expires=Environment.TickCount64+120_000;
        readonly Dictionary<(string,int),BitmapImage> images=[];

        public BitmapImage? Image(string url,int size) =>
            images.GetValueOrDefault((url,size)) ?? Card.Image(url,size);

        public void PrepareImages()
        {
            if(images.Count!=0 || !Rows.IsCompletedSuccessfully)return;
            void Load(string url,int size)
            {
                if(url.Length>0 && !images.ContainsKey((url,size)) && Card.Image(url,size) is {} bitmap)
                    images[(url,size)]=bitmap;
            }
            foreach(var c in Rows.Result.Take(6))Load(c.Avatar,64);
            foreach(var p in Rows.Result.Take(4).SelectMany(c=>c.Pics).Take(2))Load(p.Thumb,360);
        }

        public void Dispose()
        {
            Lifetime.Cancel();
            Lifetime.Dispose();
            images.Clear();
        }
    }

    readonly Dictionary<string,FirstComments> aheadComments=[];
    FirstComments? activeComments, backComments;
    int commentDirection=1;

    bool commentOwnerSignedIn;

    // Reads stay anonymous. Rows can still contain locally posted replies,
    // like state, and account-specific controls, so discard them on sign-in/out.
    void UpdateCommentScope()
    {
        if (commentOwnerSignedIn==signedIn) return;
        commentOwnerSignedIn=signedIn;
        DropCommentLeads();
        activeComments?.Dispose();
        activeComments=null;
        foreach (var key in sidePages.Keys.Where(k=>k.Item2 is "Comments" or "Replies").ToArray())
            sidePages.Remove(key);
        if (discussion==null || current is not {Live:null}) return;
        int tab=Math.Max(0,SideTabs.SelectedIndex);
        EndThread();
        if (signedIn) ShowThread(tab:tab);
    }

    void DropCommentLeads()
    {
        backComments?.Dispose();
        backComments=null;
        foreach(var entry in aheadComments.Values)entry.Dispose();
        aheadComments.Clear();
    }

    FirstComments? FindComments(string id)
    {
        long now=Environment.TickCount64;
        if(backComments is {} back && back.ID==id && now<back.Expires)return back;
        return aheadComments.TryGetValue(id,out var entry) && now<entry.Expires ? entry : null;
    }

    void AdvanceComments(Video next,int index)
    {
        var incoming=FindComments(next.ID);
        aheadComments.Remove(next.ID,out var queued);
        if(queued!=incoming)queued?.Dispose();
        if(backComments!=incoming)backComments?.Dispose();
        backComments=null;
        // Only reuse a recent return if the Go cursor is still at page 1.
        // Once a second page was requested, re-open from a fresh cursor.
        if(activeComments is {CanReturn:true} old && commentPage==1 && !commentLoading &&
           old.Rows.IsCompletedSuccessfully && old.Rows.Result.Length==commentIds.Count &&
           old.ID!=next.ID && commentHasMore)
        {
            old.Expires=Environment.TickCount64+5000;
            backComments=old;
        }
        else activeComments?.Dispose();
        activeComments=incoming;
        commentDirection=(index<selected ? -1 : 1)*(player?.Reverse==true ? -1 : 1);
    }

    // Keep a guest restriction separate from account and playback warmup.
    long guestPreloadPausedUntil;
    void PauseGuestPreload() => guestPreloadPausedUntil=Environment.TickCount64+300_000;

    bool MayPrimeComments => !closing && !authActive && !browserMinimized && pendingReplyLoads==0 && discussion!=null && SideTabs.SelectedIndex==0 &&
        commentPage>0 && (Thread.Footer==null || !commentHasMore) && Environment.TickCount64>=guestPreloadPausedUntil &&
        selected>=0 && current!=null && player?.OpeningBuffered==true &&
        Environment.TickCount64>=Math.Max(deferWarmupUntil,nextBackgroundVerification);

    void PrimeComments()
    {
        if(!MayPrimeComments)return;
        int step=commentDirection*(player!.Reverse ? -1 : 1);
        Video? first=null,second=null;
        for(int distance=1;distance<=4;distance++)
        {
            int i=selected+step*distance;
            if((uint)i>=PlaybackCount)break;
            if(VideoAt(i) is not { Local:false, Live:null, ID.Length:>0 } item ||
               item.ID==current?.ID || item.ID==first?.ID)continue;
            if(first==null)first=item;
            else { second=item; break; }
        }
        foreach(var (id,entry) in aheadComments)
        {
            if((id==first?.ID || id==second?.ID) && entry.Expires>Environment.TickCount64)continue;
            aheadComments.Remove(id);
            entry.Dispose();
        }
        if(first==null)return;
        var nearest=QueueComments(first,1);
        if(!nearest.Rows.IsCompletedSuccessfully)return;
        nearest.PrepareImages();
        // Speculative HTTP calls are serial; the second slot survives the next
        // swipe and becomes the first. Do not compete with startup on fast skips.
        if(second!=null && player.CanPreload)QueueComments(second,2);
    }

    FirstComments QueueComments(Video item,int rank)
    {
        if(FindComments(item.ID) is {} existing)return existing;
        if(aheadComments.Remove(item.ID,out var stale))stale.Dispose();
        var entry=new FirstComments(item.ID);
        aheadComments.Add(item.ID,entry);
        entry.Rows=Api.Call<Comment[]>("Comments",new {item.ID,page=0},entry.Lifetime.Token,playbackId);
        _=FinishCommentLead(entry,rank,playbackId);
        return entry;
    }

    async Task FinishCommentLead(FirstComments entry,int rank,long trace)
    {
        var start=Environment.TickCount64;
        try
        {
            var rows=await entry.Rows;
            if(entry.Lifetime.IsCancellationRequested)return;
            DiagnosticsLog.Log($"warm.comments play={trace} rank={rank} rows={rows.Length} ms={Environment.TickCount64-start}");
            if(FindComments(entry.ID)!=entry)return;
            if(NextPage?.Item?.ID==entry.ID)ShowPreviewComments(NextPage);
            if(PreviousPage?.Item?.ID==entry.ID)ShowPreviewComments(PreviousPage);
            PrimeComments();
        }
        catch(OperationCanceledException) {}
        catch(Exception ex)
        {
            if(entry.Lifetime.IsCancellationRequested)return;
            if(ex is ApiException {StopGuestPreload:true} or ApiException {Verify:true} or ApiException {NeedLogin:true} ||
               ex.Message.Contains("403") || ex.Message.Contains("429"))
                PauseGuestPreload();
            DiagnosticsLog.Log($"warm.comments play={trace} rank={rank} result={DiagnosticsLog.Outcome(ex)}");
        }
    }

    void ShowPreviewComments(SwipePreview view)
    {
        if(view.Item is not {Live:null} item || view.Aside.Visibility!=Visibility.Visible ||
           view.Thread.Visibility!=Visibility.Visible || view.Thread.Items.Count!=0)return;
        if(FindComments(item.ID) is not {Rows.IsCompletedSuccessfully:true} entry)return;
        view.CommentProgress.Visibility=Visibility.Collapsed;
        var seenRows=new HashSet<string>();
        foreach(var c in entry.Rows.Result)
            if(seenRows.Add(c.ID))view.Thread.Items.Add(CommentSlot(c,videoToken.Token,item,entry,eager:view.Thread.Items.Count<2));
        if(view.Thread.Items.Count==0)
            view.Thread.Footer=new TextBlock {Text="还没有评论",Opacity=.68,Margin=new(6)};
        DiagnosticsLog.Log($"warm.preview play={playbackId} rows={view.Thread.Items.Count}");
    }
}
