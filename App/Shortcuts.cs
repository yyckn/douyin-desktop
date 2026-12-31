using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MyDouyin;

public sealed partial class MainWindow
{
    sealed record ShortcutEntry(string Id, string Label, string Default);
    static readonly ShortcutEntry[] ShortcutBindings = [
        new("toggle","播放或暂停（连按点赞）","Space"),
        new("prev","上一条","Up"), new("next","下一条","Down"),
        new("back","快退 / 上一张图片","Left"), new("forward","快进 / 下一张图片（长按倍速）","Right"),
        new("slower","减慢视频速度","A"), new("faster","增加视频速度","D"),
        new("normalRate","在当前速度和正常速度之间切换","S"),
        new("like","点赞","Z"), new("comments","评论","X"), new("save","收藏","C"),
        new("author","查看作者","F"), new("follow","关注","G"), new("later","稍后再看","L"),
        new("auto","自动连播","K"), new("danmaku","弹幕","B"),
        new("compact","小窗模式","U"), new("clean","窗口全屏","Y"),
        new("fullscreen","全屏","H"), new("exit","退出或返回","Escape"),
        new("recommend","推荐给朋友","P"), new("ignore","不感兴趣","Alt+R"),
        new("download","下载","V"), new("category","本地分类","E"), new("delete","移入回收站","Delete"),
        new("refresh","刷新列表","F5")
    ];
    // The composer has its own key scope, independent of playback shortcuts.
    const string SendMessageId = "sendMessage";
    static readonly string[] MessageKeys = ["Enter", "Ctrl+Enter", "Shift+Enter"];
    string MessageSendKey => prefs.Shortcuts.TryGetValue(SendMessageId, out var key) && MessageKeys.Contains(key)
        ? key : MessagesView.DefaultSendKey;

    internal static string Chord(VirtualKey key) =>
        (Down(VirtualKey.Control) ? "Ctrl+" : "") + (Down(VirtualKey.Menu) ? "Alt+" : "") +
        (Down(VirtualKey.Shift) ? "Shift+" : "") + key;

    static string DisplayKey(string key) => key.Length==0 ? "已关闭" :
        key.Replace("Number","").Replace("Space","空格").Replace("Escape","Esc")
           .Replace("Up","↑").Replace("Down","↓").Replace("Left","←").Replace("Right","→");
    static ShortcutEntry? Conflict(Dictionary<string,string> map, string id, string key) =>
        ShortcutBindings.FirstOrDefault(b=>b.Id!=id && map.GetValueOrDefault(b.Id,b.Default)==key);
    // Build labels from the same bindings used by OnKey, including disabled actions.
    internal sealed class PlaybackHints
    {
        readonly Dictionary<string,string> labels = [];
        internal string Key(string action) => labels.GetValueOrDefault(action, "");
        internal string Text(string label, string action) =>
            Key(action) is { Length: > 0 } key ? $"{label}（{key}）" : label;

        internal PlaybackHints(Dictionary<string,string> bindings)
        {
            foreach (var b in ShortcutBindings)
                if (bindings.GetValueOrDefault(b.Id,b.Default) is { Length: > 0 } key)
                    labels[b.Id] = DisplayKey(key);
            var rate = new List<string>();
            foreach (var (id, title) in new[] { ("slower","减慢"), ("faster","加快"), ("normalRate","切换") })
                if (Key(id) is { Length: > 0 } key) rate.Add($"{title} {key}");
            labels["rate"] = string.Join(" / ",rate);
        }
    }

    PlaybackHints hints = new([]);
    void RefreshShortcutHints()
    {
        // An existing custom U/Y/H binding takes precedence over a new default.
        foreach (var b in ShortcutBindings)
            if (b.Id is "compact" or "clean" or "fullscreen" &&
                !prefs.Shortcuts.ContainsKey(b.Id) && Conflict(prefs.Shortcuts,b.Id,b.Default)!=null)
                prefs.Shortcuts[b.Id]="";

        hints = new(prefs.Shortcuts);
        player?.SetShortcutHints(hints);
        void Tip(FrameworkElement button,string title,string action) =>
            ToolTipService.SetToolTip(button,hints.Text(title,action));
        Tip(Prev,"上一条","prev");
        Tip(Next,"下一条","next");
        Tip(AvatarButton,"查看作者","author");
        Tip(AuthorButton,"查看作者","author");
        Tip(FollowPlus,"关注作者","follow");
        Tip(Follow,"关注作者","follow");
        Tip(ActivePage.SideFollow,"关注作者","follow");
        Tip(Like,"点赞","like");
        Tip(Save,"收藏","save");
        Tip(DownloadButton,"下载","download");
        ToolTipService.SetToolTip(Send,"发送（Enter）");
    }

