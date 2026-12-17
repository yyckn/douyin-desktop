using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace MyDouyin;

internal sealed class ImagePreviewWindow : Window
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseCookies = false })
    {
        MaxResponseContentBufferSize = 50 * 1024 * 1024, Timeout = TimeSpan.FromSeconds(25)
    };
    private readonly Grid root = new();
    private readonly Canvas viewport = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly RectangleGeometry clip = new();
    private readonly Image image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly CompositeTransform transform = new();
    private readonly TextBlock counter = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 0, 0) };
    private readonly TextBlock status = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly Button save, copy;
    private readonly TextBlock feedback = new() { Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly Border notice = new()
    {
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(205, 35, 35, 35)),
        CornerRadius = new(8), Padding = new(16, 8, 16, 8), Margin = new(0, 12, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
        Visibility = Visibility.Collapsed, IsHitTestVisible = false
    };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(1400) };
    private readonly StackPanel tools = new() { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(6) };
    private readonly Button previous, next;
    private CommentPic[] pictures = [];
    private CancellationTokenSource? loading;
    private int index;
    private double scale = 1, dragX, dragY;
    private bool fitMode = true;
    private Point dragStart;
    private uint? pointer;
    private byte[]? bytes;
    private string extension = "";

    internal ImagePreviewWindow(ElementTheme theme)
    {
        Title = "图片预览";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MyDouyin.ico"));
        var area = DisplayArea.GetFromWindowId(App.Main.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double dpi = App.Main.Content?.XamlRoot?.RasterizationScale ?? 1;
        int w = (int)Math.Min(area.Width * .84, 900 * dpi), h = (int)Math.Min(area.Height * .85, 700 * dpi);
        AppWindow.MoveAndResize(new(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        root.RequestedTheme = theme;
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new());
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        var title = new StackPanel { Height = 32, Orientation = Orientation.Horizontal, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        title.Children.Add(new TextBlock { Text = Title, FontSize = 12, Margin = new(16,0,0,0), VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(counter);
        root.Children.Add(title);
        notice.Child = feedback;
        timer.Tick += (_, _) => HideNotice();
        tools.Children.Add(save = Tool(Symbol.Save, "保存", async () => await SaveCurrent()));
        tools.Children.Add(copy = Tool(Symbol.Copy, "复制", async () => await CopyCurrent()));

        Grid.SetRow(viewport, 1);
        viewport.Clip = clip;
        viewport.Children.Add(image);
        image.RenderTransform = transform;
        viewport.SizeChanged += (_, _) => LayoutImage();
        viewport.PointerPressed += (_, e) =>
        {
            var p = e.GetCurrentPoint(viewport);
            if (pointer != null || !p.Properties.IsLeftButtonPressed || !viewport.CapturePointer(e.Pointer)) return;
            pointer = p.PointerId;
            dragStart = p.Position;
            dragX = transform.TranslateX;
            dragY = transform.TranslateY;
        };
        viewport.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            var p = e.GetCurrentPoint(viewport).Position;
            Place(dragX + p.X - dragStart.X, dragY + p.Y - dragStart.Y);
        };
        viewport.PointerReleased += (_, e) => viewport.ReleasePointerCapture(e.Pointer);
        viewport.PointerCaptureLost += (_, _) => pointer = null;
        viewport.PointerCanceled += (_, _) => pointer = null;
        viewport.PointerWheelChanged += (_, e) =>
        {
            var point = e.GetCurrentPoint(viewport);
            Zoom(Math.Pow(1.2, point.Properties.MouseWheelDelta / 120d), point.Position);
            e.Handled = true;
        };
        viewport.DoubleTapped += (_, _) => SetFit(!fitMode);
        root.Children.Add(viewport);
        Grid.SetRow(status, 1);
        root.Children.Add(status);
        previous = Tool(Symbol.Back, "上一张", () => Move(-1), false);
        next = Tool(Symbol.Forward, "下一张", () => Move(1), false);
        previous.HorizontalAlignment = HorizontalAlignment.Left;
        next.HorizontalAlignment = HorizontalAlignment.Right;
        foreach (var button in new[] { previous, next })
        {
            button.Margin = new(10);
            Grid.SetRow(button, 1);
            root.Children.Add(button);
        }
        tools.Children.Add(Tool(Symbol.ZoomOut, "缩小", () => Zoom(.8)));
        tools.Children.Add(Tool(Symbol.ZoomIn, "放大", () => Zoom(1.25)));
        tools.Children.Add(Tool(Symbol.FullScreen, "铺满窗口", () => SetFit(true)));
        tools.Children.Add(Tool(Symbol.View, "原图大小", () => SetFit(false)));
        Grid.SetRow(tools, 2);
        root.Children.Add(tools);
        Grid.SetRow(notice, 1);
        root.Children.Add(notice);
        root.SizeChanged += (_, e) =>
        {
            foreach (var button in tools.Children.OfType<Button>())
                if (button.Content is StackPanel p)
                    p.Children[1].Visibility = e.NewSize.Width < 560 ? Visibility.Collapsed : Visibility.Visible;
        };
        root.PreviewKeyDown += KeyDown;
        Content = root;
        SetTitleBar(title);
        root.ActualThemeChanged += (_, _) => UpdateTitle();
        root.Loaded += (_, _) => UpdateTitle();
        UpdateTitle();
        Closed += (_, _) =>
        {
            timer.Stop();
            loading?.Cancel();
            image.Source = null;
            bytes = null;
        };
    }

    internal void ApplyTheme(ElementTheme theme) => root.RequestedTheme = theme;

    private void UpdateTitle()
    {
        var bar = AppWindow.TitleBar;
        bool dark = root.ActualTheme == ElementTheme.Dark;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor =
            dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        bar.ButtonInactiveForegroundColor = dark ? Microsoft.UI.Colors.LightGray : Microsoft.UI.Colors.DimGray;
        byte tint = dark ? (byte)255 : (byte)0;
        bar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(24, tint, tint, tint);
        bar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(40, tint, tint, tint);
    }

    private void HideNotice()
    {
        timer.Stop();
        notice.Visibility = Visibility.Collapsed;
    }

    private void Notify(string message)
    {
        timer.Stop();
        feedback.Text = message;
        notice.Visibility = Visibility.Visible;
        timer.Start();
    }

    private static Button Tool(Symbol symbol, string label, Action action, bool showLabel = true)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new SymbolIcon(symbol));
        if (showLabel) content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        var button = new Button { Content = content, MinWidth = 40, Height = 36, Padding = new(8, 4, 8, 4) };
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();
        return button;
    }

    internal void Replace(CommentPic[] pics, int selected)
    {
        pictures = pics;
        index = Math.Clamp(selected, 0, pics.Length - 1);
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        LoadCurrent();
    }

    private void Move(int offset)
    {
        if (pictures.Length < 2) return;
        index = (index + offset + pictures.Length) % pictures.Length;
        LoadCurrent();
    }

    private async void LoadCurrent()
    {
        loading?.Cancel();
        using var request = loading = new CancellationTokenSource();
        var token = request.Token;
        try
        {
            HideNotice();
            bool multiple = pictures.Length > 1;
            counter.Text = multiple ? $"{index + 1} / {pictures.Length}" : "";
            previous.Visibility = next.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
            save.IsEnabled = copy.IsEnabled = tools.IsHitTestVisible = false;
            status.Text = "正在加载图片…";
            image.Source = null;
            bytes = null;
            var pic = pictures[index];
            foreach (var url in new[] { pic.Origin, pic.Thumb }.Distinct())
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) continue;
                try
                {
                    var data = await Client.GetByteArrayAsync(uri, token);
                    if (token.IsCancellationRequested) return;
                    using var stream = await StreamFromBytes(data);
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    if (token.IsCancellationRequested) return;
                    if ((long)decoder.PixelWidth * decoder.PixelHeight > 64_000_000) continue;
                    stream.Seek(0);
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    if (token.IsCancellationRequested) return;
                    extension = decoder.DecoderInformation.FileExtensions.FirstOrDefault(e => e.StartsWith('.')) ?? ".img";
                    bytes = data;
                    image.Source = bitmap;
                    var dpi = root.XamlRoot?.RasterizationScale ?? 1;
                    image.Width = bitmap.PixelWidth / dpi;
                    image.Height = bitmap.PixelHeight / dpi;
                    status.Text = "";
                    save.IsEnabled = copy.IsEnabled = tools.IsHitTestVisible = true;
                    SetFit(true, false);
                    return;
                }
                catch (Exception) { if (token.IsCancellationRequested) return; }
            }
            status.Text = "图片加载失败";
        }
        finally { if (loading == request) loading = null; }
    }

    private double FitScale => Math.Min(viewport.ActualWidth / image.Width, viewport.ActualHeight / image.Height);

    private void LayoutImage()
    {
        clip.Rect = new(0, 0, viewport.ActualWidth, viewport.ActualHeight);
        if (bytes == null || FitScale <= 0) return;
        if (fitMode) scale = FitScale;
        Place((viewport.ActualWidth - image.Width * scale) / 2, (viewport.ActualHeight - image.Height * scale) / 2);
    }

    private void SetFit(bool fit, bool announce = true)
    {
        fitMode = fit;
        if (!fit) scale = 1;
        LayoutImage();
        if (announce && bytes != null) Notify($"{scale * 100:0}%缩放");
    }

    private void Zoom(double factor, Point? point = null)
    {
        if (bytes == null || FitScale <= 0) return;
        var nextScale = Math.Clamp(scale * factor, Math.Min(.01, FitScale * .1), Math.Max(16, FitScale * 2));
        var ratio = nextScale / scale;
        var p = point ?? new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2);
        fitMode = false;
        scale = nextScale;
        Place(p.X - (p.X - transform.TranslateX) * ratio, p.Y - (p.Y - transform.TranslateY) * ratio);
        Notify($"{scale * 100:0}%缩放");
    }

    private void Place(double x, double y)
    {
        if (bytes == null) return;
        static double Clamp(double offset, double space) => space >= 0 ? space / 2 : Math.Clamp(offset, space, 0);
        transform.ScaleX = transform.ScaleY = scale;
        transform.TranslateX = Clamp(x, viewport.ActualWidth - image.Width * scale);
        transform.TranslateY = Clamp(y, viewport.ActualHeight - image.Height * scale);
    }

    private void KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch ((int)e.Key)
        {
            case 27: Close(); break;
            case 37: Move(-1); break;
            case 39: Move(1); break;
            case 107: case 187: Zoom(1.25); break;
            case 109: case 189: Zoom(.8); break;
            case 48: case 96: SetFit(true); break;
            default: return;
        }
        e.Handled = true;
    }

    private async Task SaveCurrent()
    {
        if (bytes is not { } data) return;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = $"抖音图片-{DateTime.Now:yyyyMMdd-HHmmss}", SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            picker.FileTypeChoices.Add("原始图片", [extension]);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSaveFileAsync() is { } file)
            {
                await FileIO.WriteBytesAsync(file, data);
                if (data == bytes) Notify("已保存");
            }
        }
        catch (Exception) { if (data == bytes) Notify("保存失败"); }
    }

    private async Task CopyCurrent()
    {
        if (bytes is not { } data) return;
        try
        {
            using var input = await StreamFromBytes(data);
            var decoder = await BitmapDecoder.CreateAsync(input);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
            if (bytes != data) return;
            stream.Seek(0);
            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(package);
            Clipboard.Flush();
            Notify("已复制");
        }
        catch (Exception) { if (data == bytes) Notify("复制失败"); }
    }

    private static async Task<InMemoryRandomAccessStream> StreamFromBytes(byte[] data)
    {
        var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(data);
        await writer.StoreAsync();
        await writer.FlushAsync();
        writer.DetachStream();
        stream.Seek(0);
        return stream;
    }
}
