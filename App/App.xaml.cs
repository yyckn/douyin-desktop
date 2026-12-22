using Microsoft.UI.Xaml;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace MyDouyin;

public partial class App : Application
{
    internal static MainWindow Main { get; private set; } = null!;
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyDouyin.WinUI");
    private EventWaitHandle? activation;
    private RegisteredWaitHandle? activationWait;
    private MemoryMappedFile? owner;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);
    public App()
    {
        InitializeComponent();
        Directory.CreateDirectory(Folder);
        UnhandledException += (_, e) => Report(e.Exception);
    }

    internal static void Report(Exception error)
    {
        try { File.WriteAllText(Path.Combine(Folder, "last-error.txt"), $"{DateTime.Now:u} {error.GetType().Name} {error.HResult:X8}\n{error.StackTrace}"); }
        catch (IOException) { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var launchArgs=Environment.GetCommandLineArgs();
        // Run before single-instance activation: the old window may still be playing a video.
        if (InstalledApp.HandleLaunch(launchArgs))
        {
            Exit();
            return;
        }
        if(launchArgs.Length==3 && launchArgs[1]=="--restart-after" && int.TryParse(launchArgs[2],out int previous))
        {
            try
            {
                using var old=System.Diagnostics.Process.GetProcessById(previous);
                if(old.ProcessName=="MyDouyin") old.WaitForExit(15000);
            }
            catch(ArgumentException) {}
        }
        MainWindow.QueueDownloadAction();
        using var identity = WindowsIdentity.GetCurrent();
        var path = Path.GetFullPath(Folder).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        var name = $@"Local\MyDouyin.WinUI.Instance.{identity.User!.Value}.{key}";
        // AutoReset keeps an early second launch pending until the first window is ready.
        activation = new EventWaitHandle(false, EventResetMode.AutoReset, name, out var primary);
        if (!primary)
        {
            // Pass foreground permission only to the active instance for this data folder.
            try
            {
                using var map = MemoryMappedFile.OpenExisting(name + ".Owner", MemoryMappedFileRights.Read);
                using var reader = map.CreateViewAccessor(0, sizeof(int), MemoryMappedFileAccess.Read);
                int pid = reader.ReadInt32(0);
                if (pid > 0) AllowSetForegroundWindow((uint)pid);
            }
            catch (FileNotFoundException) { } // The first launch is still initializing.
            activation.Set();
            activation.Dispose();
            Exit();
            return;
        }
        owner = MemoryMappedFile.CreateNew(name + ".Owner", sizeof(int));
        using (var writer = owner.CreateViewAccessor()) writer.Write(0, Environment.ProcessId);
        MainWindow.SetFontResource(Preferences.Read().UiFont);
        Main = new MainWindow();
        Main.RegisterDownloads();
        var dispatcher = Main.DispatcherQueue;
        activationWait = ThreadPool.RegisterWaitForSingleObject(activation,
            (_, _) => dispatcher.TryEnqueue(() => { if (!Main.DrainDownloadActions()) BringToFront(); }), null, Timeout.Infinite, false);
        Main.Closed += (_, _) =>
        {
            activationWait.Unregister(null);
            activationWait = null;
            owner.Dispose();
            activation.Dispose();
        };
        Main.Activate();
    }

    private void BringToFront()
    {
        if (activationWait is null) return;
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(Main);
        const int SW_RESTORE = 9;
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        Main.AppWindow.Show(true);
        SetForegroundWindow(hwnd);
    }
}
