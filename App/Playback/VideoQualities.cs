namespace MyDouyin;

public sealed partial class Video
{
    // In-memory only. Reopening the same clip can prime the right swap chain
    // before decoding, without reusing a label for another URL or rendition.
    internal (string Url, string Range)? ObservedStream { get; set; }
}

public sealed partial class PlayerView
{
    internal HdrPolicy HdrPlayback { get; set; }
    private readonly Dictionary<string,string> streamRanges = new(StringComparer.Ordinal);
    private string? warmRoute, warmSource;

    // Only the same media address can reuse verified metadata. A loopback
    // prefix is an alias for its remote URL, not a new rendition.
    private string? MediaAddress(string? address) => address==warmRoute ? warmSource : address;
    private string? StreamRange(string? address) =>
        MediaAddress(address) is { } url ? streamRanges.GetValueOrDefault(url) : null;

    private void BuildVideoDefinitions(Video video, string? prefetched=null, string preference="智能")
    {
        definitions.Clear();
        streamRanges.Clear();
        warmRoute=warmSource=null;
        smartLabel=Resolution.Automatic(video);
        var tiers=Resolution.Tiers(video,HdrPlayback);
        var main=new List<string>();
        if (Resolution.SmartVariant(video,tiers,HdrPlayback) is { } smart)
        {
            main.Add(smart.URL);
            main.AddRange(smart.BackupURLs);
        }
        if (!string.IsNullOrWhiteSpace(video.PlayURL)) main.Add(video.PlayURL);
        main.AddRange(video.PlayBackupURLs);
        foreach (var tier in tiers)
        {
            string[] urls=[tier.URL, ..tier.BackupURLs];
            definitions.Add((tier.Name,urls));
            main.AddRange(urls);
            if (tier.DynamicRange is "HDR" or "HDR10" or "HLG" or "Dolby Vision")
                foreach (var link in urls)
                    if (!string.IsNullOrEmpty(link)) streamRanges[link]=tier.DynamicRange;
        }
        if (video.ObservedStream is { } known) SetStreamRange(known.Url,known.Range);
        definitions.Insert(0,("智能",main.Distinct().ToArray()));
        if (prefetched!=null)
        {
            int initial=Resolution.Resolve(preference, definitions.Select(d=>d.Name).ToArray());
            var stream=definitions[initial];
            warmRoute=prefetched;
            warmSource=stream.Urls.FirstOrDefault();
            definitions[initial]=(stream.Name,[prefetched,..stream.Urls]);
        }
    }

    private void SetStreamRange(string url, string range)
    {
        if (range=="SDR") streamRanges.Remove(url);
        else streamRanges[url]=range;
    }

    private void ObserveStreamRange(string url, string range)
    {
        // Media Foundation may only describe the SDR output or the base
        // layer. Never replace a known source transfer with that projection.
        if (mpvSelected && current!=null)
            current.ObservedStream=(url,range);
        else if (current?.ObservedStream is { } known && known.Url==url)
            range=known.Range;
        else if (range!="SDR" && streamRanges.GetValueOrDefault(url)=="Dolby Vision")
            range="Dolby Vision";
        SetStreamRange(url,range);
    }

    private static string HdrLabel(string? size,string format,bool toolbar)
    {
        string text=string.IsNullOrEmpty(size) ? "HDR" : $"{size} HDR";
        return toolbar || format=="HDR" ? text : $"{text} ({format})";
    }

    // The same size can occur more than once. Preserve the selected variant
    // across URL refresh, but never copy the old stream's color to a new URL.
    private void RefreshVideoDefinitions(Video fresh)
    {
        string size=definitions[quality].Name;
        string? range=StreamRange(activeAddress);
        BuildVideoDefinitions(fresh);
        int index=quality==0 ? 0 : definitions.FindIndex(1,d=>d.Name==size &&
            StreamRange(d.Urls.FirstOrDefault())==range);
        if (index<0) index=Resolution.Resolve(size,definitions.Select(d=>d.Name).ToArray());
        quality=index;
        if (selectedResolution is not ("智能" or "最高")) selectedResolution=definitions[index].Name;
    }
}
