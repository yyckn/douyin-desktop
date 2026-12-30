using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MyDouyin.Messaging;

namespace MyDouyin;

public sealed partial class MessagesView
{
    private readonly SparkRules _sparkRules = new(App.Folder);
    private CancellationTokenSource _sparkAccount = new();
    private bool _checkingSparks, _pendingSparkCheck;
    private long _nextSparkLookup;
    private Pending? _sparkEmoji;
    internal event Action<string>? SparkNotice;

    private void ResetSparkAccount()
    {
        _sparkAccount.Cancel();
        _sparkAccount.Dispose();
        _sparkAccount = new();
        _nextSparkLookup = 0;
        _sparkEmoji = null;
    }

    // Startup uses the existing inbox/badge sync. The day boundary must also work
    // when playback has suspended the normal private-message timer.
    internal async Task WatchSparkDays(string owner, CancellationToken token)
    {
        var day = ChatSpark.ChinaDay(DateTimeOffset.UtcNow);
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ChatSpark.NextDayCheck(DateTimeOffset.UtcNow), token);
                var now = ChatSpark.ChinaDay(DateTimeOffset.UtcNow);
                if (now == day) continue;
                if (_sparkRules.HasEnabled)
                {
                    DiagnosticsLog.Log("spark.refresh reason=midnight");
                    await RefreshSparkInbox(owner, token);
                }
                day = now;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { DiagnosticsLog.Log($"spark.refresh result={DiagnosticsLog.Outcome(ex)}"); }
        }
    }

    private async Task RefreshSparkInbox(string owner, CancellationToken token)
    {
        while (_busy || _sending || _pinning)
            await Task.Delay(500, token);
        token.ThrowIfCancellationRequested();
        if (owner == "" || owner != _owner || _profile != Api.Profile) return;
        if (_lifetime != null && !_notifications)
            await RefreshPage(poll:true);
        else
            await CountIncoming(owner, token);
    }

    private void AddSparkOption(MenuFlyout menu, Conversation chat, CancellationToken token)
    {
        var key = SparkRules.Key(_owner, chat);
        if (key == "" || !_signedIn || _profile != Api.Profile) return;
        SparkRules.Rule rule;
        try { rule = _sparkRules.Get(key); }
        catch (Exception)
        {
            menu.Items.Add(new MenuFlyoutItem { Text="无法读取自动续火花设置", IsEnabled=false });
            return;
        }

        var item = new ToggleMenuFlyoutItem
        {
            Text="自动续火花", IsChecked=rule.Enabled,
            Icon=(PathIcon)((DataTemplate)Resources["SparkMenuIcon"]).LoadContent()
        };
        string today = ChatSpark.ChinaDay(DateTimeOffset.UtcNow);
        ToolTipService.SetToolTip(item, SparkStatus(key,chat,today) ??
            "今日未点亮时自动发送一次续火花表情，找不到表情时发送 [续火花吧] 原文");
        item.Click += async (_, _) =>
        {
            if (token.IsCancellationRequested || _profile != Api.Profile || key != SparkRules.Key(_owner,chat)) return;
            try
            {
                var latest = _sparkRules.Get(key);
                _sparkRules.Set(key, latest with { Enabled=item.IsChecked });
            }
            catch (Exception)
            {
                SparkNotice?.Invoke("保存自动续火花设置失败，设置未更改。");
                return;
            }
            UpdateSparkBadge(chat);
            if (!item.IsChecked) { SparkNotice?.Invoke("已关闭自动续火花"); return; }
            SparkNotice?.Invoke("已开启自动续火花，每天最多一次，找不到表情时发送 [续火花吧] 原文。");
            var ct = _sparkAccount.Token;
            try
            {
                // Don't send from the cached menu snapshot or drop a toggle during a poll.
                await RefreshSparkInbox(_owner, ct);
                if (ct.IsCancellationRequested || token.IsCancellationRequested || !_sparkRules.Get(key).Enabled) return;
                var latest = _inbox.FirstOrDefault(c => c.ID == chat.ID);
                if (latest != null && SparkStatus(key,latest,ChatSpark.ChinaDay(DateTimeOffset.UtcNow)) is string status)
                    SparkNotice?.Invoke(status);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                DiagnosticsLog.Log($"spark.refresh result={DiagnosticsLog.Outcome(ex)}");
                SparkNotice?.Invoke("暂时无法刷新火花状态，稍后将自动检查。");
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
        };
        menu.Items.Add(item);
    }

    private void UpdateSparkBadge(Conversation chat)
    {
        var today = ChatSpark.ChinaDay(DateTimeOffset.UtcNow);
        bool pending = false;
        if (chat.Spark?.Day != today)
        {
            var key = SparkRules.Key(_owner,chat);
            try { pending = key != "" && _sparkRules.Get(key).Enabled; }
            catch (Exception ex) { DiagnosticsLog.Log($"spark.badge result={DiagnosticsLog.Outcome(ex)}"); }
        }
        chat.UpdateSparkBadge(today,pending);
    }

    private string? SparkStatus(string key, Conversation chat, string day) =>
        _sparkRules.Evaluate(key, chat, day) switch
        {
            SparkRules.Decision.AlreadyAttempted => _sparkRules.Get(key).Confirmed
                ? "今天已发送续火花消息，点亮状态以抖音为准。" : "今天已经尝试发送，不会重复发送。",
            SparkRules.Decision.Manual => "今天已发过续火花消息，不再自动发送。",
            SparkRules.Decision.Exchanged => "今天双方已互发消息，不再自动发送。火花状态以抖音为准。",
            SparkRules.Decision.CountOnly => "抖音仅返回了连续互动天数，今日火花状态待同步，暂不发送。",
            SparkRules.Decision.Lit => "今天已点亮火花，无需发送。",
            SparkRules.Decision.Recovery => "火花待重燃，本次不自动发送。",
            SparkRules.Decision.Unknown => "未获取到今天的火花状态，暂不发送。",
            _ => null
        };

    private const string SparkText = "[续火花吧]";

    private async Task<Pending> SparkEmoji(CancellationToken ct)
    {
        if (_sparkEmoji != null && Environment.TickCount64 < _nextSparkLookup) return _sparkEmoji;
        Pending? emoji = null;
        try { emoji = await FindSparkEmoji(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            DiagnosticsLog.Log($"spark.lookup result={DiagnosticsLog.Outcome(ex)}");
        }
        ct.ThrowIfCancellationRequested();
        // This fallback applies only BEFORE submission, never after a failed acknowledgement.
        DiagnosticsLog.Log(emoji == null ? "spark.lookup mode=text" :
            emoji.StickerId.Length > 0 ? "spark.lookup mode=sticker" : "spark.lookup mode=inline");
        _nextSparkLookup = Environment.TickCount64 + 300_000;
        return _sparkEmoji = emoji ?? new Pending(SparkText);
    }

    private async Task<Pending?> FindSparkEmoji(CancellationToken ct)
    {
        if (SmileCatalog != null)
        {
            var smiles = await SmileCatalog();
            ct.ThrowIfCancellationRequested();
            if (smiles.Any(s => s.Name == SparkText)) return new Pending(SparkText);
        }
        var set = _stickerCache.GetValueOrDefault(1);
        if (set == null || Environment.TickCount64 >= set.ExpiresAt)
        {
            set = await FetchStickers(1, null, ct);
            ct.ThrowIfCancellationRequested();
            _stickerCache[1] = set;
        }
        foreach (var name in new[] { "续火花吧", "续火花" })
        {
            var match = set.Items.FirstOrDefault(x => x.ID.Length != 0 && x.Name.Trim().Trim('[', ']') == name);
            if (match != null) return new Pending(match.Name, StickerId: match.ID);
        }
        return null;
    }

    // Called only after a fresh inbox sync, including the existing background badge poll.
    private async Task CheckSparks()
    {
        if (_checkingSparks) { _pendingSparkCheck = true; return; }
        if (_owner == "" || _profile != Api.Profile || _sending) return;
        var ct = _sparkAccount.Token;
        _checkingSparks = true;
        try
        {
            var today = ChatSpark.ChinaDay(DateTimeOffset.UtcNow);
            if (!_sparkRules.HasEnabled) return;
            var due = new List<(Conversation Chat, string Key)>();
            var counts = new Dictionary<SparkRules.Decision, int>();
            foreach (var chat in _inbox)
            {
                var key = SparkRules.Key(_owner, chat);
                var decision = _sparkRules.Evaluate(key, chat, today);
                if (decision == SparkRules.Decision.Disabled) continue;
                counts[decision] = counts.GetValueOrDefault(decision) + 1;
                if (decision == SparkRules.Decision.Due) due.Add((chat,key));
            }
            DiagnosticsLog.Log($"spark.sync lit={_inbox.Count(c => c.Spark?.State == 1)} progress={_inbox.Count(c => c.Spark?.Progress == true)} " +
                $"gray={_inbox.Count(c => c.Spark is { State: 2, Progress: false })} enabled={counts.Values.Sum()} " +
                string.Join(" ", counts.Select(pair => $"{pair.Key}={pair.Value}")));
            foreach (var (chat,key) in due)
            {
                if (ct.IsCancellationRequested || _profile != Api.Profile || _sending) return;
                var emoji = await SparkEmoji(ct);
                if (ct.IsCancellationRequested || _profile != Api.Profile ||
                    _sending || today != ChatSpark.ChinaDay(DateTimeOffset.UtcNow)) return;
                if (_cachedAt is not long synced || Environment.TickCount64 - synced > 120_000) return;
                if (!_inbox.Contains(chat) || !_sparkRules.Reserve(key, chat, today)) continue;
                var id = chat.ID;
                ChatMessage sent;
                try
                {
                    sent = emoji.StickerId.Length > 0
                        ? await Api.Call<ChatMessage>("SendAttachment", new { id, emoji.StickerId }, ct)
                        : await Api.Call<ChatMessage>("SendDirectMessage", new { id, text=emoji.Name }, ct);
                    ct.ThrowIfCancellationRequested();
                    if (sent == null) throw new InvalidOperationException();
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;
                    DiagnosticsLog.Log($"spark.send result={DiagnosticsLog.Outcome(ex)}");
                    SparkNotice?.Invoke($"给 {chat.Name} 的续火花发送未确认，今天不会自动重发。");
                    continue;
                }
                _sparkRules.Set(key, _sparkRules.Get(key) with { Confirmed=true });
                DiagnosticsLog.Log("spark.send result=confirmed");
                var current = _inbox.FirstOrDefault(c => c.ID == id);
                if (current == null || !ReferenceEquals(current, chat)) continue;
                sent.Mine = true;
                if (sent.Time == default) sent.Time = DateTimeOffset.UtcNow;
                (current.Msgs ??= []).Add(sent);
                if (_lifetime == null || _notifications) continue;
                if (_current == current)
                {
                    sent.Portrait = _me;
                    Thread.ItemsSource = null;
                    Thread.ItemsSource = current.Msgs;
                    Thread.ScrollIntoView(sent);
                }
                FilterInbox();
            }
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            DiagnosticsLog.Log($"spark.check result={DiagnosticsLog.Outcome(ex)}");
            SparkNotice?.Invoke("自动续火花暂不可用，请检查表情加载及本地设置。");
        }
        finally
        {
            _checkingSparks = false;
            if (_pendingSparkCheck)
            {
                _pendingSparkCheck = false;
                _ = CheckSparks();
            }
        }
    }
}
