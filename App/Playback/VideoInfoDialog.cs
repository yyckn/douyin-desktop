using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace MyDouyin;

public sealed partial class PlayerView
{
    internal async Task<MediaInfo> ReadMediaInfo()
    {
        var info=new MediaInfo();
        info.Add("播放","播放引擎",mpvSelected ? "libmpv" : "Windows 原生");
        if (!ready) info.Add("播放","状态",failed ? "播放失败" : "正在加载");
        if (!Album && definitions.Count>1) info.Add("播放","清晰度",DefinitionText.Text);
        if (!LiveNow) info.Add("播放","播放进度",$"{Time(position)} / {Time(duration)}");
        if (Album) info.Add("播放","图片",$"{photo+1} / {current!.Album!.Photos.Length}");
        if (!ready && !Album) return info;

        if (!Album && XamlRoot is { } root)
        {
            FrameworkElement surface=mpvSelected ? MpvScreen : Screen;
            var rect=surface.TransformToVisual(Stage).TransformBounds(new(0,0,surface.ActualWidth,surface.ActualHeight));
            int Pixels(double length) => (int)Math.Round(length*root.RasterizationScale);
            info.Add("视频","显示区域",MediaInfo.Dimensions(Pixels(rect.Width),Pixels(rect.Height)));
            if (mpvSelected)
                info.Add("视频","输出分辨率",MediaInfo.Dimensions((int)MpvScreen.Width,(int)MpvScreen.Height));
        }

        try
        {
            if (mpv!=0) await info.ReadMpvAsync(mpv);
            else info.ReadWindows(player,audio);
        }
        catch (EntryPointNotFoundException)
        {
            info.Add("播放","提示","请更新 libmpv 播放组件后查看详细信息");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Log($"media.info error={ex.GetType().Name}");
            info.Add("播放","提示","部分媒体参数暂不可用");
        }
        return info;
    }
}

public sealed partial class MainWindow
{
    private bool videoInfoOpen;

    private async Task ShowVideoInfo(Video video,CancellationToken token)
    {
        if (videoInfoOpen || player is not { } view || current!=video || token.IsCancellationRequested) return;
        var panel=new StackPanel { Spacing=8, Margin=new(0,0,14,0) };
        var scroll=new ScrollViewer { Content=panel, HorizontalScrollMode=ScrollMode.Disabled };
        var dialog=new ContentDialog
        {
            XamlRoot=Root.XamlRoot, Title="视频信息", Content=scroll, CloseButtonText="关闭",
            PrimaryButtonText="复制信息", IsPrimaryButtonEnabled=false, RequestedTheme=Root.RequestedTheme
        };
        void ResizeInfo(object? sender,SizeChangedEventArgs? e)
        {
            scroll.Width=Math.Clamp(Root.ActualWidth-104,180,480);
            scroll.MaxHeight=Math.Clamp(Root.ActualHeight-200,80,640);
        }
        ResizeInfo(null,null);
        var values=new Dictionary<(string Group,string Label),TextBlock>();
        void Render(MediaInfo info)
        {
            // Reuse the text blocks so a live update does not reset scrolling or text selection.
            if (values.Count==info.Rows.Count && info.Rows.All(r=>values.ContainsKey((r.Group,r.Label))))
            {
                foreach (var row in info.Rows)
                {
                    var text=values[(row.Group,row.Label)];
                    if (text.Text!=row.Value) text.Text=row.Value;
                }
                return;
            }
            panel.Children.Clear();
            values.Clear();
            foreach (var section in info.Rows.GroupBy(r=>r.Group))
            {
                var header=new StackPanel { Orientation=Orientation.Horizontal, Spacing=9,
                    Margin=new(0,panel.Children.Count==0 ? 0 : 12,0,2) };
                header.Children.Add(new Border { CornerRadius=new(2),Width=3,Height=17,
                    Background=(Brush)Application.Current.Resources["AccentFillColorDefaultBrush"] });
                header.Children.Add(new TextBlock { Text=section.Key,FontSize=16,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold });
                panel.Children.Add(header);
                foreach (var row in section)
                {
                    var line=new Grid { ColumnSpacing=12 };
                    line.ColumnDefinitions.Add(new() { Width=new(1,GridUnitType.Star), MaxWidth=138 });
                    line.ColumnDefinitions.Add(new() { Width=new(2,GridUnitType.Star) });
                    line.Children.Add(new TextBlock { Text=row.Label,Opacity=.78,TextWrapping=TextWrapping.Wrap });
                    var value=new TextBlock { Text=row.Value,TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true };
                    Grid.SetColumn(value,1);
                    line.Children.Add(value);
                    values.Add((section.Key,row.Label),value);
                    panel.Children.Add(line);
                }
            }
            dialog.IsPrimaryButtonEnabled=true;
        }

        dialog.PrimaryButtonClick+=(_,e)=>
        {
            e.Cancel=true;
            try
            {
                var copy=new DataPackage();
                copy.SetText(string.Join(Environment.NewLine+Environment.NewLine,values.GroupBy(kv=>kv.Key.Group)
                    .Select(group=>group.Key+Environment.NewLine+string.Join(Environment.NewLine,
                        group.Select(kv=>kv.Key.Label+"  "+kv.Value.Text)))));
                Clipboard.SetContent(copy);
                dialog.PrimaryButtonText="已复制";
            }
            catch { dialog.PrimaryButtonText="复制失败，重试"; }
        };
        videoInfoOpen=true;
        Root.SizeChanged+=ResizeInfo;
        try
        {
            var closed=dialog.ShowAsync().AsTask();
            using var registration=token.Register(()=>DispatcherQueue.TryEnqueue(()=>{ if (!closed.IsCompleted) dialog.Hide(); }));
            while (!closed.IsCompleted && !token.IsCancellationRequested)
            {
                var info=await view.ReadMediaInfo();
                if (closed.IsCompleted || token.IsCancellationRequested) break;
                Render(info);
                await Task.WhenAny(closed,Task.Delay(1000));
            }
            await closed;
        }
        finally
        {
            Root.SizeChanged-=ResizeInfo;
            videoInfoOpen=false;
        }
    }
}
