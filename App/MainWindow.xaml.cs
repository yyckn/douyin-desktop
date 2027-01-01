using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.System;

using System.Runtime.InteropServices.WindowsRuntime;

namespace MyDouyin;
public sealed partial class MainWindow : Window
{
    OfficialAccount account;
    readonly Preferences prefs = Preferences.Read();
    readonly bool useMpvAtStartup;
    readonly ObservableCollection<Card> items = [];
    readonly Stack<Route> history = new();
    readonly HashSet<string> seen = [];
    readonly Dictionary<string,NavigationViewItem> menus = [];
    readonly DispatcherTimer hideNotice = new() { Interval = TimeSpan.FromSeconds(5) };
    CancellationTokenSource pageToken = new(), suggestToken = new();
    Route page = new("Picks", "精选");
    Category[]? tabs;
    JsonElement[]? liveTabs;
    Profile? self, profile;
    MessagesView? inbox;
    CancellationTokenSource? badgeLifetime;
    int noticeGeneration;

    void RenderStats(Profile u)
    {
        CopyHandle.Visibility = Show(!string.IsNullOrWhiteSpace(u.Handle));
        ProfileStats.Children.Clear();
        void AddStat(string label, long count, string method)
        {
            var caption = new TextBlock();
            caption.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text=label+" " });
            caption.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run {
                Text=Card.Count(count), FontWeight=Microsoft.UI.Text.FontWeights.Bold });
            var button = new Button { Content=caption, Padding=new(4,3,4,3),
                Style=(Style)Application.Current.Resources["SubtleButtonStyle"] };
            button.Click+=(_,_)=>{
                if (method=="Posts")
                {
                    var posts=page.SecUID=="" ? "MyPosts" : "Posts";
                    if (page.Method!=posts) Navigate(page with {Method=posts,Tab=0,Keyword=""});
                }
                else Run(()=>ShowProfileList(u,method,label,count));
            };
            ProfileStats.Children.Add(button);
        }
        AddStat("作品",u.Works,"Posts");
        AddStat("关注",u.Following,"Following");
        AddStat("粉丝",u.Followers,"Followers");
        AddStat("获赞",u.Liked,"Likes");
        string signature=u.Signature?.Trim() ?? "";
        WriteWebText(ProfileBio.Inlines,signature);
        ProfileBio.Visibility = Show(signature.Length > 0);
    }

    async void CopyProfileHandle(object sender,RoutedEventArgs e)
    {
        if (profile?.Handle is not { Length: >0 } handle) return;
        if (await TryCopyText(handle, "handle")) Toast("已复制抖音号");
    }

    async Task ShowProfileList(Profile user,string method,string label,long count)
    {
        bool likes=method=="Likes";
        bool own=page.SecUID=="" || (self!=null && self.ID==user.ID);
        var list=new ListView { SelectionMode=ListViewSelectionMode.None, IsItemClickEnabled=true,
            Height=Math.Clamp(Root.ActualHeight*.5,125,440),Width=Math.Clamp(Root.ActualWidth-100,200,400) };
        var next=new Button { Content="加载更多",HorizontalAlignment=HorizontalAlignment.Center };
        var message=new TextBlock { TextWrapping=TextWrapping.Wrap };
        var body=new StackPanel { Spacing=8,Children={message,list,next} };
        var dialog=new ContentDialog { Title=$"{label} {count:N0}",Content=body,XamlRoot=Root.XamlRoot,CloseButtonText="关闭" };
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(pageToken.Token);
        int number=0;
        string? selected=null;
        var ids=new HashSet<string>();
        void Add(string id,string name,string avatar,string detail)
        {
            var line=new Grid { Tag=id,ColumnSpacing=10,Padding=new(0,6,0,6) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.Children.Add(new PersonPicture { DisplayName=name,ProfilePicture=Card.Image(avatar,80),Width=38,Height=38 });
            var text=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
            text.Children.Add(new TextBlock {Text=name,TextTrimming=TextTrimming.CharacterEllipsis});
            if(detail.Length>0) text.Children.Add(new TextBlock {Text=detail,Opacity=.72,FontSize=12,TextWrapping=TextWrapping.Wrap});
            Grid.SetColumn(text,1);
            line.Children.Add(text);
            list.Items.Add(line);
        }
        ScrollViewer? scroll=null;
        bool loading=false,morePages=true;
        void CheckEnd()
        {
            if (!loading && morePages && !cancel.IsCancellationRequested && scroll!=null &&
                scroll.VerticalOffset >= scroll.ScrollableHeight-48) _=Load();
        }
        async Task Load()
        {
            if (loading || cancel.IsCancellationRequested) return;
            loading=true;
            next.Visibility=Visibility.Collapsed;
            next.IsEnabled=false;
            message.Text="正在加载…";
            try
            {
                int added=0;
                if(likes)
                {
                    var rows=await Api.Call<MyDouyin.Messaging.Notice[]>("Notices",new {page=number},cancel.Token);
                    foreach(var n in rows.Where(n=>n.Kind==2 && ids.Add(n.ID)))
                    {
                        Add(n.User.ID,n.User.Label,"",n.Caption+" · "+n.Stamp);
                        added++;
                    }
                    morePages=rows.Length>0;
                    message.Text="近期点赞互动，记录范围以互动消息为准。";
                }
                else
                {
                    var rows=await Api.Call<Profile[]>(method,new {SecUID=user.ID,page=number},cancel.Token);
                    foreach(var item in rows.Where(v=>ids.Add(v.ID)))
                    {
                        Add(item.ID,item.Name,item.Avatar,item.Signature??"");
                        added++;
                    }
                    morePages=added>0;
                    message.Text=list.Items.Count==0?"暂无可显示的用户":"";
                }
                number++;
                if (morePages && !cancel.IsCancellationRequested)
                    DispatcherQueue.TryEnqueue(()=>{list.UpdateLayout();CheckEnd();});
            }
            catch(OperationCanceledException) {}
            catch(Exception ex){message.Text=ex.Message;next.Content="重试";next.Visibility=Visibility.Visible;}
            finally {next.IsEnabled=true;loading=false;}
        }
        list.ItemClick+=(_,args)=>{
            if(args.ClickedItem is Grid {Tag:string id} && id.Length>0){selected=id;dialog.Hide();}
        };
        next.Click+=async (_,_)=>await Load();
        if (likes && !own)
        {
            message.Text=$"{user.Name} 累计获赞 {count:N0} 次，平台仅提供该账号的获赞总数。";
            list.Visibility=next.Visibility=Visibility.Collapsed;
        }
        else dialog.Opened+=async (_,_)=>{
            list.UpdateLayout();
            scroll=FindScrollViewer(list);
            if(scroll!=null) scroll.ViewChanged+=(_,_)=>CheckEnd();
            await Load();
        };
        await dialog.ShowAsync();
        morePages=false;
        cancel.Cancel();
        if(selected!=null) GoUser(selected);
    }

    void OpenProfileSite(object sender, RoutedEventArgs e)
    {
        if (profile is not { } user) return;
        var id = string.IsNullOrWhiteSpace(user.ID) ? page.SecUID : user.ID;
        var url = string.IsNullOrWhiteSpace(id) ? "https://www.douyin.com/user/self"
            : "https://www.douyin.com/user/" + Uri.EscapeDataString(id);
        Run(async () => { await Windows.System.Launcher.LaunchUriAsync(new Uri(url)); });
    }

    void ProfileBackdropSized(object sender, SizeChangedEventArgs e)
    {
        SizeProfileImage();
        bool tight = e.NewSize.Width < 550;
        ProfileSearchText.Visibility = ProfileWebText.Visibility = ProfileRefreshText.Visibility = Show(!tight);
        ProfileAvatar.Width = ProfileAvatar.Height = tight ? 60 : 84;
        ProfileStats.MaximumRowsOrColumns = tight ? 2 : 4;
    }
    void ProfileImageOpened(object sender, RoutedEventArgs e) => SizeProfileImage();

    async Task LoadProfileCover(Uri uri, Profile user, CancellationToken token)
    {
        try
        {
            using var input = await Windows.Storage.Streams.RandomAccessStreamReference.CreateFromUri(uri).OpenReadAsync().AsTask(token);
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(input).AsTask(token);
            var transform = new Windows.Graphics.Imaging.BitmapTransform();
            if (decoder.PixelWidth > 1600)
            {
                transform.ScaledWidth = 1600;
                transform.ScaledHeight = Math.Max(1u, (uint)(1600d * decoder.PixelHeight / decoder.PixelWidth));
            }
            var data = await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, transform,
                Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.ColorManageToSRgb).AsTask(token);
            int width = (int)(transform.ScaledWidth == 0 ? decoder.PixelWidth : transform.ScaledWidth);
            int height = (int)(transform.ScaledHeight == 0 ? decoder.PixelHeight : transform.ScaledHeight);
            var pixels = data.DetachPixelData();
            await Task.Run(() =>
            {
                for (int x = 0; x < width; x++)
                {
                    double alpha = .30 * Math.Min(1, 2d * x / width);
                    for (int i = x * 4; i < pixels.Length; i += width * 4)
                        for (int channel = 0; channel < 4; channel++)
                            pixels[i+channel] = (byte)Math.Round(pixels[i+channel] * alpha);
                }
            }, token);
            if (token.IsCancellationRequested || profile != user) return;
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(width,height);
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels);
            bitmap.Invalidate();
            ProfileCover.Source = bitmap;
            SizeProfileImage();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    void SizeProfileImage()
    {
        if (ProfileCover?.Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapSource image ||
            image.PixelHeight <= 0 || image.PixelWidth <= 0) return;
        double w = ProfileBackdrop.ActualWidth, h = ProfileBackdrop.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double ratio = Math.Min(w / image.PixelWidth, h / image.PixelHeight);
        ProfileCover.Width = image.PixelWidth * ratio;
        ProfileCover.Height = image.PixelHeight * ratio;
        Canvas.SetLeft(ProfileCover, w - ProfileCover.Width);
        Canvas.SetTop(ProfileCover, (h - ProfileCover.Height) / 2);
    }

    void EnsureInbox()
    {
        if (inbox != null) return;
        inbox = new() { SendKey = MessageSendKey, FormatText = FormatMessage, SmileCatalog = MessageSmiles, SmileImage = BulletSmile };
        inbox.Navigate += FromMessage;
        inbox.PlayShare += OpenConversationList;
        inbox.PreviewSticker += pic => _ = ViewCommentImage([pic], 0);
        inbox.ConversationChanged += WarmConversation;
        inbox.ChatCount += n => SetBadge(ChatBadge,n);
        inbox.SparkNotice += message => Toast(message);
        inbox.NoticesSeen += () => { noticeGeneration++; SetBadge(NoticeBadge,0); };
        Inbox.Content = inbox;
    }

    void SetBadge(InfoBadge badge, int count)
    {
        badge.Value = Math.Max(0,count);
        badge.Visibility = Show(signedIn && count>0);
    }

    async Task PollBadges(string owner,CancellationToken token)
    {
        while (!token.IsCancellationRequested && !closing)
        {
            int generation = noticeGeneration;
            try
            {
                var n = await Api.Call<int>("Unread",ct:token);
                if (!token.IsCancellationRequested && generation == noticeGeneration) SetBadge(NoticeBadge,n);
            }
            catch (OperationCanceledException) when(token.IsCancellationRequested) { return; }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
            if (!token.IsCancellationRequested && page.Method != "Messages")
            {
                try
                {
                    var n = await inbox!.CountIncoming(owner,token);
                    if (!token.IsCancellationRequested && page.Method != "Messages") SetBadge(ChatBadge,n);
                }
                catch (OperationCanceledException) when(token.IsCancellationRequested) { return; }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(90),token); }
            catch (OperationCanceledException) { return; }
        }
    }
    bool signedIn, busy, hasMore, verifying, authActive, authResume, closing;
    int pageNo;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);

    void UpdateMinimumSize()
    {
        if (closing || mini || AppWindow.Presenter is not OverlappedPresenter
            { State: OverlappedPresenterState.Restored, IsAlwaysOnTop: false } normal) return;
        // The native minimum includes the resize borders, unlike the XAML content area.
        const int minContentWidth = 400, minContentHeight = 302;
        var scale = Root.XamlRoot.RasterizationScale;
        var outer = AppWindow.Size;
        var client = AppWindow.ClientSize;
        int width = (int)Math.Ceiling(minContentWidth * scale) + outer.Width - client.Width;
        int height = (int)Math.Ceiling(minContentHeight * scale) + outer.Height - client.Height;
        if (normal.PreferredMinimumWidth != width) normal.PreferredMinimumWidth = width;
        if (normal.PreferredMinimumHeight != height) normal.PreferredMinimumHeight = height;
    }

    public MainWindow()
    {
        if(!HistoryStore.Options.Contains(prefs.HistoryRetention))prefs.HistoryRetention="30天";
        useMpvAtStartup=prefs.UseMpv;
        SetFontResource(prefs.UiFont);
        InitializeComponent();
        EnableCopy(ProfileBio);
        SettingsSelector.SelectedItem=InterfaceSection;
        SettingsSelector.SelectionChanged+=SettingsSectionChanged;
        SettingsParentLink.Click+=(_,_)=>GoBack();
        ConnectActivePage();
        Tiles.RightTapped+=LiveCardMenu;
        if (prefs.StartPageVersion < 1)
        {
            // Earlier releases used Picks as the implicit default. Upgrade that
            // implicit value to the new default once, then honor future choices.
            if (prefs.StartPage=="Picks") prefs.StartPage="Feed";
            prefs.StartPageVersion=1;
            prefs.Save();
        }
        ExtendsContentIntoTitleBar = true;
        KeepTaskbarAboveWindow(true);
        SetTitleBar(Bar);
        if(!prefs.StackedNavigation && !prefs.ClassicPaneOpen) Nav.IsPaneOpen=false;
        Nav.DisplayModeChanged += (_, _) => {
            LayoutHeader();
            // WinUI may still open or close the pane after raising DisplayModeChanged.
            trackClassicPane=false;
            if(Nav.IsLoaded && Nav.DisplayMode==NavigationViewDisplayMode.Expanded)
                DispatcherQueue.TryEnqueue(RestoreInlinePane);
        };
        Nav.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => NavigationPaneChanged());
        InitializeTitleDrag();
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MyDouyin.ico"));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        var w = Math.Min((int)(1280*scale), (int)(area.Width * .91));
        var h = Math.Min((int)(840*scale), (int)(area.Height * .92));
        AppWindow.MoveAndResize(new(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        Api.Switch(prefs.Active);
        account = new(BrowserHost,AccountOverlay);
        Api.Browser = account.Invoke;
        AppWindow.Changed += (_,_) => UpdateBrowserWindowState();
        VisibilityChanged += (_,_) => UpdateBrowserWindowState();
        ApplyUiFont();
        Root.RequestedTheme = (ElementTheme)Math.Clamp(prefs.Theme, 0, 2);
        Root.ActualThemeChanged += (_,_) => ApplyCaptionTheme();
        Root.Loaded += (_,_) => {
            ApplyCaptionTheme();
            if(prefs.StackedNavigation) ApplyNavigationStyle();
            else RestoreInlinePane();
        };
        foreach (var n in Nav.MenuItems.OfType<NavigationViewItem>())
        {
            menus[(string)n.Tag] = n;
        }
        RefreshNavigation();
        PageHeader.SizeChanged+=(_,_)=>ResizePageSearch();
        Tiles.ItemsSource = items;
        UserResults.ItemsSource = items;
        historyDelay.Tick+=(_,_)=>{
            if((page.Method!="History" && !PersonalQuery(page)) || FilteringCards || !hasMore || items.Count==0 || closing)
            {
                historyDelay.Stop();
                return;
            }
            if(busy || current!=null || !Tiles.IsLoaded || Tiles.ActualHeight<=0 ||
                Tiles.Visibility!=Visibility.Visible || filterPending) return;
            var count=Tiles.Items.Count;
            var panel=Tiles.ItemsPanelRoot as ItemsWrapGrid;
            var scroll=historyScroll;
            if(scroll==null || !scroll.IsLoaded)
                historyScroll=scroll=FindScrollViewer(Tiles);
            // The GridView can realize every card before the first scroll event.
            bool nearEnd=count==0 || (panel!=null && panel.LastVisibleIndex>=0 &&
                panel.LastVisibleIndex>=count-4);
            if(!nearEnd && !(scroll is { ViewportHeight: >0 } &&
                scroll.ScrollableHeight-scroll.VerticalOffset<scroll.ViewportHeight*.6)) return;
            historyDelay.Stop();
            Run(Fetch);
        };
        items.CollectionChanged+=(_,_)=>{
            if (SearchTab(page)=="" && PageQuery.Text.Length>0 && !filterPending)
            {
                filterPending=true;
                DispatcherQueue.TryEnqueue(()=>{filterPending=false;FilterTiles();});
            }
        };
        Tiles.Loaded += (_, _) =>
        {
            if (historyScroll != null) historyScroll.ViewChanged -= TilesScrolled;
            historyScroll = FindScrollViewer(Tiles);
            if (historyScroll != null) historyScroll.ViewChanged += TilesScrolled;
            QueueHistoryPage();
        };
        Tiles.Unloaded += (_, _) =>
        {
            if (historyScroll != null) historyScroll.ViewChanged -= TilesScrolled;
            historyScroll = null;
        };
        hideNotice.Tick += (_, _) => { Notice.IsOpen = false; hideNotice.Stop(); };
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKey), true);
        Root.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(OnKeyUp), true);
        Activated += (_,e) =>
        {
            updateWindowActive=e.WindowActivationState != WindowActivationState.Deactivated;
            if (updateWindowActive) { StartPendingUpdate(); return; }
            heldKey = VirtualKey.None;
            player?.ReleaseBoost(true);
        };
        Closed += (_, _) =>
        {
            closing = true;
            historyCleanup.Stop();
            historyWrite.Wait(1500);
            KeepTaskbarAboveWindow(false);
            pageToken.Cancel();
            suggestToken.Cancel();
            StopWatching();
            badgeLifetime?.Cancel();
            inbox?.Stop();
            CloseSearchView();
            account.Close();
            prefs.Save();
            Api.Close();
            DiagnosticsLog.Close();
        };
    }

    bool browserMinimized;
    void UpdateBrowserWindowState()
    {
        if (closing) return;
        bool minimized=AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (browserMinimized==minimized) return;
        browserMinimized=minimized;
        account.SetMinimized(minimized);
        if (minimized) StopRoster();
        else if (discussion!=null && current is {Live:null}) PrimeComments();
        else if (discussion!=null && current?.Live is {} room && SideTabs.SelectedIndex==1)
            StartRoster(room);
    }

    static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    void Toast(string text, InfoBarSeverity severity = InfoBarSeverity.Informational, bool verify = false, bool automatic = true, Action? retryRead = null,
        [System.Runtime.CompilerServices.CallerMemberName] string source = "")
    {
        if (closing) return;
        if (verify && automatic) RequireVerification(retryRead,source);
        else if (verify) DiagnosticsLog.Log($"verification.prompt mode=manual source={DiagnosticsLog.Name(source)}");
        if (authActive || (verify && waitingForCommentPanel)) return;
        Notice.Message = text;
        Notice.Severity = severity;
        Notice.ActionButton = verify ? ActionButton("去验证", () => ShowAccountOverlay(true,null,retryRead)) : null;
        Notice.IsOpen = true;
        hideNotice.Stop();
        hideNotice.Start();
    }
    static Button ActionButton(string title, Action action)
    {
        var b = new Button { Content = title };
        b.Click += (_, _) => action();
        return b;
    }
    void Error(Exception e)
    {
        if (e is OperationCanceledException || closing) return;
        if(e is ApiException {NeedLogin:true,Verify:false} && signedIn && !authActive)
        {
            signedIn=false;
            savedFeed=null;
            UpdateAccount();
            if(page.Method=="History")Navigate(new("History","观看历史"),false,true);
            PromptLoginOnce();
            return;
        }
        // A failed auxiliary request must not pause an otherwise playable video.
        // Blocking comment reads opt into a modal explicitly at the call site.
        Toast(e.Message, InfoBarSeverity.Warning, e is ApiException { Verify: true }, automatic:current==null);
    }
    async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { Error(e); }
    }

    async void Ready(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= Ready;
        // An upgrade can reinstall the default tile manifest even when the user opted out.
        historyCleanup.Tick+=(_,_)=>CleanHistory();
        historyCleanup.Start();
        CleanHistory();
        ApplyStartTile(prefs.FullStartTile);
        updateTimer.Tick+=(_,_)=>CheckAutomatically();
        Closed+=(_,_)=>{updateTimer.Stop();updateLifetime.Cancel();};
        ScheduleUpdateChecks();
        UpdateMinimumSize();
        LayoutHeader();
        Root.XamlRoot.Changed += (_,_) => { UpdateMinimumSize(); LayoutHeader(); };
        var openFeed = Environment.GetCommandLineArgs().Skip(1)
            .Contains("--feed", StringComparer.OrdinalIgnoreCase);
        // Local cookies may outlive the server session. Show public pages immediately,
        // and wait for the profile only if the chosen destination requires it.
        var waitForProfile = !openFeed && (!menus.Keys.Any(MenuEnabled) ||
            (menus.ContainsKey(prefs.StartPage) && !CanUsePage(prefs.StartPage) && !prefs.Hidden.Contains(prefs.StartPage)));
        void Start()
        {
            var initial = StartupRoute(openFeed);
            if (initial.Method != "Picks" && MenuAvailable("Picks")) history.Push(page);
            Navigate(initial, false);
        }
        var revision = accountRevision;
        if (!waitForProfile) Start();
        var initialToken = pageToken.Token;
        Profile? user = null;
        bool expired = false;
        try
        {
            var key=Api.Profile;
            user=await RestoreAccount(key,account);
            expired=user==null && prefs.AccountAvatars.ContainsKey(key);
        }
        catch (ApiException e) when (e.NeedLogin && !e.Verify) { expired = true; }
        catch (Exception e) { Error(e); }
        if (closing || revision!=accountRevision) return;
        signedIn = user!=null;
        UpdateAccount(user);
        if(page.Method=="History" && current==null && !waitForProfile)Navigate(new("History","观看历史"),false,true);
        else if (waitForProfile && !initialToken.IsCancellationRequested) Start();
        else if (signedIn && page.Method=="Settings") Settings();
        if (expired) PromptLoginOnce();
    }

    int accountRevision;
    void UpdateAccount(Profile? knownUser=null)
    {
        UpdateCommentScope();
        InvalidateLists();
        if(historyOwner.Task.IsCompleted)historyOwner=new(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!signedIn)BindHistoryOwner("guest");
        recentHistory.Clear();
        timeline=null;
        historySearchCards=[];
        var revision = ++accountRevision;
        badgeLifetime?.Cancel();
        badgeLifetime = null;
        ChatBadge.Visibility = NoticeBadge.Visibility = Visibility.Collapsed;
        RefreshNavigation();
        if (followLiveChip!=null) followLiveChip.Visibility=Show(signedIn);
        AccountName.Text = signedIn ? "我的账号" : "登录";
        AccountFace.Visibility = Show(signedIn);
        SignInIcon.Visibility = Show(!signedIn);
        AccountButton.Style = (Style)Application.Current.Resources[signedIn ? "SubtleButtonStyle" : "DefaultButtonStyle"];
        DescribeAccount();
        LayoutHeader();
        AccountFace.ProfilePicture = null;
        if (!signedIn) inbox?.ForgetAccount();
        self = null;
        if (signedIn) Run(async () =>
        {
            string profileKey=Api.Profile;
            Profile user;
            try { user = knownUser ?? await Api.Call<Profile>("Self"); }
            catch (ApiException e) when (e.NeedLogin)
            {
                if (closing || revision!=accountRevision || Api.Profile!=profileKey) return;
                signedIn=false;
                UpdateAccount();
                if (page.NeedsLogin || page.Method=="History") { savedFeed = null; origins.Clear(); history.Clear(); Navigate(StartupRoute(),false); }
                else if (page.Method=="Settings") Settings();
                else if (page.Method is "LiveRooms" or "LivePartitionRooms") Navigate(page,false);
                PromptLoginOnce();
                return;
            }
            if (closing || revision!=accountRevision || !signedIn || Api.Profile != profileKey) return;
            self = user;
            BindHistoryOwner("account:"+(user.ID.Length>0 ? user.ID : user.UID.Length>0 ? user.UID : Api.Profile));
            UpdateProfileBlock();
            EnsureInbox();
            badgeLifetime = new();
            _ = inbox!.WatchSparkDays(user.ID,badgeLifetime.Token);
            _ = PollBadges(user.ID,badgeLifetime.Token);
            if (current != null) UpdateRailAuthor(current);
            AccountFace.ProfilePicture = Card.Image(user.Avatar, 64);
            if (!string.IsNullOrWhiteSpace(user.Name)) AccountName.Text = user.Name;
            DescribeAccount();
            prefs.Accounts[Api.Profile] = user.Name;
            prefs.AccountAvatars[Api.Profile] = user.Avatar;
            prefs.Save();
        });
    }

    void NavInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if(args.InvokedItemContainer==UpdateEntry)
        {
            Run(AskUpdate);
            return;
        }
        if (args.IsSettingsInvoked) Navigate(new("Settings", "设置"));
        else if (args.InvokedItemContainer is NavigationViewItem n)
        {
            var method = (string)n.Tag;
            if (current != null && method != "Feed" && method == page.NavigationKey)
            {
                LeavePlayer();
                return;
            }
            Navigate(new(method, (string)n.Content));
        }
    }
    void Navigate(Route target, bool remember = true, bool refresh = false, Origin? restore = null)
    {
        if (closing || authActive) return;
        if(target.Method=="History" && !signedIn)target=target with {Keyword=""};
        if (target.Method == "Feed" && refresh) savedFeed = null;
        else
        {
            RememberFeed();
            if (target.Method == "Feed" && restore == null)
            {
                if (page.Method == "Feed" && current != null && parents.Count == 0 && selected >= 0) return;
                restore = savedFeed;
            }
        }
        RememberList();
        if (remember && (target != page || current != null && target.Method is ("Posts" or "MixVideos")))
        {
            history.Push(page);
            if (current != null && target.Method is ("Posts" or "MixVideos"))
                origins.Push(new(page, items.ToArray(), pageNo, hasMore, browseCursor, CapturePoint(), parents.ToArray(), history.Count, timeline));
        }
        while (origins.TryPeek(out var stale) && stale.Depth > history.Count) origins.Pop();
        browseCursor = restore?.Cursor ?? (target.Method is "Posts" or "MixVideos" or "History" ? Guid.NewGuid().ToString("N") : "");
        LeavePlayer();
        StopUpdateDemo();
        pageToken.Cancel();
        pageToken = new();
        CloseSearchView();
        inbox?.Stop();
        editingKeys=false;
        bool settingsTransition=page.Method=="Settings" && target.Method=="Settings" && page.Tab!=target.Tab;
        if (page.Method == "Settings" && target.Method != "Settings") ReleaseSettings();
        if(target.Method!="History" || !PersonalQuery(target)) historySearchCards=[];
        else if(page.Method=="History" && page.Keyword=="") historySearchCards=items.ToArray();
        timeline=restore?.Timeline;
        ClearHistoryButton.Visibility=Show(target.Method=="History");
        page = target;
        historyDelay.Stop();
        resettingFind=true;
        PageQuery.PlaceholderText=SearchHint(target);
        SubmitPersonal.Visibility=Show(SearchTab(target)!="");
        UserResults.Visibility=Show(target.Method=="SearchUsers");
        ClosePageSearch();
        Tiles.ItemsSource=items;
        MatchCount.Text="";
        PageFind.Visibility=Show(!target.IsSearch);
        if(PersonalQuery(target)) PageQuery.Text=target.Keyword;
        resettingFind=false;
        ResizeTiles(Tiles.ActualWidth);
        TitleBack.IsEnabled = history.Count > 0;
        busy = false;
        pageNo = 0;
        hasMore = true;
        profile = null;
        ProfileBanner.Visibility = Visibility.Collapsed;
        ProfileCover.Source = null;
        HeaderTools.Visibility = Visibility.Visible;
        items.Clear();
        seen.Clear();

        Notice.IsOpen = false;
        Nav.SelectedItem = target.Method == "Settings" ? Nav.SettingsItem : menus.GetValueOrDefault(target.NavigationKey);
        Progress.Visibility = FeedSurface.Visibility = Visibility.Collapsed;
        PageHeader.Visibility = Show(target.Method != "Feed");
        Inbox.Visibility = Show(target.IsInbox);
        Browse.Visibility = Show(!target.IsSpecial);
        SettingsPage.Visibility = Show(target.Method == "Settings");
        if (target.IsInbox)
        {
            EnsureInbox();
            inbox!.Open(target.Method == "Notices", signedIn ? self : null);
            if (restore != null) RestorePoint(restore.Point);
            return;
        }
        if (target.Method == "Settings")
        {
            Settings();
            if(settingsTransition) AnimateSettings(target.Tab!=0);
            return;
        }
        Tiles.Visibility=Show(target.Method is not ("Feed" or "SearchUsers"));
        PageHeading.Visibility = Show(!target.IsSearch);
        SearchHeading.Visibility = Show(target.IsSearch);
        SearchTerm.Text = target.IsSearch ? target.Keyword : "";
        if (target.IsSearch && SearchBox.Text.Trim() != target.Keyword)
        {
            suggestToken.Cancel();
            SearchBox.ItemsSource = null;
            SearchBox.Text = target.Keyword;
            SearchBox.IsSuggestionListOpen = false;
        }
        PageHeading.Text = target.Method == "Feed" ? "" : target.Title;
        PageNote.Text = "";
        ContextAction.Visibility = Visibility.Collapsed;
        ChooseFolder.Visibility = Show(target.Method == "Local");
        Empty.Visibility = More.Visibility = Visibility.Collapsed;
        followLiveChip=null;
        Filters.Children.Clear();
        Chips.Visibility = Visibility.Collapsed;
        if(PersonalQuery(target)) ShowPageFind(target.Method!="History");
        if (restore != null)
        {
            foreach (var card in restore.Cards) { items.Add(card); seen.Add(card.Key); }
            pageNo = restore.Number;
            hasMore = restore.More;
            More.Visibility = Show(!PersonalQuery(page) && page.Method is not ("Feed" or "History") && hasMore);
            QueueHistoryPage();
            foreach (var point in restore.Parents.Reverse()) parents.Push(point);
            Run(() => SetupFilters(target, pageToken.Token, true));
            RestorePoint(restore.Point);
            return;
        }
        bool restored = RestoreList(target,refresh);
        if(restored) QueueHistoryPage();
        Run(() => SetupFilters(target, pageToken.Token,restored));
        if (target.NeedsLogin && !signedIn) { NoResults("请登录抖音", $"登录后可查看{target.Title}。"); return; }
        if (!restored) Run(() => Fetch());
    }

    void FromMessage(string type, string id)
    {
        switch (type)
        {
            case "login": case "verify": ShowLogin(type == "verify"); break;
            case "requireVerification": RequireVerification(); break;
            case "self": Navigate(new("MyPosts","个人主页")); break;
            case "user": GoUser(id); break;
            case "video": case "comment": OpenOne(id, false, type == "comment"); break;
        }
    }
    void GoUser(string id) { if (id.Length != 0) Navigate(new("Posts", "作者主页", SecUID:id)); }
    void GoBack()
    {
        if (authActive) { EndLogin(); return; }
        if (ExitLiveFirst) { SetLivePreview(current!,true); return; }
        if (current != null && parents.TryPop(out var point)) { RestorePoint(point); return; }
        if ((current == null || page.Method is "Posts" or "MixVideos") && RestoreOrigin()) return;
        if (current != null && (mini || AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped))
        {
            Present(AppWindowPresenterKind.Default);
            return;
        }
        if (current != null && clean) { Command("restore"); return; }
        if (page.Method == "Feed")
        {
            if (history.TryPop(out var route)) Navigate(route,false);
            else if (menus.Keys.FirstOrDefault(key=>key!="Feed" && MenuAvailable(key)) is { } key)
                Navigate(new(key,(string)menus[key].Content),false);
            return;
        }
        if (current != null) { LeavePlayer(); return; }
        if (history.TryPop(out var previous)) Navigate(previous, false);
    }
    void NoResults(string title, string detail, bool verify = false)
    {
        if (verify) RequireVerification();
        Empty.Visibility = Visibility.Visible;
        EmptyTitle.Text = title;
        EmptyReason.Text = detail;
        EmptyIcon.Glyph = verify ? "\uE72E" : "\uE8B2";
        EmptyLogin.Content = verify ? "完成验证" : "登录抖音";
        EmptyLogin.Tag = verify;
        EmptyLogin.Visibility = Show(verify || !signedIn);
        TryAgain.Content = page.Method == "Local" ? "打开文件夹" : "重新加载";
        TryAgain.Tag = page.Method == "Local" ? "folder" : "refresh";
        if (page.Method == "Local") EmptyLogin.Visibility = Visibility.Collapsed;
    }

    Button? followLiveChip;
    Button Chip(string title, Route target, bool selected)
    {
        if(SearchTab(page)!="" && page.Method!=target.Method) target=target with {Keyword=""};
        var button = ActionButton(title, () => Navigate(target, false));
        button.Style = (Style)Application.Current.Resources[selected ? "AccentButtonStyle" : "SubtleButtonStyle"];
        button.CornerRadius = new(6);
        Filters.Children.Add(button);
        Chips.Visibility = Visibility.Visible;
        return button;
    }

    async Task SetupFilters(Route p, CancellationToken ct, bool restored=false)
    {
        if (p.Method == "Picks")
        {
            tabs ??= await Api.Call<Category[]>("Tabs", null, ct);
            if (ct.IsCancellationRequested) return;
            foreach (var t in tabs) Chip(t.Name, p with {Tab=t.ID}, p.Tab == t.ID);
        }
        else if (p.IsSearch)
        {
            foreach (var (method,label) in new[]{("SearchGeneralElseVideos","综合"),("Search","视频"),("SearchUsers","用户"),("SearchLive","直播")})
                Chip(label,p with {Method=method},p.Method==method);
        }
        else if (p.Method is "LiveRooms" or "LivePartitionRooms" or "FollowLive")
        {
            Chip("全部",new("LiveRooms","直播"),p.Method=="LiveRooms");
            followLiveChip=Chip("我的关注",new("FollowLive","直播"),p.Method=="FollowLive");
            followLiveChip.Visibility=Show(signedIn);
            liveTabs ??= await Api.Call<JsonElement[]>("LiveCategories", null, ct);
            if (ct.IsCancellationRequested) return;
            foreach (var top in liveTabs)
            {
                var part = top.GetProperty("partition");
                bool active = p.Parent?.GetProperty("id_str").GetString() == part.GetProperty("id_str").GetString();
                Chip(part.GetProperty("title").GetString()!,new("LivePartitionRooms","直播",Parent:part),active);
                if (active && top.TryGetProperty("sub_partition",out var children) && children.ValueKind==JsonValueKind.Array)
                    foreach (var sub in children.EnumerateArray())
                    {
                        var s=sub.GetProperty("partition");
                        Chip(s.GetProperty("title").GetString()!,p with {Sub=s},p.Sub?.GetProperty("id_str").GetString()==s.GetProperty("id_str").GetString());
                    }
            }
        }
        else if (p.Method == "Local")
        {
            Chip("全部",p with {Tab=0},p.Tab==0);
            for (int i=1;i<=9;i++) Chip($"分类 {i}",p with {Tab=i},p.Tab==i);
            PageNote.Text = prefs.Folder;
        }
        else if (p.Method is "MyPosts" or "Posts" or "Liked" or "Collected" or "CollectedMixes" or "LiveReplays" or "Following" or "Followers")
        {
            bool own=p.SecUID=="";
            if (own && !signedIn) return;
            Chip("作品",p with {Method=own?"MyPosts":"Posts"},p.Method is "MyPosts" or "Posts");
            Chip("喜欢",p with {Method="Liked"},p.Method=="Liked");
            if (own) Chip("收藏",p with {Method="Collected"},p.Method is "Collected" or "CollectedMixes");
            Chip("直播回放",p with {Method="LiveReplays"},p.Method=="LiveReplays");
            if (p.Method is "Collected" or "CollectedMixes")
                Chip(p.Method=="Collected"?"查看收藏合集":"查看收藏视频",
                    p with { Method=p.Method=="Collected"?"CollectedMixes":"Collected" },false);
            var u = (restored || PersonalQuery(p)) && own && self!=null ? self : await Api.Call<Profile>(own?"Self":"Profile", new {p.SecUID},ct);
            if (ct.IsCancellationRequested) return;
            profile = u;
            UpdateProfileBlock();
            PageHeading.Visibility = Visibility.Collapsed;
            ProfileBanner.Visibility = Visibility.Visible;
            if(PersonalQuery(p)) PageQuery.Focus(FocusState.Programmatic);
            ProfileAvatar.ProfilePicture = Card.Image(u.Avatar,180);
            ProfileAvatar.DisplayName = ProfileNickname.Text = u.Name;
            ProfileCover.Source = null;
            if (!string.IsNullOrWhiteSpace(u.Cover))
            {
                if (Uri.TryCreate(u.Cover, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                    _ = LoadProfileCover(uri, u, ct);
            }
            ProfileHandle.Text = "抖音号  " + (string.IsNullOrEmpty(u.Handle) ? "—" : u.Handle);
            RenderStats(u);
            HeaderTools.Visibility = Visibility.Collapsed;
            ContextAction.Visibility = Visibility.Collapsed;
        }
    }

    async Task Fetch()
    {
        if (busy || !hasMore || page.IsSpecial) return;
        var ct = pageToken.Token;
        var p = page;
        busy = true;
        bool failed=false;
        Empty.Visibility = More.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        // Cover the window's light workspace until the first video surface is ready.
        FeedSurface.Visibility = Show(p.Method == "Feed" && current == null);
        string method = p.Method=="Drama" ? "Picks" : p.Method;
        var query = new {p.Keyword, p.ID, p.SecUID, target=browseCursor, tab=p.Method=="Drama"?300214:p.Tab, page=pageNo, p.Parent, p.Sub};
        try
        {
            if (p.Method == "Feed")
            {
                await FetchRecommendations(ct);
                return;
            }
            Card[] rows = PersonalQuery(p) ? await SearchPage(p,ct) : p.Method switch
            {
                "SearchUsers" or "Following" or "Followers" => (await Api.Call<Profile[]>(p.Method,query,ct)).Select(u=>new Card{User=u}).ToArray(),
                "CollectedMixes" => (await Api.Call<Mix[]>(p.Method,query,ct)).Select(m=>new Card{Series=m}).ToArray(),
                "History" => await HistoryPage(query,ct),
                "Local" => await LocalFiles(p.Tab,ct),
                "Downloads" => RecentDownloads(),
                _ => (await Api.Call<Video[]>(method,query,ct)).Select(v=>new Card{Video=v}).ToArray()
            };
            ct.ThrowIfCancellationRequested();
            int before = items.Count;
            foreach (var row in rows)
            {
                if (row.Video is {Live:not null} && prefs.SkipLive && p.Method is "Picks" or "Feed" or "FollowFeed" or "FriendFeed") continue;
                if (row.Key.Length>0 && !seen.Add(row.Key)) continue;
                if (method == "WatchLater" && row.Video != null) row.Video.Later = true;
                row.Landscape=LandscapeCards;
                items.Add(row);
            }
            pageNo++;
            bool mergedHistory=p.Method=="History" && !PersonalQuery(p);
            if(mergedHistory)Run(()=>FillHistoryCards(rows,ct));
            hasMore = mergedHistory ? timeline?.More==true : rows.Length > 0 && p.Method is not ("Local" or "SearchUsers" or "FollowLive" or "Downloads");
            if (current is not null && selected>=0)
            {
                UpdateNavigationButtons();
                WarmNeighbors();
            }
            if(PersonalQuery(p)) MatchCount.Text=$"{items.Count} 项";
            if(items.Count==0 && PersonalQuery(p))
                NoResults("没有找到相关作品","换个关键词，或清空搜索框返回列表。");
            else if(items.Count==0 && mergedHistory)
                NoResults("暂无观看历史","观看视频或图文满 1 秒后，记录会显示在这里。");
            else if (items.Count == 0)
                NoResults(p.Method=="Local"?"还没有本地视频":"暂无内容", p.Method=="Local"?"选择一个包含视频的文件夹，或切换分类。":"试试刷新或切换分类。");
            else if (before==0 && p.Method=="SearchUsers") UserResults.ScrollIntoView(items[0]);
            else if (before==0) Tiles.ScrollIntoView(items[0]);
            else if (items.Count==before && p.Method!="History") Toast(hasMore ? "本页没有新作品" : "已经到底了");
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested) return;
            failed=true;
            if (current is not null && selected>=0)
            {
                UpdateNavigationButtons();
                WarmNeighbors();
            }
            if (items.Count == 0) NoResults("暂时无法加载",e.Message, e is ApiException { Verify:true });
            else if (current!=null && e is ApiException { Verify:true })
            {
                deferWarmupUntil=Environment.TickCount64+300_000;
                if (selected+1>=PlaybackCount)
                    Toast("加载更多作品需要验证。",InfoBarSeverity.Warning,verify:true,automatic:false,
                        retryRead:()=>{ if (!ct.IsCancellationRequested) Run(Fetch); });
                else DiagnosticsLog.Log("verification.deferred source=pagination");
            }
            else Error(e);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                busy = false;
                if(PersonalQuery(p) && (!hasMore || failed && items.Count==0)) CloseSearchView();
                More.Content=p.Method=="History" || PersonalQuery(p)?"重试":"加载更多";
                More.Visibility = Show(!FilteringCards && p.Method != "Feed" && ((p.Method!="History" && !PersonalQuery(p)) || failed) && hasMore && items.Count>0);
                if(failed) historyDelay.Stop();
                else QueueHistoryPage();
                Progress.Visibility = FeedSurface.Visibility = Visibility.Collapsed;
            }
        }
    }

    // Feed is a continuous player. Never show its underlying collection as tiles.
    async Task FetchRecommendations(CancellationToken ct)
    {
        int before = items.Count;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var batch = await Api.Call<Video[]>("Feed", new { page = pageNo }, ct);
            ct.ThrowIfCancellationRequested();
            pageNo++;
            foreach (var v in batch)
            {
                if (v.Live != null && prefs.SkipLive || IsMutedAuthor(v) || v.ID.Length != 0 && !seen.Add(v.ID)) continue;
                items.Add(new Card { Video = v });
            }
            if (current == null && items.Count > 0)
            {
                OpenVideo(items[0].Video!, 0);
                if (authActive) player?.Handle("pause");
            }
            if (items.Count - before >= 3) break;
        }
        if (items.Count == 0)
            NoResults("暂时没有推荐作品", "点击重新加载，再试一批。");
        else
        {
            // Retain a bounded scrollback while keeping the selected item stable.
            if (parents.Count == 0 && inner == null && selected > 160)
            {
                int trim = selected - 100;
                for (int i = 0; i < trim; i++)
                {
                    seen.Remove(items[0].Key);
                    items.RemoveAt(0);
                }
                selected -= trim;
            }
            UpdateNavigationButtons();
            WarmNeighbors();
        }
    }

    void Resize(object sender, SizeChangedEventArgs args)
    {
        if (Browse==null) return;
        bool narrow = args.NewSize.Width < 760;
        Browse.Padding = narrow ? new(12,12,8,8) : new(24,18,18,12);
        ProfileBackdrop.Margin = new(-Browse.Padding.Left, -Browse.Padding.Top, -Browse.Padding.Right, 0);
        LayoutHeader();
        PageNote.Visibility = Show(!narrow);
        FinishPanelMotion();
        if (current != null) LayoutPlayer();
    }
    bool filterPending;
    void BeginPageFind(object sender,RoutedEventArgs args)
    {
        ShowPageFind(ReferenceEquals(sender,ProfileFind));
    }
    void ShowPageFind(bool profileSearch)
    {
        var host = profileSearch ? ProfileActions : HeaderTools;
        if (LocalFind.Parent != host)
        {
            if (LocalFind.Parent is Panel previous) previous.Children.Remove(LocalFind);
            host.Children.Insert(0,LocalFind);
        }
        PageFind.Visibility=ProfileFind.Visibility=Visibility.Collapsed;
        LocalFind.Visibility=Visibility.Visible;
        ResizePageSearch();
        PageQuery.Focus(FocusState.Programmatic);
    }
    void ResizePageSearch()
    {
        if (LocalFind.Visibility!=Visibility.Visible) return;
        bool isProfile=LocalFind.Parent==ProfileActions;
        bool compact=PageHeader.ActualWidth<620;
        foreach(var child in ProfileActions.Children)
            if(child is Button button && !ReferenceEquals(button,ProfileFind))
                button.Visibility=Show(!compact);
        Refresh.Visibility=Show(!compact);
        double reserved=(compact ? 145 : isProfile ? 400 : 310) + (page.Method=="History" ? 42 : 0);
        LocalFind.Width=Math.Clamp(PageHeader.ActualWidth-reserved,145,380);
        MatchCount.Visibility=Show(LocalFind.Width>(SearchTab(page)==""?225:290));
    }
    void ClosePageSearch()
    {
        LocalFind.Visibility=Visibility.Collapsed;
        PageQuery.Text="";
        PageFind.Visibility=Refresh.Visibility=Visibility.Visible;
        foreach(var child in ProfileActions.Children)
            if(child is Button button) button.Visibility=Visibility.Visible;
    }
    void EndPageFind(object sender,RoutedEventArgs args)
    {
        if(PersonalQuery(page)) Navigate(page with {Keyword=""},false);
        else ClosePageSearch();
    }
    void PageQueryKey(object sender,KeyRoutedEventArgs e)
    {
        if(e.Key==Windows.System.VirtualKey.Escape){ EndPageFind(sender,e); e.Handled=true; }
        if(e.Key==Windows.System.VirtualKey.Enter && SearchTab(page)!="")
        {
            e.Handled=true;
            SubmitPersonalClick(sender,e);
        }
    }
    void SubmitPersonalClick(object sender,RoutedEventArgs e)
    {
        var term=PageQuery.Text.Trim();
        if(SearchTab(page)!="" && term.Length>0 && (term!=page.Keyword || !busy))
            Navigate(page with {Keyword=term},false);
    }
    readonly DispatcherTimer historyDelay=new();
    ScrollViewer? historyScroll;
    void TilesScrolled(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (page.Method == "History" || PersonalQuery(page) || sender is not ScrollViewer viewer) return;
        if (!FilteringCards && !busy && current == null && hasMore && items.Count is >0 and <500 &&
            viewer.VerticalOffset > 0 && viewer.ScrollableHeight - viewer.VerticalOffset < viewer.ViewportHeight * .6)
            Run(Fetch);
    }

    void QueueHistoryPage()
    {
        historyDelay.Stop();
        if((page.Method!="History" && !PersonalQuery(page)) || busy || !hasMore || items.Count==0 || FilteringCards) return;
        historyDelay.Interval=TimeSpan.FromMilliseconds(250);
        historyDelay.Start();
    }
    bool FilteringCards => SearchTab(page)!="" ? PageQuery.Text.Trim()!=page.Keyword : !string.IsNullOrWhiteSpace(PageQuery.Text);
    void PageQueryChanged(object sender,TextChangedEventArgs args)
    {
        if(resettingFind || Tiles==null) return;
        if(SearchTab(page)!="")
        {
            if(PageQuery.Text.Length==0 && PersonalQuery(page))
            {
                Navigate(page with {Keyword=""},false);
                return;
            }
            MatchCount.Text=FilteringCards?"回车搜索":PersonalQuery(page)?$"{items.Count} 项":"";
            More.Visibility=Show(!FilteringCards && !busy && hasMore && items.Count>0 &&
                (page.Method!="History" && !PersonalQuery(page) || More.Content as string=="重试"));
        }
        else FilterTiles();
        QueueHistoryPage();
    }
    void FilterTiles()
    {
        if(Tiles==null || MatchCount==null || SearchTab(page)!="") return;
        var query=PageQuery.Text.Trim();
        if(query.Length==0){Tiles.ItemsSource=items;MatchCount.Text="";return;}
        var matches=items.Where(c=>string.Join(" ",c.Title,c.Subtitle,c.Video?.ID,c.User?.Handle,c.User?.Signature,c.Video?.Author)
            .Contains(query,StringComparison.OrdinalIgnoreCase)).ToList();
        Tiles.ItemsSource=matches;
        MatchCount.Text=$"{matches.Count} 项";
    }
    void TileSize(object sender, SizeChangedEventArgs e)
    {
        ResizeTiles(e.NewSize.Width);
        QueueHistoryPage();
    }
    bool LandscapeCards => page.Method is "Picks" or "SearchGeneralElseVideos" or "Search";
    void ResizeUsers(object sender, RoutedEventArgs e)
    {
        if(UserResults.ItemsPanelRoot is not ItemsWrapGrid wrap || UserResults.ActualWidth<=0) return;
        var width=Math.Max(1,UserResults.ActualWidth-16);
        wrap.ItemWidth=Math.Floor(width/Math.Max(1,(int)(width/300)));
    }
    void ResizeTiles(double viewport)
    {
        if (Tiles.ItemsPanelRoot is not ItemsWrapGrid wrap) return;
        double width = Math.Max(140,viewport - 16);
        int count = Math.Max(1, (int)(width / (width < 670 ? 184 : 216)));
        wrap.ItemWidth = Math.Floor(width/count);
        wrap.ItemHeight = Math.Round((wrap.ItemWidth - 16) * (LandscapeCards ? .68 : 4d/3)) + 93;
    }
    void TileRealized(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if(page.Method=="History" || PersonalQuery(page)) return;
        if (args.InRecycleQueue || args.ItemIndex!=items.Count-3 || busy || !hasMore || pageNo==0) return;
        var ct=pageToken.Token;
        DispatcherQueue.TryEnqueue(()=>
        {
            if (ct.IsCancellationRequested || FilteringCards || busy || current!=null || items.Count>=500) return;
            if (Tiles.ItemsPanelRoot is ItemsWrapGrid panel && panel.LastVisibleIndex>=items.Count-10) Run(Fetch);
        });
    }
    void MoreClick(object sender,RoutedEventArgs args) => Run(Fetch);
    void TileSelected(object sender,ItemClickEventArgs args)
    {
        if (args.ClickedItem is not Card row) return;
        if (row.Video != null) OpenVideo(row.Video, items.IndexOf(row));
        else if (row.User != null) GoUser(row.User.ID);
        else if (row.Series is { } mix) Navigate(new("MixVideos",mix.Name,ID:mix.ID));
    }
    void ScrollChips(object sender,PointerRoutedEventArgs args)
    {
        var delta = args.GetCurrentPoint(Chips).Properties.MouseWheelDelta;
        Chips.ChangeView(Chips.HorizontalOffset - delta, null, null);
        args.Handled=true;
    }
    void SearchFocused(object sender,RoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(ShowSearchHome);
        if (ReferenceEquals(sender, SearchBox) && clean) player?.PinSearch(true);
    }
    void SearchTapped(object sender,TappedRoutedEventArgs e)
    {
        if(!SearchBox.IsSuggestionListOpen) ShowSearchHome();
    }
    private string[] hot = [];
    private long nextHotSearch;
    private bool fetchingHotSearch;

    // Suggestions are not required to render a video or the first grid. Fetch
    // only on demand, without delaying local history or a typed search.
    private async Task LoadHotSearch()
    {
        if (fetchingHotSearch || Environment.TickCount64 < nextHotSearch || closing) return;
        fetchingHotSearch = true;
        try
        {
            var words = await Api.Call<Hot[]>("HotSearch");
            if (closing) return;
            hot = words.Where(x => x != null).Select(x => x.Word).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();
            nextHotSearch = Environment.TickCount64 + (hot.Length == 0 ? 30_000 : 900_000);
            if (SearchBox.Text.Length == 0 && (SearchBox.IsSuggestionListOpen || SearchBox.FocusState != FocusState.Unfocused))
                ShowSearchHome();
        }
        catch (Exception ex) when (ex is OperationCanceledException or ApiException or IOException or InvalidOperationException)
        {
            nextHotSearch = Environment.TickCount64 + 30_000;
            DiagnosticsLog.Log($"search.hot result={DiagnosticsLog.Outcome(ex)}");
        }
        finally { fetchingHotSearch = false; }
    }

    void ShowSearchHome()
    {
        if(SearchBox.Text.Length!=0 || SearchBox.FocusState==FocusState.Unfocused &&
           FocusManager.GetFocusedElement(Root.XamlRoot) is not TextBox) return;
        var profileKey=Api.Profile;
        _ = LoadHotSearch();
        SearchBox.ItemsSource=hot;
        SearchBox.IsSuggestionListOpen=hot.Length>0 || prefs.SearchHistory.GetValueOrDefault(profileKey)?.Count>0;
        DispatcherQueue.TryEnqueue(()=>
        {
            if(profileKey!=Api.Profile || SearchBox.Text.Length!=0 || !SearchBox.IsSuggestionListOpen) return;
            if(FindSuggestions(SearchBox) is not ListView list) return;
            historyList=list;
            var header=new StackPanel {Spacing=7,Margin=new(12,8,12,4)};
            if(prefs.SearchHistory.GetValueOrDefault(profileKey) is { Count: >0 } history)
            {
                header.Children.Add(new TextBlock {Text="搜索历史",FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
                var row=new StackPanel {Orientation=Orientation.Horizontal,Spacing=6};
                header.Children.Add(row);
                double used=0, available=Math.Max(96,SearchBox.ActualWidth-48);
                foreach(var term in history.Take(12))
                {
                    var tag=new Button { Content=new TextBlock {Text=term,TextTrimming=TextTrimming.CharacterEllipsis},
                        CornerRadius=new(15),Padding=new(10,3,10,3),MaxWidth=Math.Min(available,180) };
                    ToolTipService.SetToolTip(tag,term);
                    // The suggestions popup may dismiss as soon as focus leaves the input.
                    tag.AllowFocusOnInteraction=false;
                    tag.ClickMode=ClickMode.Press;
                    tag.Click+=(_,_)=>SubmitHistoryTerm(term);
                    tag.Measure(new Windows.Foundation.Size(available,40));
                    if(used>0 && used+tag.DesiredSize.Width>available)
                    {
                        row=new StackPanel {Orientation=Orientation.Horizontal,Spacing=6};
                        header.Children.Add(row);
                        used=0;
                    }
                    row.Children.Add(tag);
                    used+=tag.DesiredSize.Width+6;
                }
                var clear=new Button { Content="清空搜索历史",Style=(Style)Application.Current.Resources["SubtleButtonStyle"],
                    AllowFocusOnInteraction=false,ClickMode=ClickMode.Press };
                clear.Click+=(_,_)=>{
                    if(profileKey!=Api.Profile)return;
                    prefs.SearchHistory.Remove(profileKey);
                    prefs.Save();
                    list.Header=null;
                    ShowSearchHome();
                };
                header.Children.Add(clear);
            }
            if(hot.Length>0) header.Children.Add(new TextBlock { Text="抖音热搜",FontWeight=Microsoft.UI.Text.FontWeights.SemiBold });
            list.Header=header;
        });
    }
    ListView? historyList;
    static ListView? FindSuggestions(DependencyObject node)
    {
        if(node is ListView list) return list;
        if(node is Microsoft.UI.Xaml.Controls.Primitives.Popup popup && popup.Child!=null)
            return FindSuggestions(popup.Child);
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
            if(FindSuggestions(VisualTreeHelper.GetChild(node,i)) is { } found) return found;
        return null;
    }
    void SubmitHistoryTerm(string term)
    {
        suggestToken.Cancel();
        SearchBox.IsSuggestionListOpen=false;
        DispatcherQueue.TryEnqueue(()=>
        {
            SearchBox.Text=term;
            SearchBox.IsSuggestionListOpen=false;
            Run(()=>Search(term));
        });
    }
    void RememberTerm(string term)
    {
        if(term.Length>100 || term.Contains("://")) return;
        if(!prefs.SearchHistory.TryGetValue(Api.Profile,out var terms))
            prefs.SearchHistory[Api.Profile]=terms=new();
        terms.RemoveAll(t=>string.Equals(t,term,StringComparison.OrdinalIgnoreCase));
        terms.Insert(0,term);
        if(terms.Count>12) terms.RemoveRange(12,terms.Count-12);
        prefs.Save();
    }
    void SearchBlurred(object sender,RoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || player == null || SearchSurface.Parent != player.SearchHost) return;
            for (var node = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
                if (node == SearchBox) return;
            player.PinSearch(false);
            SearchSurface.Visibility = Visibility.Collapsed;
            OverlayListTitle.Visibility = Visibility.Visible;
            QueueHeaderHitTest();
        });
    }
    async void Suggest(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if(historyList!=null && sender.Text.Length!=0) historyList.Header=null;
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        suggestToken.Cancel();
        suggestToken=new();
        var token=suggestToken.Token;
        string keyword=sender.Text.Trim();
        if (keyword=="") { ShowSearchHome(); return; }
        if (keyword.Contains("://")) { sender.ItemsSource=null; return; }
        try
        {
            await Task.Delay(320,token);
            var list=await Api.Call<string[]>("Suggest",new {keyword},token);
            if (!token.IsCancellationRequested) sender.ItemsSource=list;
        }
        catch (Exception) { if (!token.IsCancellationRequested) sender.ItemsSource=null; }
    }
    void SubmitSearch(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        suggestToken.Cancel();
        var keyword=(args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (keyword.Length==0 || args.ChosenSuggestion is FrameworkElement) { sender.Text=""; ShowSearchHome(); return; }
        Run(()=>Search(keyword));
    }
    async Task Search(string text)
    {
        text=text.Trim();
        if(text.Length==0) return;
        RememberTerm(text);
        var shortLink=Regex.Match(text,@"https://v\.douyin\.com/[\w-]+/?");
        if (shortLink.Success) text=await Api.Call<string>("ResolveShortLink", new{url=shortLink.Value});
        var match=Regex.Match(text,@"(?:https?://(?:www\.|www\.ies)?douyin\.com/(?:share/)?(video|note|user|vsdetail)/|https?://(live)\.douyin\.com/)([\w-]+)");
        if (match.Success)
        {
            string id=match.Groups[3].Value;
            if (match.Groups[1].Value=="user") GoUser(id);
            else OpenOne(match.Groups[1].Value=="vsdetail"?"replay:"+id:id,match.Groups[2].Success);
        }
        else if (Regex.IsMatch(text,@"^\d{17,20}$")) OpenOne(text,false);
        else Navigate(new("SearchGeneralElseVideos","搜索结果",text));
    }
}
