using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MyDouyin.Messaging;
using static MyDouyin.Messaging.Presentation;

namespace MyDouyin;

public sealed partial class MessagesView : UserControl
{
    public event Action<string, string>? Navigate;
    internal event Action<SharedWork[], int>? PlayShare;
    internal event Action<CommentPic>? PreviewSticker;
    internal event Action<Conversation?>? ConversationChanged;
    internal event Action<int>? ChatCount;
    internal event Action? NoticesSeen;

    internal async Task<int> CountIncoming(string owner, CancellationToken token)
    {
        if (owner != _owner || _profile != Api.Profile) ResetAccount(owner);
        var revision = _revision;
        if (_since == default) _since = DateTimeOffset.UtcNow;
        var batch = await Api.Call<Conversation[]>("Chats",ct:token);
        token.ThrowIfCancellationRequested();
        if (_owner != owner || _profile != Api.Profile || revision != _revision) return 0;
        // Badge polling already fetched the full snapshot. Never replace an open chat here.
        if (_lifetime == null || _notifications)
        {
            CacheInbox(batch);
            return _inbox.Sum(c => c.Unread);
        }
        return batch.Where(c => c.ID != "").Sum(c =>
            c.Msgs?.Count(m => !m.Mine && !m.Tip && m.Time > _readAt.GetValueOrDefault(c.ID,_since)) ?? 0);
    }

