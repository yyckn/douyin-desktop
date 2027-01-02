using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MyDouyin;

public sealed partial class MainWindow
{
    void AnimateSettings(bool entering)
    {
        if(!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        var visual=Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SettingsList);
        var compositor=visual.Compositor;
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(SettingsList,true);
        var motion=compositor.CreateScalarKeyFrameAnimation();
        motion.InsertKeyFrame(0,entering?48f:-48f);
        motion.InsertKeyFrame(1,0,compositor.CreateCubicBezierEasingFunction(new(.18f,.55f),new(.28f,1f)));
        motion.Duration=TimeSpan.FromMilliseconds(480);
        var fade=compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0,0);
        fade.InsertKeyFrame(1,1);
        fade.Duration=TimeSpan.FromMilliseconds(320);
        visual.StartAnimation("Translation.X",motion);
        visual.StartAnimation("Opacity",fade);
    }

    // A cache belongs to one visit. User changes, secondary pages and leaving
    // Settings drop the controls, their handlers and their account-specific state.
    private sealed record SettingsSection(StackPanel Panel, ComboBox? Startup, TextBlock? LastCheck);
    private readonly Dictionary<SelectorBarItem, SettingsSection> settingsSections = [];
    private StackPanel SettingsList = null!;

    private void ReleaseSettings()
    {
        settingsSections.Clear();
        SettingsPanels.Children.Clear();
        SettingsList = null!;
        startPageBox = null;
        lastCheckHint = null;
    }

    void SettingsSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (page.Method == "Settings" && page.Tab == 0 && sender.SelectedItem != null)
            Settings(switchingSection: true);
    }

    void Settings(bool switchingSection = false)
    {
        bool secondary = page.Tab != 0;
        if (!switchingSection) ReleaseSettings();
        SettingsHeader.Visibility = Show(!secondary);
        ShortcutHeader.Visibility = Show(secondary);
        ShortcutTitle.Text = page.Tab == 2 ? "开发者选项" : "快捷键";
        var section = SettingsSelector.SelectedItem ?? InterfaceSection;
        if (SettingsList != null) SettingsList.Visibility = Visibility.Collapsed;
        if (!secondary && settingsSections.TryGetValue(section, out var cached))
        {
            SettingsList = cached.Panel;
            startPageBox = cached.Startup;
            lastCheckHint = cached.LastCheck;
            if (lastCheckHint != null) lastCheckHint.Text = LastCheckLabel;
            SettingsList.Visibility = Visibility.Visible;
        }
        else
        {
            startPageBox = null;
            lastCheckHint = null;
            SettingsList = new StackPanel { Spacing = secondary ? 8 : 4 };
            SettingsPanels.Children.Add(SettingsList);
            if (page.Tab == 1) Shortcuts();
            else if (page.Tab == 2) DeveloperSettings();
            else if (section == PlaybackSection) PlaybackSettings();
            else if (section == UpdatesSection) UpdateSettings();
            else if (section == AboutSection) AboutSettings();
            else InterfaceSettings();
            if (!secondary) settingsSections[section] = new(SettingsList, startPageBox, lastCheckHint);
        }
        if (SettingsScroll.VerticalOffset != 0) SettingsScroll.ChangeView(null, 0, null, true);
    }

    private Border SettingsCard(UIElement content) => new()
    {
        Child = content, Style = (Style)Root.Resources["SettingsCard"]
    };

    void SettingsRow(string icon,string label,string hint,FrameworkElement control,TextBlock? description=null,Panel? parent=null)
    {
        var layout = new Grid { ColumnSpacing=14, Padding=new(16,10,16,10), MinHeight=60 };
        layout.RowDefinitions.Add(new() { Height=new(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height=GridLength.Auto });
        layout.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        layout.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        layout.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var copy=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Spacing=3};
        copy.Children.Add(new TextBlock{ Text=label,TextWrapping=TextWrapping.Wrap });
        if (hint!="")
        {
            description??=new TextBlock();
            description.Text=hint;
            description.Style=(Style)Root.Resources["SettingsHint"];
            copy.Children.Add(description);
        }
        layout.Children.Add(new FontIcon { Glyph=icon, FontSize=18 });
        if (string.IsNullOrEmpty(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(control)) &&
            control is ToggleSwitch or ComboBox)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, label);
        Grid.SetColumn(copy,1);
        Grid.SetColumn(control,2);
        control.VerticalAlignment=VerticalAlignment.Center;
        layout.Children.Add(copy);
        layout.Children.Add(control);
        // Preserve room for readable Chinese text instead of squeezing the
        // explanatory line between a fixed-width selector and the leading icon.
        if (control is not ToggleSwitch)
        {
            layout.SizeChanged += (_, e) =>
            {
                bool stack = e.NewSize.Width < 480;
                if (stack == (Grid.GetRow(control) == 1)) return;
                Grid.SetColumnSpan(copy, stack ? 2 : 1);
                Grid.SetColumn(control, stack ? 1 : 2);
                Grid.SetColumnSpan(control, stack ? 2 : 1);
                Grid.SetRow(control, stack ? 1 : 0);
                control.Margin = stack ? new(0,8,0,0) : new(0);
                control.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            };
        }
        (parent ?? SettingsList).Children.Add(SettingsCard(layout));
    }

    ToggleSwitch SettingsToggle(bool value,Action<bool> setter)
    {
        var toggle=new ToggleSwitch{ MinWidth=0, IsOn=value,OnContent="开",OffContent="关" };
        toggle.Toggled+=(_,_)=>{setter(toggle.IsOn);prefs.Save();};
        return toggle;
    }

    void InterfaceSettings()
    {
        var theme=new ComboBox{ItemsSource=new[]{"跟随系统","浅色","深色"},SelectedIndex=prefs.Theme,MinWidth=144};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(theme,"应用主题");
        theme.SelectionChanged+=(_,_)=>{if(theme.SelectedIndex<0)return;prefs.Theme=theme.SelectedIndex;Root.RequestedTheme=(ElementTheme)prefs.Theme;imagePreview?.ApplyTheme(Root.RequestedTheme);prefs.Save();};
        SettingsRow("\uE790","应用主题","",theme);
        startPageBox = new ComboBox { MinWidth=144 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(startPageBox,"启动页");
        FillStartPages();
        startPageBox.SelectionChanged += (sender,_) =>
        {
            if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string key } } && !updatingStartPages)
            {
                prefs.StartPage=key;
                prefs.Save();
            }
        };
        SettingsRow("\uE80F","启动页","打开应用时显示的页面。",startPageBox);
        var fonts=new ComboBox { MinWidth=144,MaxWidth=230,IsTextSearchEnabled=true };
        fonts.Items.Add("系统默认");
        if(prefs.UiFont.Length>0) fonts.Items.Add(prefs.UiFont);
        fonts.SelectedIndex=fonts.Items.Count-1;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(fonts,"界面字体");
        fonts.DropDownOpened+=(_,_)=>{
            if(fonts.ItemsSource!=null)return;
            string selected=prefs.UiFont.Length==0?"系统默认":prefs.UiFont;
            var options=InstalledFonts().Prepend(selected).Prepend("系统默认").Distinct().ToArray();
            fonts.Items.Clear();
            fonts.ItemsSource=options;
            fonts.SelectedItem=selected;
        };
        fonts.SelectionChanged+=(_,_)=>{
            if(fonts.SelectedItem is not string name)return;
            prefs.UiFont=name=="系统默认"?"":name;
            prefs.Save();
            SetFontResource(prefs.UiFont);
            ApplyUiFont();
        };
        SettingsRow("\uE8D2","界面字体","部分区域需重启后生效。",fonts);
        var navigation=new ComboBox
        {
            ItemsSource=new[]{"经典（图标在左）","紧凑（图标在上）"},
            SelectedIndex=prefs.StackedNavigation ? 1 : 0, MinWidth=144
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(navigation,"导航栏样式");
        navigation.SelectionChanged+=(_,_)=>{
            if(navigation.SelectedIndex<0) return;
            prefs.StackedNavigation=navigation.SelectedIndex==1;
            ApplyNavigationStyle();
            prefs.Save();
        };
        SettingsRow("\uE700","导航栏样式","",navigation);
        SettingsList.Children.Add(NavigationSettings());
        const string tileLabel="Windows 10 全屏磁贴";
        var tile=new ToggleSwitch{MinWidth=0,IsOn=prefs.FullStartTile,OnContent="开",OffContent="关"};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile,tileLabel);
        tile.Toggled+=(_,_)=>{
            if(tile.IsOn==prefs.FullStartTile) return;
            if(!ApplyStartTile(tile.IsOn))
            {
                tile.IsOn=prefs.FullStartTile;
                Toast("无法更改磁贴，请检查应用安装目录的写入权限。");
                return;
            }
            prefs.FullStartTile=tile.IsOn;
            prefs.Save();
        };
        SettingsRow("\uECA5",tileLabel,"在 Windows 10 开始菜单中，用黑色背景铺满小、中磁贴。",tile);
    }

    void PlaybackSettings()
    {
        void Heading(string title)
        {
            var heading=new TextBlock
            {
                Text=title,
                Style=(Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                Margin=new(0,SettingsList.Children.Count==0 ? 0 : 16,0,4)
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(heading,
                Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
            SettingsList.Children.Add(heading);
        }

        Heading("界面");
        var backdrop=new ComboBox { ItemsSource=new[]{"黑色","Mica Alt（云母）","封面模糊"},
            SelectedIndex=Math.Clamp(prefs.PlayerBackground,0,2), MinWidth=144 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(backdrop,"视频背景");
        backdrop.SelectionChanged+=(_,_)=>{
            if(backdrop.SelectedIndex<0) return;
            prefs.PlayerBackground=backdrop.SelectedIndex;
            prefs.Save();
        };
        SettingsRow("\uE790","视频背景","",backdrop);
        SettingsRow("\uE9D9","显示高能进度条","平均每秒达到 0.3 条弹幕时显示热度曲线。",SettingsToggle(prefs.ShowDanmakuHeat,x=>prefs.ShowDanmakuHeat=x));

        Heading("视频和音频");
        bool hasMpv=MpvBridge.Available;
        var engine=new ComboBox { ItemsSource=new[]{"libmpv（高性能）","Windows原生（兼容性好）"},
            SelectedIndex=prefs.UseMpv && hasMpv?0:1, MinWidth=216, IsEnabled=hasMpv };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(engine,"播放引擎");
        engine.SelectionChanged+=(_,_)=>{
            if(engine.SelectedIndex<0) return;
            prefs.UseMpv=engine.SelectedIndex==0;
            prefs.Save();
        };
        SettingsRow("\uE714","播放引擎",hasMpv
            ? "重启后生效。部分直播、图文和音频仍使用 Windows 原生引擎。"
            : "当前安装未包含 libmpv 组件。",engine);
        var quality=new ComboBox { ItemsSource=Resolution.Choices, SelectedItem=prefs.DefaultQuality, MinWidth=144 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(quality,"默认分辨率");
        quality.SelectionChanged+=(_,_)=>{if(quality.SelectedItem is string value){prefs.DefaultQuality=value;prefs.Save();}};
        SettingsRow("\uE7F4","默认分辨率","不可用时自动选择下一级清晰度。",quality);
        var hdr=new ComboBox {
            ItemsSource=new[]{"自动","始终映射到 SDR","优先使用 SDR 视频源"},
            SelectedIndex=Enum.IsDefined(prefs.HdrPlayback) ? (int)prefs.HdrPlayback : 0, MinWidth=216
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(hdr,"HDR 视频播放");
        hdr.SelectionChanged+=(_,_)=>{
            if(hdr.SelectedIndex<0) return;
            prefs.HdrPlayback=(HdrPolicy)hdr.SelectedIndex;
            prefs.Save();
        };
        SettingsRow("\uE7F4","HDR 视频播放","自动模式跟随 Windows HDR 开关。色调映射选项仅适用于 libmpv。",hdr);
        SettingsRow("\uE767","响度平衡","减小切换视频时的音量差异。",SettingsToggle(prefs.LoudnessBalance,x=>prefs.LoudnessBalance=x));

        Heading("功能");
        var doubleTap=new ComboBox { ItemsSource=new[]{"点赞","全屏","窗口全屏"}, SelectedItem=prefs.DoubleTapAction, MinWidth=144 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(doubleTap,"双击视频操作");
        doubleTap.SelectionChanged+=(_,_)=>{
            if(doubleTap.SelectedItem is not string value) return;
            prefs.DoubleTapAction=value;
            if(player!=null) player.DoubleTapAction=value;
            prefs.Save();
        };
        SettingsRow("\uE8B0","双击视频操作","",doubleTap);
        SettingsRow("\uE823","记住播放进度","本机保留最近 200 条进度，仅从观看历史续播。",SettingsToggle(prefs.Resume,x=>{prefs.Resume=x;if(!x)prefs.Positions.Clear();}));
        SettingsRow("\uE714","跳过直播","推荐、精选和关注中只显示非直播作品。",SettingsToggle(prefs.SkipLive,x=>prefs.SkipLive=x));
        SettingsRow("\uED1A","已屏蔽作者","仅在本机的推荐页隐藏这些作者的作品，不影响抖音账号黑名单。",MutedAuthorsButton());
        SettingsRow("\uE81C","同步观看历史","登录后，观看满 2 秒同步到抖音账号。",SettingsToggle(prefs.Record,x=>prefs.Record=x));
        var retention=new ComboBox {ItemsSource=HistoryStore.Options,SelectedItem=prefs.HistoryRetention,MinWidth=144};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(retention,"自动清除本地历史");
        retention.SelectionChanged+=(_,_)=>{
            if(retention.SelectedItem is not string value || value==prefs.HistoryRetention)return;
            prefs.HistoryRetention=value;
            prefs.Save();
            CleanHistory();
        };
        SettingsRow("\uE81C","自动清除本地历史","观看满 1 秒记入本机，按最后观看时间清理，不影响云端。",retention);
        Heading("快捷键");
        var shortcutLink=new Button
        {
            HorizontalAlignment=HorizontalAlignment.Stretch,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Padding=new(16,10,16,10),MinHeight=60,CornerRadius=new(4)
        };
        var shortcutContent=new Grid {ColumnSpacing=15};
        shortcutContent.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        shortcutContent.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        shortcutContent.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var shortcutLabel=new TextBlock{Text="播放快捷键",VerticalAlignment=VerticalAlignment.Center};
        var chevron=new FontIcon{Glyph="\uE76C",FontSize=12,VerticalAlignment=VerticalAlignment.Center};
        Grid.SetColumn(shortcutLabel,1);
        Grid.SetColumn(chevron,2);
        shortcutContent.Children.Add(new FontIcon{Glyph="\uE92E",FontSize=19});
        shortcutContent.Children.Add(shortcutLabel);
        shortcutContent.Children.Add(chevron);
        shortcutLink.Content=shortcutContent;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(shortcutLink,"播放快捷键");
        shortcutLink.Click+=(_,_)=>Navigate(page with { Tab=1 });
        SettingsList.Children.Add(shortcutLink);
    }

    void UpdateSettings()
    {
        var silent=SettingsToggle(prefs.SilentUpdates,x=>{
            prefs.SilentUpdates=x;
            if(prefs.CheckUpdates) prefs.SilentUpdatesCustomized=true;
            pendingAutoUpdate=x && available!=null;
            StartPendingUpdate();
        });
        silent.IsEnabled=prefs.CheckUpdates;
        SettingsRow("\uE895","自动检查更新","",SettingsToggle(prefs.CheckUpdates,x=>{
            prefs.CheckUpdates=x;
            silent.IsEnabled=x;
            if(!x) silent.IsOn=false;
            ScheduleUpdateChecks();
        }));
        var sourceBox=new ComboBox{ItemsSource=new[]{"CNB 国内镜像","GitHub Releases"},
            SelectedIndex=prefs.UpdateSource==UpdateOrigin.Github?1:0,MinWidth=160};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sourceBox,"更新源");
        sourceBox.SelectionChanged+=(_,_)=>{
            if(sourceBox.SelectedIndex<0)return;
            prefs.UpdateSource=sourceBox.SelectedIndex==1?UpdateOrigin.Github:UpdateOrigin.Cnb;
            prefs.Save();
            UpdateChannelChanged();
        };
        SettingsRow("\uE774","更新源","",sourceBox);
        SettingsRow("\uE7C3","接收预览版更新","",SettingsToggle(prefs.PreviewUpdates,x=>{
            prefs.PreviewUpdates=x;
            UpdateChannelChanged();
        }));
        SettingsRow("\uE896","自动下载更新","在前台自动下载并安装，重启后生效。",silent);
        lastCheckHint=new TextBlock();
        SettingsRow("\uE72C","立即检查更新",LastCheckLabel,ActionButton("检查更新",()=>Run(()=>CheckRelease(true))),lastCheckHint);
    }

    void AboutSettings()
    {
        var aboutActions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        var projectLink=ActionButton("项目地址",()=>Run(async ()=>
        {
            if(!await Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/yyckn/douyin-desktop/")))
                Toast("无法打开项目地址，请检查默认浏览器设置");
        }));
        projectLink.ContentTemplate=(DataTemplate)Root.Resources["GitHubLinkContent"];
        aboutActions.Children.Add(projectLink);
        aboutActions.Children.Add(ActionButton("开源许可",()=>Run(async ()=>
        {
            var txt = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"NOTICE"));
            var license = new TextBlock { Text=txt, TextWrapping=TextWrapping.Wrap, IsTextSelectionEnabled=true };
            EnableCopy(license);
            await new ContentDialog{XamlRoot=Root.XamlRoot,Title="开源许可",Content=new ScrollViewer{MaxHeight=460,Content=license},CloseButtonText="关闭"}.ShowAsync();
        })));
        var version=new TextBlock{IsDoubleTapEnabled=false,HorizontalAlignment=HorizontalAlignment.Left};
        long lastTap=0;
        int taps=0;
        version.Tapped+=(_,args)=>
        {
            args.Handled=true;
            long now=Environment.TickCount64;
            taps=now-lastTap<1000 ? taps+1 : 1;
            lastTap=now;
            if(taps==5) Navigate(page with { Tab=2 });
        };
        SettingsRow("\uE946","抖音 Desktop",$"版本号 v{CurrentBuild}",aboutActions,version);
    }

    void DeveloperSettings()
    {
        SettingsRow("\uE9D9","诊断日志","仅保存在本机，记录播放、评论和请求耗时及错误状态。保留最近约 4 MB。",ActionButton("打开日志文件夹",()=>Run(async ()=>
        {
            Directory.CreateDirectory(DiagnosticsLog.Folder);
            var folder=await Windows.Storage.StorageFolder.GetFolderFromPathAsync(DiagnosticsLog.Folder);
            if(!await Windows.System.Launcher.LaunchFolderAsync(folder)) Toast("无法打开日志文件夹");
        })));
        var status=new TextBlock();
        var progress=new ProgressBar{Visibility=Visibility.Collapsed,Maximum=100};
        var button=new Button{Content="开始测试"};
        button.Click+=(_,_)=>{
            if(updateDemo!=null) StopUpdateDemo();
            else Run(()=>RunUpdateDemo(button,status,progress));
        };
        SettingsRow("\uE895","测试更新新版本",DemoHint,button,status);
        SettingsList.Children.Add(progress);
    }
    Expander NavigationSettings()
    {
        const string title="导航栏显示的内容";
        var header=new Grid {ColumnSpacing=15,Padding=new(0,10,0,10)};
        header.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        header.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        header.Children.Add(new FontIcon{Glyph="\uE700",FontSize=19});
        var label=new StackPanel{Spacing=3,VerticalAlignment=VerticalAlignment.Center,Children={
            new TextBlock{Text=title,TextWrapping=TextWrapping.Wrap},
            new TextBlock{Text="至少保留一个栏目。",FontSize=12,Opacity=.7,TextWrapping=TextWrapping.Wrap}
        }};
        Grid.SetColumn(label,1);
        header.Children.Add(label);
        var options=new StackPanel();
        var choices=new Dictionary<string,CheckBox>();
        void UpdateEnabled()
        {
            bool multiple=choices.Values.Count(c=>c.IsChecked==true)>1;
            foreach(var choice in choices.Values)
                choice.IsEnabled=multiple || choice.IsChecked!=true;
        }
        void Changed(object sender,RoutedEventArgs args)
        {
            if(!choices.Values.Any(c=>c.IsChecked==true))
            {
                ((CheckBox)sender).IsChecked=true;
                return;
            }
            foreach(var (key,choice) in choices)
            {
                if(choice.IsChecked==true) prefs.Hidden.Remove(key);
                else if(!prefs.Hidden.Contains(key)) prefs.Hidden.Add(key);
            }
            UpdateEnabled();
            RefreshNavigation();
            FillStartPages();
            prefs.Save();
        }
        foreach(var (id,item) in menus.Where(pair=>CanUsePage(pair.Key)))
        {
            var option=new CheckBox
            {
                Content=item.Content,IsChecked=MenuAvailable(id),
                VerticalContentAlignment=VerticalAlignment.Center,Padding=new(8,0,0,0),
                HorizontalAlignment=HorizontalAlignment.Stretch,MinHeight=50,Margin=new(50,0,16,0)
            };
            choices.Add(id,option);
            option.Checked+=Changed;
            option.Unchecked+=Changed;
            options.Children.Add(new Border
            {
                BorderThickness=new(0,options.Children.Count==0?0:1,0,0),
                BorderBrush=(Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Child=option
            });
        }
        UpdateEnabled();
        var expander=new Expander
        {
            Header=header,Content=options,MinHeight=60,Padding=new(0),
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(expander,title);
        return expander;
    }
}
