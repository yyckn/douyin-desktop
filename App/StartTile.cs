using Microsoft.Win32;

namespace MyDouyin;

public sealed partial class MainWindow
{
    const string TileManifest="MyDouyin.VisualElementsManifest.xml";

    static bool ApplyStartTile(bool enabled)
    {
        var file=Path.Combine(AppContext.BaseDirectory,TileManifest);
        try
        {
            if(enabled==File.Exists(file)) return true;
            if(enabled)
            {
                using var resource=typeof(App).Assembly.GetManifestResourceStream(TileManifest)!;
                using var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                resource.CopyTo(output);
            }
            else File.Delete(file);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            App.Report(ex);
            return false;
        }

        // Windows re-reads VisualElementsManifest.xml when the Start shortcut changes.
        // Only refresh the installed copy, never a separate development build.
        try
        {
            const string key=@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\MyDouyin.WinUI3";
            if(Registry.GetValue(key,"InstallLocation",null) is string directory &&
               string.Equals(Path.Combine(directory,"MyDouyin.exe"),Environment.ProcessPath,StringComparison.OrdinalIgnoreCase))
            {
                var link=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),"抖音 Desktop.lnk");
                if(File.Exists(link)) File.SetLastWriteTimeUtc(link,DateTime.UtcNow);
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            App.Report(ex);
        }
        return true;
    }
}
