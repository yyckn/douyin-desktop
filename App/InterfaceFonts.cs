using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;

namespace MyDouyin;

public sealed partial class MainWindow
{
    static FontFamily? systemFont;
    internal static void SetFontResource(string name)
    {
        var resources=Application.Current.Resources;
        systemFont??=resources["ContentControlThemeFontFamily"] as FontFamily ?? new FontFamily("Segoe UI");
        resources["ContentControlThemeFontFamily"]=string.IsNullOrWhiteSpace(name)
            ? systemFont : new FontFamily(name+", "+systemFont.Source);
    }

    void ApplyUiFont()
    {
        SetFontResource(prefs.UiFont);
        var font=(FontFamily)Application.Current.Resources["ContentControlThemeFontFamily"];
        Nav.FontFamily=font;
        SearchBox.FontFamily=font;
        AccountButton.FontFamily=font;
        Tiles.FontFamily=font;
        SettingsScroll.FontFamily=font;
        SettingsTitle.FontFamily=SettingsParentTitle.FontFamily=ShortcutTitle.FontFamily=SettingsSelector.FontFamily=font;
    }

    internal static IEnumerable<string> InstalledFonts()
    {
        var names=new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
        foreach(var hive in new[]{Registry.CurrentUser,Registry.LocalMachine})
        {
            using var fonts=hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
            if(fonts==null)continue;
            foreach(var value in fonts.GetValueNames())
            {
                var label=value.Split(" (")[0];
                foreach(var family in label.Split(" & ",StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
                    if(!family.StartsWith('@'))names.Add(family);
            }
        }
        return names;
    }
}
