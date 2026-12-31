using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace MyDouyin;
public sealed partial class MainWindow
{
    void AccountClicked(object sender, RoutedEventArgs args)
    {
        if (!signedIn && !KnownAccounts().Any()) { ShowLogin(false); return; }
        BuildAccountMenu().ShowAt(AccountButton);
    }
    IEnumerable<KeyValuePair<string,string>> KnownAccounts() =>
        prefs.Accounts.Where(kv=>kv.Key==Api.Profile ? signedIn :
            kv.Value is not ("未登录账号" or "默认账号") && (kv.Key=="" || Guid.TryParseExact(kv.Key,"N",out _)));

    MenuFlyout BuildAccountMenu()
    {
        var menu=new MenuFlyout { Placement=FlyoutPlacementMode.BottomEdgeAlignedRight };
        void Add(string name,Action action,string icon)
        {
            var item=new MenuFlyoutItem {Text=name, Icon=new FontIcon{Glyph=icon}};
            item.Click+=(_,_)=>action();
            menu.Items.Add(item);
        }
        if (signedIn)
        {
            Add("个人主页",()=>Navigate(new("MyPosts","个人主页")),"\uE77B");
            Add("我的喜欢",()=>Navigate(new("Liked","我的喜欢")),"\uEB51");
            Add("我的收藏",()=>Navigate(new("Collected","我的收藏")),"\uE728");
            Add("观看历史",()=>Navigate(new("History","观看历史")),"\uE81C");
            Add("稍后再看",()=>Navigate(new("WatchLater","稍后再看")),"\uE823");
            Add("我的作品",()=>Navigate(new("MyPosts","我的作品")),"\uE8B2");
        }
        else Add("登录抖音",()=>ShowLogin(false),"\uE8D7");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("管理账号",()=>Run(ManageAccounts),"\uE716");
        var otherAccounts=KnownAccounts().ToArray();
        if (otherAccounts.Length>0)
        {
            var switchMenu=new MenuFlyoutSubItem{Text="切换到",Icon=new FontIcon{Glyph="\uE748"}};
            foreach(var kv in otherAccounts)
            {
                bool active=kv.Key==Api.Profile;
                var item=new MenuFlyoutItem{Text=kv.Value,IsEnabled=!active,Icon=new FontIcon{Glyph=active?"\uE73E":"\uE77B"}};
                item.Click+=(_,_)=>Run(()=>SwitchAccount(kv.Key));
                switchMenu.Items.Add(item);
            }
            menu.Items.Add(switchMenu);
        }
        if (signedIn) Add(otherAccounts.Length>1?"退出登录当前账号":"退出登录",()=>Run(()=>LogoutAccount(Api.Profile)),"\uF3B1");
        return menu;
    }
    async Task ManageAccounts()
    {
        string? operation=null;
        var rows=new StackPanel{Spacing=8};
        var manager=new ContentDialog{XamlRoot=Root.XamlRoot,Title="管理账号",Content=new ScrollViewer{Content=rows,MaxHeight=Math.Max(160,Root.ActualHeight-240)},CloseButtonText="关闭"};
        foreach(var (key,name) in KnownAccounts().OrderByDescending(kv=>kv.Key==Api.Profile))
        {
            var row=new Grid{ColumnSpacing=10,Padding=new(8,6,4,6)};
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            var face=new PersonPicture{Width=42,Height=42,DisplayName=name,ProfilePicture=Card.Image(prefs.AccountAvatars.GetValueOrDefault(key),64),VerticalAlignment=VerticalAlignment.Center};
            var label=new TextBlock{Text=name,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis,MaxWidth=225};
            var swap=new Button{Content="切换到此账号",IsEnabled=key!=Api.Profile,Padding=new(10,5,10,5)};
            var logout=new Button{Content="退出登录",Padding=new(10,5,10,5)};
            Grid.SetColumn(label,1);Grid.SetColumn(swap,2);Grid.SetColumn(logout,3);
            row.Children.Add(face);row.Children.Add(label);row.Children.Add(swap);row.Children.Add(logout);
            rows.Children.Add(new Border{Child=row,CornerRadius=new(8),Background=(Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]});
            swap.Click+=(_,_)=>{operation="switch:"+key;manager.Hide();};
            logout.Click+=(_,_)=>{operation="logout:"+key;manager.Hide();};
        }
        if(rows.Children.Count==0) rows.Children.Add(new TextBlock{Text="当前没有已登录账号。",Margin=new(8)});
        var add=new Button{Content="添加账号",HorizontalAlignment=HorizontalAlignment.Left,Margin=new(8,8,0,0)};
        add.Click+=(_,_)=>{operation="add";manager.Hide();};
        rows.Children.Add(add);
        var verify=ActionButton("账号验证",()=>{operation="verify";manager.Hide();});
        rows.Children.Add(verify);
        await manager.ShowAsync();
        if(operation=="verify") { ShowLogin(true);return; }
        if(operation=="add") {await SwitchAccount(Guid.NewGuid().ToString("N"),true);return;}
        if(operation is null) return;
        var split=operation.Split(':',2);
        if(split[0]=="switch") await SwitchAccount(split[1]);
        else if(split[0]=="logout") await LogoutAccount(split[1]);
    }

