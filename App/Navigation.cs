using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

public sealed partial class MainWindow
{
    private ComboBox? startPageBox;
    private bool updatingStartPages;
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

