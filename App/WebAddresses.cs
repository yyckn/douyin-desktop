using System.Text;
using System.Text.RegularExpressions;

namespace MyDouyin;

public sealed record CommentLink(int Start, int End, int Kind, string Target);

internal static class WebAddresses
{
    internal readonly record struct Part(string Text, Uri? Address=null, CommentLink? Extra=null);
    readonly record struct Range(int Start,int End,Uri? Address,CommentLink? Extra);

    // Only infer a scheme for recognizable web domains. Don't turn timestamps,
    // filenames, user handles, or the domain part of an email into buttons.
    static readonly Regex Start = new(
        @"https?://|www\.|(?:[a-z0-9][a-z0-9-]*\.)+(?:com|net|org|gov|edu|info|biz|xyz|top|shop|cloud|tech|app|dev|pro|vip|site|online|link|wiki|cn|io|co|me|tv|cc|ai|im|gg|uk|us|jp|hk|tw|de|ru)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    static Uri? Http(string value)
    {
        if (value.Length>8192 || value.Contains('\\') || value.Any(char.IsControl) ||
            !Uri.TryCreate(value,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length!=0 || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return null;
        return uri;
    }

    static bool Stop(char c) => char.IsWhiteSpace(c) || char.IsControl(c) ||
        "<>\"“”‘’。，！？、；：（）《》「」【】『』…\u200B\u202A\u202B\u202C\u202D\u202E\u2066\u2067\u2068\u2069".Contains(c);

    static IEnumerable<Range> Detect(string text)
    {
        int consumed=0;
        foreach(Match match in Start.Matches(text))
        {
            int start=match.Index, end=start+match.Length;
            if(start<consumed)continue;
            bool scheme=match.ValueSpan.EndsWith("://");
            if(start>0 && (char.IsAsciiLetterOrDigit(text[start-1]) || "@_./\\-".Contains(text[start-1]))) continue;
            if(!scheme && !match.ValueSpan.EndsWith(".") && end<text.Length &&
                (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '-' or '_')) continue;
            int round=0,square=0,brace=0;
            bool host=true;
            while(end<text.Length && !Stop(text[end]))
            {
                char c=text[end];
                // Preserve Chinese paths, but stop at prose after an ASCII
                // domain, and keep adjacent Douyin [emoji] tokens intact.
                if(c is '/' or '?' or '#')host=false;
                if(host && c is >= '\u3400' and <= '\u9fff' && end-start>=3 &&
                    char.IsAsciiLetter(text[end-1]) && char.IsAsciiLetter(text[end-2]) &&
                    text.AsSpan(start,end-start).Contains('.'))break;
                if(c=='[' && end+1<text.Length && text[end+1] is >= '\u3400' and <= '\u9fff')break;
                if(c=='(')round++;
                if(c=='[')square++;
                if(c=='{')brace++;
                if(c==')' && --round<0 || c==']' && --square<0 || c=='}' && --brace<0)break;
                end++;
            }
            consumed=end;
            while(end>start && ".,!?;:'".Contains(text[end-1]))end--;
            if(end<=start+match.Length && (scheme || match.ValueSpan.EndsWith(".")))continue;
            if(end-start>8192)continue;
            var raw=text[start..end];
            if(Http(scheme ? raw : "https://"+raw) is {} address)
                yield return new(start,end,address,null);
        }
    }

    // Explicit URLs win over overlapping search highlights, #tags and @names.
    // The Go client uses UTF-8 byte offsets; WinUI and regex use UTF-16.
    internal static IEnumerable<Part> Split(string text,IEnumerable<CommentLink>? extras=null)
    {
        if(text.Length==0)yield break;
        var ranges=text.Contains('.') || text.Contains("://") ? Detect(text).ToList() : [];
        if(extras!=null)
        {
            var urls=ranges.Count;
            byte[]? bytes=null;
            int previous=0,chars=0,url=0;
            foreach(var mark in extras)
            {
                bytes??=Encoding.UTF8.GetBytes(text);
                if(mark.Start<previous || mark.End<=mark.Start || mark.End>bytes.Length ||
                    (bytes[mark.Start]&0xc0)==0x80 || (mark.End<bytes.Length && (bytes[mark.End]&0xc0)==0x80))continue;
                int start=chars+Encoding.UTF8.GetCharCount(bytes,previous,mark.Start-previous);
                chars=start+Encoding.UTF8.GetCharCount(bytes,mark.Start,mark.End-mark.Start);
                previous=mark.End;
                while(url<urls && ranges[url].End<=start)url++;
                if(url<urls && ranges[url].Start<chars)continue;
                if(mark.Kind==2)
                {
                    if(Http(mark.Target) is {} target) ranges.Add(new(start,chars,target,null));
                }
                else if(mark.Kind is 1 or 4) ranges.Add(new(start,chars,null,mark));
            }
            if(urls>0 && ranges.Count>urls)ranges.Sort((a,b)=>a.Start.CompareTo(b.Start));
        }
        int cursor=0;
        foreach(var range in ranges)
        {
            if(range.Start>cursor)yield return new(text[cursor..range.Start]);
            yield return new(text[range.Start..range.End],range.Address,range.Extra);
            cursor=range.End;
        }
        if(cursor<text.Length)yield return new(text[cursor..]);
    }
}
