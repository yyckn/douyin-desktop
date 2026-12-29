using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyDouyin;

internal static class ReleaseNotesSource
{
    const string Repo="yyckn/douyin-desktop";
    static readonly HttpClient Client=new(){Timeout=TimeSpan.FromSeconds(7),MaxResponseContentBufferSize=2*1024*1024};

    static async Task<string> Get(string url,Version version,CancellationToken token)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.UserAgent.ParseAdd($"Douyin-Desktop/{version}");
        using var response=await Client.SendAsync(request,token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    }

    internal static async Task<string> Fetch(Version version,string folder,CancellationToken token)
    {
        string markdown;
        try
        {
            var json=await Get($"https://api.github.com/repos/{Repo}/releases/tags/{version}",version,token).ConfigureAwait(false);
            using var doc=JsonDocument.Parse(json);
            if(doc.RootElement.ValueKind!=JsonValueKind.Object || !doc.RootElement.TryGetProperty("body",out var body)
                || body.ValueKind!=JsonValueKind.String || string.IsNullOrWhiteSpace(body.GetString()))
                throw new InvalidDataException();
            markdown=body.GetString()!;
        }
        catch(Exception ex) when(!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            var html=await Get($"https://github.com/{Repo}/releases/tag/{version}",version,token).ConfigureAwait(false);
            markdown=ParsePage(html);
        }
        try
        {
            Directory.CreateDirectory(folder);
            string path=Path.Combine(folder,version+".md");
            await File.WriteAllTextAsync(path+".tmp",markdown,token).ConfigureAwait(false);
            File.Move(path+".tmp",path,true);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
        return markdown;
    }

    // Only extract the release body, never navigation, assets or executable HTML.
    internal static string ParsePage(string html)
    {
        int start=html.IndexOf("data-test-selector=\"body-content\"",StringComparison.Ordinal);
        int end=start<0 ? -1 : html.IndexOf("class=\"Box-footer",start,StringComparison.Ordinal);
        if(end<0 || end-start>256*1024)throw new InvalidDataException();
        string text=html[start..end];
        int first=text.IndexOf('>');
        int last=text.LastIndexOf("</div>",StringComparison.Ordinal);
        if(first<0 || last<=first)throw new InvalidDataException();
        text=text[(first+1)..last];
        text=Regex.Replace(text,@"<svg\b[^>]*>.*?</svg>","",RegexOptions.Singleline);
        text=Regex.Replace(text,@"<p class=""markdown-alert-title"">(\w+)</p>","> [!$1]\n");
        text=Regex.Replace(text,@"<a [^>]*?href=""(https://[^""\s]+)""[^>]*>(.*?)</a>","[$2]($1)");
        text=Regex.Replace(text,@"<h([1-6])\b[^>]*>",m=>"\n"+new string('#',m.Groups[1].Value[0]-'0')+" ");
        text=Regex.Replace(text,@"<li\b[^>]*>","\n- ");
        text=Regex.Replace(text,@"</(?:li|p|h[1-6])>|<br\s*/?>","\n");
        text=WebUtility.HtmlDecode(Regex.Replace(text,@"<[^>]*>",""));
        text=string.Join("\n",text.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries));
        return text.Length>0 ? text : throw new InvalidDataException();
    }
}
