namespace MyDouyin;

internal enum HdrPolicy { Auto, ToneMap, PreferSdr }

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

    // Sort ties only: never trade the requested resolution for a higher or
    // lower resolution just to change the transfer function.
    internal static Quality[] Tiers(Video video, HdrPolicy policy) =>
        video.Qualities.Where(q=>!string.IsNullOrWhiteSpace(q.URL))
            .OrderByDescending(q=>Rank(q.Name))
            .ThenBy(q=>string.IsNullOrEmpty(q.DynamicRange) != (policy==HdrPolicy.PreferSdr))
            .ToArray();

    // 智能 keeps the service's selected resolution. Prefer a matching
    // alternative only if there is one, without consuming another quality slot.
    internal static Quality? SmartVariant(Video video, Quality[] tiers, HdrPolicy policy)
    {
        if (tiers.Length==0) return null;
        string? size=Automatic(video);
        return tiers.FirstOrDefault(q=>q.Name==size &&
            (policy==HdrPolicy.PreferSdr ? string.IsNullOrEmpty(q.DynamicRange) : !string.IsNullOrEmpty(q.DynamicRange)));
    }

    internal static string Source(Video v,string preference,HdrPolicy policy=HdrPolicy.Auto)
    {
        if (v.Live!=null || v.Qualities.Length==0) return v.PlayURL;
        var tiers=Tiers(v,policy);
        int index=Resolve(preference, (string[])["智能", ..tiers.Select(q=>q.Name)]);
        return index==0 ? SmartVariant(v,tiers,policy)?.URL ?? v.PlayURL : tiers[index-1].URL;
    }
}
