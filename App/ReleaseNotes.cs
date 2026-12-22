using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyDouyin;

public sealed partial class MainWindow
{
    static readonly HttpClient notesClient=new(){Timeout=TimeSpan.FromSeconds(10)};
    Task<string>? currentNotes;

    static async Task<string> FetchNotesAsync(CancellationToken token)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/yyckn/douyin-desktop/releases/tags/{CurrentBuild}");
        request.Headers.UserAgent.ParseAdd($"Douyin-Desktop/{CurrentBuild}");
        using var response=await notesClient.SendAsync(request,token);
        response.EnsureSuccessStatusCode();
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        if(json.RootElement.ValueKind!=JsonValueKind.Object || !json.RootElement.TryGetProperty("body",out var value) ||
            value.ValueKind!=JsonValueKind.String)throw new InvalidDataException();
        var body=value.GetString();
        return !string.IsNullOrWhiteSpace(body) ? body : throw new InvalidDataException();
    }

    Expander ReleaseNotesSettings()
    {
        var header=new StackPanel{Orientation=Orientation.Horizontal,Spacing=15,Children={
            new FontIcon{Glyph="\uE81C",FontSize=19},
            new TextBlock{Text="更新日志",VerticalAlignment=VerticalAlignment.Center}
        }};
        var body=new StackPanel{Spacing=6};
        var progress=new ProgressBar{Visibility=Visibility.Collapsed};
        var status=new TextBlock{FontSize=12,Opacity=.75,TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed};
        var retry=new Button{Content="重试",Visibility=Visibility.Collapsed};
        var link=ActionButton("在 GitHub 中查看",()=>Run(async ()=>
        {
            var uri=new Uri($"https://github.com/yyckn/douyin-desktop/releases/tag/{CurrentBuild}");
            if(!await Windows.System.Launcher.LaunchUriAsync(uri))Toast("无法打开发布页，请检查默认浏览器设置");
        }));
        var panel=new StackPanel{Spacing=6,Children={progress,body,status,
            new StackPanel{Orientation=Orientation.Horizontal,Spacing=8,Children={link,retry}}}};
        var expander=new Expander{Header=header,Content=panel,MinHeight=66,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetName(expander,"更新日志");
        string? shown=null;
        bool loading=false,loaded=false;
        async Task LoadAsync()
        {
            if(loaded || loading)return;
            loading=true;
            retry.Visibility=status.Visibility=Visibility.Collapsed;
            try
            {
                if(shown==null && currentNotes?.IsCompletedSuccessfully!=true)
                {
                    using var stream=typeof(App).Assembly.GetManifestResourceStream($"MyDouyin.Notes.{CurrentBuild}");
                    if(stream!=null)
                    {
                        using var reader=new StreamReader(stream);
                        shown=reader.ReadToEnd();
                        RenderNotes(body,shown);
                    }
                }
                progress.Visibility=Visibility.Visible;
                progress.IsIndeterminate=true;
                if(currentNotes==null || currentNotes.IsFaulted || currentNotes.IsCanceled)
                    currentNotes=FetchNotesAsync(updateLifetime.Token);
                var markdown=await currentNotes;
                if(markdown!=shown)RenderNotes(body,markdown);
                loaded=true;
            }
            catch(OperationCanceledException) when(updateLifetime.IsCancellationRequested) {}
            catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
            {
                status.Text=shown==null ? "暂时无法获取此版本的更新日志。" : "暂时无法从 GitHub 刷新，显示随应用附带的更新日志。";
                retry.Visibility=status.Visibility=Visibility.Visible;
            }
            finally
            {
                progress.IsIndeterminate=false;
                progress.Visibility=Visibility.Collapsed;
                loading=false;
            }
        }
        expander.Expanding+=async (_,_)=>await LoadAsync();
        retry.Click+=async (_,_)=>await LoadAsync();
        return expander;
    }

    static TextBlock NotesText(string text)
    {
        var block=new TextBlock{TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true};
        int start=0;
        foreach(Match m in Regex.Matches(text,@"\[([^\]]+)\]\((https://[^\s)]+)\)"))
        {
            if(!Uri.TryCreate(m.Groups[2].Value,UriKind.Absolute,out var uri))continue;
            block.Inlines.Add(new Run{Text=text[start..m.Index]});
            block.Inlines.Add(new Hyperlink{NavigateUri=uri,Inlines={new Run{Text=m.Groups[1].Value}}});
            start=m.Index+m.Length;
        }
        block.Inlines.Add(new Run{Text=text[start..]});
        return block;
    }

    static void RenderNotes(StackPanel panel,string markdown)
    {
        panel.Children.Clear();
        foreach(var raw in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var line=raw.Trim();
            if(line.Length==0)continue;
            bool quoted=line.StartsWith('>');
            if(quoted)line=line[1..].TrimStart();
            if(line.Length==0)continue;
            var alert=Regex.Match(line,@"^(?:\[!\s*)?(IMPORTANT|TIP|NOTE|WARNING|CAUTION)(?:\])?(?=$|[\s:：])[\s:：]*(.*)$",
                RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
            if(alert.Success && (quoted || line.StartsWith("[!")))
            {
                var label=alert.Groups[1].Value.ToUpperInvariant() switch
                {
                    "IMPORTANT"=>"重要","TIP"=>"提示","WARNING"=>"警告","CAUTION"=>"注意",_=>"说明"
                };
                var title=NotesText(label);
                title.Style=(Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
                title.Margin=new(0,10,0,2);
                panel.Children.Add(title);
                line=alert.Groups[2].Value;
                if(line.Length==0)continue;
            }
            var heading=Regex.Match(line,@"^(#{1,6})\s+(.+?)(?:\s+#+)?$");
            if(heading.Success)
            {
                int level=heading.Groups[1].Length;
                var title=NotesText(heading.Groups[2].Value);
                var style=level switch{1=>"TitleTextBlockStyle",2=>"SubtitleTextBlockStyle",_=>"BodyStrongTextBlockStyle"};
                title.Style=(Style)Application.Current.Resources[style];
                title.Margin=new(0,panel.Children.Count==0 ? 0 : 10,0,2);
                AutomationProperties.SetHeadingLevel(title,(Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel)level);
                panel.Children.Add(title);
                continue;
            }
            var item=Regex.Match(line,@"^(?:[-*+]|(\d{1,9})[.)、])\s+(.+)$");
            if(!item.Success){panel.Children.Add(NotesText(line));continue;}
            var indent=Math.Min(12,raw.Length-raw.TrimStart().Length);
            var row=new Grid{ColumnSpacing=6,Margin=new(indent*8,0,0,0)};
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto,MinWidth=20});
            row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            row.Children.Add(new TextBlock{Text=item.Groups[1].Success ? item.Groups[1].Value+"." : "•",HorizontalAlignment=HorizontalAlignment.Center});
            var content=NotesText(item.Groups[2].Value);
            Grid.SetColumn(content,1);
            row.Children.Add(content);
            panel.Children.Add(row);
        }
    }
}