    private readonly Dictionary<string, DateTimeOffset> _readAt = [];
    private readonly List<Notice> _notices = [];
    private readonly ObservableCollection<Notice> _visible = [];
    private ScrollViewer? _noticeScroll;
    private bool _moreNotices, _noticeCheckQueued;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(40) };
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _activePoll;
    private bool _playbackActive;
    private List<Conversation> _inbox = [];
    private readonly InboxRows _rows = [];
    private DateOnly _snapshotDay;
    private string _profile = "";
    private long? _cachedAt;
    private int _revision;

    private void CacheInbox(Conversation[] batch)
    {
        var date = DateOnly.FromDateTime(DateTime.Now);
        var prior = _inbox.ToDictionary(c => c.ID, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = new List<Conversation>(batch.Length);
        var today = ChatSpark.ChinaDay(DateTimeOffset.UtcNow);
        foreach (var incoming in batch)
        {
            if (incoming is not { ID.Length: > 0, Peer: not null } || !seen.Add(incoming.ID)) continue;
            var chat = incoming;
            if (date == _snapshotDay && prior.TryGetValue(chat.ID, out var old) && old.SameThread(chat))
            {
                old.Pinned = chat.Pinned;
                old.PinnedAt = chat.PinnedAt;
                old.Spark = chat.Spark;
                old.MissingFromSync = chat.MissingFromSync;
                chat = old;
            }
            var since = _readAt.GetValueOrDefault(chat.ID, _since);
            chat.Unread = chat.Msgs?.Count(m => !m.Mine && !m.Tip && m.Time > since) ?? 0;
            UpdateSparkBadge(chat, today);
            next.Add(chat);
        }
        _inbox = next;
        _snapshotDay = date;
        _cachedAt = Environment.TickCount64;
        _revision++;
        _ = CheckSparks();
    }

    internal void ForgetAccount()
    {
        Stop();
        ResetAccount("");
    }

    private Conversation? _current;
    private DateTimeOffset _since;
    private string _owner = "";
    private Person _me = new();
    private int _page;
    private bool _pinning;
    private bool _notifications, _busy, _sending, _signedIn;
    private CancellationToken Lifetime => _lifetime?.Token ?? new CancellationToken(true);

    public MessagesView()
    {
        InitializeComponent();
        _stampTimer.Tick += (_, _) => RefreshThreadStamps(Thread.ItemsSource as List<ChatMessage>);
        Draft.TextCompositionStarted += (_, _) => _composing = true;
        Draft.TextCompositionEnded += (_, _) => _composing = false;
        Draft.LostFocus += (_, _) => _composing = false;
        Notices.ItemsSource = _visible;
        Chats.ItemsSource = _rows;
        NoticeFilter.SelectedIndex = 0;
        _poll.Tick += (_, _) =>
        {
            if (!_playbackActive && !_busy && !_sending && !_notifications && _signedIn && !Alert.IsOpen)
                _ = RefreshPage(poll: true);
        };
        Unloaded += (_, _) => Stop();
    }

    public void Open(bool notifications, Profile? account = null)
    {
        Stop();
        if (_profile != Api.Profile || account != null && _owner != account.ID)
            ResetAccount(account?.ID ?? "");
        _lifetime = new();
        _notifications = notifications;
        Heading.Text = notifications ? "互动消息" : "私信";
        SignInHint.Text = notifications ? "登录后查看通知" : "登录后查看私信";
        Search.Text = "";
        NoChats.Visibility = NoNotices.Visibility = Visibility.Collapsed;
        if (!notifications && account is { ID.Length: > 0 } && _cachedAt is long saved)
        {
            _me = new Person { ID=account.ID, Name=account.Name, Avatar=account.Avatar };
            _signedIn = true;
            Inbox.Visibility = Visibility.Visible;
            FilterInbox();
            _poll.Start();
            if (Environment.TickCount64 - saved >= 15_000) _ = RefreshPage(poll: true);
            return;
        }
        _ = RefreshPage();
    }

    internal void SetPlaybackActive(bool playing)
    {
        if (_lifetime == null || _playbackActive == playing) return;
        _playbackActive = playing;
        if (playing)
        {
            _poll.Stop();
            // Cancel only background polling. Keep the open conversation and pending sends alive.
            _activePoll?.Cancel();
        }
        else if (_signedIn && !_notifications) _poll.Start();
        else if (!playing) QueueNoticeCheck();
    }

    public void Stop()
    {
        _poll.Stop();
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _activePoll = null;
        _playbackActive = false;
        _pinning = _busy = _sending = _signedIn = false;
        _page = 0;
        _moreNotices = false;
        SetCurrent(null);
        _notices.Clear();
        _visible.Clear();
        _drafts.Clear();
        _attachments.Clear();
        _stickerLoads.Clear();
        Choices.ItemsSource = null;
        _rows.Clear();
        Picker.Hide();
        Inbox.Visibility = Notifications.Visibility = SignIn.Visibility = Visibility.Collapsed;
        Alert.IsOpen = false;
        UpdateTools();
    }

    private void UpdateTools()
    {
        Activity.Visibility = Show(_busy || _sending);
        Refresh.IsEnabled = !_busy && !_sending && !_pinning;
        NoticeFilter.Visibility = Show(_notifications && _signedIn);
        Sidebar.IsHitTestVisible = Composer.IsHitTestVisible = Chats.IsEnabled = Face.IsEnabled = Back.IsEnabled = !_sending;
        Draft.IsReadOnly = _sending;
        Send.Content = _sending ? "发送中…" : Attachment.Visibility == Visibility.Visible ? "发送附件" : "发送";
        Send.IsEnabled = !_sending && (!string.IsNullOrWhiteSpace(Draft.Text) || Attachment.Visibility == Visibility.Visible);
    }

    private void Error(Exception ex, string prefix = "", bool automatic=true)
    {
        bool verify = ex is ApiException { Verify: true };
        bool login = ex.Message.Contains("登录") || ex.Message.Contains("login", StringComparison.OrdinalIgnoreCase);
        Alert.Title = prefix;
        Alert.Message = ex.Message;
        Alert.ActionButton = null;
        if (verify || login)
        {
            var action = new Button { Content = verify ? "去验证" : "登录" };
            action.Click += (_, _) => Navigate?.Invoke(verify ? "verify" : "login", "");
            Alert.ActionButton = action;
        }
        Alert.IsOpen = true;
        if (verify && automatic) Navigate?.Invoke("requireVerification", "");
    }

    private async Task RefreshPage(bool append = false, bool poll = false)
    {
        if (_busy || _sending || _pinning || _lifetime == null) return;
        var lifetime = Lifetime;
        using var request = poll ? CancellationTokenSource.CreateLinkedTokenSource(lifetime) : null;
        _activePoll = request;
        var ct = request?.Token ?? lifetime;
        _busy = true;
        Alert.IsOpen = false;
        UpdateTools();
        try
        {
            bool signedIn = await Api.Call<bool>("SignedIn", ct: ct);
            if (ct.IsCancellationRequested) return;
            _signedIn = signedIn;
            SignIn.Visibility = Show(_signedIn == false);
            Inbox.Visibility = Show(_signedIn && !_notifications);
            Notifications.Visibility = Show(_signedIn && _notifications);
            if (!_signedIn)
            {
                _poll.Stop();
                ResetAccount("");
                return;
            }
            if (_notifications)
            {
                int page = append ? _page : 0;
                var batch = await Api.Call<Notice[]>(append ? "Notices" : "NoticesRead", new { page }, ct);
                if (ct.IsCancellationRequested) return;
                if (!append)
                {
                    NoticesSeen?.Invoke();
                    _notices.Clear();
                    _visible.Clear();
                }
                var ids = _notices.Select(n => n.ID).ToHashSet();
                var added = batch.Where(n => n.ID == "" || ids.Add(n.ID)).ToList();
                _notices.AddRange(added);
                _page = page + 1;
                _moreNotices = added.Count > 0;
                ApplyFilter(added);
                // Refresh scroll extent before checking the old bottom offset again.
                Notices.UpdateLayout();
            }
            else
            {
                var start = DateTimeOffset.UtcNow;
                if (!poll)
                {
                    var me = await Api.Call<Person>("Self", ct: ct);
                    if (ct.IsCancellationRequested) return;
                    if (_owner != me.ID) ResetAccount(me.ID);
                    _me = me;
                    if (_since == default) _since = start;
                }
                var batch = await Api.Call<Conversation[]>("Chats", ct: ct);
                if (ct.IsCancellationRequested) return;
                // Keep acknowledged local sends until the next inbox snapshot includes them.
                if (_current is { } open)
                {
                    var index = Array.FindIndex(batch, c => c?.ID == open.ID);
                    open.MissingFromSync = index < 0;
                    if (index < 0) { open.Spark = null; batch = [.. batch, open]; }
                    else if (batch[index].Last < open.Last)
                    {
                        open.Spark = batch[index].Spark;
                        batch[index] = open;
                    }
                }
                CacheInbox(batch);
                if (_current != null)
                {
                    var now = _inbox.FirstOrDefault(c => c.ID == _current.ID);
                    if (ReferenceEquals(now, _current)) MarkViewed(_current);
                    else SetCurrent(now, preservePosition: true);
                }
                FilterInbox();
                if (!_playbackActive) _poll.Start();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (ex is ApiException { NeedLogin:true })
            {
                _poll.Stop();
                _signedIn = false;
                ResetAccount("");
                Inbox.Visibility = Visibility.Collapsed;
                SignIn.Visibility = Visibility.Visible;
            }
            Error(ex,automatic:!poll);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally
        {
            // A paused poll releases the busy state. A previous page must not change a new session.
            if (!lifetime.IsCancellationRequested)
            {
                _activePoll = null;
                _busy = false;
                UpdateTools();
                if (_notifications) QueueNoticeCheck();
            }
        }
    }

    private void ResetAccount(string owner)
    {
        _revision++;
        _cachedAt = null;
        ResetSparkAccount();
        _profile = Api.Profile;
        _owner = owner;
        _me = new();
        _since = default;
        _readAt.Clear();
        _stickerCache.Clear();
        _stickerLoads.Clear();
        _stickerRequest++;
        Choices.ItemsSource = null;
        _inbox.Clear();
        SetCurrent(null);
        _drafts.Clear();
        _attachments.Clear();
        _rows.Clear();
    }

    private void ApplyFilter(IEnumerable<Notice> added)
    {
        foreach (var n in added)
            if (NoticeFilter.SelectedIndex <= 0 || n.Kind == NoticeFilter.SelectedIndex) _visible.Add(n);
        NoNotices.Visibility = Show(_visible.Count == 0 && !_moreNotices);
    }

    private void FilterNotices(object sender, SelectionChangedEventArgs e)
    {
        _visible.Clear();
        ApplyFilter(_notices);
        _noticeScroll?.ChangeView(null, 0, null, true);
        QueueNoticeCheck();
    }

    private void NoticeRowSized(object sender, SizeChangedEventArgs e)
    {
        var row = (Grid)sender;
        bool narrow = e.NewSize.Width < 460;
        var actions = (StackPanel)row.Children[2];
        Grid.SetColumnSpan((StackPanel)row.Children[1], narrow ? 2 : 1);
        Grid.SetRow(actions, narrow ? 1 : 0);
        Grid.SetColumn(actions, narrow ? 1 : 2);
        Grid.SetColumnSpan(actions, narrow ? 2 : 1);
        row.RowSpacing = narrow ? 6 : 0;
    }

    private void NoticeListLoaded(object sender, RoutedEventArgs e)
    {
        if (_noticeScroll != null) _noticeScroll.ViewChanged -= NoticeScrolled;
        _noticeScroll = MainWindow.FindScrollViewer(Notices);
        if (_noticeScroll != null) _noticeScroll.ViewChanged += NoticeScrolled;
        QueueNoticeCheck();
    }

    private void NoticeScrolled(object? sender, ScrollViewerViewChangedEventArgs e) => QueueNoticeCheck();
    private void NoticeListSized(object sender, SizeChangedEventArgs e) => QueueNoticeCheck();

    private bool CanPageNotices => _notifications && _signedIn && _moreNotices && !_busy &&
        !_playbackActive && _lifetime != null && !Alert.IsOpen && Notices.IsLoaded;

    private void QueueNoticeCheck()
    {
        if (_noticeCheckQueued || !CanPageNotices) return;
        _noticeCheckQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _noticeCheckQueued = false;
            if (!CanPageNotices || _noticeScroll is not { ViewportHeight: > 0 } scroll) return;
            if (scroll.ScrollableHeight - scroll.VerticalOffset <= Math.Max(120, scroll.ViewportHeight * .25))
                _ = RefreshPage(append: true);
        });
    }

    private void FilterInbox()
    {
        var q = Search.Text.Trim();
        var visible = _inbox.Where(c => q == "" || c.Contains(q))
            .OrderByDescending(c => c.Pinned).ThenByDescending(c => c.PinnedAt)
            .ThenByDescending(c => c.Last).ToArray();
        _rows.Apply(visible);
        var selected = _current != null && _rows.Contains(_current) ? _current : null;
        if (Chats.SelectedItem != selected) Chats.SelectedItem = selected;
        NoChats.Visibility = Show(visible.Length == 0);
        NoChats.Text = q != "" ? "没有匹配的会话" : "暂无私信";
        int unread = _inbox.Sum(c => c.Unread);
        ChatCount?.Invoke(unread);
    }

    private void LayoutChanged(object sender, SizeChangedEventArgs e) => LayoutInbox();

    private void LayoutInbox()
    {
        if (LeftColumn == null) return;
        var compact = Root.ActualWidth < 680;
        LeftColumn.Width = new GridLength(compact ? 0 : Math.Clamp(Root.ActualWidth * .32, 252, 360));
        Grid.SetColumnSpan(Sidebar, compact ? 2 : 1);
        Grid.SetColumn(ConversationPane, compact ? 0 : 1);
        Grid.SetColumnSpan(ConversationPane, compact ? 2 : 1);
        Sidebar.Visibility = Show(!compact || _current == null);
        ConversationPane.Visibility = Show(!compact || _current != null);
        Back.Visibility = Show(compact);
    }

    private void MarkViewed(Conversation chat)
    {
        _readAt[chat.ID] = chat.Last > DateTimeOffset.UtcNow ? chat.Last : DateTimeOffset.UtcNow;
        chat.Unread = 0;
    }

    private readonly DispatcherTimer _stampTimer = new();

    private void RefreshThreadStamps(List<ChatMessage>? messages)
    {
        _stampTimer.Stop();
        if (messages is not { Count: > 0 }) return;
        _stampTimer.Interval = ChatMessage.UpdateStamps(messages, DateTimeOffset.Now) + TimeSpan.FromMilliseconds(50);
        _stampTimer.Start();
    }

    private void BindThread(List<ChatMessage>? messages)
    {
        RefreshThreadStamps(messages);
        Thread.ItemsSource = messages;
    }

    private void SetCurrent(Conversation? chat, bool preservePosition = false)
    {
        bool updating = preservePosition && chat != null && chat.ID == _current?.ID;
        double? offset = updating && MainWindow.FindScrollViewer(Thread) is { } scroll &&
            scroll.ScrollableHeight - scroll.VerticalOffset > 36 ? scroll.VerticalOffset : null;
        if (_current is { } old)
        {
            if (Draft.Text.Length > 0) _drafts[old.ID] = Draft.Text;
            else _drafts.Remove(old.ID);
        }
        _current = chat;
        PeerSpark.Content = chat;
        ConversationChanged?.Invoke(chat);
        ThreadPane.Visibility = Show(chat != null);
        ChooseChat.Visibility = Show(chat == null);
        // Only incoming group messages carry an individual sender in the inbox.
        if (chat?.Msgs is { } messages)
            foreach (var message in messages)
                message.Portrait = message.Mine ? _me : chat.Group ? message.Sender : chat.Peer;
        BindThread(chat?.Msgs);
        if (!updating)
        {
            Draft.Text = chat == null ? "" : _drafts.GetValueOrDefault(chat.ID, "");
            Draft.SelectionStart = Draft.Text.Length;
        }
        UpdateAttachment();
        LayoutInbox();
        if (chat == null) return;
        if (SmileCatalog != null && !_stickerCache.ContainsKey(0)) _ = SmileCatalog();
        MarkViewed(chat);
        PeerName.Text = chat.Name;
        Peer.IsEnabled = chat.Peer.ID != "";
        if (chat.Msgs?.LastOrDefault() is not { } last) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_current != chat) return;
            // The first selection makes the pane visible. Realize the viewport before
            // asking the virtualized list to measure its last (possibly very tall) row.
            Thread.UpdateLayout();
            if (offset is double y && MainWindow.FindScrollViewer(Thread) is { } prior)
            {
                prior.ChangeView(null, Math.Min(y, prior.ScrollableHeight), null, true);
                return;
            }
            Thread.ScrollIntoView(last, ScrollIntoViewAlignment.Leading);
            Thread.UpdateLayout();
            if (MainWindow.FindScrollViewer(Thread) is { } viewer)
                viewer.ChangeView(null, viewer.ScrollableHeight, null, true);
        });
    }

    private void SelectChat(object sender, ItemClickEventArgs e) => SelectVisibleChat(e?.ClickedItem);

    private Conversation? FindVisibleChat(object? item)
    {
        if (_lifetime == null || _notifications || !_signedIn || _profile != Api.Profile ||
            item is not Conversation { ID.Length: > 0, Peer: not null } row) return null;
        var target = _rows.FirstOrDefault(c => c.ID == row.ID);
        return target != null && target.Peer.ID == row.Peer.ID && target.Group == row.Group ? target : null;
    }

    private void SelectVisibleChat(object? item)
    {
        // A recycled row can disappear or be replaced while the pointer is down.
        if (FindVisibleChat(item) is not { } target || ReferenceEquals(target, _current)) return;
        bool changed = target.Unread != 0;
        SetCurrent(target);
        if (changed) ChatCount?.Invoke(_inbox.Sum(c => c.Unread));
    }

    private void BackClick(object sender, RoutedEventArgs e) { SetCurrent(null); Chats.SelectedItem = null; }

    private void SearchChanged(object sender, TextChangedEventArgs e) { if (_lifetime != null && !_notifications && _signedIn) FilterInbox(); }
    private void Login(object sender, RoutedEventArgs e) => Navigate?.Invoke("login", "");
    private void RefreshClick(object sender, RoutedEventArgs e) => _ = RefreshPage();
    private void PeerClick(object sender, RoutedEventArgs e) => GoToUser(_current?.Peer);
    private void OpenSender(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatMessage message }) return;
        if (message.Mine) Navigate?.Invoke("self", "");
        else GoToUser(message.Portrait);
    }
    private void OpenPerson(object sender, RoutedEventArgs e) => GoToUser(((sender as Button)?.DataContext as Notice)?.User);
    private void GoToUser(Person? person)
    {
        if (person is { ID.Length: > 0 }) Navigate?.Invoke("user", person.ID);
    }
    private void MessageRowSized(object sender, SizeChangedEventArgs e) =>
        FitMessage((Grid)sender, ((Grid)sender).DataContext as ChatMessage);

    private void MessageRowChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        FitMessage((Grid)sender, args.NewValue as ChatMessage);

    private static void FitMessage(Grid row, ChatMessage? message)
    {
        if (row.ActualWidth <= 0 || row.FindName("MessageBody") is not ContentPresenter body) return;
        double available = Math.Max(0, row.ActualWidth - 50); // avatar and gutters
        bool sticker = message is { HasSticker: true, Share.IsCard: false };
        body.Width = sticker ? Math.Min(available, 220) :
            message?.Share.IsCard == true ? Math.Min(available, 300) : double.NaN;
        body.Height = sticker ? body.Width : double.NaN;
    }

    private void ChatContext(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (sender is not Grid row || FindVisibleChat(row.DataContext) is not { } chat) return;
        bool wasPinned = chat.Pinned;
        var menu = new MenuFlyout();
        var pin = new MenuFlyoutItem
        {
            IsEnabled = !_pinning && (!_busy || _activePoll != null),
            Text = chat.Pinned ? "取消置顶" : "置顶",
            Icon = new FontIcon { Glyph = chat.Pinned ? "\uE77A" : "\uE718" }
        };
        var token = Lifetime;
        pin.Click += async (_, _) =>
        {
            if (token.IsCancellationRequested || _pinning || !_signedIn || (_busy && _activePoll == null)) return;
            var target = _inbox.FirstOrDefault(c => c.ID == chat.ID);
            if (target == null || target.Pinned != wasPinned || target.Peer.ID != chat.Peer.ID) return;
            bool on = !target.Pinned;
            _pinning = true;
            _activePoll?.Cancel();
            UpdateTools();
            try
            {
                var at = await Api.Call<ulong>("PinChat", new { id=target.ID, on }, token);
                if (token.IsCancellationRequested) return;
                target.Pinned = on;
                target.PinnedAt = on ? at : 0;
                _revision++;
                FilterInbox();
                if (on && Chats.Items.Contains(target)) Chats.ScrollIntoView(target);
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { Error(ex, on ? "置顶失败" : "取消置顶失败"); }
            catch (Exception) when (token.IsCancellationRequested) { }
            finally
            {
                if (!token.IsCancellationRequested) { _pinning = false; UpdateTools(); }
            }
        };
        menu.Items.Add(pin);
        AddSparkOption(menu, chat, token);
        args.Handled = true;
        if (args.TryGetPosition(row, out var point)) menu.ShowAt(row, point);
        else menu.ShowAt(row);
    }

    private void OpenShare(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatMessage m } || !m.Share.CanPlay ||
            Thread.ItemsSource is not IEnumerable<ChatMessage> messages) return;
        // Snapshot the displayed thread, not the inbox or a newer poll result.
        // A work can be shared multiple times; start at this exact message.
        var playable = messages.Where(x => !x.Tip && x.Share.CanPlay).ToArray();
        int index = Array.IndexOf(playable, m);
        if (index >= 0) PlayShare?.Invoke(playable.Select(x => x.Share).ToArray(), index);
    }
    private void OpenNotice(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Notice n } && n.VideoID != "")
            Navigate?.Invoke(n.Kind == 1 ? "comment" : "video", n.VideoID);
    }
    private void ShowLikers(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Notice { Others: { } others } } button) return;
        var menu = new MenuFlyout();
        foreach (var person in others)
        {
            var item = new MenuFlyoutItem { Text = person.Label };
            item.Click += (_, _) => GoToUser(person);
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }
}


