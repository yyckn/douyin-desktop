namespace MyDouyin;

internal readonly record struct AdSegment(double Start, double End)
{
    internal bool Contains(double seconds) => seconds >= Start && seconds < End;
}

// Time is in seconds here. Keep only keyword hits, never a second copy of the comments.
internal sealed class AdDetector
{
    private const double Window = 10, MaxSegment = 90;
    private enum Keyword { None, Reaction, Skip, Unlike, Ad, Brand }
    private readonly record struct Hit(double At, Keyword Kind);
    private readonly record struct Boundary(double At, bool Ad, bool Resume);
    private readonly Dictionary<long, Hit[]> windows = [];
    private readonly Boundary[] chapters;
    private readonly bool tagged;

    internal AdDetector(Video video)
    {
        tagged = System.Text.RegularExpressions.Regex.IsMatch(video.Desc,
            @"#(?:爱回收严选|转转二手机|转转回收|转转|回收平台|抖音商城|广告)(?![\p{L}\p{N}_])");
        chapters = video.Chapters.Select(c =>
        {
            bool resume = c.Title.Contains("广告结束") || c.Title.Contains("正片开始") ||
                          c.Title.Contains("回到正片") || c.Title.Contains("继续正片");
            bool ad = !resume && (Classify(c.Title) is Keyword.Ad or Keyword.Brand ||
                       c.Title.Contains("赞助") || c.Title.Contains("恰饭") || c.Title.Contains("商业推广"));
            return new Boundary(c.At / 1e9, ad, resume);
        }).OrderBy(c => c.At).ToArray();
    }

    private static Keyword Classify(string text)
    {
        if (text.Contains("广告结束") || text.Contains("没有广告") || text.Contains("无广告") ||
            text.Contains("不是广告")) return Keyword.None;
        if (text.Contains("广告")) return Keyword.Ad;
        if (text.Contains("转转") || text.Contains("爱回收") || text.Contains("抖音商城") ||
            text.Contains("回收平台")) return Keyword.Brand;
        if (text.Contains("你赞没了") || text.Contains("撤回一个赞")) return Keyword.Unlike;
        if (text.Contains("跳过")) return Keyword.Skip;
        if (text.Contains("杀人了") || text.Contains("打人了") || text.Contains("有杀气"))
            return Keyword.Reaction;
        return Keyword.None;
    }

    internal bool Replace(long start, Danmaku[] lines)
    {
        var hits = lines.Where(d => d.At >= start && !string.IsNullOrEmpty(d.Text))
            .Select(d => new Hit(d.At / 1e9, Classify(d.Text)))
            .Where(h => h.Kind != Keyword.None).Distinct().ToArray();
        if (hits.Length == 0) return windows.Remove(start);
        windows[start] = hits;
        return true;
    }

    internal AdSegment[] Detect(double duration)
    {
        if (!double.IsFinite(duration) || duration <= 0 || windows.Count == 0) return [];
        var hits = windows.Values.SelectMany(w => w).Where(h => h.At < duration).OrderBy(h => h.At).ToArray();
        var result = new List<AdSegment>();
        // Sliding windows also catch bursts straddling two 32-second API responses.
        int left = 0, chapter = -1, ads = 0, skips = 0, brands = 0, unlikes = 0;
        void Count(Keyword kind, int delta)
        {
            if (kind == Keyword.Ad) ads += delta;
            if (kind == Keyword.Skip) skips += delta;
            if (kind == Keyword.Brand) brands += delta;
            if (kind == Keyword.Unlike) unlikes += delta;
        }
        for (int right = 0; right < hits.Length; right++)
        {
            Count(hits[right].Kind, 1);
            while (hits[right].At - hits[left].At > Window) Count(hits[left++].Kind, -1);
            int count = right - left + 1;
            if (count < 3) continue;
            double first = hits[left].At, last = hits[right].At;
            while (chapter + 1 < chapters.Length && chapters[chapter + 1].At <= first + 1) chapter++;
            bool labeled = chapter >= 0 && chapters[chapter].Ad && first - chapters[chapter].At <= 20;
            // Without supporting metadata, require stronger evidence than a repeated
            // brand name, generic reactions or a request to skip an intro.
            bool strong = ads >= 2 || unlikes >= 3 || (ads + brands >= 1 && skips + unlikes >= 1) ||
                          (skips + unlikes >= 2 && count > skips);
            if (!labeled && !tagged && (count < 5 || !strong)) continue;

            double start = Math.Max(0, first - 1.5), end = last + 4;
            bool aligned = chapter >= 0 && !chapters[chapter].Resume && first - chapters[chapter].At <= 4;
            if (labeled || aligned) start = Math.Max(0, chapters[chapter].At);
            if (chapter + 1 < chapters.Length)
            {
                var next = chapters[chapter + 1];
                if (next.At > start && next.At - start <= MaxSegment &&
                    (labeled || next.Resume || (aligned && next.At <= last + 30) || next.At <= end))
                    end = next.At;
            }
            end = Math.Min(end, duration);
            if (result.Count > 0 && start <= result[^1].End + 1)
            {
                start = result[^1].Start;
                end = Math.Max(end, result[^1].End);
                result.RemoveAt(result.Count - 1);
            }
            result.Add(new(start, end));
        }
        // Avoid skipping a whole short clip or a sustained discussion about ads.
        return result.Where(s => s.End - s.Start >= 2 && s.End - s.Start <= MaxSegment &&
                                 s.End - s.Start < duration * .8).ToArray();
    }
}