    async Task SwitchAccount(string key,bool add=false)
    {
        if(!add && key==Api.Profile) return;
        if (authActive || writing.Count!=0 || sending || gifting) {Toast("请等当前操作完成后切换账号。");return;}
        {
            string name=prefs.Accounts.GetValueOrDefault(key,"此账号");
            var confirm=new ContentDialog{XamlRoot=Root.XamlRoot,Title="切换账号？",Content=add?"要切换到新账号并打开登录页面吗？":$"要切换到“{name}”吗？当前页面将返回该账号的首页。",CloseButtonText="取消",PrimaryButtonText="切换",DefaultButton=ContentDialogButton.Close};
            if(await confirm.ShowAsync()!=ContentDialogResult.Primary) return;
        }
        LeavePlayer();
        pageToken.Cancel();
        inbox?.ForgetAccount();
        CloseSearchView();
        await account.Retire();
        Api.Switch(key);
        nextAutomaticVerification=nextBackgroundVerification=0;
        account=new(BrowserHost,AccountOverlay);
        Api.Browser=account.Invoke;
        prefs.Active=key;
        prefs.Positions.Clear();

        prefs.Save();
        savedFeed = null; origins.Clear(); history.Clear();
        var selected=Api.Profile;
        var selectedAccount=account;
        signedIn=false;
        UpdateAccount();
        var revision=accountRevision;
        Profile? restored=null;
        bool prompt=add;
        if(!add)
        {
            try
            {
                restored=await RestoreAccount(selected,selectedAccount);
                prompt=restored==null;
            }
            catch(ApiException e) when(e.NeedLogin && !e.Verify){prompt=true;}
            catch(Exception e){if(account==selectedAccount && !closing) Error(e);}
        }
        if(closing || selectedAccount!=account || revision!=accountRevision) return;
        signedIn=restored!=null;
        if(signedIn) UpdateAccount(restored);
        Navigate(MenuAvailable("Picks") ? new("Picks","精选") : StartupRoute(),false);
        if (prompt) PromptLoginOnce();
    }

    async Task<Profile?> RestoreAccount(string key,OfficialAccount owner)
    {
        if(!await Api.Call<bool>("SignedIn")) return null;
        if(closing || owner!=account || key!=Api.Profile) throw new OperationCanceledException();
        var user=await Api.Call<Profile>("Self");
        if(closing || owner!=account || key!=Api.Profile) throw new OperationCanceledException();
        return user;
    }

    int promptedRevision=-1;
    void PromptLoginOnce()
    {
        if(closing || authActive || promptedRevision==accountRevision) return;
        promptedRevision=accountRevision;
        ShowLogin(false);
    }

    void EmptyAuth(object sender, RoutedEventArgs args) => ShowLogin(EmptyLogin.Tag is true);
    int authGeneration;
    bool syncingAccount;
    long nextAutomaticVerification;
    Action? resumeVerifiedRead;
    bool waitingForCommentPanel;
    void RequireVerification(Action? retryRead=null,
        [System.Runtime.CompilerServices.CallerMemberName] string source="")
    {
        if (closing || authActive) return;
        if (Environment.TickCount64 < nextAutomaticVerification)
        {
            DiagnosticsLog.Log($"verification.prompt mode=cooldown source={DiagnosticsLog.Name(source)}");
            return;
        }
        if (retryRead!=null && discussion!=null && current is {Live:null} && SideTabs.SelectedIndex==0)
        {
            if (waitingForCommentPanel) return;
            DiagnosticsLog.Log($"verification.prompt mode=checking source={DiagnosticsLog.Name(source)}");
            ShowAccountOverlay(true,null,retryRead,waitForPanel:true);
            return;
        }
        DiagnosticsLog.Log($"verification.prompt mode=auto source={DiagnosticsLog.Name(source)}");
        ShowAccountOverlay(true,null,retryRead);
    }

