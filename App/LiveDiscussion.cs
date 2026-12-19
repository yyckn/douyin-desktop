using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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
            var block = new TextBlock { TextWrapping=TextWrapping.Wrap, IsTextSelectionEnabled=true };
            if (msg.User.Length>0)
            {
                block.Inlines.Add(new TextRun { Text=msg.User, FontWeight=Microsoft.UI.Text.FontWeights.Normal,
                    Foreground=(Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"] });
                block.Inlines.Add(new TextRun { Text="：" });
            }
            block.Inlines.Add(new TextRun { Text=msg.Text+(msg.GiftCount>1 ? $" × {msg.GiftCount}" : "") });
            lines.Children.Add(block);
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
        var viewers = audience?.Viewers ?? [];
        var total = audience is { Total:>0 } data ? data.Total.ToString("N0") : room.Viewers;
        string count = total.Length>0 ? $"{total} 人在线" : "在线观众";
        ActivePage.AudienceSummary.Text = viewers.Length==0
            ? $"{count} · 暂无公开观众名单" : $"{count} · 仅显示直播间公开的观众";
        var list = ActivePage.AudienceList;
        while (list.Items.Count>viewers.Length) list.Items.RemoveAt(list.Items.Count-1);
        for (int i=0;i<viewers.Length;i++)
        {
            var viewer = viewers[i];
            if (i<list.Items.Count && list.Items[i] is Grid { Tag:LiveViewer previous } && previous==viewer) continue;
            var row = new Grid { ColumnSpacing=12, Tag=viewer };
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
            row.Children.Add(new PersonPicture { DisplayName=viewer.Name, Width=34, Height=34,
                ProfilePicture=Card.Image(viewer.Avatar,80) });
            var name = new TextBlock { Text=viewer.Name, VerticalAlignment=VerticalAlignment.Center,
                TextTrimming=TextTrimming.CharacterEllipsis };
            Grid.SetColumn(name,1);
            row.Children.Add(name);
            if (i<list.Items.Count) list.Items[i]=row;
            else list.Items.Add(row);
        }
    }
}
