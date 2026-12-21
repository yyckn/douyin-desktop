using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyDouyin;

public sealed partial class MainWindow
{
    bool CanMuteAuthor(Video v) => !v.Local && v.Live == null &&
        (page.Method != "MyPosts" || inner != null) &&
        v.AuthorID is not ("." or "..") && !IsSelfAuthor(v.AuthorID, v.AuthorUID) &&
        (!string.IsNullOrWhiteSpace(v.AuthorID) || !string.IsNullOrWhiteSpace(v.AuthorUID));

    bool IsMutedAuthor(Video video) => prefs.MutedAuthors.Exists(author => author.Matches(video));

    void ToggleMutedAuthor(Video video)
    {
        if (!CanMuteAuthor(video)) return;
        if (prefs.MutedAuthors.Find(author => author.Matches(video)) is { } existing)
        {
            UnmuteAuthor(existing);
            Toast($"已取消屏蔽 {existing.Name}");
            return;
        }

        string name = string.IsNullOrWhiteSpace(video.Author)
            ? (video.AuthorUID.Length > 0 ? video.AuthorUID : video.AuthorID)
            : "@" + video.Author.Trim().TrimStart('@');
        var author = new MutedAuthor(video.AuthorID, video.AuthorUID, name);
        prefs.MutedAuthors.Insert(0, author);
        prefs.Save();
        if (page.Method == "Feed" && inner == null && selected >= 0)
            RestorePoint(CapturePoint());
        Toast($"已屏蔽 {name}，推荐页将隐藏其作品。");
        Notice.ActionButton = ActionButton("撤销", () =>
        {
            UnmuteAuthor(author);
            Notice.IsOpen = false;
        });
    }

    void UnmuteAuthor(MutedAuthor author)
    {
        if (prefs.MutedAuthors.Remove(author)) prefs.Save();
    }

    Button MutedAuthorsButton()
    {
        var button = new Button();
        void Update()
        {
            button.Content = $"管理（{prefs.MutedAuthors.Count}）";
            button.IsEnabled = prefs.MutedAuthors.Count > 0;
        }
        Update();
        button.Click += (_, _) => Run(async () =>
        {
            var rows = new StackPanel { Spacing = 8 };
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = "已屏蔽作者", CloseButtonText = "关闭",
                Content = new ScrollViewer { Content = rows, MaxHeight = 360 }
            };
            foreach (var author in prefs.MutedAuthors)
            {
                var row = new Grid { ColumnSpacing = 12, Padding = new(0,0,12,0) };
                row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.Children.Add(new TextBlock
                {
                    Text = author.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var remove = ActionButton("解除屏蔽", () =>
                {
                    UnmuteAuthor(author);
                    rows.Children.Remove(row);
                    Update();
                    if (rows.Children.Count == 0) dialog.Hide();
                });
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                rows.Children.Add(row);
            }
            await dialog.ShowAsync();
        });
        return button;
    }
}
