using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyDouyin;

internal sealed record Release(Version Number,string Tag,string Name,long Size,string Hash,bool Preview)
{
    public string Github => $"https://github.com/yyckn/douyin-desktop/releases/download/{Tag}/{Name}";
    public string Mirror => UpdateSources.Cnb+$"{Tag}/{Name}";
}

internal sealed class UpdateSources(HttpClient http)
{
    internal const string Cnb="https://cnb.cool/yyckn/douyin-desktop/-/releases/download/";
    const string Github="https://api.github.com/repos/yyckn/douyin-desktop/releases?per_page=100";

    static Release? Parse(string tag,string name,long size,string hash,bool preview)
    {
        var match=Regex.Match(tag,@"\A[vV]?([0-9]+\.[0-9]+\.[0-9]+)(?:[-+][a-zA-Z0-9._-]+)?\z");
        if(!match.Success || !Version.TryParse(match.Groups[1].Value,out var version) ||
            size is <=0 or >512*1024*1024 || !Regex.IsMatch(hash,@"\A[0-9a-fA-F]{64}\z")) return null;
        if(name!=$"Douyin_Desktop-Setup-v{version}-x64.exe" &&
           name!=$"Douyin_Desktop-Setup-v{tag.TrimStart('v','V')}-x64.exe")return null;
        return new(version,tag,name,size,hash,preview);
    }

    internal static Release VerifyManifest(JsonElement envelope,bool preview)
    {
        var payload=envelope.GetProperty("payload").GetBytesFromBase64();
        var signature=envelope.GetProperty("signature").GetBytesFromBase64();
        using var key=ECDsa.Create();
        using var reader=new StreamReader(typeof(UpdateSources).Assembly.GetManifestResourceStream("MyDouyin.UpdateKey")!);
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(reader.ReadToEnd()),out _);
        if(!key.VerifyData(payload,signature,HashAlgorithmName.SHA256))
            throw new InvalidDataException("更新清单签名无效");
        using var json=JsonDocument.Parse(payload);
        var d=json.RootElement;
        if(d.GetProperty("preview").GetBoolean()!=preview)throw new InvalidDataException("更新通道不匹配");
        return Parse(d.GetProperty("tag").GetString()!,d.GetProperty("name").GetString()!,
            d.GetProperty("size").GetInt64(),d.GetProperty("sha256").GetString()!,preview)
            ?? throw new InvalidDataException("更新清单无效");
    }

    static Release? ReadGithub(JsonElement list,bool includePreview)
    {
        Release? best=null;
        foreach(var item in list.EnumerateArray())
        {
            bool preview=item.GetProperty("prerelease").GetBoolean();
            if(item.GetProperty("draft").GetBoolean() || preview && !includePreview)continue;
            var tag=item.GetProperty("tag_name").GetString()??"";
            foreach(var a in item.GetProperty("assets").EnumerateArray())
            {
                if(!a.TryGetProperty("digest",out var d) || d.GetString() is not string digest ||
                    !digest.StartsWith("sha256:",StringComparison.Ordinal))continue;
                var candidate=Parse(tag,a.GetProperty("name").GetString()??"",a.GetProperty("size").GetInt64(),digest[7..],preview);
                if(candidate==null || a.GetProperty("browser_download_url").GetString()!=candidate.Github)continue;
                if(best==null || candidate.Number>best.Number || candidate.Number==best.Number && best.Preview && !preview)
                    best=candidate;
            }
        }
        return best;
    }

    async Task<Release?> Query(string url,bool preview,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.UserAgent.ParseAdd("Douyin-Desktop/1.0");
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(url==Github ? 8*1024*1024 : 8192,timeout.Token).ConfigureAwait(false);
        using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
        return url==Github ? ReadGithub(json.RootElement,preview) : VerifyManifest(json.RootElement,preview);
    }

    public async Task<Release?> Find(bool preview,CancellationToken token)
    {
        // Prefer GitHub when available so a withdrawn release isn't installed from a stale mirror.
        try { return await Query(Github,preview,token).ConfigureAwait(false); }
        catch(Exception ex) when(!token.IsCancellationRequested){Debug.WriteLine(ex.Message);}
        var stable=await Query(Cnb+"updates/stable.json",false,token).ConfigureAwait(false);
        if(!preview)return stable;
        try
        {
            var next=await Query(Cnb+"updates/preview.json",true,token).ConfigureAwait(false);
            return next!=null && (stable==null || next.Number>stable.Number) ? next : stable;
        }
        // A missing or invalid preview must not suppress a valid signed stable update.
        catch(Exception ex) when(!token.IsCancellationRequested){Debug.WriteLine(ex.Message);return stable;}
    }

    async Task<bool> Probe(string url,CancellationToken token)
    {
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.Range=new(0,65535);
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await input.ReadExactlyAsync(new byte[65536],token).ConfigureAwait(false);
            return true;
        }
        catch(Exception){return false;}
    }

    async Task<bool> PreferMirror(Release release,CancellationToken token)
    {
        using var probe=CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(TimeSpan.FromSeconds(4));
        var mirror=Probe(release.Mirror,probe.Token);
        var github=Probe(release.Github,probe.Token);
        var first=await Task.WhenAny(mirror,github).ConfigureAwait(false);
        probe.Cancel();
        bool succeeded=await first.ConfigureAwait(false);
        return first==mirror ? succeeded : !succeeded;
    }

    public async Task Download(Release release,int preference,string file,IProgress<(string Source,long Bytes)> progress,CancellationToken token)
    {
        bool mirror=preference==1 || preference!=2 && await PreferMirror(release,token).ConfigureAwait(false);
        for(int attempt=0;attempt<3;attempt++,mirror=!mirror)
        {
            token.ThrowIfCancellationRequested();
            string source=mirror?"CNB":"GitHub";
            progress.Report((source,0));
            try
            {
                await Transfer(release,mirror?release.Mirror:release.Github,file,
                    n=>progress.Report((source,n)),token).ConfigureAwait(false);
                return;
            }
            catch(Exception ex) when(attempt<2 && !token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
            {
                Debug.WriteLine($"{source}: {ex.Message}");
                File.Delete(file);
                if(attempt==1)await Task.Delay(800,token).ConfigureAwait(false);
            }
        }
    }

    async Task Transfer(Release r,string url,string file,Action<long> report,CancellationToken token)
    {
        using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(12000);
        using var response=await http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,idle.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if(response.Content.Headers.ContentLength is long length && length!=r.Size)
            throw new InvalidDataException("安装包大小不符");
        await using var input=await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        await using var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[131072];
        long bytes=0,last=0;
        while(true)
        {
            idle.CancelAfter(12000);
            int count=await input.ReadAsync(buffer,idle.Token).ConfigureAwait(false);
            if(count==0)break;
            bytes+=count;
            if(bytes>r.Size)throw new InvalidDataException("安装包大小不符");
            hash.AppendData(buffer,0,count);
            await output.WriteAsync(buffer.AsMemory(0,count),token).ConfigureAwait(false);
            if(Environment.TickCount64-last<600)continue;
            last=Environment.TickCount64;
            report(bytes);
        }
        if(bytes!=r.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(r.Hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包校验失败");
    }
}
