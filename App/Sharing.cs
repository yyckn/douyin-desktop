using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Windows.ApplicationModel.DataTransfer;

namespace MyDouyin;

public sealed partial class MainWindow
{
    private sealed record CollectionFolder(
        [property: JsonPropertyName("collects_id_str")] string ID,
        [property: JsonPropertyName("collects_name")] string Name);

    static string PublicAddress(Video v)
    {
        if (v.Local) return "";
        if (v.Live != null) return v.Live.WebRID.Length == 0 ? "" : "https://live.douyin.com/" + v.Live.WebRID;
        if (v.ID.StartsWith("replay:")) return "https://www.douyin.com/vsdetail/" + v.ID[7..];
        return "https://www.douyin.com/" + (v.Album == null ? "video/" : "note/") + v.ID;
    }

    private Flyout? shareFlyout;
    private Task<string>? shareCode;
    private Task<ShareRecipient[]>? shareContacts;

    private void CloseShare()
    {
        shareFlyout?.Hide();
        shareFlyout = null;
        shareCode = null;
        shareContacts = null;
    }

    internal static string ShareCaption(Video video, string link)
    {
        var text = Regex.Replace(video.Desc, @"\s+", " ").Trim();
        var starts = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        if (starts.Length > 30) text = text[..starts[30]];
        return $"复制打开抖音，看看【{video.Author.TrimStart('@')}】的作品：{text}... {link}";
    }

