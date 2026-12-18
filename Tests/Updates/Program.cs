using System.Net;
using System.Text.Json;
using System.Security.Cryptography;
using MyDouyin;

static void Check(bool pass)
{
    if(!pass)throw new Exception("Update check failed");
}

var signed=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"signed.json"));
using var doc=JsonDocument.Parse(signed);
var release=UpdateSources.VerifyManifest(doc.RootElement,false);
Check(release.Tag=="1.3.0" && release.Size==84370043);
var envelope=JsonSerializer.Deserialize<Dictionary<string,string>>(signed)!;
var data=Convert.FromBase64String(envelope["payload"]);
data[10]^=1;
envelope["payload"]=Convert.ToBase64String(data);
foreach(var invalid in new[]{(doc.RootElement,true),(JsonSerializer.SerializeToElement(envelope),false)})
{
    try { UpdateSources.VerifyManifest(invalid.Item1,invalid.Item2);throw new Exception("Accepted invalid manifest"); }
    catch(InvalidDataException){}
}

var fallback=new UpdateSources(new HttpClient(new Mock((req,_)=>Task.FromResult(
    req.RequestUri!.AbsoluteUri==UpdateSources.Cnb+"updates/stable.json"
        ? new HttpResponseMessage { Content=new StringContent(signed) }
        : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))));
Check(await fallback.Find(true,UpdateOrigin.Github,default)==release);

var hosts=new List<string>();
var mirror=new UpdateSources(new HttpClient(new Mock((req,_)=>{
    hosts.Add(req.RequestUri!.Host);
    return Task.FromResult(new HttpResponseMessage{Content=new StringContent(signed)});
})));
Check(await mirror.Find(false,UpdateOrigin.Cnb,default)==release);
Check(hosts.SequenceEqual(["cnb.cool"]));

byte[] content=[1,2,3];
release=release with{Size=3,Hash=Convert.ToHexString(SHA256.HashData(content))};
var github=new UpdateSources(new HttpClient(new Mock((req,_)=>Task.FromResult(new HttpResponseMessage{
    Content=new StringContent(JsonSerializer.Serialize(new[]{new {
        tag_name=release.Tag,prerelease=true,draft=false,
        assets=new[]{new {name=release.Name,browser_download_url=release.Github,size=3,digest="sha256:"+release.Hash}}
    }}))
}))));
Check(await github.Find(false,UpdateOrigin.Github,default)==null);
Check(await github.Find(true,UpdateOrigin.Github,default)==(release with{Preview=true}));
Check(await github.Find(true,UpdateOrigin.Cnb,default)==(release with{Preview=true}));

foreach(string reason in new[]{"timeout","tamper","truncated","unavailable"})
{
    int calls=0;
    var sources=new UpdateSources(new HttpClient(new Mock((req,token)=>{
        calls++;
        if(req.RequestUri!.AbsoluteUri==release.Mirror)
        {
            if(reason=="timeout")throw new TaskCanceledException();
            if(reason=="unavailable")throw new HttpRequestException();
            return Task.FromResult(new HttpResponseMessage{Content=new ByteArrayContent(reason=="tamper"?[1,2,4]:[1,2])});
        }
        Check(req.RequestUri!.AbsoluteUri==release.Github);
        return Task.FromResult(new HttpResponseMessage {Content=new ByteArrayContent(content)});
    })));
    string file=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".tmp");
    try
    {
        await sources.Download(release,UpdateOrigin.Cnb,file,new Progress<(string,long)>(),default);
        Check(calls==2 && File.ReadAllBytes(file).SequenceEqual(content));
    }
    finally { File.Delete(file); }
}
Console.WriteLine("PASS: signed manifest, tampering, channel isolation, GitHub fallback, download retry and integrity");

sealed class Mock(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> respond):HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>respond(request,token);
}
