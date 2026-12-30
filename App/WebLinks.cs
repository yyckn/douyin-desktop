using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Windows.System;
using TextRun = Microsoft.UI.Xaml.Documents.Run;

namespace MyDouyin;

public sealed partial class MainWindow
{
    void AddWebLink(InlineCollection inlines,string label,Uri uri)
    {
        var link=AccentLink(bold:false);
        link.UnderlineStyle=UnderlineStyle.Single;
        link.Inlines.Add(new TextRun {Text=label});
        ToolTipService.SetToolTip(link,uri.AbsoluteUri);
        link.Click+=(_,_)=>Run(()=>OpenBrowser(uri));
        inlines.Add(link);
    }

    async Task OpenBrowser(Uri uri)
    {
        if (uri.Scheme is not ("https" or "http") || uri.UserInfo.Length!=0) return;
        if (!await Launcher.LaunchUriAsync(uri,new LauncherOptions { IgnoreAppUriHandlers=true }))
            Toast("无法打开默认浏览器，请检查系统设置");
    }

    void WriteWebText(InlineCollection inlines,string value)
    {
        inlines.Clear();
        foreach(var part in WebAddresses.Split(value))
            if(part.Address is {} uri) AddWebLink(inlines,part.Text,uri);
            else inlines.Add(new TextRun {Text=part.Text});
    }
}
