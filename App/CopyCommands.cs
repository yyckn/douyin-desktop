using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace MyDouyin;

public sealed partial class MainWindow
{
    internal static string CopyError(Exception ex, string kind)
    {
        if (ex is System.ComponentModel.Win32Exception native)
        {
            DiagnosticsLog.Log($"clipboard.{kind} step={DiagnosticsLog.Name(native.Message)} win32={native.NativeErrorCode}");
            if (native.Message == "OpenClipboard") return "剪贴板正被占用，请稍后再试。";
        }
        else DiagnosticsLog.Log($"clipboard.{kind} error={ex.GetType().Name} hr={ex.HResult:X8}");
        return "复制失败，请重试。";
    }

    private async Task<bool> TryCopyText(string text, string kind, Action<string>? onError = null)
    {
        try
        {
            await ClipboardWriter.CopyTextAsync(WinRT.Interop.WindowNative.GetWindowHandle(this), text);
            return true;
        }
        catch (Exception ex)
        {
            var message = CopyError(ex, kind);
            if (onError == null) Toast(message);
            else onError(message);
            return false;
        }
    }

    internal void EnableCopy(RichTextBlock block, Action<string>? search = null)
    {
        block.SelectionFlyout = block.ContextFlyout =
            SelectionMenu(block, () => block.SelectedText, block.SelectAll, search);
    }

    private void EnableCopy(TextBlock block)
    {
        block.SelectionFlyout = block.ContextFlyout =
            SelectionMenu(block, () => block.SelectedText, block.SelectAll);
    }

    private MenuFlyout SelectionMenu(FrameworkElement block, Func<string> selected, Action selectAll, Action<string>? search = null)
    {
        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = "复制", Icon = new SymbolIcon(Symbol.Copy), KeyboardAcceleratorTextOverride = "Ctrl+C" };
        menu.Items.Add(copy);
        // Keep the selection as it was before focus moves into the menu.
        string selection = "";
        menu.Opening += (_, _) =>
        {
            selection = selected();
            copy.IsEnabled = selection.Length > 0;
        };
        copy.Click += async (_, _) => await TryCopyText(selection, "selection");
        block.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != VirtualKey.C || !Down(VirtualKey.Control) || Down(VirtualKey.Menu) || Down(VirtualKey.Shift)) return;
            var value = selected();
            if (value.Length == 0) return;
            e.Handled = true;
            await TryCopyText(value, "selection");
        };
        if (search != null)
        {
            var find = new MenuFlyoutItem { Text = "搜索此文本", Icon = new SymbolIcon(Symbol.Find) };
            menu.Opening += (_, _) => find.Visibility = Show(!string.IsNullOrWhiteSpace(selection));
            find.Click += (_, _) => search(selection.Trim());
            menu.Items.Add(find);
        }
        var all = new MenuFlyoutItem { Text = "全选", KeyboardAcceleratorTextOverride = "Ctrl+A" };
        all.Click += (_, _) => selectAll();
        menu.Items.Add(all);
        return menu;
    }
}
