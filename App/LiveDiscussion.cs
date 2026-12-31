using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Documents;
using TextRun = Microsoft.UI.Xaml.Documents.Run;

namespace MyDouyin;

public sealed partial class MainWindow
{
    LiveAudience? audience;
    long audienceListAt;
    bool followLive = true;
    double hiddenChatOffset;

    void ClearLiveMessages()
    {
        StopRoster();
        liveIds.Clear();
        ActivePage.LiveLines.Children.Clear();
        ActivePage.AudienceList.Items.Clear();
        ActivePage.AudienceSummary.Text = "";
        LiveStatusText("");
        followLive = true;
        hiddenChatOffset = 0;
    }

    void LiveStatusText(string text)
    {
        var status = ActivePage.LiveStatus;
        if (status.Text == text) return;
        status.Text = text;
        status.Visibility = Show(text.Length > 0);
    }

    static void AddLiveSender(InlineCollection inlines,string user)
    {
        if (user.Length==0) return;
        inlines.Add(new TextRun { Text=user, FontWeight=Microsoft.UI.Text.FontWeights.Normal,
            Foreground=(Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"] });
        inlines.Add(new TextRun { Text="：" });
    }

    void AppendLiveBatch(LiveMessage[] messages)
    {
        if (current?.Live is not { } room) return;
        var chat = ActivePage.LiveChat;
        var lines = ActivePage.LiveLines;
        if (discussion!=null && chat.Visibility==Visibility.Visible)
            followLive = chat.ScrollableHeight-chat.VerticalOffset <= 20;
        int added = 0;
        bool audienceChanged=false;
        foreach (var msg in messages)
        {
            if (msg.Audience is { } latest)
            {
                // Counts can arrive more frequently than the public roster.
                if (latest.Viewers is { Length:>0 }) audienceListAt=Environment.TickCount64;
                else if (audience!=null && Environment.TickCount64-audienceListAt<15000)
                    latest=latest with { Viewers=audience.Viewers };
                audience=latest;
                audienceChanged=true;
                continue;
            }
            if (msg.Text.Length==0 || msg.ID!=0 && !liveIds.Add(msg.ID)) continue;
            if (liveIds.Count>3000) liveIds.Clear();
            if (player?.DanmakuEnabled==true) player.ShowDanmaku(msg.Text);
            if (discussion==null) continue;
            var text=msg.Text+(msg.GiftCount>1 ? $" × {msg.GiftCount}" : "");
            if (text.Contains('[') && text.Contains(']'))
            {
                var rich=new RichTextBlock { TextWrapping=TextWrapping.Wrap, IsTextSelectionEnabled=true };
                var paragraph=new Paragraph();
                EnableCopy(rich);
                rich.Blocks.Add(paragraph);
                AddLiveSender(paragraph.Inlines,msg.User);
                FormatMessage(paragraph,text,19);
                lines.Children.Add(rich);
            }
            else
            {
                var block=new TextBlock { TextWrapping=TextWrapping.Wrap, IsTextSelectionEnabled=true };
                EnableCopy(block);
                AddLiveSender(block.Inlines,msg.User);
                foreach(var part in WebAddresses.Split(text))
                    if(part.Address is {} uri) AddWebLink(block.Inlines,part.Text,uri);
                    else block.Inlines.Add(new TextRun { Text=part.Text });
                lines.Children.Add(block);
            }
            added++;
        }
        if (discussion==null) return;
        if (audienceChanged && SideTabs.SelectedIndex==1) RenderAudience(room);
        LiveStatusText(lines.Children.Count==0 ? "等待直播间新消息…" : "");
        if (added==0) return;
        double removed=0;
        while (lines.Children.Count>200)
        {
            removed+=((FrameworkElement)lines.Children[0]).ActualHeight+lines.Spacing;
            lines.Children.RemoveAt(0);
        }
        if (chat.Visibility!=Visibility.Visible)
        {
            hiddenChatOffset=Math.Max(0,hiddenChatOffset-removed);
            return;
        }
        if (!followLive && removed==0) return;
        // Only lay out the updated message strip. Do not animate or rebuild the sidebar.
        double offset=chat.VerticalOffset;
        chat.UpdateLayout();
        chat.ChangeView(null,followLive ? chat.ScrollableHeight : Math.Max(0,offset-removed),null,true);
    }

    void RenderAudience(Live room)
    {
        var viewers = publicRoster.Length>0 ? publicRoster : audience?.Viewers ?? [];
        var total = audience is { Total:>0 } data ? data.Total.ToString("N0") : room.Viewers;
        string count = total.Length>0 ? $"{total} 人在线" : "在线观众";
        ActivePage.AudienceSummary.Text = viewers.Length>0 ? count :
            rosterLifetime!=null ? $"{count} · 正在加载观众…" : $"{count} · 暂未获取到公开名单";
        var list = ActivePage.AudienceList;
        while (list.Items.Count>viewers.Length) list.Items.RemoveAt(list.Items.Count-1);
        for (int i=0;i<viewers.Length;i++)
        {
            var viewer = viewers[i];
            if (i<list.Items.Count && list.Items[i] is Grid { Tag:LiveViewer previous } && previous==viewer) continue;
            var row = new Grid { ColumnSpacing=8, Tag=viewer };
            row.ColumnDefinitions.Add(new(){Width=new GridLength(24)});
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            var rank = new TextBlock { Text=viewer.Rank ?? "–", VerticalAlignment=VerticalAlignment.Center,
                HorizontalAlignment=HorizontalAlignment.Center };
            if (viewer.Rank is "1" or "2" or "3")
                rank.Foreground=new SolidColorBrush(viewer.Rank switch { "1"=>Microsoft.UI.Colors.Tomato,
                    "2"=>Microsoft.UI.Colors.DarkOrange, _=>Microsoft.UI.Colors.Goldenrod });
            else rank.Opacity=.65;
            row.Children.Add(rank);
            var picture=new PersonPicture { Width=34, Height=34,
                ProfilePicture=Card.Image(viewer.Avatar,80) };
            Grid.SetColumn(picture,1);
            row.Children.Add(picture);
            var label = new Grid { HorizontalAlignment=HorizontalAlignment.Left, ColumnSpacing=6 };
            label.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            label.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            var nickname=viewer.Name;
            if(!string.IsNullOrEmpty(nickname) && !nickname.Contains('*') && !nickname.Contains('＊'))
                nickname=System.Globalization.StringInfo.GetNextTextElement(nickname)+"***";
            picture.DisplayName=nickname;
            label.Children.Add(new TextBlock { Text=nickname, VerticalAlignment=VerticalAlignment.Center,
                TextTrimming=TextTrimming.CharacterEllipsis });
            if (!string.IsNullOrEmpty(viewer.Badge) && Card.Image(viewer.Badge,80) is { } badge)
            {
                var icon=new Image { Source=badge,Height=16,Width=34,Stretch=Stretch.Uniform };
                Grid.SetColumn(icon,1);
                label.Children.Add(icon);
            }
            Grid.SetColumn(label,2);
            row.Children.Add(label);
            if (i<list.Items.Count) list.Items[i]=row;
            else list.Items.Add(row);
        }
    }
}
