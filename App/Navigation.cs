using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

public sealed partial class MainWindow
{
    private ComboBox? startPageBox;
    private bool updatingStartPages;
    private static readonly string[] StartPageKeys = ["Picks", "Feed", "FollowFeed", "FriendFeed", "Drama", "LiveRooms"];
    private bool CanUsePage(string key) => signedIn || !new Route(key,"").NeedsLogin;
    private bool MenuAvailable(string key) => key=="Picks" || (CanUsePage(key) && !prefs.Hidden.Contains(key));

    private Route StartupRoute(bool feedOverride = false)
    {
        var key = prefs.StartPage;
        if (feedOverride) return new("Feed","推荐");
        if (!StartPageKeys.Contains(key) || !menus.TryGetValue(key,out var item) || !MenuAvailable(key))
            return menus.ContainsKey("Feed") && MenuAvailable("Feed") ? new("Feed","推荐") : new("Picks","精选");
        return new(key,(string)item.Content);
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
            foreach(var key in StartPageKeys)
            {
                if(!menus.TryGetValue(key, out var item) || !MenuAvailable(key)) continue;
                var option=new ComboBoxItem { Tag=key, Content=(string)item.Content };
                startPageBox.Items.Add(option);
                if (key==selected) startPageBox.SelectedItem=option;
            }
        }
        finally { updatingStartPages=false; }
    }
}

