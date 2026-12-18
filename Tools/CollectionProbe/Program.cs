using System.IO;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;

class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var host=new Form { Width=880,Height=500,Opacity=0,ShowInTaskbar=false };
        host.Shown+=async (_,_)=>{
            try { await Probe(host,args.FirstOrDefault() ?? "电脑"); }
            catch(Exception e) { Console.WriteLine(e.HResult==unchecked((int)0x8007139F)?"Close the desktop application before retrying this separate WebView2 host.":$"{e.GetType().Name} {e.HResult:X}"); Environment.ExitCode=1; }
            finally { host.Close(); }
        };
        Application.Run(host);
    }

    static async Task Probe(Form host,string keyword)
    {
        var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MyDouyin.WinUI");
        using var settings=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"settings.json")));
        var profile=settings.RootElement.EnumerateObject().Single(x=>x.Name.Equals("Active",StringComparison.OrdinalIgnoreCase)).Value.GetString();
        if(profile!="" && !Guid.TryParseExact(profile,"N",out _)) throw new InvalidDataException();
        var folder=Path.Combine(root,"Official"+profile);
        if(!Directory.Exists(folder)) throw new DirectoryNotFoundException();
        var env=await CoreWebView2Environment.CreateAsync(null,folder);
        var controller=await env.CreateCoreWebView2ControllerAsync(host.Handle);
        try
        {
            controller.Bounds=host.ClientRectangle;
            var web=controller.CoreWebView2;
            web.IsMuted=true;
            web.NewWindowRequested+=(_,e)=>e.Handled=true;
            web.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            web.Navigate("https://www.douyin.com/user/self?showTab=favorite_collection");
            var script=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"collection.js"));
            async Task<JsonElement> Read(string action)
            {
                var response=await web.ExecuteScriptAsync($"({script})({JsonSerializer.Serialize(action)},{JsonSerializer.Serialize(keyword)})");
                return JsonSerializer.Deserialize<JsonElement>(response);
            }
            async Task<Dictionary<string,JsonElement>> WaitForCards(bool searching,HashSet<string> previous)
            {
                var batch=new Dictionary<string,JsonElement>();
                int stable=0;
                for(int i=0;i<24;i++)
                {
                    await Task.Delay(500);
                    var state=await Read("read");
                    if(state.GetProperty("status").GetString()!="ready" ||
                       state.GetProperty("searching").GetBoolean()!=searching) continue;
                    int count=batch.Count;
                    var cards=state.GetProperty("rows").EnumerateArray().ToArray();
                    if(previous.Count>0 && !cards.Any(x=>!previous.Contains(x.GetProperty("id").GetString()!))) continue;
                    foreach(var card in cards)
                        batch[card.GetProperty("id").GetString()!]=card;
                    stable=batch.Count==count?stable+1:0;
                    if(batch.Count>0 && stable>=4) break;
                }
                return batch;
            }

            var before=await WaitForCards(false,new());
            Console.WriteLine($"Initial cards: {before.Count}");
            if(before.Count==0) throw new InvalidOperationException("Collection unavailable");
            await Read("search");
            var first=await WaitForCards(true,before.Keys.ToHashSet());
            if(first.Count==0) throw new InvalidOperationException("No distinct result set observed");
            void Report(string phase,Dictionary<string,JsonElement> rows)
            {
                var titles=rows.Values.Select(x=>x.GetProperty("title").GetString()!).ToArray();
                var covers=rows.Values.Count(x=>x.GetProperty("cover").GetString()!.StartsWith("https://"));
                Console.WriteLine($"{phase}: unique={rows.Count}, new={rows.Keys.Except(before.Keys).Count()}, titles={titles.Count(t=>t.Length>0)}, literal={titles.Count(t=>t.Contains(keyword))}, covers={covers}");
            }
            Report("Search",first);
            var seen=first.Keys.ToHashSet();
            for(int page=1;page<=2;page++)
            {
                var scroll=await Read("next");
                var next=await WaitForCards(true,seen);
                int added=next.Keys.Except(seen).Count();
                Console.WriteLine($"Scroll {page}: added={added}, moved={scroll.GetProperty("moved")}");
                if(added==0) { Console.WriteLine("Further pagination not demonstrated"); break; }
                seen.UnionWith(next.Keys);
                Report("After scroll",next);
            }
        }
        finally { controller.Close(); }
    }
}
