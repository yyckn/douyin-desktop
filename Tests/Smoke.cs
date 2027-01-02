using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;
namespace MyDouyin;

public sealed partial class MainWindow
{
    async Task CheckPreview()
    {
        var bytes=await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"Assets","Logo.png"));
        using var server=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        server.Start();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct=timeout.Token;
        async Task Respond()
        {
            for(int i=0;i<2;i++)
            {
                using var client=await server.AcceptTcpClientAsync(ct);
                using var stream=client.GetStream();
                using var reader=new StreamReader(stream);
                while(await reader.ReadLineAsync(ct) is {Length:>0}) {}
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nContent-Type: image/png\r\nConnection: close\r\n\r\n"),ct);
                await stream.WriteAsync(bytes,ct);
            }
        }
        var requests=Respond();
        var url="http://"+server.LocalEndpoint+"/";
        CommentPic[] pics=[new(){Origin=url+"1"},new(){Origin=url+"2"}];
        await ViewCommentImage(pics,0);
        var window=imagePreview!;
        try
        {
            var grid=(Grid)window.Content;
            var bar=(CommandBar)grid.Children[0];
            var canvas=(Canvas)grid.Children[1];
            var image=(Image)canvas.Children[0];
            var t=(CompositeTransform)image.RenderTransform;
            if (bar.IsOpen || bar.OverflowButtonVisibility!=CommandBarOverflowButtonVisibility.Collapsed ||
                !bar.PrimaryCommands.Cast<AppBarButton>().Select(b=>b.Label).SequenceEqual(new[]{"保存","复制"}) ||
                window.Title!="图片预览") throw new Exception("Preview commands");
            for (int i=0; i<2; i++)
            {
                if (i>0) await ViewCommentImage(pics,i);
                window.AppWindow.Hide();
                while (image.Source==null) await Task.Delay(80,ct);
                grid.UpdateLayout();
                if (window!=imagePreview || image.Source is not BitmapImage {PixelWidth:>0} || !bar.PrimaryCommands.Cast<AppBarButton>().All(b=>b.IsEnabled))
                    throw new Exception("Preview data");
                var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                window.GetType().GetMethod("SetFit",flags)!.Invoke(window,[false]);
                window.GetType().GetMethod("Zoom",flags)!.Invoke(window,[1.25,null]);
                if(Math.Abs(t.ScaleX-1.25)>.001) throw new Exception("Preview zoom");
            }
            await requests;
        }
        finally {window.Close();}
        if (imagePreview!=null) throw new Exception("Preview retained");
    }

    private static string CaptionText(RichTextBlock block)
    {
        static string Read(Microsoft.UI.Xaml.Documents.Inline line) => line switch
        {
            Microsoft.UI.Xaml.Documents.Run text => text.Text,
            Microsoft.UI.Xaml.Documents.Span span => string.Concat(span.Inlines.Select(Read)),
            _ => ""
        };
        return string.Concat(block.Blocks.OfType<Microsoft.UI.Xaml.Documents.Paragraph>()
            .SelectMany(p => p.Inlines).Select(Read));
    }

    public async void Check()
    {
        void Log(string msg) => File.AppendAllText("ui-test.log",DateTime.Now.ToString("HH:mm:ss")+" "+msg+"\n");
        void CheckHeader(bool overlay)
        {
            bool minimal = Nav.DisplayMode == NavigationViewDisplayMode.Minimal;
            bool sideRail = !overlay && !minimal;
            if (Workspace.CornerRadius.TopLeft != (sideRail ? 12 : 0) ||
                VideoMica.CornerRadius.TopLeft != (sideRail ? 11 : 0))
                throw new Exception("Unexpected navigation corner");
            if (Nav.IsPaneToggleButtonVisible != sideRail ||
                (TitleMenu.Visibility == Visibility.Visible) != (!overlay && minimal))
                throw new Exception("Unexpected navigation button placement");
            if (!overlay && minimal && TitleMenu.TransformToVisual(TitleBack).TransformPoint(new(0,0)).X + TitleMenu.ActualWidth > 0)
                throw new Exception("Navigation button overlaps Back");
            var host = overlay ? player!.SearchHost : TitleSearchHost;
            var search = SearchBox.TransformToVisual(Root).TransformPoint(new(0,0));
            var right = search.X + SearchBox.ActualWidth;
            var account = AccountButton.TransformToVisual(Root).TransformPoint(new(0,0));
            var inset = AppWindow.TitleBar.RightInset/Root.XamlRoot.RasterizationScale;
            var width = overlay ? Stage.ActualWidth : Root.ActualWidth;
            Log($"Header overlay={overlay}, w={width}, search={search.X}+{SearchBox.ActualWidth} y={search.Y}, account={account.X}+{AccountButton.ActualWidth}, caption={inset}");
            if (SearchSurface.Parent!=host || SearchBox.ActualWidth<110 ||
                (width>=940 && Math.Abs((search.X+right)/2-width/2)>1.5))
                throw new Exception("Search box placement");
            if(!overlay && (right>account.X-4 || account.X+AccountButton.ActualWidth+inset>width ||
                width-(account.X+AccountButton.ActualWidth+inset)>20 || Math.Abs(account.Y-search.Y)>3))
                throw new Exception("Account button spacing");
            if (overlay && (!player!.SearchVisible || right>width-4 || search.X<52))
                throw new Exception("Search overlaps player controls");
            var input=Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var regions=input.GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough);
            if (!regions.Any(r=>Math.Abs(r.X/Root.XamlRoot.RasterizationScale-search.X)<2))
                throw new Exception("Search overlaps title drag region, regions " + string.Join(", ",regions.Select(r=>$"{r.X}+{r.Width}")));
        }
        void CheckRail()
        {
            void CheckHit(Button button)
            {
                if (button.Visibility != Visibility.Visible || !button.IsEnabled) return;
                var point = button.TransformToVisual(Root).TransformPoint(new(button.ActualWidth/2,button.ActualHeight/2));
                var first = VisualTreeHelper.FindElementsInHostCoordinates(point,Root).OfType<Button>().FirstOrDefault();
                if (first!=button) throw new Exception($"{button.Name} at {point} blocked by {first?.Name ?? "another layer"}");
            }
            foreach (var button in new[]{Options, DownloadButton, Share, Save, Discuss, Like})
                if (button.Visibility == Visibility.Visible) CheckHit(button);
            if (RailAuthor.Visibility==Visibility.Visible)
            {
                CheckHit(AvatarButton);
                if (FollowPlus.Visibility == Visibility.Visible) CheckHit(FollowPlus);
            }
            if (ActivePage.CaptionToggle.Visibility == Visibility.Visible) CheckHit(ActivePage.CaptionToggle);
            var gap=ActionGroup.TransformToVisual(Rail).TransformPoint(new(0,0)).Y
                -StepGroup.TransformToVisual(Rail).TransformPoint(new(0,StepGroup.ActualHeight)).Y;
            Log($"Rail step={StepGroup.ActualHeight} action={ActionGroup.ActualHeight} gap={gap}");
            if (Prev.Parent!=StepGroup || Next.Parent!=StepGroup || Like.Parent!=ActionGroup ||
                Save.Parent!=ActionGroup || Discuss.Parent!=ActionGroup || Share.Parent!=ActionGroup ||
                Options.Parent!=Rail || StepGroup.Parent!=Rail || ActionGroup.Parent!=Rail ||
                StepGroup.ActualHeight<1 || ActionGroup.ActualHeight<1 || gap<9)
                throw new Exception("Previous and next must be separate from interactions");
            if (StepGroup.CornerRadius.TopLeft < StepGroup.ActualWidth/2 || StepGroup.BorderThickness.Top!=1 ||
                StepGroup.Spacing!=0 || StepGroup.ActualHeight<StepGroup.ActualWidth*1.7)
                throw new Exception("Navigation capsule geometry");
            if (current is { Local:false, AuthorID.Length: > 0 } v && Stage.ActualHeight>600)
            {
                if (RailAuthor.Visibility!=Visibility.Visible || RailAuthor.Parent!=Rail ||
                    AvatarButton.Tag as string!="author" || FollowPlus.Tag as string!="followAdd" ||
                    (FollowPlus.Visibility==Visibility.Visible)!=(v.AuthorFollow==0 && CanFollow(v)) ||
                    (v.Live==null && ShareText.Text!=Card.Count(v.Shares)))
                    throw new Exception("Author or share count is inconsistent with the video");
                Log($"Avatar={RailPicture.ActualWidth}, follow={FollowPlus.Visibility}, shares={ShareText.Text}");
            }
            if (Options.Background is SolidColorBrush dots && dots.Color.A!=0)
                throw new Exception("More should be a bare ellipsis");
            if(ActionGroup.Background!=null || DownloadButton.Parent!=ActionGroup || ActivePage.ShowGiftBar.Parent!=ActionGroup ||
               ActionGroup.Children.OfType<Button>().Any(b=>b.Background is SolidColorBrush brush && brush.Color.A!=0))
                throw new Exception("Action buttons need transparent backgrounds");
            foreach(var g in new[]{ActivePage.LikeShadow, ActivePage.DiscussShadow, ActivePage.SaveShadow, ActivePage.ShareShadow, ActivePage.OptionsShadow})
                if (g.ActualHeight>0 && (ElementCompositionPreview.GetElementChildVisual(g) is not ContainerVisual layer ||
                    !layer.Children.OfType<SpriteVisual>().Any(s=>s.Shadow is DropShadow {Mask:not null, Color.R: > 0, Opacity: < .7f})))
                    throw new Exception($"Missing glyph shadow on {g.Name}, loaded={g.IsLoaded}, width={g.ActualWidth}, height={g.ActualHeight}, video={railOverVideo}, layer={ElementCompositionPreview.GetElementChildVisual(g)}");
        }
        void CheckWindowButtons()
        {
            var title=AppWindow.TitleBar;
            var scale=Root.XamlRoot.RasterizationScale;
            Log($"Window buttons h={title.Height}, inset={title.RightInset}, style={title.PreferredHeightOption}, drag={PlayerDragRegion.ActualHeight}");
            if (title.Height<1 || title.RightInset<90*scale ||
                title.PreferredHeightOption!=Microsoft.UI.Windowing.TitleBarHeightOption.Standard ||
                PlayerDragRegion.Visibility!=Visibility.Visible || title.ButtonForegroundColor!=Microsoft.UI.Colors.White)
                throw new Exception("Missing native caption controls");
            if (Aside.Visibility==Visibility.Visible)
            {
                var closeY=CloseAside.TransformToVisual(Root).TransformPoint(new(0,0)).Y;
                Log($"Comments close button starts at {closeY}, title ends at {title.Height/scale}");
                if(closeY*scale<title.Height) throw new Exception("Comments close button overlaps title");
            }
        }
        void CheckContentPlayer(bool expectedPane)
        {
            Log($"Content player {page.Method} selected={selected}, area={Stage.ActualWidth}x{Stage.ActualHeight}, pane={Nav.IsPaneOpen}");
            if (clean || !Nav.IsPaneVisible || Nav.IsPaneOpen!=expectedPane || Bar.Visibility!=Visibility.Visible ||
                !TitleBack.IsEnabled || ReturnButton.Visibility!=Visibility.Collapsed ||
                Browse.Visibility!=Visibility.Collapsed || Watch.Visibility!=Visibility.Visible ||
                Rail.Parent!=player!.RailHost || Caption.Parent!=player.CaptionHost ||
                Stage.CornerRadius.TopLeft!=0 || Math.Abs(Watch.ActualWidth-Stage.ActualWidth)>1 ||
                Math.Abs(Watch.ActualHeight-Stage.ActualHeight)>1 || Stage.ActualWidth<=0)
                throw new Exception($"Unexpected normal playback layout on {page.Method}");
        }
        async Task Snap(string file)
        {
            try
            {
                var target=new RenderTargetBitmap();
                await target.RenderAsync(Root);
                var bytes=await target.GetPixelsAsync();
                using var stream = new InMemoryRandomAccessStream();
                var writer=await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,stream);
                writer.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Premultiplied,(uint)target.PixelWidth,(uint)target.PixelHeight,96,96,bytes.ToArray());
                await writer.FlushAsync();
                stream.Seek(0);
                using var output=File.Create(file+".png");
                await stream.AsStreamForRead().CopyToAsync(output);
            }
            catch(Exception e) { Log("Snapshot "+e.Message); }
        }
        try
        {
            Log("Started");
            string[] levels=["智能","720P","1080P","540P"];
            if(Resolution.Resolve("最高",levels)!=2 || Resolution.Resolve("4K",levels)!=2 ||
                Resolution.Resolve("720P",levels)!=1 || Resolution.Resolve("智能",levels)!=0 ||
                Resolution.Resolve("1080P",["智能","4K","720P"])!=2) throw new Exception("Resolution fallback");
            Log("Resolution defaults and fallback OK");
            var savedAccounts=prefs.Accounts;
            var priorSignIn=signedIn;
            signedIn=true;
            prefs.Accounts=new(){[Api.Profile]="访客测试"};
            var single=BuildAccountMenu();
            if((single.Items.Last() as MenuFlyoutItem)?.Text!="退出登录") throw new Exception("Single account");
            prefs.Accounts.Add(Guid.NewGuid().ToString("N"),"第二个测试账号");
            var multi=BuildAccountMenu();
            if(!multi.Items.OfType<MenuFlyoutItem>().Select(x=>x.Text).SequenceEqual(new[]{
                "个人主页","我的喜欢","我的收藏","观看历史","稍后再看","我的作品","管理账号","退出登录当前账号"}) ||
                multi.Items.OfType<MenuFlyoutSubItem>().Single().Items.Count!=2)
                throw new Exception("Multiple accounts");
            signedIn=priorSignIn;
            prefs.Accounts=savedAccounts;
            Log("Account menu and default profile OK");
            if (Title!="抖音 Desktop" || TitleName.Text!=Title) throw new Exception("Window branding");
            while (!Root.IsLoaded) await Task.Delay(50);
            if(new Preferences().StartPage!="Feed") throw new Exception("Default startup");
            if (PlayerView.LoudnessGainDb(default)!=0 ||
                PlayerView.LoudnessGainDb(new(true,-8,1))!=-6 ||
                PlayerView.LoudnessGainDb(new(true,-14,1))!=0 ||
                PlayerView.LoudnessGainDb(new(true,-24,0))!=0 ||
                PlayerView.LoudnessGainDb(new(true,-24,.2))!=6 ||
                Math.Abs(PlayerView.LoudnessGainDb(new(true,-24,.5))-5.0206)>.001)
                throw new Exception("Loudness target, boost limit or peak headroom");
            var quickReturn = new Video { ID="quick-return" };
            var bookmark=new SwipeState(2.5,3,1000);
            swipePositions[quickReturn.ID]=bookmark;
            if (PreviewTurns(quickReturn,6000)!=3 || TakeSwipeState(quickReturn,6000)!=bookmark ||
                TakeSwipeState(quickReturn,6000)!=default)
                throw new Exception("Five-second swipe resume boundary or consumption");
            swipePositions[quickReturn.ID]=bookmark;
            if (PreviewTurns(quickReturn,6001)!=0 || TakeSwipeState(quickReturn,6001)!=default)
                throw new Exception("Expired swipe position or rotation");
            Navigate(new("Picks","精选"),false);
            await CheckPreview();
            Log("Image preview decode, zoom, replacement and close OK");
            new PlayerView(previewOnly:true).CheckHeatCurve();
            Log("Danmaku density threshold, seek and reset OK");
            for(int i=0;i<128 && items.Count==0;i++) await Task.Delay(250);
            await Task.Delay(1400);
            Log($"Home {items.Count} cards. Area {Root.ActualWidth} × {Root.ActualHeight}, {Nav.DisplayMode}, status {EmptyReason.Text} {Notice.Message}");
            CheckHeader(false);
            await Snap("home");
            if(items.Count==0) throw new InvalidOperationException("No items in Picks");
            if(items.Count!=0)
            {
                var c=items.First(x=>x.Video is {Live:null,Album:null});
                OpenVideo(c.Video!,items.IndexOf(c));
                ShowThread();
                for(int i=0;i<50 && player!.PositionSeconds<2.5;i++) await Task.Delay(300);
                Log($"Player pos {player!.PositionSeconds} comments {Thread.Items.Count}, status {Notice.Message}");
                if (Caption.Parent!=player.CaptionHost || Rail.Parent!=player.RailHost || Stage.CornerRadius.TopLeft!=0 ||
                    ReturnButton.Visibility==Visibility.Visible || VideoArea.Margin.Left!=0 || !Nav.IsPaneVisible)
                    throw new Exception("Picks should use the full player");
                await Snap("watch");
                if(player.PositionSeconds<1 || player.FrameWidth==0)throw new Exception("No video opened");
                Log($"Opened media {player.FrameWidth}×{player.FrameHeight}, comments={Thread.Items.Count}");
                player.Handle("pause");
                player.Seek(5);
                player.Handle("play");
                var firstIndex = selected;
                if (firstIndex + 1 < items.Count)
                {
                    await Step(1);
                    if (selected != firstIndex + 1) throw new Exception("Next failed");
                    await Step(-1);
                    if (selected != firstIndex) throw new Exception("Previous failed");
                }
                EndThread();
                player.Shortcut("clean");
                await Task.Delay(450);
                if (!clean || !player.HasOverlay(Caption) || Rail.Parent!=player.RailHost || ReturnButton.Parent!=player.BackHost)
                    throw new Exception("Window fullscreen failed");
                Log($"Window fullscreen, {player.ButtonInfo()}");
                CheckHeader(true);
                await Snap("window-full");
                for(int wait=0;wait<29 && player.ChromeVisible;wait++) await Task.Delay(175);
                if (player.ChromeVisible || player.SearchVisible) throw new Exception("Overlay still visible " + player.VisibilityState());
                Log("Overlay hidden");
                CheckWindowButtons();
                await Snap("window-hidden");
                player.ShowToolbar();
                if (!player.HasOverlay(Caption)) throw new Exception("Overlay not restored");
                await Task.Delay(150);
                CheckHeader(true);
                if (!SearchBox.Focus(FocusState.Programmatic)) throw new Exception("Search not focusable");
                await Task.Delay(2900);
                if (!player.SearchVisible) throw new Exception("Search disappeared while editing");
                SearchBox.IsSuggestionListOpen=false;
                player.Focus(FocusState.Programmatic);
                Log("Search stays visible while editing");
                Act(ReturnButton,new());
                if (clean || Caption.Parent != player.CaptionHost || Caption.Visibility != Visibility.Visible || Rail.Parent!=player.RailHost)
                    throw new Exception("Caption not returned to window");
                LeavePlayer();
                Log("Returned to grid");
            }
            var testRoute = new Route("Liked","喜欢");
            var simulated = new SavedList([new Card{Video=new Video{ID="test"}}],3,true,Environment.TickCount64+5000,Api.Profile,null,"");
            var originalLogin=signedIn;
            signedIn=true;
            personal["Liked"]=simulated;
            if(RestoreList(testRoute,true)) throw new Exception("Refresh used cached page");
            personal["Liked"]=simulated with { Account="other-account" };
            if(RestoreList(testRoute,false)) throw new Exception("Account isolation failed");
            personal["Liked"]=simulated with { Expires=0 };
            if(RestoreList(testRoute,false)) throw new Exception("Restored expired page");
            items.Clear();
            seen.Clear();
            personal["Liked"]=simulated;
            if(!RestoreList(testRoute,false) || pageNo!=3 || !hasMore || !seen.Contains("test"))
                throw new Exception("Personal list cursor did not resume");
            signedIn=originalLogin;
            Log("Personal cache refresh, account, expiry, cursor OK");
            Navigate(new("Feed","推荐"));
            if(PageHeader.Visibility!=Visibility.Collapsed || (busy && Progress.Visibility!=Visibility.Visible))
                throw new Exception("Feed loading state");
            for (int wait=0; wait<96 && (busy || current==null && Empty.Visibility!=Visibility.Visible); wait++) await Task.Delay(250);
            Log($"Feed items={items.Count}, selected={selected}, opened={current!=null}, status {EmptyReason.Text} {Notice.Message}");
            if (current==null || selected!=0 || Tiles.Visibility!=Visibility.Collapsed || Watch.Visibility!=Visibility.Visible)
                throw new Exception("Feed did not open its first video");
            for(int i=0; i<55 && player!.PositionSeconds < 1 && current?.Live==null; i++) await Task.Delay(220);
            Log($"Feed media {player!.FrameWidth}×{player.FrameHeight}, time {player.PositionSeconds}");
            if (clean || authActive || Bar.Visibility!=Visibility.Visible || !Nav.IsPaneVisible || Rail.Parent!=player.RailHost || Caption.Parent!=player.CaptionHost)
                throw new Exception("Feed must retain navigation and use in-player controls");
            if (player.PositionSeconds < .1 && (player.FrameWidth==0 || current?.Live==null))
                throw new Exception("First feed video did not start");
            Log($"Normal root {Root.ActualWidth}x{Root.ActualHeight}, nav open={Nav.IsPaneOpen}, title={Bar.ActualHeight}, stage {Stage.ActualWidth}x{Stage.ActualHeight}");
            if (Math.Abs(Watch.ActualWidth-Stage.ActualWidth)>1 || Math.Abs(Watch.ActualHeight-Stage.ActualHeight)>1)
                throw new Exception("Feed normal has a gutter");
            player.ShowToolbar();
            await Task.Delay(210);
            CheckHeader(false);
            CheckRail();
            foreach(var action in new[]{Like,Discuss,Save,Share,Options})
            {
                if(action.Visibility!=Visibility.Visible) continue;
                VisualStateManager.GoToState(action,"PointerOver",false);
                await Task.Delay(45);
                var face=(ContentPresenter)VisualTreeHelper.GetChild(action,0);
                if(face.Background is SolidColorBrush fill && fill.Color.A!=0)
                    throw new Exception($"Hover background on {action.Name}: {fill.Color}");
                VisualStateManager.GoToState(action,"Normal",false);
            }
            Log("Transparent interaction hover verified");
            await Snap("feed");
            var wholeWidth=Stage.ActualWidth;
            Act(Discuss,new());
            await Task.Delay(85);
            Log($"Opening comments {Aside.ActualWidth} player {Stage.ActualWidth} total {wholeWidth}");
            if(player.AnimationsEnabled && panelMotion!=null && (Aside.ActualWidth<=0 || Stage.ActualWidth>=wholeWidth))
                throw new Exception("Comments did not animate");
            await Snap("opening-comments");
            for(int i=0;i<20 && Thread.Items.Count==0;i++) await Task.Delay(200);
            await Task.Delay(280);
            player.ShowToolbar();
            await Snap("feed-comments");
            if(Send.Content is not FontIcon || Bullet.Content is not FontIcon || Picture.Content is not FontIcon)
                throw new Exception("Expected native composer icons");
            double asideStart=Aside.TransformToVisual(Watch).TransformPoint(new(0,0)).X;
            Log($"Feed width {wholeWidth}, player {Stage.ActualWidth}, aside {asideStart}+{Aside.ActualWidth}, comments {Thread.Items.Count}");
            if (Aside.Visibility!=Visibility.Visible || Microsoft.UI.Xaml.Controls.Grid.GetColumn(Aside)!=2 || Stage.ActualWidth>=wholeWidth || Math.Abs(asideStart-Stage.ActualWidth)>2)
                throw new Exception("Comments must be on the right");
            if(SideTabs.TabItems.Count!=3 || SideTabs.TabItems.Cast<TabViewItem>().Any(t=>t.IsClosable))
                throw new Exception("Comment side tabs");
            Input.Text="临时草稿";
            var originalVideo=current;
            Act(AvatarButton,new());
            for(int n=0;n<30 && SideWorks.Footer is ProgressRing;n++) await Task.Delay(150);
            await Task.Delay(450);
            Log($"Author tab rows={SideWorks.Items.Count}, stats={SideStats.Text}, width={SideTabs.ActualWidth}");
            if(SideTabs.SelectedIndex!=1 || AuthorPanel.Visibility!=Visibility.Visible ||
                Composer.Visibility!=Visibility.Collapsed || SideWorks.Footer==null || current!=originalVideo)
                throw new Exception("Author tab did not open");
            if(SideWorks.Items.Count==0 || SideWorks.Items[0] is not Grid firstRow ||
                firstRow.ColumnDefinitions.Count!=3 || firstRow.Children[0] is not Button firstWork ||
                firstWork.ActualWidth < 40 || Math.Abs(firstWork.ActualHeight-firstWork.ActualWidth*16/9)>3)
                throw new Exception("Author card size");
            await Snap("side-author");
            SideTabs.SelectedIndex=2;
            for(int n=0;n<30 && SideRelated.Footer is ProgressRing;n++) await Task.Delay(150);
            await Task.Delay(450);
            Log($"Related rows={SideRelated.Items.Count}");
            if(SideRelated.Visibility!=Visibility.Visible || Composer.Visibility!=Visibility.Collapsed || SideRelated.Items.Count==0)
                throw new Exception("Related tab did not open");
            await Snap("side-related");
            Act(Discuss,new());
            await Task.Delay(120);
            if(Thread.Visibility!=Visibility.Visible || Composer.Visibility!=Visibility.Visible || Input.Text!="临时草稿")
                throw new Exception("Comments draft lost");
            Input.Text="";
            Log("Comment, author and related tabs verified");
            var (surfaceWidth, surfaceHeight, _) = player.VideoSurfaceGeometry;
            var expectedScreen = current is { Live:null, Album:null } && player.FrameWidth > 0;
            Act(Discuss,new());
            await Task.Delay(75);
            if (expectedScreen)
            {
                var (renderWidth, renderHeight, center) = player.VideoSurfaceGeometry;
                if (Math.Abs(renderWidth-surfaceWidth)>1 || Math.Abs(renderHeight-surfaceHeight)>1 ||
                    Math.Abs(center-Stage.ActualWidth/2)>1)
                    throw new Exception("Video surface resized or failed to track the first close animation");
            }
            await Task.Delay(250);
            if(Math.Abs(Stage.ActualWidth-wholeWidth)>1) throw new Exception("Player width not restored");
            if (expectedScreen && Math.Abs(player.VideoSurfaceGeometry.Center-wholeWidth/2)>1)
                throw new Exception("Video stayed in the narrowed viewport after the first close");
            Log($"First comment close restored player and video geometry, stable surface checked={expectedScreen}");
            Act(Discuss,new());
            await Task.Delay(65);
            Act(Discuss,new());
            await Task.Delay(55);
            Act(Discuss,new());
            await Task.Delay(330);
            if (discussion==null || panelMotion!=null || !Aside.IsHitTestVisible ||
                Math.Abs(Aside.ActualWidth+Stage.ActualWidth-wholeWidth)>1) throw new Exception("Panel reversal failed");
            Act(CloseAside,new());
            await Task.Delay(330);
            if (Aside.Visibility!=Visibility.Collapsed || Math.Abs(Stage.ActualWidth-wholeWidth)>1)
                throw new Exception("Panel close failed");
            Log("Rapid panel reversal and restore verified");
            var normalHeight=AppWindow.TitleBar.PreferredHeightOption;
            var normalForeground=AppWindow.TitleBar.ButtonForegroundColor;
            player.Shortcut("clean");
            await Task.Delay(500);
            Log($"Window full {Stage.ActualWidth}x{Stage.ActualHeight}, root {Root.ActualWidth}x{Root.ActualHeight}, title={AppWindow.TitleBar.Height}");
            CheckWindowButtons();
            CheckHeader(true);
            CheckRail();
            await player.CheckDanmaku();
            Log("Transparent danmaku with outline and glyph shadow OK");
            await Snap("feed-full");
            Act(Discuss,new());
            await Task.Delay(350);
            CheckWindowButtons();
            CheckHeader(true);
            await Snap("window-comments");
            var sameVideo=current;
            var stackCount=history.Count;
            Input.Text="仅用于本地测试，切换显示模式后保留";
            Act(ReturnButton,new());
            await Task.Delay(420);
            if (clean || !Nav.IsPaneVisible || current!=sameVideo || history.Count!=stackCount ||
                discussion==null || Input.Text.Length==0 || page.Method!="Feed")
                throw new Exception("Window back navigated away or lost the draft");
            CheckHeader(false);
            player.Shortcut("clean");
            await Task.Delay(350);
            if(!clean || current!=sameVideo || discussion==null || Input.Text.Length==0)
                throw new Exception("Window fullscreen lost the draft");
            Act(CloseAside,new());
            await Task.Delay(260);
            Log("Return from window fullscreen kept feed, video, history and draft");
            if (!clean || Nav.IsPaneVisible || Bar.Visibility==Visibility.Visible || Math.Abs(Root.ActualWidth-Stage.ActualWidth)>2 || Math.Abs(Root.ActualHeight-Stage.ActualHeight)>2)
                throw new Exception("Gutter in window fullscreen");
            if(items.Count>1)
            {
                var warmed=clips.GetValueOrDefault(items[1].Video!.PlayURL)?.Local!=null;
                Log($"Prefetch ready={clips.Values.Count(c=>c.Local!=null)}/{clips.Count}, next={warmed}");
                var change=Step(1);
                await Task.Delay(70);
                Log($"Swipe incoming={NextPage?.Visibility} height={Watch.ActualHeight} allowed={player.CanSlide}");
                await change;
                if (selected!=1 || !player.HasOverlay(Caption) || CaptionText(Description)!=current!.Desc)
                    throw new Exception("Feed swipe or caption failed");
                if(warmed)
                {
                    for(int i=0;i<50 && player.PositionSeconds<.5;i++)await Task.Delay(150);
                    Log($"Prefetched playback local={player.UsingLocalStream}, frame={player.FrameWidth}, time={player.PositionSeconds}");
                    if(player.PositionSeconds<.1 || player.FrameWidth==0)throw new Exception("Prefetched playback failed");
                }
                if (current is { Live:null, Album:null } && player.FrameWidth > 0)
                {
                    Act(Discuss,new());
                    await Task.Delay(280);
                    var beforeClose = player.VideoSurfaceGeometry;
                    Act(CloseAside,new());
                    await Task.Delay(300);
                    var afterClose = player.VideoSurfaceGeometry;
                    if (Aside.Visibility != Visibility.Collapsed ||
                        Math.Abs(afterClose.Width-beforeClose.Width)>1 ||
                        Math.Abs(afterClose.Center-Stage.ActualWidth/2)>1)
                        throw new Exception("First comment close after swiping left the video narrowed");
                    Log("First comment close after swiping restored full video geometry");
                }
                await Step(-1);
                if(selected!=0 || !player.HasOverlay(Caption))throw new Exception("Feed previous failed");
            }
            Command("fullscreen");
            await Task.Delay(660);
            var screen=Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
            var scale=Root.XamlRoot.RasterizationScale;
            Log($"Fullscreen {Stage.ActualWidth}x{Stage.ActualHeight} at {scale}, screen {screen.OuterBounds.Width}x{screen.OuterBounds.Height}");
            if (AppWindow.Presenter.Kind!=Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen ||
                Bar.Visibility!=Visibility.Collapsed || Nav.IsPaneVisible || Caption.Parent!=player.CaptionHost ||
                Math.Abs(Stage.ActualWidth*scale-screen.OuterBounds.Width)>4 || Math.Abs(Stage.ActualHeight*scale-screen.OuterBounds.Height)>4)
                throw new Exception("System fullscreen did not occupy the monitor");
            Command("exit");
            await Task.Delay(350);
            // The presenter changes before Windows finishes restoring the title bar.
            for (int wait=0;wait<30 && AppWindow.TitleBar.RightInset<90*scale;wait++) await Task.Delay(60);
            if(!clean || Nav.IsPaneVisible || Bar.Visibility==Visibility.Visible)
                throw new Exception("F11 did not preserve the previous window layout");
            CheckWindowButtons();
            Act(ReturnButton,new());
            await Task.Delay(420);
            if(clean || Bar.Visibility!=Visibility.Visible || !Nav.IsPaneVisible || Caption.Parent!=player.CaptionHost)
                throw new Exception("Exit window fullscreen must restore the feed");
            if (AppWindow.TitleBar.PreferredHeightOption!=normalHeight || AppWindow.TitleBar.ButtonForegroundColor!=normalForeground ||
                PlayerDragRegion.Visibility!=Visibility.Collapsed || AsideContent.Padding.Top!=14)
                throw new Exception("Normal title bar not restored");
            Log($"Normal restored {Stage.ActualWidth}x{Stage.ActualHeight}, nav open={Nav.IsPaneOpen}");
            CheckHeader(false);
            var beforeResize=AppWindow.Size;
            var beforeMini=AppWindow.Position;
            Command("compact");
            await Task.Delay(420);
            if(!mini || AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { IsResizable:true, IsAlwaysOnTop:true })
                throw new Exception("Mini presenter failed");
            foreach(var (w,h) in new[]{(290,190),(600,350),(1350,600)})
            {
                AppWindow.Resize(new((int)(w*scale),(int)(h*scale)));
                player.ShowToolbar();
                await Task.Delay(400);
                Log($"Mini {Stage.ActualWidth}x{Stage.ActualHeight}");
                if(Math.Abs(Stage.ActualWidth-w)>30) throw new Exception("Mini resize failed");
                player.CheckToolbar(w>1200);
            }
            Command("compact");
            await Task.Delay(450);
            if(mini || !AppWindow.Size.Equals(beforeResize) || !AppWindow.Position.Equals(beforeMini) || !Nav.IsPaneVisible)
                throw new Exception("Mini restore failed");
            Log("Mini resize and restore OK");
            AppWindow.Resize(new((int)(620*scale),beforeResize.Height));
            await Task.Delay(520);
            CheckHeader(false);
            player.ShowToolbar();
            await Snap("narrow-feed");
            foreach (var height in new[]{650,605,570})
            {
                AppWindow.Resize(new((int)(620*scale),(int)(height*scale)));
                await Task.Delay(300);
                player.ShowToolbar();
                await Task.Delay(120);
                Log($"Short player {Stage.ActualWidth}x{Stage.ActualHeight}");
                CheckRail();
            }
            await Snap("short-feed");
            AppWindow.Resize(beforeResize);
            await Task.Delay(520);
            CheckHeader(false);
            var sample = current!;
            Command("back");
            if (page.Method!="Picks" || current!=null) throw new Exception("Feed back failed");
            Log("Feed navigation OK");
            var localClip=Path.GetFullPath("sample-video/clip.mp4");
            if (File.Exists(localClip))
            {
                prefs.Folder=Path.GetDirectoryName(localClip)!;
                prefs.Downloads=[localClip];
            }
            foreach (var mode in new[]{"Messages","Notices","Settings","LiveRooms","History","Local","Downloads","Drama"})
            {
                Navigate(new(mode,menus.TryGetValue(mode,out var menu)?(string)menu.Content:mode));
                if(mode is "LiveRooms" or "Drama" or "Local" or "Downloads")
                    for (int wait=0;wait<90 && busy;wait++) await Task.Delay(250);
                await Task.Delay(550);
                Log($"{mode} cards {items.Count}, status {Notice.Message}");
                if (current!=null || Watch.Visibility!=Visibility.Collapsed)
                    throw new Exception($"{mode} started playback without selecting a work");
                if (mode=="Settings")
                {
                    await Snap("settings");
                    var left=SettingsList.TransformToVisual(SettingsScroll).TransformPoint(new(0,0)).X;
                    var right=SettingsScroll.ActualWidth-left-SettingsList.ActualWidth;
                    Log($"Settings margins {left}, {right}");
                    if (left<16 || Math.Abs(left-right)>18 || SettingsScroll.ScrollableWidth>0)
                        throw new Exception("Settings overflow or alignment");
                    if (menus.ContainsKey("Orbit") || menus.Values.Any(m=>new Route((string)m.Tag,"").NeedsLogin && m.Visibility==Visibility.Visible))
                        throw new Exception("Guest navigation");
                    var choices=startPageBox!.Items.Cast<ComboBoxItem>().ToArray();
                    if (choices.Any(c=>new Route((string)c.Tag,"").NeedsLogin)) throw new Exception("Private startup choice");
                    foreach(var key in new[]{"LiveRooms","Feed","Picks"})
                    {
                        startPageBox.SelectedItem=choices.Single(c=>(string)c.Tag==key);
                        if (StartupRoute().Method!=key || Preferences.Read().StartPage!=key)
                            throw new Exception("Startup preference not saved");
                    }
                    prefs.StartPage="Liked";
                    if (StartupRoute().Method!="Feed" || prefs.StartPage!="Liked") throw new Exception("Guest fallback");
                    var navigationOptions=SettingsList.Children.OfType<Expander>().Single();
                    if(navigationOptions.IsExpanded) throw new Exception("Navigation settings must start collapsed");
                    navigationOptions.IsExpanded=true;
                    var checkboxes=((StackPanel)navigationOptions.Content).Children.Cast<Border>()
                        .Select(row=>(CheckBox)row.Child).ToArray();
                    if(checkboxes.Length!=menus.Keys.Count(CanUsePage) || checkboxes.Any(c=>!c.IsEnabled))
                        throw new Exception("Navigation options do not match available pages");
                    var feedOption=checkboxes.Single(c=>(string)c.Content=="推荐");
                    feedOption.IsChecked=false;
                    if(menus["Feed"].Visibility!=Visibility.Collapsed || !Preferences.Read().Hidden.Contains("Feed") ||
                        StartupRoute().Method!="Picks" || startPageBox.Items.Cast<ComboBoxItem>().Any(x=>(string)x.Tag=="Feed") ||
                        choices.Any(c=>!StartPageKeys.Contains((string)c.Tag))) throw new Exception("Hidden startup choice");
                    feedOption.IsChecked=true;
                    if(menus["Feed"].Visibility!=Visibility.Visible || Preferences.Read().Hidden.Contains("Feed") ||
                        !startPageBox.Items.Cast<ComboBoxItem>().Any(x=>(string)x.Tag=="Feed"))
                        throw new Exception("Navigation choice did not return");
                    var liveOption=checkboxes.Single(c=>(string)c.Content=="直播");
                    foreach(var option in checkboxes.Where(c=>c!=liveOption)) option.IsChecked=false;
                    if(liveOption.IsEnabled || StartupRoute().Method!="LiveRooms" || startPageBox.Items.Count!=1 ||
                        menus["Picks"].Visibility!=Visibility.Collapsed)
                        throw new Exception("Last navigation choice must stay visible");
                    feedOption.IsChecked=true;
                    if(!liveOption.IsEnabled) throw new Exception("Last navigation choice remained locked");
                    foreach(var option in checkboxes) option.IsChecked=true;
                    navigationOptions.IsExpanded=false;
                    prefs.StartPage="Picks";
                    prefs.Shortcuts=new(){["next"]="Ctrl+Q",["normalRate"]=""};
                    prefs.Save();
                    var savedKeys=Preferences.Read().Shortcuts;
                    var shortcuts=new PlaybackHints(savedKeys);
                    if (shortcuts.Key("next")!=DisplayKey("Ctrl+Q") || shortcuts.Key("normalRate")!="" ||
                        shortcuts.Key("toggle")!=DisplayKey("Space") || Conflict(savedKeys,"prev","Ctrl+Q")==null)
                        throw new Exception("Shortcut preferences");
                    prefs.Shortcuts.Clear();
                    prefs.Save();
                    Log("Shortcut remapping, conflicts and disabling OK");
                    Log("Startup choices and guest fallback verified");
                    AppWindow.Resize(new((int)(560*scale),beforeResize.Height));
                    await Task.Delay(400);
                    await Snap("settings-small");
                    if (SettingsScroll.ScrollableWidth>0 || SettingsList.ActualWidth>SettingsScroll.ActualWidth-38)
                        throw new Exception("Narrow settings overflow");
                    SettingsSelector.SelectedItem=PlaybackSection;
                    await Task.Delay(250);
                    var settingsOrigin=SettingsTitle.TransformToVisual(Root).TransformPoint(new(0,0));
                    var settingsBaseline=settingsOrigin.Y+SettingsTitle.BaselineOffset;
                    Navigate(page with { Tab=1 });
                    await Task.Delay(550);
                    if (SettingsHeader.Visibility!=Visibility.Collapsed || ShortcutHeader.ActualHeight<=0)
                        throw new Exception("Shortcut header missing");
                    foreach (var heading in new[]{SettingsParentTitle,ShortcutTitle})
                    {
                        var origin=heading.TransformToVisual(Root).TransformPoint(new(0,0));
                        if (Math.Abs(origin.Y+heading.BaselineOffset-settingsBaseline)>0.5 ||
                            (heading==SettingsParentTitle && Math.Abs(origin.X-settingsOrigin.X)>0.5))
                            throw new Exception("Settings breadcrumb alignment");
                    }
                    SettingsScroll.ChangeView(null,SettingsScroll.ScrollableHeight,null,true);
                    await Task.Delay(200);
                    GoBack();
                    await Task.Delay(550);
                    if (SettingsSelector.SelectedItem!=PlaybackSection || SettingsScroll.VerticalOffset!=0 ||
                        SettingsHeader.ActualHeight<=0 || SettingsList.Children.LastOrDefault() is not Button)
                        throw new Exception("Shortcut return did not restore playback settings");
                    SettingsSelector.SelectedItem=UpdatesSection;
                    if (lastCheckHint==null || startPageBox!=null) throw new Exception("Settings section mismatch");
                    SettingsSelector.SelectedItem=InterfaceSection;
                    AppWindow.Resize(beforeResize);
                    await Task.Delay(400);
                }
                if (mode is "Local" or "Downloads" && File.Exists(localClip))
                {
                    var row = items.Single(x=>x.Video?.ID==localClip);
                    var opened = Nav.IsPaneOpen;
                    OpenVideo(row.Video!,items.IndexOf(row));
                    for (int wait=0;wait<30 && player.FrameWidth==0;wait++) await Task.Delay(150);
                    await Task.Delay(200);
                    CheckContentPlayer(opened);
                    if (player.FrameWidth!=320 || player.FrameHeight!=180 || Like.Visibility==Visibility.Visible ||
                        RailAuthor.Visibility==Visibility.Visible || Discuss.Visibility==Visibility.Visible)
                        throw new Exception("Local playback or action visibility");
                    var timed = CommentText(new Comment {
                        Text = "🙂@甲 [赞] 看这里：0:02 和 00：03 [0:04] 0:06 1:75:02",
                        Links = [new(4,8,1,"test-user")]
                    }, videoToken.Token);
                    var parts = ((Microsoft.UI.Xaml.Documents.Paragraph)timed.Blocks[0]).Inlines;
                    var links = parts.OfType<Microsoft.UI.Xaml.Documents.Hyperlink>().ToArray();
                    if (!links.Select(link=>((Microsoft.UI.Xaml.Documents.Run)link.Inlines[0]).Text)
                            .SequenceEqual(new[]{"@甲","0:02","00：03","0:04"}) ||
                        links.Any(link=>link.FontWeight.Weight!=Microsoft.UI.Text.FontWeights.Normal.Weight) ||
                        parts.OfType<Microsoft.UI.Xaml.Documents.InlineUIContainer>().Count()!=1)
                        throw new Exception("Comment timestamps, mention or emoji");
                    Act(TitleBack,new());
                    if (!items.Contains(row) || current!=null || Browse.Visibility!=Visibility.Visible)
                        throw new Exception("Missing local list");
                }
                if (mode is "Messages" or "Notices")
                {
                    var open = Nav.IsPaneOpen;
                    inbox!.SeedPlaybackTest();
                    OpenVideo(sample,-1);
                    await Task.Delay(280);
                    CheckContentPlayer(open);
                    inbox.CheckPlaybackState(true);
                    Act(TitleBack,new());
                    await Task.Delay(250);
                    inbox.CheckPlaybackState(false);
                    if (current!=null || Inbox.Visibility!=Visibility.Visible || page.Method!=mode)
                        throw new Exception("Missing inbox after playback");
                    Log($"{mode} playback preserved local state");
                }
                if (mode=="Drama")
                {
                    int index = Math.Min(items.Count-1,1);
                    if(index<0 || items[index].Video is not { } choice) throw new Exception($"Missing {mode} selection");
                    var paneOpen = Nav.IsPaneOpen;
                    var count = history.Count;
                    var origin = page;
                    OpenVideo(choice,index);
                    await Task.Delay(610);
                    CheckContentPlayer(paneOpen);
                    if (current!=choice || selected!=index) throw new Exception("Wrong video selected");
                    await Snap(mode+"-player");
                    if(mode=="Drama")
                    {
                        if (index>0)
                        {
                            await Step(-1);
                            if (selected!=index-1 || current!=items[index-1].Video) throw new Exception("Drama previous");
                            await Step(1);
                        }
                        Command("comments");
                        await Task.Delay(240);
                        if (Aside.Visibility!=Visibility.Visible || Stage.ActualWidth>=Watch.ActualWidth)
                            throw new Exception("Drama comments not docked");
                        Command("comments");
                        Command("clean");
                        await Task.Delay(310);
                        CheckHeader(true);
                        Act(ReturnButton,new());
                        await Task.Delay(350);
                        CheckContentPlayer(paneOpen);
                        if(current!=choice) throw new Exception("Drama window fullscreen lost selection");
                    }
                    Act(TitleBack,new());
                    await Task.Delay(300);
                    if (current!=null || page!=origin || history.Count!=count || Browse.Visibility!=Visibility.Visible ||
                        Nav.IsPaneOpen!=paneOpen || items[index].Video!=choice ||
                        Tiles.Visibility!=Visibility.Visible)
                        throw new Exception($"Player return lost the {mode} list");
                    Log($"{mode} list and selection restored");
                }
                if (mode=="LiveRooms" && items.Where(i=>i.Video?.Live!=null).OrderByDescending(i=>i.Video!.Live!.Viewers.Contains("万")?1000000:int.TryParse(i.Video.Live.Viewers,out int count)?count:0).FirstOrDefault() is { } first)
                {
                    var paneOpen = Nav.IsPaneOpen;
                    OpenVideo(first.Video!,items.IndexOf(first));
                    await Task.Delay(270);
                    CheckContentPlayer(paneOpen);
                    ShowThread();
                    for(int i=0;i<62 && player!.FrameWidth==0;i++)await Task.Delay(300);
                    for(int i=0;i<40 && Thread.Items.Count==0;i++) await Task.Delay(500);
                    Log($"Live {player!.FrameWidth}×{player.FrameHeight}, messages={Thread.Items.Count} {Notice.Message}");
                    Act(TitleBack,new());
                    if (sample.Live == null)
                    {
                        var b = items.FirstOrDefault(x=>x.Video?.Live==null && x.Video!=null)?.Video ?? sample;
                        items.Clear();
                        hasMore=false;
                        items.Add(new Card {Video=sample});
                        items.Add(new Card {Video=b});
                        items.Add(first);
                        items.Add(new Card {Video=sample});
                        OpenVideo(sample,0);
                        ShowThread();
                        await Task.Delay(350);
                        var slide=Step(1);
                        await Task.Delay(75);
                        if (player.CanSlide && !slide.IsCompleted &&
                            (NextPage?.Visibility!=Visibility.Visible || NextPage.Aside.Visibility!=Visibility.Visible ||
                             Aside.Parent!=Watch || NextPage.Parent!=SwipeStrip ||
                             Math.Abs(NextPage.Aside.ActualWidth-Aside.ActualWidth)>1))
                            throw new Exception("Missing incoming comments during transition");
                        await slide;
                        if (discussion==null || selected!=1) throw new Exception("Comment state lost between works");
                        await Step(1);
                        if (discussion!=null || selected!=2) throw new Exception("Video comments opened live chat");
                        await Step(1);
                        if (discussion==null || selected!=3) throw new Exception("Live dropped comments");
                        EndThread();
                        await Step(-1);
                        ShowThread();
                        await Step(-1);
                        if (discussion!=null || selected!=1) throw new Exception("Live chat opened video comments");
                        Log("Swipe and video/live/video comment isolation OK");
                        LeavePlayer();
                    }
                }
            }
            Error(new ApiException("测试验证提示", verify:true));
            var generation=authGeneration;
            Error(new ApiException("测试重复提示", verify:true));
            await Task.Delay(350);
            Root.UpdateLayout();
            var position=AccountDialog.TransformToVisual(Root).TransformPoint(new(0,0));
            if (!authActive || !verifying || !AccountOverlay.IsHitTestVisible || Nav.IsEnabled ||
                authGeneration!=generation || position.X != position.Y || position.X<1 ||
                Math.Abs(AccountDialog.ActualWidth+2*position.X-Root.ActualWidth)>1 ||
                Math.Abs(AccountDialog.ActualHeight+2*position.Y-Root.ActualHeight)>1)
                throw new Exception("Verification dialog layout or duplicate prompt");
            for(int i=0;i<65 && !LoginDone.IsEnabled;i++) await Task.Delay(500);
            if(!LoginDone.IsEnabled || !authActive || LoginDone.Content.ToString()!="完成验证")
                throw new Exception("Manual verification unavailable or false auto-completion");
            Log("Verification page "+AccountHint.Text);
            EndLogin();
            if(authActive || !Nav.IsEnabled) throw new Exception("Verification cancel failed");
            Log($"Verification dialog, equal margin {position.X}, deduplication and cancel OK");
            ShowLogin(false);
            for(int i=0;i<60 && !LoginDone.IsEnabled;i++) await Task.Delay(500);
            Log($"Login {AccountHint.Text} ready={LoginDone.IsEnabled}");
            EndLogin();
            var result=await account.Invoke("Eval", System.Text.Json.JsonSerializer.SerializeToElement(new {js="return document.location.hostname;"}));
            Log("Official component "+result);
            if(result?.ToString()!="www.douyin.com")throw new Exception("Login page unavailable");
            Log("OK");
        }
        catch(Exception e) {Log(e.ToString());}
        Close();
    }
}


