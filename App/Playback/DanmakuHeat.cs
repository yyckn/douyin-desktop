using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private const double MinimumHeatCommentsPerSecond = 0.3;
    internal bool ShowDanmakuHeat { get; set; } = true;
    // Replace a window on replay or seek. Only timestamps are needed for the graph.
    private readonly Dictionary<long, double[]> heatWindows = new();

    internal bool HasHeatWindow(long start) => heatWindows.ContainsKey(start);

    internal void SetHeatWindow(long start, Danmaku[] lines)
    {
        if (!ShowDanmakuHeat) return;
        heatWindows[start] = lines.Where(line => line.At >= start && !string.IsNullOrWhiteSpace(line.Text))
                                  .Select(line => line.At / Nanoseconds).ToArray();
        RedrawHeat();
    }

    private void ClearHeat()
    {
        heatWindows.Clear();
        SetHeatCurve(null);
    }

    private void SetHeatCurve(PathGeometry? geometry)
    {
        if (geometry == null && HeatCurve.Data == null) return;
        HeatCurve.Data = geometry;
        var visibility = Visible(geometry != null);
        if (HeatCurve.Visibility == visibility) return;
        HeatCurve.Visibility = visibility;
        UpdateRailInset();
    }

    private void RedrawHeat()
    {
        if (!ShowDanmakuHeat || duration <= 0 || !double.IsFinite(duration) || Album || LiveNow ||
            heatWindows.Values.Sum(times => times.Length) / duration < MinimumHeatCommentsPerSecond)
        {
            SetHeatCurve(null);
            return;
        }

        // Fixed normalized coordinates let XAML scale the path during a resize
        // without rebuilding it on every frame of the comments panel animation.
        int bins = (int)Math.Clamp(Math.Ceiling(duration * 2), 32, 144);
        var counts = new int[bins];
        int total = 0;
        foreach (var window in heatWindows.Values)
        foreach (var time in window)
        {
            if (time < 0 || time >= duration) continue;
            counts[Math.Min(bins - 1, (int)(time / duration * bins))]++;
            total++;
        }
        if (total / duration < MinimumHeatCommentsPerSecond) { SetHeatCurve(null); return; }

        // Smooth the histogram with a five-tap kernel. The extra endpoints
        // are on the baseline so the fill closes without a visible bottom stroke.
        int Count(int index) => (uint)index < bins ? counts[index] : 0;
        var heights = new double[bins + 2];
        for (int i = 0; i < bins; i++)
            heights[i + 1] = Count(i - 2) + 4 * Count(i - 1) + 6 * Count(i) + 4 * Count(i + 1) + Count(i + 2);
        var peak = heights.Max();
        Point Sample(int i) => new(Math.Clamp(i - .5, 0, bins) / bins * 1000, 24 * (1 - heights[i] / peak));
        // Shared tangents keep slopes continuous without overshooting the peaks.
        double Slope(int i)
        {
            if (i == 0 || i == heights.Length - 1) return 0;
            var a = Sample(i - 1);
            var b = Sample(i);
            var c = Sample(i + 1);
            double left = (b.Y - a.Y) / (b.X - a.X);
            double right = (c.Y - b.Y) / (c.X - b.X);
            return left * right <= 0 ? 0 : 2 * left * right / (left + right);
        }
        var figure = new PathFigure { StartPoint = Sample(0), IsClosed = false, IsFilled = true };
        for (int i = 1; i < heights.Length; i++)
        {
            var left = Sample(i - 1);
            var right = Sample(i);
            var dx = (right.X - left.X) / 3;
            figure.Segments.Add(new BezierSegment
            {
                Point1 = new(left.X + dx, left.Y + dx * Slope(i - 1)),
                Point2 = new(right.X - dx, right.Y - dx * Slope(i)),
                Point3 = right
            });
        }
        if (HeatCurve.Stroke is SolidColorBrush accent)
        {
            var color = accent.Color;
            HeatPeak.Color = color;
            color.A = 0;
            HeatBase.Color = color;
        }
        SetHeatCurve(new PathGeometry { Figures = { figure } });
    }
}
