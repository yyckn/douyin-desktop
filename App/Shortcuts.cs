using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MyDouyin;

public sealed partial class MainWindow
{
    sealed record ShortcutEntry(string Id, string Label, string Default);
    static readonly ShortcutEntry[] ShortcutBindings = [
        new("toggle","播放或暂停","Space"), new("double","双击点赞","Space"),
        new("prev","上一条","Up"), new("next","下一条","Down"),
        new("back","快退 / 上一张","Left"), new("forward","快进 / 下一张","Right"),
        new("boost","长按 2 倍速","Right"),
        new("slower","减慢视频速度","A"), new("faster","增加视频速度","D"),
        new("normalRate","在当前速度和正常速度之间切换","S"),
        new("like","点赞","Z"), new("comments","评论","X"), new("save","收藏","C"),
        new("author","查看作者","F"), new("follow","关注","G"), new("later","稍后再看","L"),
        new("auto","自动连播","K"), new("danmaku","弹幕","B"), new("clean","窗口全屏","J"),
        new("fullscreen","全屏","F11"), new("exit","退出或返回","Escape"),
        new("recommend","推荐给朋友","P"), new("ignore","不感兴趣","Alt+R"),
        new("download","下载","V"), new("category","本地分类","E"), new("delete","移入回收站","Delete"),
        ..Enumerable.Range(1,9).Select(i=>new ShortcutEntry(i.ToString(), $"本地分类 {i}", $"Number{i}")),
        new("refresh","刷新列表","F5")
    ];
    static string Chord(VirtualKey key) =>
        (Down(VirtualKey.Control) ? "Ctrl+" : "") + (Down(VirtualKey.Menu) ? "Alt+" : "") +
        (Down(VirtualKey.Shift) ? "Shift+" : "") + key;

    static string DisplayKey(string key) => key.Length==0 ? "已关闭" :
        key.Replace("Number","").Replace("Space","空格").Replace("Escape","Esc")
           .Replace("Up","↑").Replace("Down","↓").Replace("Left","←").Replace("Right","→");
    static string ActionId(string id) => id.EndsWith("Alt",StringComparison.Ordinal) ? id[..^3] : id;
    static bool Compatible(string a,string b) => (ActionId(a),ActionId(b)) is
        ("toggle","double") or ("double","toggle") or ("forward","boost") or ("boost","forward");
    static ShortcutEntry? Conflict(Dictionary<string,string> map, string id, string key) =>
        ShortcutBindings.FirstOrDefault(b=>b.Id!=id && map.GetValueOrDefault(b.Id,b.Default)==key && !Compatible(b.Id,id));
    string ActionFor(string chord, bool gesture=false)
    {
        foreach(var b in ShortcutBindings)
            if (prefs.Shortcuts.GetValueOrDefault(b.Id,b.Default)==chord &&
                (b.Id is "boost" or "boostAlt" or "double")==gesture) return ActionId(b.Id);
        return "";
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
        var path=new StackPanel{Orientation=Orientation.Horizontal,Spacing=4,Margin=new(-9,0,0,0)};
        Button Crumb(string text,bool currentPage) => new()
        {
            Style=(Style)Application.Current.Resources["SubtleButtonStyle"],
            Content=text,FontSize=28,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,
            Padding=new(8,4,8,4),VerticalAlignment=VerticalAlignment.Center,
            VerticalContentAlignment=VerticalAlignment.Center,
            IsHitTestVisible=!currentPage,IsTabStop=!currentPage,AllowFocusOnInteraction=!currentPage
        };
        var parent=Crumb("设置",false);
        parent.Foreground=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        parent.Click+=(_,_)=>GoBack();
        path.Children.Add(parent);
        path.Children.Add(new FontIcon{Glyph="\uE76C",FontFamily=new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize=14,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center,
            Foreground=parent.Foreground,IsHitTestVisible=false});
        path.Children.Add(Crumb("快捷键",true));
        SettingsList.Children.Add(path);
        SettingsList.Children.Add(note);
        SettingsList.Children.Add(rows);
        SettingsList.Children.Add(reset);
        SettingsScroll.ChangeView(null,0,null);
        void SaveKeys(){prefs.Shortcuts=new(draft);prefs.Save();}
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
        reset.Click+=(_,_)=>{
            draft.Clear();
            prefs.DisabledKeys.Clear();
            syncing=true;
            foreach(var toggle in switches.Values) toggle.IsOn=true;
            syncing=false;
            SaveKeys();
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
        if (authActive || editingKeys || args.OriginalSource is TextBox or RichEditBox or PasswordBox ||
            FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox or RichEditBox or PasswordBox) return;
        var chord=Chord(args.Key);
        var action=ActionFor(chord);
        if(current==null)
        {
            if(action=="refresh" && !args.KeyStatus.WasKeyDown) {Navigate(page,false,refresh:true);args.Handled=true;}
            return;
        }
        if(player==null || action=="refresh") return;
        var gesture=ActionFor(chord,true);
        if(action=="" && gesture=="") return;
        if(action is "delete" or "category" or {Length:1} && !current.Local) return;
        args.Handled=true;
        if(args.KeyStatus.WasKeyDown && action!="back") return;
        if(gesture=="boost") heldKey=args.Key;
        if(action.Length==1) LocalAction(action);
        else player.Shortcut(action,gesture);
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
    bool seekOnRelease, toggleOnTimeout;

    internal void Shortcut(string action,string gesture="")
    {
        if(gesture=="double")
        {
            if(spaceAt!=0) { spaceAt=0; Like(); }
            else { toggleOnTimeout=action=="toggle"; spaceAt=Now+240; }
            return;
        }
        if(gesture=="boost" && !Album && !paused && !LiveNow)
        {
            seekOnRelease=action=="forward";
            boostAt=Now+275;
            return;
        }
        if(action=="clean") action=clean ? "restore" : "clean";
        if(action!="") Handle(action);
    }

    internal void ReleaseBoost(bool cancel=false)
    {
        if(boostAt==0) return;
        boostAt=0;
        if(fast) {fast=false; Feedback.Visibility=Visibility.Collapsed; ApplyRate();}
        else if(!cancel && seekOnRelease) Handle("forward");
    }
}