public sealed partial class MessagesView
{
    internal void SeedPlaybackTest()
    {
        if (_notifications) NoticeFilter.SelectedIndex=1;
        else
        {
            SetCurrent(new Messaging.Conversation { ID="test-draft" });
            Draft.Text="仅供本地测试";
        }
    }
    internal void CheckPlaybackState(bool playing)
    {
        if (_lifetime==null || _playbackActive!=playing || (playing && _poll.IsEnabled) ||
            (_notifications ? NoticeFilter.SelectedIndex!=1 : _current?.ID!="test-draft" || Draft.Text!="仅供本地测试"))
            throw new Exception("Message draft or filter lost while viewing a video");
    }
}

public sealed partial class PlayerView
{
    internal void CheckHeatCurve()
    {
        duration=60;
        var first=Enumerable.Range(0,17)
            .Select(_=>new Danmaku{At=16_000_000_000,Text="峰值"}).ToArray();
        SetHeatWindow(0,first);
        SetHeatWindow(0,first);
        if(HeatCurve.Visibility!=Visibility.Collapsed) throw new Exception("Repeated window counted twice");
        SetHeatWindow(32_000_000_000,[new Danmaku{At=60_000_000_000,Text="越界"}]);
        if(HeatCurve.Visibility!=Visibility.Collapsed) throw new Exception("Out-of-range comment affected density");
        SetHeatWindow(32_000_000_000,[new Danmaku{At=48_000_000_000,Text="测试"}]);
        if(HeatCurve.Visibility!=Visibility.Visible || HeatCurve.Data is not PathGeometry geometry ||
            Math.Abs(HeatCurve.Fill.Opacity-.3)>.001 || HeatBase.Color.A!=0)
            throw new Exception("Missing heat curve or gradient");
        var peak=geometry.Figures[0].Segments.Cast<BezierSegment>().MinBy(s=>s.Point3.Y)!.Point3;
        if(Math.Abs(peak.X/1000*duration-16)>1) throw new Exception("Incorrect danmaku peak");
        duration=60.1;
        RedrawHeat();
        if(HeatCurve.Visibility!=Visibility.Collapsed) throw new Exception("Rounded up a density below 0.3");
        duration=120;
        SetHeatWindow(0,[..first,..first]);
        if(HeatCurve.Visibility!=Visibility.Collapsed) throw new Exception("35 comments over 120 seconds should be hidden");
        ClearHeat();
        if(HeatCurve.Visibility!=Visibility.Collapsed || HeatCurve.Data!=null) throw new Exception("Stale heat curve");
        ShowDanmakuHeat=false;
        duration=60;
        SetHeatWindow(0,[..first,..first]);
        if(HasHeatWindow(0) || HeatCurve.Visibility!=Visibility.Collapsed)
            throw new Exception("Disabled heat curve still collected data");
        ShowDanmakuHeat=true;
    }

