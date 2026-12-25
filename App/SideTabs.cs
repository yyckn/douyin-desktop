using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI;

namespace MyDouyin;

public sealed partial class MainWindow
{
    void OpenCommentUser(string id)
    {
        if (id.Length > 0 && current?.AuthorID == id) Command("author");
        else GoUser(id);
    }

    void OpenSideProfile(object sender, RoutedEventArgs args)
    {
        if (current is { } v) GoUser(v.AuthorID);
    }

    void ClearSideLists()
    {
        foreach (var list in new[] { SideWorks, SideMix, SideRelated })
        {
            list.Items.Clear();
            list.Footer = null;
        }
        SideAvatar.ProfilePicture = null;
        SideStats.Text = SideName.Text = "";
    }

    void SideTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (discussion != null && SideTabs.SelectedIndex >= 0) SelectSideTab(SideTabs.SelectedIndex);
    }

    int SetPanelContent(SwipePreview view, Video v, int tab)
    {
        bool live=v.Live!=null;
        bool guest=GuestFor(view,v);
        if(live && (tab is not (1 or 2) || guest && tab==2))tab=0;
        view.ChatTab.Header=live?"互动":"评论";
        view.PeopleTab.Header=live?"在线观众":"作者";
        if(view.PeopleTab.IconSource is FontIconSource icon) icon.Glyph=live?"\uE716":"\uE77B";
        view.RelatedTab.Visibility=Show(!live);
        view.MixTab.Header=live?"礼物":"合集";
        if(view.MixTab.IconSource is FontIconSource mixIcon) mixIcon.Glyph=live?"\uF133":"\uE8FD";
        view.MixTab.Visibility=Show(live ? !guest : v.Mix.ID.Length>0);
        if(tab==2 && view.MixTab.Visibility==Visibility.Collapsed)tab=3;
        view.GiftList.Visibility=Show(live && tab==2);
        view.Bullet.Visibility=Show(!live && v.Album==null);
        view.Picture.Visibility=Show(!live);
        view.Input.PlaceholderText=live?"和主播聊一聊":"写下你的评论";
        if(view.SideTabs.SelectedIndex!=tab)view.SideTabs.SelectedIndex=tab;
        bool readOnly=live && (guest || !signedIn);
        view.LiveReadOnly.Content=guest ? "点击进入直播间即可发送评论" : "登录后才能发言";
        view.LiveReadOnly.Visibility=Show(readOnly && tab==0);
        view.Composer.Visibility=view.DraftRow.Visibility=Show(tab==0 && !readOnly);
        view.Thread.Visibility=Show(!live && tab==0);
        view.LiveChat.Visibility=Show(live && tab==0);
        view.AudiencePanel.Visibility=Show(live && tab==1);
        view.AuthorPanel.Visibility=Show(!live && tab==1);
        view.SideMix.Visibility=Show(!live && tab==2);
        view.SideRelated.Visibility=Show(tab==3);
        return tab;
    }

    void SelectSideTab(int tab)
    {
        if (discussion == null || current is not { } v) return;
        var chat=ActivePage.LiveChat;
        bool chatVisible=chat.Visibility==Visibility.Visible;
        if (v.Live!=null && tab!=0 && chatVisible)
        {
            hiddenChatOffset=chat.VerticalOffset;
            followLive=chat.ScrollableHeight-hiddenChatOffset<=20;
        }
        tab=SetPanelContent(ActivePage,v,tab);
        if (tab!=1 || v.Live==null) StopRoster();
        account.SetRepliesActive(tab==0 && v.Live==null && hasExpandableReplies);
        UpdateCommentProgress();
        if (v.Live!=null)
        {
            if (tab==2) Run(()=>LoadGifts(v,discussion.Token));
            else if (tab==1) { StartRoster(v.Live); RenderAudience(v.Live); }
            else if (!chatVisible && ActivePage.LiveLines.Children.Count>0)
            {
                chat.UpdateLayout();
                chat.ChangeView(null,followLive ? chat.ScrollableHeight : hiddenChatOffset,null,true);
            }
            return;
        }
        if (tab == 0)
        {
            if (Thread.Footer == null)
            {
                if (v.CommentSearch.Word is { Length: > 0 } word)
                {
                    var search = new Button
                    {
                        Style = (Style)Aside.Resources["DiscussionButton"],
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        ContentTemplate = (DataTemplate)Aside.Resources["CommentSearchTemplate"],
                        Content = word
                    };
                    DiscussionHint(search, "大家都在搜：" + word);
                    search.Click += (_, _) => Run(() => Search(word));
                    Thread.Header = search;
                }
                Run(() => MoreComments(v, discussion.Token));
            }
            return;
        }
        var list = tab == 1 ? SideWorks : tab == 2 && v.Mix.ID.Length > 0 ? SideMix : SideRelated;
        if (list.Footer != null) return;
        var ct = discussion.Token;
        if (tab == 1)
        {
            SideAvatar.ProfilePicture = Card.Image(v.Avatar,96);
            SideName.Text = "@" + v.Author;
            SideAvatar.DisplayName = v.Author;
            SideProfile.IsEnabled = v.AuthorID.Length > 0;
            if (!SideProfile.IsEnabled)
            {
                list.Footer = new TextBlock { Text = "暂无作者信息" };
                return;
            }
            SideStats.Text = "正在加载作者资料…";
            Run(async () =>
            {
                try
                {
                    var u = await ReadSidePage<Profile>("Profile",new { SecUID=v.AuthorID },ct);
                    ct.ThrowIfCancellationRequested();
                    if (u.ID == v.AuthorID && current == v)
                    {
                        if (v.AuthorUID.Length == 0) v.AuthorUID = u.UID;
                        if (v.AuthorFollow == 0) v.AuthorFollow = u.FollowStatus;
                        UpdateRailAuthor(v);
                    }
                    if (u.Avatar.Length > 0) SideAvatar.ProfilePicture = Card.Image(u.Avatar,96);
                    if (u.Name.Length > 0) SideName.Text = "@" + u.Name;
                    SideStats.Text = $"{Card.Count(u.Works)} 作品    {Card.Count(u.Followers)} 粉丝    {Card.Count(u.Liked)} 获赞";
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested || current != v) return;
                    SideStats.Text = "暂时无法获取作者数据";
                    // Optional sidebar metadata must not replace the active undo notification.
                    if (ex is ApiException { Verify:false, NeedLogin:false } or TimeoutException) return;
                    throw;
                }
            });
        }
        LoadSideList(v, list, ct);
    }

    void LoadSideList(Video owner, ListView list, CancellationToken ct)
    {
        bool works = list == SideWorks;
        int tab = works ? 1 : list == SideMix ? 2 : 3;
        // Related pages stay anchored to the video that started the list.
        var source = inner?.Tab == tab && (tab == 3 || inner.Key == (works ? owner.AuthorID : owner.Mix.ID))
            ? inner : CurrentSideList(owner, tab);
        var seenIds = new HashSet<string>();
        Grid? row = null;
        int pageIndex = 0;
        void Append(Video video)
        {
            if (video.ID.Length == 0 || !seenIds.Add(video.ID)) return;
            if (row == null || row.Children.Count == (works ? 3 : 1))
            {
                row = new Grid { ColumnSpacing=6 };
                for (int i=0; i<(works?3:1); i++)
                    row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
                list.Items.Add(row);
            }
            var button = SideVideoButton(video, works, owner.ID == video.ID, source);
            Grid.SetColumn(button,row.Children.Count);
            row.Children.Add(button);
        }
        if (tab == 3 && source != inner)
        {
            source.Append(owner);
            Append(owner);
        }
        Button Pager(string label)
        {
            var button = new Button { Content=label, HorizontalAlignment=HorizontalAlignment.Center, Margin=new(0,8,0,8) };
            button.Click += (_,_) => Run(More);
            return button;
        }
        FrameworkElement AuthorPageEnd()
        {
            var end = new Border { Height=12 };
            ScrollViewer? viewer = null;
            void CheckEnd()
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(list.Footer, end) || !end.IsLoaded ||
                    viewer is not { ViewportHeight: > 1 } || list.ActualHeight <= 0) return;
                if (viewer.ScrollableHeight - viewer.VerticalOffset <= 160)
                    Run(More);
            }
            void Scrolled(object? sender, ScrollViewerViewChangedEventArgs e) => CheckEnd();
            void Resized(object sender, SizeChangedEventArgs e) => CheckEnd();
            end.Loaded += (_,_) =>
            {
                if (FindScrollViewer(list) is not { } scroll) return;
                viewer = scroll;
                scroll.ViewChanged += Scrolled;
                scroll.SizeChanged += Resized;
                list.DispatcherQueue.TryEnqueue(() => CheckEnd());
            };
            end.Unloaded += (_,_) =>
            {
                if (viewer == null) return;
                viewer.ViewChanged -= Scrolled;
                viewer.SizeChanged -= Resized;
                viewer = null;
            };
            return end;
        }
        async Task More()
        {
            ct.ThrowIfCancellationRequested();
            list.Footer = new ProgressRing { IsActive=true, Width=24, Height=24 };
            try
            {
                if (source.Videos.Count == seenIds.Count && source.More)
                {
                    // A click can promote this list to the player while its next page loads.
                    var lifetime = inner == source || pageIndex > 0 ? pageToken.Token : videoToken.Token;
                    await source.Load(lifetime).WaitAsync(ct);
                }
                ct.ThrowIfCancellationRequested();
                foreach (var video in source.Videos.Skip(seenIds.Count))
                {
                    if (works && video.ID==owner.ID) MergeCreators(owner,video);
                    Append(video);
                }
                if (inner == source) { UpdateNavigationButtons(); WarmNeighbors(); }
                pageIndex++;
                list.Footer = source.More ? (works ? AuthorPageEnd() : Pager("加载更多")) :
                    new TextBlock { Text=works?"暂时没有更多作品":list==SideMix?"暂无更多合集作品":"暂时没有更多推荐", Opacity=.65, Margin=new(0,10,0,10),
                                    HorizontalAlignment=HorizontalAlignment.Center };
            }
            catch
            {
                if (ct.IsCancellationRequested) return;
                if (works && pageIndex == 0)
                {
                    foreach (var item in items)
                        if (item.Video is { Live:null } known && known.AuthorID == owner.AuthorID)
                            { source.Append(known); Append(known); }
                }
                list.Footer = Pager(works ? "重新加载作者作品" : list==SideMix ? "重新加载合集" : "重新加载推荐");
                throw;
            }
        }
        Run(More);
    }

    Button SideVideoButton(Video video, bool works, bool playing, VideoList source)
    {
        var card = new Card { Video=video };
        var button = new Button
        {
            Padding=new(0), BorderThickness=new(0), CornerRadius=new(8), MinWidth=0,
            HorizontalAlignment=HorizontalAlignment.Stretch, HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Background=new SolidColorBrush(Colors.Transparent)
        };
        AutomationProperties.SetName(button, (playing?"播放中 ":"播放 ") + card.Title);
        ToolTipService.SetToolTip(button,card.Title);
        var root = new Grid { ColumnSpacing=8 };
        var cover = new Grid { CornerRadius=new(8), Background=new SolidColorBrush(Windows.UI.Color.FromArgb(75,55,55,55)) };
        root.Children.Add(cover);
        button.Content = root;
        var image = new PreviewCover();
        cover.Children.Add(image);
        image.Loaded += (_,_) => image.Source ??= works && video.Cover.Length>0 ? Card.Image(video.Cover,256) : card.Poster;
        image.Unloaded += (_,_) => image.Source=null;
        if (works)
        {
            cover.Height=145;
            button.SizeChanged += (_,e) =>
            {
                if (e.NewSize.Width>0) cover.Height=e.NewSize.Width*4/3;
            };
        }
        else
        {
            cover.Height=76;
            root.ColumnDefinitions.Add(new(){Width=new GridLength(92)});
            root.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
            var info = new Grid { Margin=new(0,3,4,4) };
            Grid.SetColumn(info,1);
            root.Children.Add(info);
            info.Children.Add(new TextBlock { Text=card.Title, TextWrapping=TextWrapping.Wrap, MaxLines=2,
                TextTrimming=TextTrimming.CharacterEllipsis, VerticalAlignment=VerticalAlignment.Top });
            var meta = new Grid { VerticalAlignment=VerticalAlignment.Bottom, Opacity=.72, ColumnSpacing=5 };
            meta.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            meta.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
            meta.Children.Add(SideLikes(video));
            var name = new TextBlock { Text=video.Author, FontSize=12, TextTrimming=TextTrimming.CharacterEllipsis,
                HorizontalAlignment=HorizontalAlignment.Right };
            Grid.SetColumn(name,1);
            meta.Children.Add(name);
            info.Children.Add(meta);
        }
        if (playing)
        {
            var mark = new StackPanel { Spacing=3, VerticalAlignment=VerticalAlignment.Center, HorizontalAlignment=HorizontalAlignment.Center };
            mark.Children.Add(new FontIcon { Glyph="\uE768",FontSize=18,Foreground=new SolidColorBrush(Colors.White) });
            mark.Children.Add(new TextBlock { Text="播放中", FontSize=12, Foreground=new SolidColorBrush(Colors.White) });
            cover.Children.Add(new Border { Background=new SolidColorBrush(Windows.UI.Color.FromArgb(163,14,17,21)),Child=mark });
        }
        else
        {
            var badge = new Border { VerticalAlignment=VerticalAlignment.Bottom,
                HorizontalAlignment=works?HorizontalAlignment.Left:HorizontalAlignment.Right, Margin=new(4), CornerRadius=new(4),
                Padding=new(4,2,4,2), RequestedTheme=ElementTheme.Dark, Background=new SolidColorBrush(Windows.UI.Color.FromArgb(150,0,0,0)),
                Child=works ? SideLikes(video) : new TextBlock { Text=card.Badge,FontSize=11,Foreground=new SolidColorBrush(Colors.White) } };
            if (works || card.Badge.Length>0) cover.Children.Add(badge);
            button.Click += (_,_) => EnterList(source, video);
        }
        if (works && video.Pinned)
            cover.Children.Add((Border)((DataTemplate)Application.Current.Resources["PinnedVideoBadge"]).LoadContent());
        return button;
    }

    static StackPanel SideLikes(Video video)
    {
        var panel = new StackPanel { Orientation=Orientation.Horizontal,Spacing=3 };
        panel.Children.Add(new FontIcon { Glyph="\uEB51",FontSize=12 });
        panel.Children.Add(new TextBlock { Text=Card.Count(video.Likes),FontSize=12 });
        return panel;
    }
}
