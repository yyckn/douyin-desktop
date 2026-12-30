using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;

namespace MyDouyin;

public sealed partial class MainWindow
{
    CancellationTokenSource? rosterLifetime;
    LiveViewer[] publicRoster = [];
    string rosterRoom = "";

    void StopRoster()
    {
        rosterLifetime?.Cancel();
        rosterLifetime = null;
        publicRoster = [];
        rosterRoom = "";
    }

    void StartRoster(Live room)
    {
        if (browserMinimized || (rosterLifetime != null && rosterRoom == room.WebRID)) return;
        StopRoster();
        if (discussion == null || room.WebRID.Length is 0 or > 24 || !room.WebRID.All(char.IsAsciiDigit)) return;
        rosterRoom = room.WebRID;
        rosterLifetime = CancellationTokenSource.CreateLinkedTokenSource(discussion.Token);
        _ = WatchRoster(room, rosterLifetime);
    }

    // The official page exposes a separate, partial audience panel. Only read
    // its rendered rows; never use account identifiers or infer users from chat.
    const string ReadPublicRoster = """
    (()=>{
      const count=document.querySelector('[data-e2e="live-room-audience"]');
      const panel=count?.parentElement?.parentElement;
      if (!panel || !panel.innerText.includes('在线观众')) return null;
      const rows=[],seen=new Set();
      const image=img=>img?.src?.startsWith('https://') ? img.src : '';
      for(const avatar of panel.querySelectorAll('img')){
        if(avatar.width<24 || avatar.height<24 || !avatar.getClientRects().length)continue;
        let row=avatar.parentElement;
        for(let depth=0;row && row!==panel && depth<5;depth++,row=row.parentElement){
          if(row.children.length<3 || !row.children[1].contains(avatar))continue;
          const rank=row.children[0].innerText.trim();
          if(!/^(?:-|[0-9]{1,4})$/.test(rank))continue;
          const label=row.children[2];
          const name=label.innerText.trim().split('\n')[0];
          if(!name || seen.has(row))break;
          seen.add(row);
          const badge=[...label.querySelectorAll('img')].find(x=>x.height>0 && x.height<=22 && x.width>x.height);
          const first=Intl.Segmenter ? new Intl.Segmenter().segment(name)[Symbol.iterator]().next().value.segment : Array.from(name)[0];
          rows.push({Name:/[*＊]/.test(name)?name:first+'***',Avatar:image(avatar),Rank:rank,Badge:image(badge)});
          break;
        }
        if(rows.length>=100)break;
      }
      return rows;
    })()
    """;

    async Task WatchRoster(Live room, CancellationTokenSource lifetime)
    {
        var ct=lifetime.Token;
        var host=new Canvas { IsHitTestVisible=false };
        var view=new WebView2 { Width=1280, Height=800, Opacity=0, IsHitTestVisible=false, IsTabStop=false };
        bool Active()=>!ct.IsCancellationRequested && current?.Live?.WebRID==room.WebRID && SideTabs.SelectedIndex==1;
        try
        {
            await Task.Delay(350,ct);
            if(!Active())return;
            host.Children.Add(view);
            Root.Children.Add(host);
            var env=await CoreWebView2Environment.CreateWithOptionsAsync(null,Path.Combine(App.Folder,"GuestLive"),null);
            if(!Active())return;
            var options=env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled=true;
            await view.EnsureCoreWebView2Async(env,options);
            if(!Active())return;
            var web=view.CoreWebView2;
            web.IsMuted=true;
            web.NewWindowRequested+=(_,e)=>e.Handled=true;
            web.DownloadStarting+=(_,e)=>e.Cancel=true;
            web.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            var url="https://live.douyin.com/"+room.WebRID;
            web.NavigationStarting+=(_,e)=>{
                if (!Uri.TryCreate(e.Uri,UriKind.Absolute,out var uri) || uri.GetLeftPart(UriPartial.Path).TrimEnd('/')!=url)
                    e.Cancel=true;
            };
            web.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.Media);
            foreach(var pattern in new[]{"*.flv*","*.m3u8*","*.ts?*","*.mp4*"})
                web.AddWebResourceRequestedFilter(pattern,CoreWebView2WebResourceContext.All);
            web.WebResourceRequested+=(_,e)=>e.Response=env.CreateWebResourceResponse(null,204,"No Content","");
            web.Navigate(url);
            long lastData=Environment.TickCount64;
            while(Active())
            {
                await Task.Delay(publicRoster.Length==0 ? 1000 : 10000,ct);
                if(!Active())break;
                var raw=await web.ExecuteScriptAsync(ReadPublicRoster);
                if(!Active())break;
                var rows=JsonSerializer.Deserialize<LiveViewer[]>(raw);
                if(rows is {Length:>0})
                {
                    publicRoster=rows;
                    lastData=Environment.TickCount64;
                    RenderAudience(room);
                }
                else if(Environment.TickCount64-lastData>20000)break;
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) {}
        catch(Exception ex) { DiagnosticsLog.Log($"live.roster result={DiagnosticsLog.Outcome(ex)}"); }
        finally
        {
            try { Root.Children.Remove(host); view.Close(); }
            catch(Exception ex) { DiagnosticsLog.Log($"live.roster.close result={DiagnosticsLog.Outcome(ex)}"); }
            if(rosterLifetime==lifetime)
            {
                StopRoster();
                if(current?.Live?.WebRID==room.WebRID && SideTabs.SelectedIndex==1)RenderAudience(room);
            }
            lifetime.Dispose();
        }
    }
}
