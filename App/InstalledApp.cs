using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyDouyin;

internal static class InstalledApp
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MyDouyin.WinUI3";
    const string Exe = "MyDouyin.exe";
    const string BaseName = "MyDouyin.WinUI";
    static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    internal static bool HandleLaunch(string[] args)
    {
        bool repair = args is [_, "--repair-taskbar"];
        try
        {
            if (Environment.ProcessPath is not { } current ||
                !File.Exists(Path.Combine(AppContext.BaseDirectory, "Uninstall.exe"))) return repair;

            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            if (key?.GetValue("InstallLocation") is not string directory ||
                !Path.IsPathFullyQualified(directory) ||
                directory.StartsWith(@"\\", StringComparison.Ordinal)) return repair;
            string target = Path.Combine(Path.GetFullPath(directory), Exe);
            if (repair)
            {
                if (Paths.Equals(target, current))
                {
                    var pins = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                    RepairPins(pins, target);
                }
                return true;
            }

            // A cached pin can still invoke the previous installation. Never redirect
            // a development build, a rollback, or a launch after an incomplete update.
            if (Paths.Equals(target, current) || !IsUpdateDirectory(directory) ||
                !Version.TryParse(key.GetValue("DisplayVersion") as string, out var registered) ||
                !CanForward(target, registered, typeof(App).Assembly.GetName().Version!)) return false;

            var start = new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = directory };
            foreach (string argument in args.Skip(1)) start.ArgumentList.Add(argument);
            using var next = Process.Start(start);
            return next != null;
        }
        catch (Exception ex) { App.Report(ex); }
        return repair;
    }

    static bool IsUpdateDirectory(string directory)
    {
        var programs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        var name = Path.GetFileName(directory);
        return Paths.Equals(Path.GetDirectoryName(directory), programs) &&
            (Paths.Equals(name, BaseName) || name.StartsWith(BaseName + "-", StringComparison.OrdinalIgnoreCase) &&
             Version.TryParse(name[(BaseName.Length + 1)..], out _));
    }

    internal static bool CanForward(string target, Version registered, Version running)
    {
        if (registered <= running) return false;
        string folder = Path.GetDirectoryName(target)!;
        if (!File.Exists(target) || !File.Exists(Path.Combine(folder, "Uninstall.exe")) ||
            !File.Exists(Path.Combine(folder, "core.exe")) || !File.Exists(Path.Combine(folder, "MyDouyin.dll"))) return false;
        var info = FileVersionInfo.GetVersionInfo(target);
        return info.ProductName == "抖音 Desktop" && info.OriginalFilename == "MyDouyin.dll" &&
            Version.TryParse(info.FileVersion, out var actual) && actual == registered &&
            System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(folder, "MyDouyin.dll")).Version == registered;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern void SHChangeNotify(uint type, uint flags, string path, nint other);

    internal static void RepairPins(string pins, string target)
    {
        if (!Directory.Exists(pins)) return;
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        foreach (var file in Directory.EnumerateFiles(pins, "*.lnk"))
        {
            try
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) continue;
                dynamic link = shell.CreateShortcut(file);
                string old = link.TargetPath;
                if (!Paths.Equals(Path.GetFileName(old), Exe) || Paths.Equals(old, target) ||
                    !Path.IsPathFullyQualified(old) || old.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                string oldDir = Path.GetDirectoryName(old)!;
                bool standard = IsUpdateDirectory(oldDir);
                if (!standard && !File.Exists(Path.Combine(oldDir, "Uninstall.exe"))) continue;
                if (File.Exists(old))
                {
                    var info = FileVersionInfo.GetVersionInfo(old);
                    if (info.ProductName != "抖音 Desktop" || info.OriginalFilename != "MyDouyin.dll") continue;
                }
                else if (!standard) continue;

                // Edit the existing link so the pin order, arguments and custom icons survive.
                string icon = link.IconLocation;
                string working = link.WorkingDirectory;
                link.TargetPath = target;
                if (Paths.Equals(Path.TrimEndingDirectorySeparator(working), oldDir))
                    link.WorkingDirectory = Path.GetDirectoryName(target);
                int comma = icon.LastIndexOf(',');
                if (comma >= 0 && Paths.Equals(icon[..comma].Trim('"'), old))
                    link.IconLocation = target + icon[comma..];
                link.Save();
                SHChangeNotify(0x2000, 0x0005, file, 0); // SHCNE_UPDATEITEM, SHCNF_PATHW
            }
            catch (Exception ex) { App.Report(ex); }
        }
    }
}
