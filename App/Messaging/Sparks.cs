using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MyDouyin.Messaging;

namespace MyDouyin;

public sealed partial class MessagesView
{
    private readonly SparkRules _sparkRules = new(App.Folder);
    private CancellationTokenSource _sparkAccount = new();
    private bool _checkingSparks;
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

        var item = new ToggleMenuFlyoutItem { Text="自动续火花", IsChecked=rule.Enabled };
        string today = ChatSpark.ChinaDay(DateTimeOffset.UtcNow);
        ToolTipService.SetToolTip(item, rule.Attempt == today
            ? rule.Confirmed ? "今天已发送续火花表情，点亮状态以抖音为准" : "今天已尝试发送，请检查会话，不会重复发送"
            : "应用运行时，今日未点亮会自动发送一次[续火花吧]表情");
        item.Click += (_, _) =>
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
            SparkNotice?.Invoke(!item.IsChecked ? "已关闭自动续火花" :
                "已开启自动续火花，应用运行时每天最多发送一次。");
            // A menu may have been opened on a cached conversation. Recheck it first.
            if (item.IsChecked) _ = RefreshPage(poll:true);
        };
        menu.Items.Add(item);
    }

    // Use the same interactive sticker as the private-message picker. Only use
    // inline syntax if the official smile catalog actually lists that token.
    private async Task<Pending?> SparkEmoji(CancellationToken ct)
    {
        if (Environment.TickCount64 < _nextSparkLookup) return _sparkEmoji;
        _nextSparkLookup = Environment.TickCount64 + 300_000;
        _sparkEmoji = null;
        if (SmileCatalog != null)
        {
            var smiles = await SmileCatalog();
            ct.ThrowIfCancellationRequested();
            if (smiles.Any(s => s.Name == "[续火花吧]")) return _sparkEmoji = new Pending("[续火花吧]");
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
            var match = set.Items.FirstOrDefault(x => x.ID.Length != 0 && x.Name.Trim('[', ']') == name);
            if (match != null) return _sparkEmoji = new Pending(match.Name, StickerId: match.ID);
        }
        SparkNotice?.Invoke("抖音表情列表里没有续火花表情，本次未发送。");
        return null;
    }

    // Called only after a fresh inbox sync, including the existing background badge poll.
    private async Task CheckSparks()
    {
        DiagnosticsLog.Log($"spark.sync lit={_inbox.Count(c => c.Spark?.State == 1)} gray={_inbox.Count(c => c.Spark?.State == 2)} recover={_inbox.Count(c => c.Spark?.State == 3)}");
        if (_checkingSparks || _owner == "" || _profile != Api.Profile || _sending) return;
        var ct = _sparkAccount.Token;
        _checkingSparks = true;
        try
        {
            var today = ChatSpark.ChinaDay(DateTimeOffset.UtcNow);
            foreach (var chat in _inbox.ToArray())
            {
                if (ct.IsCancellationRequested || _profile != Api.Profile || _sending) return;
                if (chat.Spark?.State != 2) continue;
                var key = SparkRules.Key(_owner, chat);
                if (!_sparkRules.Due(key, chat, today)) continue;
                var emoji = await SparkEmoji(ct);
                if (emoji == null || ct.IsCancellationRequested || _profile != Api.Profile ||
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
                catch (Exception)
                {
                    if (!ct.IsCancellationRequested)
                        SparkNotice?.Invoke($"给 {chat.Name} 的续火花发送未确认，今天不会自动重发。");
                    return;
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
        finally { _checkingSparks = false; }
    }
}
