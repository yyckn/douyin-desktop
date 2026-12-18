using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace MyDouyin;

public sealed partial class PlayerView
{
    private readonly record struct DanmakuLane(long ExitAt, double Speed)
    {
        public bool Available(long now, double width, double nextSpeed)
        {
            // A resize changes both the entry point and the speed. Leave a gap
            // at the right edge and keep it until the previous line exits.
            return ExitAt <= now || (ExitAt - now) * Math.Max(Speed, nextSpeed) / 1000 <= width - 32;
        }
    }
    private readonly DanmakuLane[] lanes = new DanmakuLane[160];
    private long bulletGeneration, frozenAt;
    private readonly Dictionary<Grid, AnimationController> bulletAnimations = new();

    private void FreezeBullets(bool freeze)
    {
        if (freeze == (frozenAt != 0)) return;
        if (freeze) frozenAt = Now;
        else
        {
            long elapsed = Now - frozenAt;
            for (int i=0; i<lanes.Length; i++)
                if (lanes[i].ExitAt > frozenAt)
                    lanes[i] = lanes[i] with { ExitAt = lanes[i].ExitAt + elapsed };
            frozenAt = 0;
        }
        foreach (var controller in bulletAnimations.Values)
            if (freeze) controller.Pause(); else controller.Resume();
    }
    private static string Time(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds))
        .ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss");

    private void Progress(double? overrideTime = null)
    {
        var seconds = overrideTime ?? position;
        var percent = duration > 0 ? Math.Clamp(seconds / duration, 0, 1) : 0;
        VideoTrack.Visibility=Elapsed.Visibility=Knob.Visibility=Markers.Visibility=Visible(!Album);
        AlbumTrack.Visibility=Visible(Album);
        if (Album)
        {
            int count=current!.Album!.Photos.Length;
            if (AlbumTrack.Children.Count!=count)
            {
                AlbumTrack.Children.Clear();
                AlbumTrack.ColumnDefinitions.Clear();
                for(int i=0;i<count;i++)
                {
                    AlbumTrack.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition());
                    var part=new Microsoft.UI.Xaml.Controls.Border { CornerRadius=new(2) };
                    Microsoft.UI.Xaml.Controls.Grid.SetColumn(part,i);
                    AlbumTrack.Children.Add(part);
                }
            }
            AlbumTrack.ColumnSpacing=Math.Min(4,Track.ActualWidth/(count*4));
            int active=Math.Min(count-1,(int)(seconds/PhotoSeconds));
            for(int i=0;i<count;i++)
                ((Microsoft.UI.Xaml.Controls.Border)AlbumTrack.Children[i]).Background=i<=active ? Elapsed.Background : VideoTrack.Background;
        }
        var x = Track.ActualWidth * percent;
        KnobLocation.X = x - 5.5;
        Elapsed.Width = x;
        ThinProgress.Width = Album ? 0 : Stage.ActualWidth * percent;
        var label = LiveNow ? "直播中" : $"{Time(seconds)} / {Time(duration)}";
        if (Clock.Text != label) Clock.Text = label;
    }

    private void TrackSized(object sender, SizeChangedEventArgs args)
    {
        RedrawChapters();
        Progress();
    }

    private void RedrawChapters()
    {
        Markers.Children.Clear();
        if (current == null || duration <= 0) return;
        foreach (var chapter in current.Chapters)
        {
            var x = chapter.At / Nanoseconds * Track.ActualWidth / duration;
            if (x <= 1 || x >= Track.ActualWidth - 1) continue;
            var dot = new Ellipse { Width = 5, Height = 5, Fill = new SolidColorBrush(Colors.White) };
            Canvas.SetLeft(dot, x - 2.5);
            Canvas.SetTop(dot, 9.5);
            Markers.Children.Add(dot);
        }
    }

    private double ToTime(PointerRoutedEventArgs e)
    {
        double fraction=Math.Clamp(e.GetCurrentPoint(Track).Position.X / Math.Max(1,Track.ActualWidth),0,1);
        if (!Album) return duration*fraction;
        int count=current!.Album!.Photos.Length;
        return Math.Min(count-1,(int)(fraction*count))*PhotoSeconds;
    }

    private void TrackPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(Track).Properties.IsLeftButtonPressed || duration <= 0) return;
        dragging = Track.CapturePointer(e.Pointer);
        TrackMoved(sender, e);
        e.Handled = true;
    }

    private void TrackMoved(object sender, PointerRoutedEventArgs e)
    {
        if (current == null || duration <= 0 || LiveNow) return;
        var seconds = ToTime(e);
        if (dragging) Progress(seconds);
        var chapter = current.Chapters.LastOrDefault(c => c.At <= seconds * Nanoseconds);
        PreviewText.Text = Album ? $"第 {(int)(seconds/PhotoSeconds)+1} 张 / 共 {current.Album!.Photos.Length} 张" : chapter == null ? Time(seconds) : $"{Time(seconds)}   {chapter.Title}";
        Tile.Visibility = Visible(ShowFrame(current.Thumbs, seconds));
        Preview.Visibility = Visibility.Visible;
        Preview.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var max = Math.Max(0, Stage.ActualWidth - Preview.DesiredSize.Width);
        PreviewLocation.X = Math.Clamp(e.GetCurrentPoint(Stage).Position.X - Preview.DesiredSize.Width / 2, 0, max);
    }

    private void TrackReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        Seek(ToTime(e));
        Track.ReleasePointerCapture(e.Pointer);
        Preview.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void TrackLost(object sender, PointerRoutedEventArgs e)
    {
        dragging = false;
        Preview.Visibility = Visibility.Collapsed;
        Progress();
    }

    private void TrackExited(object sender, PointerRoutedEventArgs e)
    {
        if (!dragging) Preview.Visibility = Visibility.Collapsed;
    }

    private bool ShowFrame(Frames? f, double seconds)
    {
        if (f == null || f.N < 1 || f.Cols < 1 || f.Rows < 1 || f.W < 1 || f.H < 1 ||
            (long)f.Cols * f.W > 8192 || (long)f.Rows * f.H > 8192) return false;
        var ns = (long)(seconds * Nanoseconds);
        int index;
        if (f.Times.Length > 0)
        {
            index = Array.BinarySearch(f.Times, ns);
            if (index < 0) index = ~index - 1;
        }
        else if (f.Interval > 0) index = (int)(ns / f.Interval);
        else return false;
        index = Math.Clamp(index, 0, f.N - 1);
        var perSheet = f.Cols * f.Rows;
        var sheetIndex = index / perSheet;
        if (sheetIndex >= f.URLs.Length || !Uri.TryCreate(f.URLs[sheetIndex], UriKind.Absolute, out var uri))
            return false;
        if (Sheet.Source is not BitmapImage bitmap || bitmap.UriSource != uri)
            Sheet.Source = new BitmapImage(uri);
        var scale = Math.Min(180d / f.W, 120d / f.H);
        Tile.Width = f.W * scale;
        Tile.Height = f.H * scale;
        TileClip.Rect = new Rect(0, 0, Tile.Width, Tile.Height);
        Sheet.Width = Tile.Width * f.Cols;
        Sheet.Height = Tile.Height * f.Rows;
        Canvas.SetLeft(Sheet, -Tile.Width * (index % f.Cols));
        Canvas.SetTop(Sheet, -Tile.Height * (index % perSheet / f.Cols));
        return true;
    }

    private void ClearBullets()
    {
        bulletGeneration++;
        foreach (var line in bulletAnimations.Keys)
            ElementCompositionPreview.GetElementVisual(line).StopAnimation("Translation.X");
        bulletAnimations.Clear();
        frozenAt = paused ? Now : 0;
        Comments.Children.Clear();
        Array.Clear(lanes);
    }

    // One text layout supplies the glyph mask for the outline and the shadow.
    // The visual tree moves with the line, without re-rendering text on each tick.
    private static void DrawDanmakuEffects(object sender, RoutedEventArgs args)
    {
        var line = (Grid)sender;
        line.Loaded -= DrawDanmakuEffects;
        var effects = (Grid)line.Children[0];
        var label = (TextBlock)line.Children[1];
        var mask = label.GetAlphaMask();
        var compositor = mask.Compositor;
        var outline = compositor.CreateMaskBrush();
        outline.Mask = mask;
        outline.Source = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(215, 0, 0, 0));
        var layer = compositor.CreateContainerVisual();
        var shadow = compositor.CreateDropShadow();
        shadow.Mask = mask;
        shadow.Color = Colors.Black;
        shadow.Opacity = .85f;
        shadow.BlurRadius = 3;
        shadow.Offset = new(.8f, 1.6f, 0);
        for (int i = 0; i < 8; i++)
        {
            var edge = compositor.CreateSpriteVisual();
            edge.Size = new((float)label.ActualWidth, (float)label.ActualHeight);
            var angle = i * (MathF.PI / 4);
            edge.Offset = new(.85f * MathF.Cos(angle), .85f * MathF.Sin(angle), 0);
            edge.Brush = outline;
            if (i == 0) edge.Shadow = shadow;
            layer.Children.InsertAtTop(edge);
        }
        ElementCompositionPreview.SetElementChildVisual(effects, layer);
    }

    // The compositor scrolls text without UI ticks.
    public void ShowDanmaku(string text)
    {
        if (paused || !DanmakuEnabled || current == null || string.IsNullOrWhiteSpace(text) ||
            Stage.ActualWidth <= 0 || Comments.Children.Count >= 45) return;
        var pitch=bulletSize*1.45+6;
        var count=Math.Clamp((int)((Stage.ActualHeight-Comments.Margin.Top)*areas[bulletArea]/100/pitch),1,lanes.Length);
        var viewport = Stage.ActualWidth;
        RefreshBulletRate();
        var velocity = Math.Max(95, viewport / 6)*bulletFactor;
        var now = Now;
        var lane = Array.FindIndex(lanes, 0, count, l => l.Available(now, viewport, velocity));
        if (lane < 0) return;
        var label = new TextBlock
        {
            Text = text.ReplaceLineEndings(" "), Foreground = new SolidColorBrush(Colors.White),
            MaxWidth = Math.Max(180, viewport), TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = bulletSize, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        label.FontFamily=bulletFont ?? (FontFamily)Application.Current.Resources["ContentControlThemeFontFamily"];
        var line = new Grid { Children = { new Grid(), label } };
        line.Loaded += DrawDanmakuEffects;
        line.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = line.DesiredSize.Width;
        var duration = TimeSpan.FromSeconds((viewport + width) / velocity);
        lanes[lane] = new(now + (long)Math.Ceiling(duration.TotalMilliseconds), velocity);
        Canvas.SetTop(line, 8 + lane * pitch);
        Comments.Children.Add(line);
        ElementCompositionPreview.SetIsTranslationEnabled(line, true);
        var visual = ElementCompositionPreview.GetElementVisual(line);
        var compositor = visual.Compositor;
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0, (float)viewport);
        animation.InsertKeyFrame(1, -(float)width, compositor.CreateLinearEasingFunction());
        animation.Duration = TimeSpan.FromSeconds(duration.TotalSeconds*bulletFactor);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var generation = bulletGeneration;
        visual.StartAnimation("Translation.X", animation);
        if (visual.TryGetAnimationController("Translation.X") is { } controller)
        {
            controller.PlaybackRate=(float)bulletFactor;
            bulletAnimations[line] = controller;
        }
        batch.Completed += (_, _) =>
        {
            // A completion may arrive after a seek, a new video, or window teardown.
            if (generation != bulletGeneration) return;
            bulletAnimations.Remove(line);
            Comments.Children.Remove(line);
        };
        batch.End();
    }
}