    internal async Task CheckDanmaku()
    {
        var icon = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
        var preview = new PlayerView(previewOnly:true) { DanmakuEmoji = name => name=="[赞]" ? icon : null };
        if (preview.RenderDanmaku("😀[赞]文字[赞][赞]", 480, 1.25) is not Microsoft.UI.Xaml.Controls.Canvas mixed ||
            mixed.Children.Count!=4 || preview.RenderDanmaku("[未知]",480,2) is not Microsoft.UI.Xaml.Controls.Image)
            throw new Exception("Inline danmaku emoji or unknown token handling");
        var crowded = preview.RenderDanmaku(string.Concat(Enumerable.Repeat("[赞]",80)), 240, 2);
        if (crowded is not Microsoft.UI.Xaml.Controls.Canvas strip || strip.Width>240 || strip.Children.Count<2 ||
            strip.Children.OfType<Microsoft.UI.Xaml.Controls.Grid>().Any(e=>Microsoft.UI.Xaml.Controls.Canvas.GetLeft(e)+e.Width>strip.Width))
            throw new Exception("Trailing emoji exceed the danmaku viewport");
        // Old text may still be off-screen to the right after the window narrows.
        var prior=new DanmakuLane(6000, 300);
        if (prior.Available(1000, 1200, 200) || !prior.Available(2300, 1200, 200) ||
            prior.Available(0, 1920, 320) || !prior.Available(200, 1920, 320))
            throw new Exception("New danmaku would overlap after resize");
        bool enabled=DanmakuEnabled;
        int savedOpacity=bulletOpacity;
        try
        {
            ClearBullets();
            DanmakuEnabled=true;
            ShowDanmaku("弹幕效果测试  WinUI 3");
            await Task.Delay(400);
            if (Comments.Children.Count==0 || Comments.Children[0] is not Microsoft.UI.Xaml.Controls.Image line ||
                line.Source is not Microsoft.Graphics.Canvas.UI.Xaml.CanvasImageSource || line.Shadow!=null)
                throw new Exception("Danmaku text and outline must move together without a shadow");
            SetBulletOpacity(30);
            if (Math.Abs(line.Opacity-.3)>.001 ||
                Comments.Opacity!=1)
                throw new Exception("Danmaku effects must fade with the text");
            SetBulletOpacity(savedOpacity);
            if(!bulletAnimations.TryGetValue(line,out var controller)) throw new Exception("Danmaku controller missing");
            var oldExit=lanes[0].ExitAt;
            Pause(true);
            await Task.Delay(500);
            if(frozenAt==0 || !Comments.Children.Contains(line)) throw new Exception("Danmaku moved while paused");
            Pause(false);
            if(frozenAt!=0 || lanes[0].ExitAt-oldExit<450) throw new Exception("Danmaku did not resume");
            controller.Progress=.95f;
            Pause(true);
            await Task.Delay(800);
            if(!Comments.Children.Contains(line)) throw new Exception("Paused line expired");
            Pause(false);
            for(int i=0;i<22 && Comments.Children.Contains(line);i++) await Task.Delay(100);
            if(Comments.Children.Contains(line)) throw new Exception("Resumed line never finished");
            if (Comments.Margin.Top<32) throw new Exception("Danmaku overlaps the window controls");
        }
        finally
        {
            ClearBullets();
            SetBulletOpacity(savedOpacity);
            DanmakuEnabled=enabled;
        }
    }
    internal bool UsingLocalStream=>source?.Uri?.IsLoopback==true;
    internal (double Width, double Height, double Center) VideoSurfaceGeometry =>
        (Screen.Width, Screen.Height, ScreenTransform.TranslateX + Screen.Width * ScreenTransform.ScaleX / 2);
    internal uint FrameWidth=>player?.PlaybackSession.NaturalVideoWidth??0;
    internal uint FrameHeight=>player?.PlaybackSession.NaturalVideoHeight??0;
    internal string VisibilityState() => $"paused={paused} clean={clean} failed={failed} hovered={hovering} dragging={dragging} remaining={chromeUntil-Now} pulse={pulse.IsEnabled}";
    internal bool ChromeVisible => Chrome.Visibility == Visibility.Visible || OverlayTools.Visibility == Visibility.Visible;
    internal void CheckToolbar(bool wide)
    {
        foreach(var button in new[]{Mini,Clean,FullScreenButton})
        {
            var x=button.TransformToVisual(Stage).TransformPoint(new(0,0)).X;
            if(button.Visibility!=Visibility.Visible || button.ActualWidth<30 || x<0 || x+button.ActualWidth>Stage.ActualWidth+1)
                throw new Exception($"Clipped {button.Name} at {x} in {Stage.ActualWidth}");
        }
        if(new FrameworkElement[]{ChaptersText,BulletText,LoopText,ModeText,AudioText,RateIcon,MiniText,CleanText,FullScreenText,DefinitionIcon}
            .Any(label=>label.Visibility!=Visible(wide)) || DefinitionText.Visibility!=Visibility.Visible)
            throw new Exception("Mixed button labels");
        if(Stage.ActualWidth<300 && OptionsButton.Visibility!=Visibility.Visible) throw new Exception("Missing overflow");
        var saved=AutoNext;
        foreach(var enabled in new[]{true,false,saved})
        {
            AutoNext=enabled;
            UpdateButtons();
            if(SequenceIcon.Visibility!=Visible(enabled) || LoopIcon.Visibility!=Visible(!enabled)) throw new Exception("Playback mode icon");
        }
        var streams=definitions.ToArray();
        var labelBefore=smartLabel;
        definitions.Clear();
        definitions.Add(("智能",[]));
        definitions.Add(("4K",[]));
        smartLabel=Resolution.FromSize(540,960);
        var names=QualityItems().Select(x=>x.Text).ToArray();
        if(!names.Contains("智能（540P）") || !names.Contains("最高（4K）")) throw new Exception("Quality labels");
        definitions.Clear();
        definitions.AddRange(streams);
        smartLabel=labelBefore;
    }

    internal void ShowToolbar() => ShowChrome();
    internal bool HasOverlay(UIElement caption) => ChromeVisible && OverlayCaption.Children.Contains(caption);
    internal string ButtonInfo() => $"window button x={Clean.ActualOffset.X}, fullscreen x={FullScreenButton.ActualOffset.X}";
}