    bool editingKeys;
    void Shortcuts()
    {
        var draft = new Dictionary<string,string>(prefs.Shortcuts);
        var rows = new StackPanel{Spacing=4};
        var switches=new Dictionary<string,ToggleSwitch>();
        bool syncing=false;
        string KeyOf(ShortcutEntry b) => draft.GetValueOrDefault(b.Id,b.Default) is {Length:>0} key
            ? key : prefs.DisabledKeys.GetValueOrDefault(b.Id,b.Default);
        var note = new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=13};
        var reset = new Button{Content="恢复默认"};
        editingKeys=false;
        SettingsList.Children.Add(note);
        SettingsList.Children.Add(rows);
        var sendKey = new ComboBox { ItemsSource=MessageKeys, SelectedItem=MessageSendKey, MinWidth=150 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sendKey,"发送私信");
        var lineBreak = new TextBlock();
        string LineBreakHint() => MessageSendKey == "Enter" ? "Ctrl+Enter 或 Shift+Enter 换行" : "Enter 换行";
        SettingsRow("\uE724","发送私信",LineBreakHint(),sendKey,lineBreak);
        SettingsList.Children.Add(reset);
        void SaveKeys(){prefs.Shortcuts=new(draft);RefreshShortcutHints();prefs.Save();}
        var buttons=new Dictionary<string,Button>();
        string? capture=null;
        void SelectKey(string? id)
        {
            capture=id;
            editingKeys=id!=null;
            note.Text=id==null ? "点击按键后，按下新的键或组合键。" : "请按下新快捷键，可搭配 Ctrl、Alt 或 Shift。";
            foreach(var b in ShortcutBindings)
                buttons[b.Id].Content=id==b.Id ? "请按键…" : DisplayKey(KeyOf(b));
        }
        void AddSpeedStep()
        {
            const string stepLabel="按下“增加或减慢视频倍速”快捷键的操作";
            var step=new ComboBox { MinWidth=232 };
            step.Items.Add(new ComboBoxItem { Content="在倍速菜单内的选项之间切换", Tag=0d });
            step.Items.Add(new ComboBoxItem { Content="增加或减小0.1倍速度", Tag=0.1 });
            step.Items.Add(new ComboBoxItem { Content="增加或减小0.05倍速度", Tag=0.05 });
            step.Items.Add(new ComboBoxItem { Content="增加或减小0.01倍速度", Tag=0.01 });
            step.SelectedItem=step.Items.OfType<ComboBoxItem>().FirstOrDefault(item=>item.Tag is double value && value==prefs.SpeedShortcutStep) ?? step.Items[0];
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(step,stepLabel);
            step.DropDownOpened+=(_,_)=>SelectKey(null);
            step.SelectionChanged+=(_,_)=>{
                if(step.SelectedItem is not ComboBoxItem { Tag:double value }) return;
                prefs.SpeedShortcutStep=value;
                if(player!=null) player.SpeedShortcutStep=value;
                prefs.Save();
            };
            SettingsRow("\uE8AB",stepLabel,"",step,parent:rows);
        }