    Profile? blockTarget;
    void ShowLogin(bool verify) => ShowAccountOverlay(verify,null);

    // Several independent reply fetches can finish together. Join only
    // requests already in flight, with one continuation per thread.
    readonly Dictionary<ReplyThread,Action> joinedReplyReads=new();
    bool JoinCommentVerification(ReplyThread thread,Action resume)
    {
        if (!(waitingForCommentPanel || (authActive && verifying)) || resumeVerifiedRead==null)
            return false;
        joinedReplyReads.TryAdd(thread,resume);
        return true;
    }

    // An API verification flag alone does not mean the site has presented
    // anything the user can interact with. Keep playback and navigation live.
    void CancelCommentPanelCheck()
    {
        if (!waitingForCommentPanel) return;
        authGeneration++;
        waitingForCommentPanel=false;
        UpdateCommentProgress();
        CancelAccount.IsEnabled=true;
        joinedReplyReads.Clear();
        resumeVerifiedRead=null;
        account.Hide();
        AccountOverlay.Visibility=Visibility.Collapsed;
    }

    void NoCommentPanel()
    {
        var retry=resumeVerifiedRead;
        CancelCommentPanelCheck();
        nextAutomaticVerification=Environment.TickCount64+300_000;
        DiagnosticsLog.Log("verification.panel result=unavailable");
        if (!closing && discussion!=null && SideTabs.SelectedIndex==0)
            Toast("抖音要求验证，但网页暂未显示验证内容。可手动打开验证页，或稍后重试。",
                InfoBarSeverity.Warning,verify:true,automatic:false,retryRead:retry);
    }

    void ShowAccountOverlay(bool verify, Profile? author, Action? retryRead=null, bool waitForPanel=false)
    {
        if (authActive || closing) return;
        CancelCommentPanelCheck();
        resumeVerifiedRead=verify ? retryRead : null;
        blockTarget=author;
        verifying=verify;
        waitingForCommentPanel=waitForPanel;
        if (waitForPanel)
        {
            // WebView2 needs the final dimensions to lay out the challenge.
            // Do not capture input or pause until a real panel is visible.
            CancelAccount.IsEnabled=false;
            UpdateCommentProgress();
            AccountOverlay.IsHitTestVisible=false;
            AccountOverlay.Opacity=0;
            AccountOverlay.Visibility=Visibility.Visible;
        }
        else PresentAccountOverlay();
        LoadLogin();
    }

    void PresentAccountOverlay()
    {
        if (waitingForCommentPanel)
        {
            waitingForCommentPanel=false;
            UpdateCommentProgress();
        }
        authActive=true;
        authResume=player?.IsPlaying==true;
        if (authResume) player?.Handle("pause");
        SearchBox.IsSuggestionListOpen=false;
        Notice.IsOpen=false;
        AccountOverlay.Opacity=1;
        AccountOverlay.IsHitTestVisible=true;
        AccountOverlay.Visibility=Visibility.Visible;
        Nav.IsEnabled=SearchBox.IsEnabled=AccountButton.IsEnabled=TitleBack.IsEnabled=false;
        LoginDone.Visibility=Show(blockTarget==null);
        LoginDone.Content=verifying?"完成验证":"完成登录";
        CancelAccount.IsEnabled=true;
        CancelAccount.Content=blockTarget!=null?"关闭":"取消";
        CancelAccount.Focus(FocusState.Programmatic);
    }
    async Task LimitCommentPanelWait(int generation)
    {
        await Task.Delay(12000);
        if (generation==authGeneration && waitingForCommentPanel && !closing)
            NoCommentPanel();
    }

