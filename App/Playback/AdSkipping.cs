using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private AdDetector? adDetector;
    private double adDuration = -1;
    private AdSegment[] adSegments = [];
    private readonly HashSet<AdSegment> handledAds = [];
    private Grid? adBands;
    private Thumb? seekThumb;

    private void ClearAdSegments()
    {
        adDetector = null;
        adDuration = -1;
        handledAds.Clear();
        if (adSegments.Length == 0) return;
        adSegments = [];
        DrawAdBands(adBands);
        DrawAdBands(ThinAdBands);
    }

    private void UpdateAdSegments()
    {
        bool resized = adDuration != duration;
        adDuration = duration;
        var segments = adDetector!.Detect(duration);
        if (segments.Length == 0 && adSegments.Length == 0) return;
        if (!resized && adSegments.SequenceEqual(segments)) return;
        adSegments = segments;
        AttachAdBands();
        DrawAdBands(adBands);
        DrawAdBands(ThinAdBands);
    }

    // Put the gray regions above the native track but behind its draggable thumb.
    private void AttachAdBands()
    {
        if (adSegments.Length == 0 || seekThumb is not { } thumb || adBands != null ||
            VisualTreeHelper.GetParent(thumb) is not Grid track) return;
        adBands = new Grid
        {
            IsHitTestVisible = false, Margin = new(thumbInset, 0, thumbInset, 0),
            Height = 4, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumnSpan(adBands, Math.Max(1, track.ColumnDefinitions.Count));
        Grid.SetRowSpan(adBands, Math.Max(1, track.RowDefinitions.Count));
        track.Children.Insert(track.Children.IndexOf(thumb), adBands);
    }

    private void DrawAdBands(Grid? bands)
    {
        if (bands == null) return;
        bands.Children.Clear();
        bands.ColumnDefinitions.Clear();
        if (adSegments.Length == 0) return;
        var gray = new SolidColorBrush(Color.FromArgb(255, 146, 146, 146));
        void Span(double seconds) => bands.ColumnDefinitions.Add(new() { Width = new(seconds, GridUnitType.Star) });
        double last = 0;
        foreach (var segment in adSegments)
        {
            Span(segment.Start - last);
            Span(segment.End - segment.Start);
            var band = new Border { Background = gray };
            Grid.SetColumn(band, bands.ColumnDefinitions.Count - 1);
            bands.Children.Add(band);
            last = segment.End;
        }
        Span(duration - last);
    }

    private void SkipAdIfNeeded()
    {
        if (adSegments.Length == 0 || !ready || SwipeActive ||
            (mpv == 0 && player?.PlaybackSession.CanSeek != true)) return;
        foreach (var segment in adSegments)
        {
            if (position < segment.Start) break;
            if (position >= segment.End - .5) continue;
            // A seek completes asynchronously. Re-scanning the next window can also
            // shift a boundary. Never repeatedly pull the viewer out of the same ad.
            foreach (var done in handledAds)
                if (done.End > segment.Start && done.Start < segment.End) return;
            handledAds.Add(segment);
            var target = Math.Min(duration - .1, segment.End);
            var skipped = target - position;
            Seek(target, 0);
            Hint($"已跳过约 {Math.Ceiling(skipped)} 秒广告");
            break;
        }
    }
}