    void ShareMenu(Video v)
    {
        var link = PublicAddress(v);
        if (link.Length == 0) { Toast("暂时没有可分享的链接"); return; }
        if (shareFlyout != null) return;
        var panel = new SharePanel();
        panel.Configure(Root.ActualWidth, Root.ActualHeight, signedIn);
        var popup = new Flyout
        {
            Content = panel,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.LeftEdgeAlignedBottom
        };
        var token = videoToken.Token;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = lifetime.Token;
        var accountKey = prefs.Active;
        Action? afterClose = null;
        popup.Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
            if (shareFlyout == popup) shareFlyout = null;
            if (!token.IsCancellationRequested && current == v && accountKey == prefs.Active)
                afterClose?.Invoke();
        };
        panel.Chosen += target =>
        {
            afterClose = () => Run(() => ConfirmShare(v, link, target, accountKey, token));
            popup.Hide();
        };
        panel.LoginRequested += () =>
        {
            afterClose = () => ShowLogin(false);
            popup.Hide();
        };
        panel.CopyRequested += caption =>
        {
            try
            {
                var package = new DataPackage();
                package.SetText(caption ? ShareCaption(v, link) : link);
                Clipboard.SetContent(package);
                Clipboard.Flush();
                popup.Hide();
                Toast(caption ? "已复制分享文案" : "已复制链接");
            }
            catch (Exception e) { Error(e); }
        };
        async Task LoadContacts()
        {
            var request = shareContacts ??= Api.Call<ShareRecipient[]>("ShareFriends", null, token);
            try
            {
                var people = await request;
                if (!ct.IsCancellationRequested) panel.Populate(people);
            }
            catch (Exception ex)
            {
                if (shareContacts == request) shareContacts = null;
                if (!ct.IsCancellationRequested) panel.Populate(null);
                DiagnosticsLog.Log($"share.contacts failed={ex.GetType().Name}");
            }
        }
        async Task LoadCode()
        {
            if (v.Live != null || v.ID.StartsWith("replay:"))
            {
                panel.SetDouyinCode(v.Live?.ShareCode ?? "", false);
                return;
            }
            var request = shareCode ??= Api.Call<string>("ShareCode", new { v.ID }, token);
            try
            {
                var url = await request;
                if (!ct.IsCancellationRequested) panel.SetDouyinCode(url, true);
            }
            catch (Exception ex)
            {
                if (shareCode == request) shareCode = null;
                if (!ct.IsCancellationRequested) panel.SetDouyinCode("", true);
                DiagnosticsLog.Log($"share.code failed={ex.GetType().Name}");
            }
        }
        panel.RetryRequested += () => { shareCode = null; Run(LoadCode); };
        popup.ShowAt(Share);
        shareFlyout = popup;
        Run(() => panel.SetLink(link, ct));
        if (signedIn) Run(LoadContacts);
        Run(LoadCode);
    }

    static StackPanel AuthorRow(string name, string avatar, string caption)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new(0, 4, 0, 4) };
        panel.Children.Add(new PersonPicture
        {
            DisplayName = name, Width = 38, Height = 38, ProfilePicture = Card.Image(avatar, 86)
        });
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 250 };
        labels.Children.Add(new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (caption.Length > 0) labels.Children.Add(new TextBlock { Text = caption, FontSize = 12, Opacity = .72, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(labels);
        return panel;
    }

    async Task ConfirmShare(Video v, string link, ShareRecipient target, string accountKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var preview = new StackPanel { Spacing = 10 };
        preview.Children.Add(AuthorRow(target.Name, target.Avatar, target.Group ? "群聊" : "好友"));
        preview.Children.Add(new TextBlock
        {
            Text = $"@{v.Author}  {v.Desc}", MaxLines = 4, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis
        });
        preview.Children.Add(new TextBlock { Text = link, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .7 });
        var confirm = new ContentDialog
        {
            Title = target.Group ? "确认发送到此群聊？" : "确认私信分享？", Content = preview,
            XamlRoot = Root.XamlRoot, PrimaryButtonText = "发送", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        ct.ThrowIfCancellationRequested();
        if (current != v || !signedIn || prefs.Active != accountKey) return;
        var video = new { v.ID, v.Live, v.Album };
        await Api.Call<bool>("ShareTo", new { video, to = target, confirm = true });
        Toast($"已分享给 {target.Name}");
    }

    async Task FolderMenu(Video v)
    {
        var ct = videoToken.Token;
        var folders = await Api.Call<CollectionFolder[]>("CollectFolders", null, ct);
        ct.ThrowIfCancellationRequested();
        var body = new StackPanel { Spacing = 10 };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 256 };
        foreach (var folder in folders)
            list.Items.Add(new TextBlock { Text = folder.Name, Tag = folder, TextTrimming = TextTrimming.CharacterEllipsis });
        if (folders.Length > 0) body.Children.Add(list);
        var name = new TextBox { Header = "新建收藏夹", PlaceholderText = "名称，最多 15 个字", MaxLength = 15 };
        var visible = new CheckBox { Content = "公开新收藏夹", IsEnabled = false };
        body.Children.Add(name);
        body.Children.Add(visible);
        var dialog = new ContentDialog
        {
            Title = "加入收藏夹", XamlRoot = Root.XamlRoot, Content = body,
            PrimaryButtonText = "收藏", CloseButtonText = "取消", IsPrimaryButtonEnabled = false
        };
        void Validate()
        {
            visible.IsEnabled = name.Text.Trim().Length > 0;
            dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0 || visible.IsEnabled;
            dialog.PrimaryButtonText = visible.IsEnabled ? "创建并收藏" : "收藏";
        }
        name.TextChanged += (_, _) => Validate();
        list.SelectionChanged += (_, _) => Validate();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        ct.ThrowIfCancellationRequested();
        if (current != v || !signedIn) return;
        var chosen = list.SelectedItems.OfType<TextBlock>().Select(row => (CollectionFolder)row.Tag).ToList();
        string key = v.ID + ":save";
        if (!writing.Add(key)) { Toast("作品正在收藏，请稍后再试"); return; }
        try
        {
            if (name.Text.Trim().Length > 0)
                chosen.Add(await Api.Call<CollectionFolder>("CreateCollectFolder",
                    new { name = name.Text.Trim(), @public = visible.IsChecked == true }));
            if (chosen.Count == 0) return;
            if (!v.Saved)
            {
                await Api.Call<bool>("SetSaved", new { v.ID, v.AwemeType, on = true });
                InvalidateLists();
                v.Saved = true;
                v.Collects++;
                if (current == v) RenderInfo(v);
            }
            var selected = chosen.Select(f => f.ID).ToArray();
            int complete = 0;
            foreach (var folder in chosen)
            {
                try
                {
                    await Api.Call<bool>("PutInCollectFolder", new { v.ID, folder, selected });
                    complete++;
                }
                catch (ApiException e)
                {
                    throw new ApiException($"作品已收藏，已加入 {complete}/{chosen.Count} 个收藏夹。{e.Message}", e.Verify, e.NeedLogin);
                }
            }
            Toast($"已加入 {complete} 个收藏夹");
        }
        finally { writing.Remove(key); }
    }

    Hyperlink AccentLink() => new()
    {
        UnderlineStyle = UnderlineStyle.None, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
    };

    void WriteCaption(Video v, InlineCollection inlines, Action<Action> Select, int limit = int.MaxValue)
    {
        int remaining = limit;
        void Link(string text, Action action)
        {
            if (remaining <= 0) return;
            var link = AccentLink();
            link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text[..Math.Min(remaining, text.Length)] });
            remaining -= text.Length;
            link.Click += (_, _) => Select(action);
            inlines.Add(link);
        }
        void Plain(string value)
        {
            if (remaining <= 0 || value.Length == 0) return;
            inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = value[..Math.Min(remaining, value.Length)] });
            remaining -= value.Length;
        }
        void Format(string part)
        {
            int last = 0;
            foreach (Match match in Regex.Matches(part, @"https?://(?:(?:www|live|v)\.)?douyin\.com/[^\s，。！？；]+|[#@][\p{L}\p{M}\p{N}_]+"))
            {
                Plain(part[last..match.Index]);
                string target = match.Value;
                Link(target, () => Run(() => Search(target.TrimStart('#'))));
                last = match.Index + match.Length;
            }
            Plain(part[last..]);
        }
        var bytes = Encoding.UTF8.GetBytes(v.Desc);
        int cursor = 0;
        foreach (var mention in v.Mentions.OrderBy(m => m.Start))
        {
            if (mention.Start < cursor || mention.End > bytes.Length || mention.End <= mention.Start) continue;
            Format(Encoding.UTF8.GetString(bytes, cursor, mention.Start - cursor));
            Link(Encoding.UTF8.GetString(bytes, mention.Start, mention.End - mention.Start), () => GoUser(mention.SecUID));
            cursor = mention.End;
        }
        Format(Encoding.UTF8.GetString(bytes, cursor, bytes.Length - cursor));
    }

    async Task Detail(Video v)
    {
        var body = new StackPanel { Spacing = 12 };
        var dialog = new ContentDialog
        {
            Title = v.Local ? "本地视频" : v.Live != null ? "直播详情" : "视频简介",
            XamlRoot = Root.XamlRoot, CloseButtonText = "关闭", Content = new ScrollViewer
            {
                MaxHeight = Math.Max(160, Root.ActualHeight - 280), Content = body
            }
        };
        Action? next = null;
        void Select(Action action) { next = action; dialog.Hide(); }
        void Author(string name, string avatar, string id, string role)
        {
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = AuthorRow(name, avatar, role), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new(2), IsEnabled = id.Length != 0
            };
            button.Click += (_, _) => Select(() => GoUser(id));
            body.Children.Add(button);
        }
        if (!v.Local) Author(v.Author, v.Avatar, v.AuthorID,
            v.Created.Year > 1971 ? v.Created.LocalDateTime.ToString("yyyy年M月d日  HH:mm") : "作者");
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, LineHeight = 23 };
        WriteCaption(v, description.Inlines, Select);
        body.Children.Add(description);
        if (v.CoCreators.Length > 0)
        {
            body.Children.Add(new TextBlock { Text = "共同创作", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            foreach (var creator in v.CoCreators) Author(creator.Name, creator.Avatar, creator.ID, creator.Role);
        }
        if (!v.Local && v.Live == null)
            body.Children.Add(new TextBlock
            {
                Text = $"{Card.Count(v.Likes)} 赞    {Card.Count(v.Comments)} 评论    {Card.Count(v.Collects)} 收藏    {Card.Count(v.Shares)} 分享",
                TextWrapping = TextWrapping.Wrap, Opacity = .72, FontSize = 12
            });
        if (v.Mix.ID != "")
            body.Children.Add(ActionButton("合集  " + v.Mix.Name, () => Select(() => Navigate(new("MixVideos", v.Mix.Name, ID: v.Mix.ID)))));
        await dialog.ShowAsync();
        next?.Invoke();
    }

    async Task ShowProfile(Profile u)
    {
        var profileBody = new StackPanel { Spacing = 12 };
        profileBody.Children.Add(AuthorRow(u.Name, u.Avatar,
            string.Join("    ", new[] { u.Handle.Length > 0 ? "抖音号 " + u.Handle : "", u.Place }.Where(s => s != ""))));
        profileBody.Children.Add(new TextBlock
        {
            Text = $"{Card.Count(u.Following)} 关注    {Card.Count(u.Followers)} 粉丝    {Card.Count(u.Liked)} 获赞",
            TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        profileBody.Children.Add(new TextBlock
        {
            Text = u.Signature.Length > 0 ? u.Signature : "暂无个人简介",
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
        });
        bool own = page.Method == "MyPosts" || u.ID == self?.ID;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = "个人资料", CloseButtonText = "关闭",
            PrimaryButtonText = own ? "" : u.FollowStatus != 0 ? "取消关注" : "关注",
            SecondaryButtonText = u.Live == null ? "" : "进入直播间",
            Content = new ScrollViewer { Content = profileBody, MaxHeight = Math.Max(160, Root.ActualHeight - 280) }
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary && u.Live?.Live is { } live) { OpenOne(live.WebRID, true); return; }
        if (result != ContentDialogResult.Primary || own) return;
        if (!signedIn) { ShowLogin(false); return; }
        var on = u.FollowStatus == 0;
        u.FollowStatus = await Api.Call<int>("SetFollowed", new { u.UID, secUID = u.ID, on });
        InvalidateLists();
        u.Followers = Math.Max(0, u.Followers + (on ? 1 : -1));
        foreach (var card in items)
            if (card.Video?.AuthorID == u.ID) card.Video.AuthorFollow = u.FollowStatus;
        if (current?.AuthorID == u.ID)
        {
            current.AuthorFollow = u.FollowStatus;
            RenderInfo(current);
        }
        if (profile == u) RenderStats(u);
        Toast(on ? $"已关注 {u.Name}" : $"已取消关注 {u.Name}");
    }
}
