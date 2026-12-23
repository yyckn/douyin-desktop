using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
    private readonly Dictionary<FrameworkElement, AnimationController> bulletAnimations = new();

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

    private uint? timelinePointer;
    private bool dragging => timelinePointer.HasValue;
    private bool syncingSlider, seekPending;
    private double thumbInset;

    private void InitializeTimeline()
    {
        // Slider and its Thumb handle the pointer events before the parent sees them.
        Track.AddHandler(PointerPressedEvent, new PointerEventHandler(TrackPressed), true);
        Track.AddHandler(PointerMovedEvent, new PointerEventHandler(TrackMoved), true);
        Track.AddHandler(PointerReleasedEvent, new PointerEventHandler(TrackReleased), true);
        Track.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(TrackLost), true);
        Track.AddHandler(PointerCanceledEvent, new PointerEventHandler(TrackLost), true);
        SeekSlider.ValueChanged += SeekValueChanged;
    }

    private void SeekSliderLoaded(object sender, RoutedEventArgs args)
    {
        if (VisualTreeHelper.GetChildrenCount(SeekSlider)>0 &&
            VisualTreeHelper.GetChild(SeekSlider,0) is FrameworkElement template &&
            template.FindName("HorizontalThumb") is Thumb thumb)
        {
            thumbInset=thumb.Width/2;
            DrawBuffer();
            HeatCurve.Margin = new(Track.Margin.Left,0,Track.Margin.Right,HeatCurve.Margin.Bottom);
            RedrawChapters();
        }
    }

    private void SeekValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (syncingSlider || dragging || seekPending || current==null || Album || LiveNow || duration<=0) return;
        // A click can change Value before PointerPressed bubbles. Allow the pointer
        // handler to take over, otherwise commit keyboard and automation changes.
        seekPending=true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!seekPending) return;
            seekPending=false;
            Seek(SeekSlider.Value);
        });
    }

    private int lastAlbumSegment=-1;
    private void Progress(double? overrideTime = null)
    {
        if ((dragging || seekPending) && overrideTime==null) return;
        var seconds = overrideTime ?? position;
        var percent = duration > 0 ? Math.Clamp(seconds / duration, 0, 1) : 0;
        SeekSlider.Visibility=Markers.Visibility=Visible(!Album);
        AlbumTrack.Visibility=Visible(Album);
        if (Album)
        {
            int count=current!.Album!.Photos.Length;
            if (AlbumTrack.Children.Count!=count)
            {
                lastAlbumSegment=-1;
                AlbumTrack.Children.Clear();
                AlbumTrack.ColumnDefinitions.Clear();
                for(int i=0;i<count;i++)
                {
                    AlbumTrack.ColumnDefinitions.Add(new ColumnDefinition());
                    var part=new ProgressBar { Maximum=1, Height=4 };
                    Grid.SetColumn(part,i);
                    AlbumTrack.Children.Add(part);
                }
            }
            AlbumTrack.ColumnSpacing=Math.Min(4,Track.ActualWidth/(count*4));
            int active=Math.Min(count-1,(int)(seconds/PhotoSeconds));
            for(int i=Math.Min(active,lastAlbumSegment)+1;i<=Math.Max(active,lastAlbumSegment);i++)
            {
                var part=(ProgressBar)AlbumTrack.Children[i];
                var value=i<=active ? 1 : 0;
                if (part.Value!=value) part.Value=value;
            }
            lastAlbumSegment=active;
        }
        else if (!LiveNow)
        {
            if (!dragging)
            {
                syncingSlider=true;
                try
                {
                    var maximum=duration>0 ? duration : 1;
                    if (SeekSlider.Maximum!=maximum) SeekSlider.Maximum=maximum;
                    SeekSlider.Value=Math.Clamp(seconds,0,maximum);
                }
                finally { syncingSlider=false; }
            }
            ThinProgress.Value=percent;
        }
        var label = LiveNow ? "" : $"{Time(seconds)} / {Time(duration)}";
        if (Clock.Text != label) Clock.Text = label;
    }

    private void TrackSized(object sender, SizeChangedEventArgs args)
    {
        DrawBuffer();
        RedrawChapters();
        Progress();
    }

    private void RedrawChapters()
    {
        Markers.Children.Clear();
        if (current == null || duration <= 0 || Album || LiveNow) return;
        double span=Track.ActualWidth-2*thumbInset;
        foreach (var chapter in current.Chapters)
        {
            var x = chapter.At / Nanoseconds * span / duration;
            if (x <= 1 || x >= span - 1) continue;
            var dot = new Ellipse { Width = Markers.Height, Height = Markers.Height, Fill = new SolidColorBrush(Colors.White) };
            Canvas.SetLeft(dot, thumbInset + x - dot.Width / 2);
            Markers.Children.Add(dot);
        }
    }

    private double ToTime(PointerRoutedEventArgs e)
    {
        if (dragging && !Album) return SeekSlider.Value;
        double inset=Album ? 0 : thumbInset;
        double fraction=Math.Clamp((e.GetCurrentPoint(Track).Position.X-inset) / Math.Max(1,Track.ActualWidth-2*inset),0,1);
        if (!Album) return duration*fraction;
        int count=current!.Album!.Photos.Length;
        return Math.Min(count-1,(int)(fraction*count))*PhotoSeconds;
    }

    private void TrackPressed(object sender, PointerRoutedEventArgs e)
    {
        if (dragging || !e.GetCurrentPoint(Track).Properties.IsLeftButtonPressed || duration <= 0 || LiveNow) return;
        if (Album && (horizontalDrag || !Track.CapturePointer(e.Pointer))) return;
        timelinePointer=e.Pointer.PointerId;
        seekPending=false;
        TrackMoved(sender, e);
        if (Album) e.Handled = true;
    }

    private void TrackMoved(object sender, PointerRoutedEventArgs e)
    {
        if (current == null || duration <= 0 || LiveNow) return;
        if (dragging && timelinePointer!=e.Pointer.PointerId) return;
        var seconds = ToTime(e);
        if (dragging)
        {
            if (Album && (position != seconds || photoSlide != null)) Seek(seconds);
            Progress(seconds);
        }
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
        if (timelinePointer!=e.Pointer.PointerId) return;
        var seconds=ToTime(e);
        timelinePointer=null;
        Seek(seconds);
        if (Album) Track.ReleasePointerCapture(e.Pointer);
        Preview.Visibility = Visibility.Collapsed;
        if (Album) e.Handled = true;
    }

    private void TrackLost(object sender, PointerRoutedEventArgs e)
    {
        if (timelinePointer!=e.Pointer.PointerId) return;
        if (!Album && !e.Pointer.IsInContact && !e.GetCurrentPoint(Track).Properties.IsCanceled)
        {
            TrackReleased(sender,e);
            return;
        }
        timelinePointer=null;
        Preview.Visibility = Visibility.Collapsed;
        if (Album) { CachePhotos(); StartVisibleMotion(); }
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

    // Rasterize the outline and fill from one layout, at the same DPI and origin.
    // A separately stretched XAML alpha mask drifts away from the glyphs at both ends.
    private FrameworkElement RenderDanmaku(string text,double viewport,double scale)
    {
        var device=CanvasDevice.GetSharedDevice();
        var font=bulletFont ?? (FontFamily)Application.Current.Resources["ContentControlThemeFontFamily"];
        using var format=new CanvasTextFormat
        {
            FontFamily=font.Source.Split(',')[0].Trim(),
            FontSize=bulletSize, FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,
            WordWrapping=CanvasWordWrapping.NoWrap,
            TrimmingGranularity=CanvasTextTrimmingGranularity.Character,
            TrimmingSign=CanvasTrimmingSign.Ellipsis,
            Options=CanvasDrawTextOptions.NoPixelSnap
        };
        const float pad=2;
        var content=text.ReplaceLineEndings(" ");
        var icons=ExtractDanmakuEmoji(ref content);
        using var layout=new CanvasTextLayout(device,content,format,
            (float)Math.Max(180,viewport)-2*pad,bulletSize*3);
        var iconSize=(float)(Math.Round(bulletSize*1.25*scale)/scale);
        if(icons!=null)
            foreach(var icon in icons) layout.SetCharacterSpacing(icon.Index,1,0,0,iconSize+1);
        var ink=layout.DrawBounds;
        var x=pad-Math.Min(0,ink.Left);
        var y=pad-Math.Min(0,ink.Top);
        var bounds=icons==null ? layout.LayoutBounds : layout.LayoutBoundsIncludingTrailingWhitespace;
        var width=Math.Ceiling((Math.Max(ink.Right,bounds.Right)+x+pad)*scale)/scale;
        // DirectWrite includes trailing emoji spaces even when they run past the trimming edge.
        if(icons!=null) width=Math.Min(width,Math.Max(180,viewport));
        var height=Math.Ceiling((Math.Max(ink.Bottom,layout.LayoutBounds.Bottom)+y+pad)*scale)/scale;
        var bitmap=new CanvasImageSource(device,(float)width,(float)height,(float)(96*scale));
        using var drawing=bitmap.CreateDrawingSession(Colors.Transparent);
        drawing.TextAntialiasing=CanvasTextAntialiasing.Grayscale;
        var origin=new System.Numerics.Vector2((float)x,(float)y);
        var outline=Windows.UI.Color.FromArgb(215,0,0,0);
        for (int i = 0; i < 8; i++)
        {
            var angle = i * (MathF.PI / 4);
            var offset=new System.Numerics.Vector2(MathF.Cos(angle),MathF.Sin(angle))*.85f;
            drawing.DrawTextLayout(layout,origin+offset,outline);
        }
        layout.Options|=CanvasDrawTextOptions.EnableColorFont;
        drawing.DrawTextLayout(layout,origin,Colors.White);
        var image=new Image { Source=bitmap, Width=width, Height=height };
        FrameworkElement line=icons==null ? image : AddDanmakuEmoji(image,layout,icons,x,iconSize);
        line.Opacity=bulletOpacity/100d;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(line,text);
        return line;
    }

    // The compositor scrolls text without UI ticks.
    public void ShowDanmaku(string text)
    {
        if (paused || !DanmakuEnabled || current == null || string.IsNullOrWhiteSpace(text) ||
            XamlRoot is not {} root || Stage.ActualWidth <= 0 || Comments.Children.Count >= 45) return;
        var pitch=bulletSize*1.45+6;
        var count=Math.Clamp((int)((Stage.ActualHeight-Comments.Margin.Top)*areas[bulletArea]/100/pitch),1,lanes.Length);
        var viewport = Stage.ActualWidth;
        RefreshBulletRate();
        var velocity = Math.Max(95, viewport / 6)*bulletFactor;
        var now = Now;
        var lane = Array.FindIndex(lanes, 0, count, l => l.Available(now, viewport, velocity));
        if (lane < 0) return;
        FrameworkElement line;
        try { line = RenderDanmaku(text,viewport,root.RasterizationScale); }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // A failed surface or font must not interrupt the video or live chat loop.
            DiagnosticsLog.Log($"danmaku.render failed hr={ex.HResult:X8}");
            return;
        }
        var width = line.Width;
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
