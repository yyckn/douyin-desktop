using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MyDouyin.Messaging;
using static MyDouyin.Messaging.Presentation;

namespace MyDouyin;

public sealed partial class MessagesView : UserControl
{
    public event Action<string, string>? Navigate;
    internal event Action<int>? ChatCount;
    internal event Action? NoticesSeen;

    internal async Task<int> CountIncoming(string owner, CancellationToken token)
    {
        if (owner != _owner) ResetAccount(owner);
        if (_since == default) _since = DateTimeOffset.UtcNow;
        var batch = await Api.Call<Conversation[]>("Chats",ct:token);
        token.ThrowIfCancellationRequested();
        if (_owner != owner) return 0;
        _hidden.RevealNew(batch.ToList());
        return batch.Where(c => c.ID != "" && !_hidden.IsHidden(c)).Sum(c =>
            c.Msgs?.Count(m => !m.Mine && !m.Tip && m.Time > _readAt.GetValueOrDefault(c.ID,_since)) ?? 0);
    }

    private readonly HiddenConversations _hidden = new();
    private readonly Dictionary<string, DateTimeOffset> _readAt = [];
    private readonly List<Notice> _notices = [];
    private readonly ObservableCollection<Notice> _visible = [];
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(40) };
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _activePoll;
    private bool _playbackActive;
    private List<Conversation> _inbox = [];
    private Conversation? _current;
    private DateTimeOffset _since;
    private string _owner = "";
    private Person _me = new();
    private int _page;
    private bool _notifications, _busy, _sending, _signedIn;
    private CancellationToken Lifetime => _lifetime?.Token ?? new CancellationToken(true);

    public MessagesView()
    {
        InitializeComponent();
        Draft.TextCompositionStarted += (_, _) => _composing = true;
        Draft.TextCompositionEnded += (_, _) => _composing = false;
        Draft.LostFocus += (_, _) => _composing = false;
        Notices.ItemsSource = _visible;
        NoticeFilter.SelectedIndex = 0;
        _poll.Tick += (_, _) =>
        {
            if (!_playbackActive && !_busy && !_sending && !_notifications && _signedIn && !Alert.IsOpen)
                _ = RefreshPage(poll: true);
        };
        Unloaded += (_, _) => Stop();
    }

    public void Open(bool notifications)
    {
        Stop();
        _lifetime = new();
        _notifications = notifications;
        Heading.Text = notifications ? "互动消息" : "私信";
        SignInHint.Text = notifications ? "登录后查看通知" : "登录后查看私信";
        Search.Text = "";
        Reveal.IsChecked = false;
        NoChats.Visibility = NoNotices.Visibility = Visibility.Collapsed;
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
    }

    public void Stop()
    {
        _poll.Stop();
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _activePoll = null;
        _playbackActive = false;
        _busy = _sending = _signedIn = false;
        _page = 0;
        SetCurrent(null);
        _inbox.Clear();
        _notices.Clear();
        _visible.Clear();
        _drafts.Clear();
        _attachments.Clear();
        Choices.ItemsSource = Chats.ItemsSource = null;
        Picker.Hide();
        Inbox.Visibility = Notifications.Visibility = SignIn.Visibility = Visibility.Collapsed;
        Alert.IsOpen = false;
        UpdateTools();
    }

    private void UpdateTools()
    {
        Activity.Visibility = Show(_busy || _sending);
        Refresh.IsEnabled = !_busy && !_sending;
        More.IsEnabled = MarkRead.IsEnabled = !_busy;
        MarkRead.Visibility = NoticeFilter.Visibility = Show(_notifications && _signedIn);
        Sidebar.IsHitTestVisible = Composer.IsHitTestVisible = Chats.IsEnabled = Reveal.IsEnabled = Face.IsEnabled = HideChat.IsEnabled = Back.IsEnabled = !_sending;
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

    private async Task RefreshPage(bool append = false, bool mark = false, bool poll = false)
    {
        if (_busy || _sending || _lifetime == null) return;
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
                var batch = await Api.Call<Notice[]>(mark ? "NoticesRead" : "Notices", new { page }, ct);
                if (ct.IsCancellationRequested) return;
                if (mark) NoticesSeen?.Invoke();
                if (!append)
                {
                    _notices.Clear();
                    _visible.Clear();
                }
                var ids = _notices.Select(n => n.ID).ToHashSet();
                var added = batch.Where(n => n.ID == "" || ids.Add(n.ID)).ToList();
                _notices.AddRange(added);
                _page = page + 1;
                ApplyFilter(added);
                More.Visibility = Show(added.Count > 0);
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
                    var index = Array.FindIndex(batch, c => c.ID == open.ID);
                    if (index < 0) batch = [.. batch, open];
                    else if (batch[index].Last < open.Last) batch[index] = open;
                }
                _inbox = batch.Where(c => c.ID != "").ToList();
                _hidden.RevealNew(_inbox);
                foreach (var chat in _inbox)
                {
                    var since = _readAt.GetValueOrDefault(chat.ID, _since);
                    chat.Unread = chat.Msgs?.Count(m => !m.Mine && !m.Tip && m.Time > since) ?? 0;
                }
                if (_current != null)
                {
                    var now = _inbox.FirstOrDefault(c => c.ID == _current.ID);
                    if (now != null && now.Last == _current.Last && now.Msgs?.Count == _current.Msgs?.Count && poll)
                    {
                        MarkViewed(now);
                        _current = now;
                    }
                    else SetCurrent(now);
                }
                FilterInbox();
                if (!_playbackActive) _poll.Start();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { Error(ex,automatic:!poll); }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally
        {
            // A paused poll releases the busy state. A previous page must not change a new session.
            if (!lifetime.IsCancellationRequested)
            {
                _activePoll = null;
                _busy = false;
                UpdateTools();
            }
        }
    }

    private void ResetAccount(string owner)
    {
        _owner = owner;
        _me = new();
        _hidden.Owner = owner;
        _since = default;
        _readAt.Clear();
        _inbox.Clear();
        SetCurrent(null);
        _drafts.Clear();
        _attachments.Clear();
        Chats.ItemsSource = null;
    }

    private void ApplyFilter(IEnumerable<Notice> added)
    {
        foreach (var n in added)
            if (NoticeFilter.SelectedIndex <= 0 || n.Kind == NoticeFilter.SelectedIndex) _visible.Add(n);
        NoNotices.Visibility = Show(_visible.Count == 0);
    }

    private void FilterNotices(object sender, SelectionChangedEventArgs e)
    {
        _visible.Clear();
        ApplyFilter(_notices);
    }

    private void FilterInbox()
    {
        bool hidden = Reveal.IsChecked == true;
        var q = Search.Text.Trim();
        var visible = _inbox.Where(c => _hidden.IsHidden(c) == hidden && (q == "" || c.Contains(q))).ToArray();
        Chats.ItemsSource = visible;
        Chats.SelectedItem = _current;
        NoChats.Visibility = Show(visible.Length == 0);
        NoChats.Text = q != "" ? "没有匹配的会话" : hidden ? "暂无已隐藏的会话" : "暂无私信";
        int unread = _inbox.Where(c => !_hidden.IsHidden(c)).Sum(c => c.Unread);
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

    private void SetCurrent(Conversation? chat)
    {
        if (_current is { } old)
        {
            if (Draft.Text.Length > 0) _drafts[old.ID] = Draft.Text;
            else _drafts.Remove(old.ID);
        }
        _current = chat;
        ThreadPane.Visibility = Show(chat != null);
        ChooseChat.Visibility = Show(chat == null);
        // Only incoming group messages carry an individual sender in the inbox.
        if (chat?.Msgs is { } messages)
            foreach (var message in messages)
                message.Portrait = message.Mine ? _me : chat.Group ? message.Sender : chat.Peer;
        Thread.ItemsSource = chat?.Msgs;
        Draft.Text = chat == null ? "" : _drafts.GetValueOrDefault(chat.ID, "");
        Draft.SelectionStart = Draft.Text.Length;
        UpdateAttachment();
        LayoutInbox();
        if (chat == null) return;
        MarkViewed(chat);
        PeerName.Text = chat.Name;
        Peer.IsEnabled = chat.Peer.ID != "";
        var help = _hidden.IsHidden(chat) ? "恢复会话" : "隐藏会话（有新消息时恢复）";
        ToolTipService.SetToolTip(HideChat, help);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HideChat, help);
        if (chat.Msgs?.LastOrDefault() is { } last)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_current == chat) Thread.ScrollIntoView(last, ScrollIntoViewAlignment.Default);
            });
    }

    private void SelectChat(object sender, ItemClickEventArgs e)
    {
        var target = (Conversation)e.ClickedItem;
        bool changed = target.Unread != 0;
        SetCurrent(target);
        if (changed) FilterInbox();
    }

    private void BackClick(object sender, RoutedEventArgs e) { SetCurrent(null); Chats.SelectedItem = null; }
    private void HideClick(object sender, RoutedEventArgs e)
    {
        if (_current is not { } c) return;
        _hidden.Set(c, !_hidden.IsHidden(c));
        SetCurrent(null);
        FilterInbox();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) { if (_lifetime != null && !_notifications) FilterInbox(); }
    private void ToggleHidden(object sender, RoutedEventArgs e) { SetCurrent(null); FilterInbox(); }
    private void Login(object sender, RoutedEventArgs e) => Navigate?.Invoke("login", "");
    private void RefreshClick(object sender, RoutedEventArgs e) => _ = RefreshPage();
    private void ReadNotices(object sender, RoutedEventArgs e) => _ = RefreshPage(mark: true);
    private void MoreNotices(object sender, RoutedEventArgs e) => _ = RefreshPage(append: true);
    private void PeerClick(object sender, RoutedEventArgs e) => GoToUser(_current?.Peer);
    private void OpenSender(object sender, RoutedEventArgs e) => GoToUser(((sender as Button)?.DataContext as ChatMessage)?.Sender);
    private void OpenPerson(object sender, RoutedEventArgs e) => GoToUser(((sender as Button)?.DataContext as Notice)?.User);
    private void GoToUser(Person? person)
    {
        if (person is { ID.Length: > 0 }) Navigate?.Invoke("user", person.ID);
    }
    private void OpenShare(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatMessage m } && m.Share.ID != "")
            Navigate?.Invoke(m.Share.Comment != "" ? "comment" : "video", m.Share.ID);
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


