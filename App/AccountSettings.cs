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
}