    async void LoadLogin()
    {
        int generation=++authGeneration;
        LoginDone.IsEnabled=ReloadAccount.IsEnabled=false;
        AccountHint.Text=verifying?"请在抖音官方页面完成验证，通过后将尝试自动返回。":"正在连接抖音官方账号服务…";
        try
        {
            if (blockTarget is { } target)
            {
                AccountHint.Text=$"正在打开 @{target.Name} 的抖音主页…";
                await account.ShowAuthor(target.ID);
                if (generation==authGeneration && !closing)
                    AccountHint.Text=$"请在 @{target.Name} 主页的「…」菜单中查看拉黑状态或手动拉黑。";
                return;
            }
            bool staged=waitingForCommentPanel;
            if (staged) _=LimitCommentPanelWait(generation);
            var passed=await account.Show(verifying, () =>
            {
                if (generation!=authGeneration || closing || syncingAccount) return;
                if (waitingForCommentPanel)
                {
                    DiagnosticsLog.Log("verification.panel result=presented");
                    PresentAccountOverlay();
                }
                LoginDone.IsEnabled=ReloadAccount.IsEnabled=true;
                AccountHint.Text="请在官方页面完成验证。通过后将自动返回，未返回时可点击「完成验证」。";
            },waitForPanel:staged);
            if (generation!=authGeneration || closing || syncingAccount) return;
            if (waitingForCommentPanel)
            {
                if (!passed) { NoCommentPanel(); return; }
                // An explicit official success callback needs no visible dialog.
                waitingForCommentPanel=false;
                UpdateCommentProgress();
                authActive=true;
                authResume=false;
            }
            if (passed && verifying) { await FinishLogin(); return; }
            AccountHint.Text=verifying?"请在下方完成验证。若未自动返回，请点击「完成验证」。":"请扫码或使用抖音提供的登录方式，成功后点击「完成登录」。";
        }
        catch(OperationCanceledException) when (generation!=authGeneration || closing || syncingAccount) { }
        catch(Exception e)
        {
            if (generation==authGeneration && !closing && !syncingAccount && waitingForCommentPanel)
                NoCommentPanel();
            else if (generation==authGeneration && !closing && !syncingAccount)
                AccountHint.Text=e is TimeoutException && verifying ? "请在官方页面完成验证后，点击「完成验证」。" : e.Message;
        }
        finally
        {
            if (generation==authGeneration && !closing && !syncingAccount)
            {
                LoginDone.IsEnabled=blockTarget==null;
                ReloadAccount.IsEnabled=true;
            }
        }
    }
    void ReloadLogin(object sender,RoutedEventArgs args) { if(ReloadAccount.IsEnabled) {account.Close();LoadLogin();} }
    void CancelLogin(object sender,RoutedEventArgs args) => EndLogin();
    void EndLogin()
    {
        if (!authActive || syncingAccount) return;
        authGeneration++;
        joinedReplyReads.Clear();
        resumeVerifiedRead=null;
        if (verifying)
        {
            nextAutomaticVerification=Environment.TickCount64+300_000;
            DiagnosticsLog.Log("verification.closed cooldown_seconds=300");
        }
        authActive=false;
        if (blockTarget!=null)
        {
            blockTarget=null;
            InvalidateLists();
        }
        account.Hide();
        AccountOverlay.Visibility=Visibility.Collapsed;
        Nav.IsEnabled=SearchBox.IsEnabled=AccountButton.IsEnabled=true;
        TitleBack.IsEnabled=current!=null || history.Count>0;
        if (current!=null) player?.Focus(FocusState.Programmatic);
        else AccountButton.Focus(FocusState.Programmatic);
        if (authResume) player?.Handle("play");
    }
    async void CompleteLogin(object sender,RoutedEventArgs args) => await FinishLogin();
    async Task FinishLogin()
    {
        if (syncingAccount || closing || !authActive) return;
        syncingAccount=true;
        LoginDone.IsEnabled=ReloadAccount.IsEnabled=CancelAccount.IsEnabled=false;
        try
        {
            if (verifying) account.StopVerificationWait();
            bool online=await Api.Call<bool>("SyncCookies", new{verified=verifying});
            if (closing) return;
            if (!verifying && !online) { AccountHint.Text="尚未检测到登录，请在抖音页面完成登录后重试。"; return; }
            bool viewerChanged=signedIn!=online;
            if (viewerChanged) savedFeed = null;
            signedIn=online;
            UpdateAccount();
            var retry=viewerChanged ? null : resumeVerifiedRead;
            var joined=viewerChanged || !verifying ? Array.Empty<Action>() : joinedReplyReads.Values.ToArray();
            syncingAccount=false;
            EndLogin();
            if (verifying) deferWarmupUntil=0;
            if (nextBackgroundVerification!=0)
            {
                nextBackgroundVerification=0;
                if (current!=null && discussion==null) BeginBullets();
            }
            if (retry!=null)
            {
                DiagnosticsLog.Log("verification.resume type=read");
                retry();
                foreach (var read in joined) read();
                return;
            }
            if (current==null && (!verifying || !page.IsInbox)) Navigate(page,false);
            else if (!verifying && (!viewerChanged || current?.Live!=null) && discussion!=null && Input.Text.Length==0 && picturePath==null && pictureBytes==null) { EndThread(); ShowThread(); }
            Toast(verifying?"已更新验证状态，请重试刚才的操作。":"登录成功",InfoBarSeverity.Success);
        }
        catch(Exception e)
        {
            if (!closing && authActive && AccountOverlay.Opacity==0)
            {
                syncingAccount=false;
                EndLogin();
                Toast("未能同步验证结果，请稍后重试。",InfoBarSeverity.Warning);
            }
            else if (!closing) AccountHint.Text=e.Message;
        }
        finally
        {
            syncingAccount=false;
            if (!closing) LoginDone.IsEnabled=ReloadAccount.IsEnabled=CancelAccount.IsEnabled=true;
        }
    }
    async Task LogoutAccount(string key)
    {
        if(!KnownAccounts().Any(kv=>kv.Key==key)) return;
        bool active=key==Api.Profile;
        if(active && (authActive || writing.Count!=0 || sending || gifting)) {Toast("请等当前操作完成后退出登录。");return;}
        var name=prefs.Accounts.GetValueOrDefault(key,"当前账号");
        var dialog=new ContentDialog {
            XamlRoot=Root.XamlRoot, Title="退出登录？",
            Content=$"将退出“{name}”并清除这个账号在本机保存的登录状态。其他账号不受影响。",
            CloseButtonText="取消",PrimaryButtonText="退出登录", DefaultButton=ContentDialogButton.Close
        };
        if (await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
        if(active)
        {
            LeavePlayer();inbox?.ForgetAccount();pageToken.Cancel();
            CloseSearchView();
            await Api.Call<bool>("Logout");
            await account.Forget();
            prefs.Accounts.Remove(key);prefs.AccountAvatars.Remove(key);
            prefs.Positions.Clear();prefs.Save();savedFeed = null; origins.Clear(); history.Clear();signedIn=false;UpdateAccount();
            Navigate(MenuAvailable("Feed") ? new("Feed","推荐") : StartupRoute(),false);
            Toast("已退出登录");
            return;
        }
        // Use a separate worker and WebView profile. Never redirect active requests.
        await Api.LogoutInactive(key);
        var hiddenHost=new Grid{Visibility=Visibility.Collapsed};
        Root.Children.Add(hiddenHost);
        var inactive=new OfficialAccount(hiddenHost,hiddenHost,key);
        try { await inactive.Forget(); }
        finally { inactive.Close();Root.Children.Remove(hiddenHost); }
        prefs.Accounts.Remove(key);
        prefs.AccountAvatars.Remove(key);
        prefs.Save();
        Toast("已退出该账号");
    }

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

    void SettingsSectionChanged(SelectorBar sender,SelectorBarSelectionChangedEventArgs args)
    {
        if(page.Method!="Settings" || page.Tab!=0 || sender.SelectedItem==null) return;
        Settings();
    }

    void Settings()
    {
        bool secondary=page.Tab!=0;
        SettingsHeader.Visibility=Show(!secondary);
        ShortcutHeader.Visibility=Show(secondary);
        ShortcutTitle.Text=page.Tab==2 ? "开发者选项" : "快捷键";
        SettingsList.Children.Clear();
        SettingsList.Spacing=secondary ? 9 : 4;
        startPageBox=null;
        lastCheckHint=null;
        if(page.Tab==1) Shortcuts();
        else if(page.Tab==2) DeveloperSettings();
        else if(SettingsSelector.SelectedItem==PlaybackSection) PlaybackSettings();
        else if(SettingsSelector.SelectedItem==UpdatesSection) UpdateSettings();
        else if(SettingsSelector.SelectedItem==AboutSection) AboutSettings();
        else InterfaceSettings();
        SettingsPage.UpdateLayout();
        SettingsScroll.ChangeView(null,0,null,true);
    }

    void SettingsRow(string icon,string label,string hint,FrameworkElement control,TextBlock? description=null,Panel? parent=null)
    {
        var layout = new Grid {ColumnSpacing=15,Padding=new(16,12,16,12),MinHeight=64};
        layout.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        layout.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        layout.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var copy=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Spacing=3};
        copy.Children.Add(new TextBlock{ Text=label,TextWrapping=TextWrapping.Wrap });
        if (hint!="")
        {
            description??=new TextBlock();
            description.Text=hint;
            description.FontSize=12;
            description.Opacity=.7;
            description.TextWrapping=TextWrapping.Wrap;
            copy.Children.Add(description);
        }
        layout.Children.Add(new FontIcon{Glyph=icon,FontSize=19});
        Grid.SetColumn(copy,1);
        Grid.SetColumn(control,2);
        control.VerticalAlignment=VerticalAlignment.Center;
        layout.Children.Add(copy);
        layout.Children.Add(control);
        (parent ?? SettingsList).Children.Add(new Border{Child=layout,CornerRadius=new(6),BorderThickness=new(1),
            BorderBrush=(Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Background=(Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]});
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
        theme.SelectionChanged+=(_,_)=>{prefs.Theme=theme.SelectedIndex;Root.RequestedTheme=(ElementTheme)prefs.Theme;imagePreview?.ApplyTheme(Root.RequestedTheme);prefs.Save();};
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
        SettingsRow("\uE80F","启动页","打开应用时默认进入的页面",startPageBox);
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
            ApplyUiFont();
        };
        SettingsRow("\uE8D2","界面字体","部分区域的字体将在重启软件后生效。",fonts);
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
        SettingsRow("\uE9D9","显示高能进度条","全片平均每秒至少有 0.3 条弹幕时，在进度条上方显示热度曲线。",SettingsToggle(prefs.ShowDanmakuHeat,x=>prefs.ShowDanmakuHeat=x));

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
            ? "将在下次重启软件后生效，部分直播、图文、音频仍然会使用 Windows 原生引擎。"
            : "当前安装未包含 libmpv 组件。",engine);
        var quality=new ComboBox { ItemsSource=Resolution.Choices, SelectedItem=prefs.DefaultQuality, MinWidth=144 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(quality,"默认分辨率");
        quality.SelectionChanged+=(_,_)=>{if(quality.SelectedItem is string value){prefs.DefaultQuality=value;prefs.Save();}};
        SettingsRow("\uE7F4","默认分辨率","没有所选分辨率时，自动选择较低的可用分辨率。",quality);
        SettingsRow("\uE767","响度平衡","根据视频的响度数据，减小切换视频时的音量差异。",SettingsToggle(prefs.LoudnessBalance,x=>prefs.LoudnessBalance=x));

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
        SettingsRow("\uE823","记住播放进度","在本机保存最近 200 条进度，仅从观看历史打开时续播。",SettingsToggle(prefs.Resume,x=>{prefs.Resume=x;if(!x)prefs.Positions.Clear();}));
        SettingsRow("\uE714","跳过直播","推荐、精选和关注中只显示非直播作品。",SettingsToggle(prefs.SkipLive,x=>prefs.SkipLive=x));
        SettingsRow("\uED1A","已屏蔽作者","仅在本机的推荐页隐藏这些作者的作品，不影响抖音账号黑名单。",MutedAuthorsButton());
        SettingsRow("\uE81C","同步观看历史","登录后视频观看时长满2秒，将同步抖音账号的云端观看历史。",SettingsToggle(prefs.Record,x=>prefs.Record=x));
        var retention=new ComboBox {ItemsSource=HistoryStore.Options,SelectedItem=prefs.HistoryRetention,MinWidth=144};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(retention,"自动清除本地历史");
        retention.SelectionChanged+=(_,_)=>{
            if(retention.SelectedItem is not string value || value==prefs.HistoryRetention)return;
            prefs.HistoryRetention=value;
            prefs.Save();
            CleanHistory();
        };
        SettingsRow("\uE81C","自动清除本地历史","观看满 1 秒记录到本机，按最后观看时间清除，不影响云端历史。",retention);
        Heading("快捷键");
        var shortcutLink=new Button
        {
            HorizontalAlignment=HorizontalAlignment.Stretch,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Padding=new(16,12,16,12),MinHeight=64,CornerRadius=new(6)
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
        var sourceBox=new ComboBox{ItemsSource=new[]{"CNB 国内镜像","Github Release"},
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
        SettingsRow("\uE896","自动下载更新","应用在前台时将自动下载新版本并安装，安装完成后将在下次重启自动生效新版本。",silent);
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
            new TextBlock{Text="选择要在导航栏中显示的栏目，至少保留一个",FontSize=12,Opacity=.7,TextWrapping=TextWrapping.Wrap}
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
            Header=header,Content=options,MinHeight=66,Padding=new(0),
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(expander,title);
        return expander;
    }
}