        foreach (var b in ShortcutBindings)
        {
            var row=new Grid{ColumnSpacing=12,Padding=new(16,12,16,12),MinHeight=64};
            row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            row.Children.Add(new TextBlock{Text=b.Label,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap});
            var button=buttons[b.Id]=new Button{MinWidth=112,HorizontalAlignment=HorizontalAlignment.Stretch};
            var toggle=switches[b.Id]=new ToggleSwitch{MinWidth=0,OnContent="开",OffContent="关",
                IsOn=draft.GetValueOrDefault(b.Id,b.Default)!="",VerticalAlignment=VerticalAlignment.Center};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle,b.Label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,"修改"+b.Label+"快捷键");
            Grid.SetColumn(button,1);
            Grid.SetColumn(toggle,2);
            row.Children.Add(button);
            row.Children.Add(toggle);
            rows.Children.Add(new Border{Child=row,CornerRadius=new(6),BorderThickness=new(1),
                BorderBrush=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Background=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]});
            if (b.Id=="faster") AddSpeedStep();
            button.Click+=(_,_)=>SelectKey(capture==b.Id ? null : b.Id);
            toggle.Toggled+=(_,_)=>{
                if(syncing)return;
                SelectKey(null);
                var key=KeyOf(b);
                if(toggle.IsOn && Conflict(draft,b.Id,key) is {} other)
                {
                    syncing=true;
                    toggle.IsOn=false;
                    syncing=false;
                    note.Text=$"{DisplayKey(key)} 已用于「{other.Label}」，请先更换按键。";
                    Toast(note.Text);
                    return;
                }
                if(toggle.IsOn) prefs.DisabledKeys.Remove(b.Id);
                else prefs.DisabledKeys[b.Id]=key;
                draft[b.Id]=toggle.IsOn?key:"";
                SaveKeys();
            };
        }
        void UpdateSendKey()
        {
            lineBreak.Text=LineBreakHint();
            if(inbox!=null) inbox.SendKey=MessageSendKey;
        }
        sendKey.DropDownOpened+=(_,_)=>SelectKey(null);
        sendKey.SelectionChanged+=(_,_)=>{
            if(syncing || sendKey.SelectedItem is not string key) return;
            draft[SendMessageId]=key;
            SaveKeys();
            UpdateSendKey();
        };
        reset.Click+=(_,_)=>{
            draft.Clear();
            prefs.DisabledKeys.Clear();
            syncing=true;
            foreach(var toggle in switches.Values) toggle.IsOn=true;
            sendKey.SelectedItem=MessagesView.DefaultSendKey;
            syncing=false;
            SaveKeys();
            UpdateSendKey();
            SelectKey(null);
        };
        SelectKey(null);
        rows.PreviewKeyDown+=(_,e)=>
        {
            if(capture is not string id) return;
            e.Handled=true;
            if(e.KeyStatus.WasKeyDown || e.Key is VirtualKey.None or VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu
                or VirtualKey.LeftWindows or VirtualKey.RightWindows) return;
            var key=Chord(e.Key);
            if(key is "Alt+F4" or "Tab" or "Shift+Tab") {note.Text="此组合用于窗口操作，请换一个按键。";return;}
            if(Conflict(draft,id,key) is {} other)
            {
                note.Text=$"{DisplayKey(key)} 已用于「{other.Label}」，请换一个按键或先关闭原快捷键。";
                return;
            }
            if(switches[id].IsOn) draft[id]=key;
            else prefs.DisabledKeys[id]=key;
            SaveKeys();
            SelectKey(null);
        };
    }

    VirtualKey heldKey;
    void OnKey(object sender,KeyRoutedEventArgs args)
    {
        if (authActive && args.Key==VirtualKey.Escape && !args.Handled) { EndLogin(); args.Handled=true; return; }
        if (args.Handled && args.OriginalSource is Slider) return;
        if (authActive || editingKeys || videoInfoOpen || blockPromptOpen || args.OriginalSource is TextBox or RichEditBox or PasswordBox ||
            FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox or RichEditBox or PasswordBox) return;
        var chord=Chord(args.Key);
        var action=ShortcutBindings.FirstOrDefault(b=>prefs.Shortcuts.GetValueOrDefault(b.Id,b.Default)==chord)?.Id;
        if(action=="refresh")
        {
            if(current!=null && page.Method!="Feed") return;
            args.Handled=true;
            if(!args.KeyStatus.WasKeyDown) Navigate(page,false,refresh:true);
            return;
        }
        if(current==null || player==null || action==null) return;
        if(action is "delete" or "category" && !current.Local) return;
        args.Handled=true;
        if(args.KeyStatus.WasKeyDown && action!="back") return;
        if(action=="author" && current.Live==null && discussion!=null && SideTabs.SelectedIndex==1)
        {
            EndThread(true);
            return;
        }
        if(action=="forward") heldKey=args.Key;
        player.Shortcut(action);
    }
    void OnKeyUp(object sender,KeyRoutedEventArgs args)
    {
        if(heldKey==VirtualKey.None || args.Key!=heldKey) return;
        heldKey=VirtualKey.None;
        player?.ReleaseBoost();
    }
}

public sealed partial class PlayerView
{
    private MainWindow.PlaybackHints hints = new([]);
    internal void SetShortcutHints(MainWindow.PlaybackHints bindings)
    {
        hints = bindings;
        ToolTipService.SetToolTip(PlayButton,hints.Text("播放或暂停","toggle"));
        ToolTipService.SetToolTip(TransportPrev,hints.Text("上一条","prev"));
        ToolTipService.SetToolTip(TransportNext,hints.Text("下一条","next"));
        foreach (var button in PhotoBar.Children.OfType<Button>())
        {
            if (button.Tag is "previousPhoto") ToolTipService.SetToolTip(button,hints.Text("上一张","back"));
            if (button.Tag is "nextPhoto") ToolTipService.SetToolTip(button,hints.Text("下一张","forward"));
        }
        ToolTipService.SetToolTip(Mini,hints.Text(miniMode ? "退出小窗" : "切换小窗","compact"));
        UpdateButtons();
    }

    internal void Shortcut(string action)
    {
        if(action=="toggle")
        {
            if(spaceAt!=0) { spaceAt=0; Like(); }
            else spaceAt=Now+240;
            return;
        }
        if(action=="forward" && !Album && !paused && !LiveNow)
        {
            boostAt=Now+275;
            return;
        }
        if(action=="clean") action=clean ? "restore" : "clean";
        Handle(action);
    }

    internal void ReleaseBoost(bool cancel=false)
    {
        if(boostAt==0) return;
        boostAt=0;
        if(fast) {fast=false; Feedback.Visibility=Visibility.Collapsed; ApplyRate();}
        else if(!cancel) Handle("forward");
    }
}
