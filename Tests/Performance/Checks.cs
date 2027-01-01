using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MyDouyin.Messaging;

namespace MyDouyin;

public sealed partial class MainWindow
{
    partial void ExtendChecks(List<Func<Task>> checks)
    {
        checks.Add(CheckFraming);
        checks.Add(CheckSwipe);
        checks.Add(CheckSettings);
        checks.Add(CheckLifetime);
        checks.Add(CheckAlbum);
        checks.Add(async () =>
        {
            Navigate(new("Messages", "私信"));
            await Measurement.Until(()=>inbox?.HasSnapshot==true && inbox.ReadyForMeasurement, "Inbox check");
            await inbox!.CheckContacts();
        });
        checks.Add(async () =>
        {
            using var time = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var work = Enumerable.Range(0, 128).Select(async i =>
            {
                if (i % 4 == 0)
                {
                    using var stop=new CancellationTokenSource(2);
                    try { await Api.Call<bool>("PerfDelay",ct:stop.Token); throw new Exception("Not cancelled"); }
                    catch (OperationCanceledException) {}
                }
                else if ((await Api.Call<int[]>("PerfJson",ct:time.Token)).Sum()!=6) throw new Exception("Out of order IPC");
            });
            await Task.WhenAll(work);
            Measurement.Mark("parallelRpc",128);
        });
        checks.Add(CheckWorkerRestart);
    }
}

public sealed partial class MessagesView
{
    internal async Task CheckContacts()
    {
        var list=Chats.ItemsSource;
        var sample=await Api.Call<Conversation[]>("Chats");
        var first=_rows[0];
        SelectChat(Chats,null!);
        SelectVisibleChat(null);
        SelectVisibleChat(new object());
        SelectVisibleChat(new Conversation());
        SelectVisibleChat(new Conversation {ID=first.ID, Peer=null!});
        if (_current != null) throw new Exception("Stale input selected a row");
        SelectVisibleChat(first);
        Draft.Text="unsent";
        Draft.SelectionStart=2;
        Chats.SelectedItem=_current;
        var oldThread=Thread.ItemsSource;
        await Task.Delay(100);
        var viewer=MainWindow.FindScrollViewer(Thread)!;
        if(viewer.ScrollableHeight<1)throw new Exception("Not scrollable");
        viewer.ChangeView(null,0,null,true);
        await Task.Delay(80);
        var offset=viewer.VerticalOffset;
        if (viewer.ScrollableHeight-offset<36) throw new Exception("Test did not scroll away from bottom");
        var initial = $"offset={viewer.VerticalOffset}, caret={Draft.SelectionStart}, first={_current==first}, selected={Chats.SelectedItem==first}";
        var changes=0;
        void Count(object? sender,System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => changes++;
        _rows.CollectionChanged+=Count;
        await RefreshPage(poll:true);
        if(_current!=first || Chats.SelectedItem!=first || Thread.ItemsSource!=oldThread ||
            Math.Abs(viewer.VerticalOffset-offset)>2 || Draft.Text!="unsent" || Draft.SelectionStart!=2 || changes!=0)
            throw new Exception($"No-op poll reset: {initial}; after offset={viewer.VerticalOffset}, caret={Draft.SelectionStart}, first={_current==first}, selected={Chats.SelectedItem==first}, thread={Thread.ItemsSource==oldThread}, draft={Draft.Text}, changes={changes}");
        sample[0].Msgs![^1].Text="mutated";
        CacheInbox([..sample,sample[1],new Conversation(),null!]);
        FilterInbox();
        if (_rows.Count!=120 || _rows[0]==first || changes!=1)throw new Exception("Incorrect update diff");
        SelectVisibleChat(first);
        if(_current?.Msgs![^1].Text!="mutated") throw new Exception("Clicked stale object");
        var stale=_rows[2];
        Search.Text="林一";
        FilterInbox();
        SelectVisibleChat(stale);
        if (_current?.ID!=first.ID)throw new Exception("Clicked filtered conversation");
        Search.Text="";
        FilterInbox();
        _rows.CollectionChanged-=Count;
        var random=new Random(64);
        for(int i=0;i<60;i++)
        {
            var chat=_inbox[random.Next(_inbox.Count)];
            chat.Pinned=!chat.Pinned;
            chat.PinnedAt=(ulong)(chat.Pinned?i+1:0);
            chat.Unread=i;
            FilterInbox();
            var expected=_inbox.OrderByDescending(x=>x.Pinned).ThenByDescending(x=>x.PinnedAt).ThenByDescending(x=>x.Last);
            if (!_rows.SequenceEqual(expected) || Chats.ItemsSource!=list || Chats.Items.Count!=120)
                throw new Exception("Unstable order or source");
            if(i%10==0)await Task.Delay(20);
        }
        Measurement.Mark("pinAndUnreadPasses",60);
        var source=_rows[0];
        var peer=source.Peer;
        var mixed=new Conversation { ID=source.ID,Peer=peer,Msgs=[
            new ChatMessage { Text="text" },
            new ChatMessage { Share=new(){ID="42",Title="card"} },
            new ChatMessage { Sticker=new(){URLs=[""]} },
            new ChatMessage { Picture=new(){ID="1"} }
        ]};
        SetCurrent(mixed);
        await Task.Delay(250);
        var tags=new[]{"Text","Share","Sticker","Picture"};
        for(int i=0;i<4;i++)
        {
            Thread.ScrollIntoView(mixed.Msgs[i]);
            await Task.Delay(80);
            var row=(ListViewItem)Thread.ContainerFromIndex(i);
            var host=(ContentPresenter)((FrameworkElement)row.ContentTemplateRoot).FindName("MessageBody");
            if(host==null || host.ActualHeight<4 || host.Content!=mixed.Msgs[i])
                throw new Exception($"Invalid layout for {tags[i]}");
            if(i==1 && Math.Abs(host.ActualWidth-300)>1 || i==2 && Math.Abs(host.ActualWidth-host.ActualHeight)>1)
                throw new Exception("Card or sticker sizing");
        }
        Measurement.Mark("messageTemplates",4);
        Stop();
        SelectVisibleChat(first);
        if(_current!=null || _rows.Count!=0 || Thread.ItemsSource!=null) throw new Exception("Conversation survived Stop");
        ResetAccount("new-user");
        if(_inbox.Count!=0 || _drafts.Count!=0 || _attachments.Count!=0) throw new Exception("Cross-account data");
        Measurement.Mark("contactGuards",1);
    }
}
