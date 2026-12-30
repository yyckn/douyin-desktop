namespace MyDouyin;

internal static class Resolution
{
    internal static readonly string[] Choices = ["智能","最高","4K","2K","1080P","720P","540P"];

    internal static string? Automatic(Video video) =>
        video.Qualities.FirstOrDefault(q => q.URL.Length > 0 && q.URL == video.PlayURL)?.Name
        ?? FromSize(video.W,video.H);

    internal static string? FromSize(int w,int h)
    {
        var shortEdge=Math.Min(w,h);
        var longEdge=Math.Max(w,h);
        if (shortEdge<=0) return null;
        if (shortEdge>=2000 || longEdge>=3840) return "4K";
        if (shortEdge>=1400 || longEdge>=2560) return "2K";
        return shortEdge switch { >=1080=>"1080P", >=720=>"720P", >=540=>"540P", _=>$"{shortEdge}P" };
    }

    internal static int Rank(string name)
    {
        var label = name.ToUpperInvariant();
        if (label.IndexOf('P') is > 0 and var p && int.TryParse(label.AsSpan(0,p),out int pixels))
            return pixels;
        if (label.Contains("4K") || label.Contains("2160")) return 2160;
        if (label.Contains("2K") || label.Contains("1440")) return 1440;
        foreach (var n in new[]{1080,720,540,480,360,240})
            if (label.Contains(n.ToString())) return n;
        return label switch { "原画"=>2160, "蓝光"=>1080, "超清"=>720, "高清"=>540, "标清"=>360, _=>0 };
    }

    // The first entry is always the service's automatic stream.
    internal static int Resolve(string preference, string[] labels, bool live=false)
    {
        if (labels.Length < 2 || preference=="智能") return 0;
        int ceiling = preference=="最高" ? int.MaxValue : Rank(preference);
        int best=0, bestRank=0, lowest=0, lowestRank=int.MaxValue;
        for (int i=1;i<labels.Length;i++)
        {
            if (labels[i]==preference) return i;
            int rank=Rank(labels[i]);
            if (rank==0) continue;
            if (rank<lowestRank) {lowest=i;lowestRank=rank;}
            if (rank<=ceiling && rank>bestRank) {best=i;bestRank=rank;}
        }
        if (best!=0) return best;
        if (preference=="最高") return 1;
        return live && ceiling>0 ? lowest : 0;
    }

    internal static string Source(Video v,string preference)
    {
        if (preference=="智能" || v.Live!=null || v.Qualities.Length==0) return v.PlayURL;
        var streams=v.Qualities.Where(q=>!string.IsNullOrWhiteSpace(q.URL)).ToArray();
        int index=Resolve(preference, (string[])["智能", ..streams.Select(q=>q.Name)]);
        return index==0 ? v.PlayURL : streams[index-1].URL;
    }
}
