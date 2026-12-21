using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

// Keep full page names in Content for routing, startup options and the classic pane.
public sealed class CompactNavigationLabel : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,string language) => value switch
    {
        NavigationViewItem { Tag: "Notices" } => "消息",
        NavigationViewItem { Tag: "WatchLater" } => "稍后",
        NavigationViewItem { Tag: "History" } => "历史",
        NavigationViewItem { Tag: "Update" } => "更新",
        NavigationViewItem { Content: string label } => label,
        _ => ""
    };

    public object ConvertBack(object value,Type targetType,object parameter,string language) => throw new NotSupportedException();
}

public sealed partial class MainWindow
{
    private ComboBox? startPageBox;
    private bool updatingStartPages;
    private double CompactNavigationWidth => prefs.StackedNavigation ? 76 : 50;
    private bool trackClassicPane;

    // Only the inline pane represents a lasting choice. Narrow windows use a temporary drawer.
    private bool InlinePaneVisible => !closing && Nav.IsPaneVisible &&
        Nav.DisplayMode==NavigationViewDisplayMode.Expanded;

    private void RestoreInlinePane()
    {
        trackClassicPane=false;
        if(!InlinePaneVisible) return;
        Nav.IsPaneOpen=prefs.StackedNavigation || prefs.ClassicPaneOpen;
        trackClassicPane=!prefs.StackedNavigation;
    }

    private void NavigationPaneChanged()
    {
        UpdateNavigationLabel();
        if(!trackClassicPane || !InlinePaneVisible || prefs.ClassicPaneOpen==Nav.IsPaneOpen) return;
        prefs.ClassicPaneOpen=Nav.IsPaneOpen;
        prefs.Save();
    }

    private void ApplyNavigationStyle()
    {
        var stacked=prefs.StackedNavigation;
        trackClassicPane=false;
        var template=(ControlTemplate)Root.Resources["StackedNavigationItem"];
        // NavigationView tracks the selected indicator in the old template.
        var selected=Nav.SelectedItem;
        Nav.SelectedItem=null;
        var entries=Nav.MenuItems.OfType<NavigationViewItem>().Append(UpdateEntry);
        if(Nav.SettingsItem is NavigationViewItem settings) entries=entries.Append(settings);
        foreach(var item in entries)
        {
            if(stacked) item.Template=template;
            else item.ClearValue(Control.TemplateProperty);
        }
        // WinUI's closed list retains its old width when CompactPaneLength changes.
        // The stacked rail is always inline above the drawer breakpoint.
        Nav.OpenPaneLength=stacked ? CompactNavigationWidth : 190;
        if(Nav.IsPaneVisible) Nav.CompactPaneLength=CompactNavigationWidth;
        Nav.ExpandedModeThresholdWidth=stacked ? Nav.CompactModeThresholdWidth : 1080;
        RestoreInlinePane();
        LayoutHeader();
        if(selected!=null)
        {
            Nav.UpdateLayout();
            Nav.SelectedItem=selected;
        }
    }

    private static readonly string[] StartPageKeys = ["Picks", "Feed", "FollowFeed", "FriendFeed", "Drama", "LiveRooms"];
    private bool CanUsePage(string key) => signedIn || !new Route(key,"").NeedsLogin;
    private bool MenuEnabled(string key) => CanUsePage(key) && !prefs.Hidden.Contains(key);
    // A signed-out user may have kept only account pages. Keep their saved selection intact.
    private bool MenuAvailable(string key) => MenuEnabled(key) || (key=="Feed" && !menus.Keys.Any(MenuEnabled));

    private string[] AvailableStartPages()
    {
        var pages=StartPageKeys.Where(MenuAvailable).ToArray();
        return pages.Length>0 ? pages : menus.Keys.Where(MenuAvailable).ToArray();
    }

    private Route StartupRoute(bool feedOverride = false)
    {
        if (feedOverride) return new("Feed","推荐");
        var pages=AvailableStartPages();
        var key=pages.Contains(prefs.StartPage) ? prefs.StartPage : pages.Contains("Feed") ? "Feed" : pages[0];
        return new(key,(string)menus[key].Content);
    }

    private void RefreshNavigation()
    {
        NavigationViewItemSeparator? divider=null;
        bool hasItems=false;
        foreach (var entry in Nav.MenuItems)
        {
            if (entry is NavigationViewItemSeparator separator)
            {
                separator.Visibility=Visibility.Collapsed;
                divider=separator;
            }
            if (entry is not NavigationViewItem item) continue;
            item.Visibility=Show(MenuAvailable((string)item.Tag));
            if (item.Visibility!=Visibility.Visible) continue;
            if (divider!=null && hasItems) divider.Visibility=Visibility.Visible;
            divider=null;
            hasItems=true;
        }
    }

    private void FillStartPages()
    {
        if (startPageBox==null) return;
        updatingStartPages=true;
        try
        {
            startPageBox.Items.Clear();
            var selected=StartupRoute().Method;
            foreach(var key in AvailableStartPages())
            {
                var option=new ComboBoxItem { Tag=key, Content=(string)menus[key].Content };
                startPageBox.Items.Add(option);
                if (key==selected) startPageBox.SelectedItem=option;
            }
        }
        finally { updatingStartPages=false; }
    }
}

