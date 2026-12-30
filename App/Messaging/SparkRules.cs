using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyDouyin.Messaging;

public sealed class ChatSpark
{
    public int Days { get; init; }
    public int State { get; init; }
    public string Day { get; init; } = "";
    public bool Progress { get; init; }

    // A two-way exchange prevents a redundant send. It does not establish
    // a streak by itself: only use it alongside today's server snapshot.
    internal bool ExchangedToday(Conversation chat, string day)
    {
        if (Day != day || State is not (2 or 4) || chat.Msgs == null) return false;
        bool mine = false, theirs = false;
        foreach (var m in chat.Msgs)
        {
            if (m.Tip || m.Time == default || ChinaDay(m.Time) != day) continue;
            if (m.Mine) mine = true;
            else theirs = true;
            if (mine && theirs) return true;
        }
        return false;
    }

    // Recheck the wall clock after sleep or clock changes without polling the network.
    internal static TimeSpan NextDayCheck(DateTimeOffset now)
    {
        var remaining = TimeSpan.FromDays(1) - now.ToOffset(TimeSpan.FromHours(8)).TimeOfDay;
        return remaining > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : remaining + TimeSpan.FromSeconds(1);
    }

    internal static string ChinaDay(DateTimeOffset at) =>
        at.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

// Only hashed account/contact keys and daily send decisions are persisted, never chat content.
internal sealed class SparkRules(string folder)
{
    internal sealed record Rule(bool Enabled = false, string Attempt = "", bool Confirmed = false);
    private readonly string _path = Path.Combine(folder, "spark-rules.json");
    private Dictionary<string, Rule>? _rules;

    private Dictionary<string, Rule> Read() => _rules ??= File.Exists(_path)
        ? JsonSerializer.Deserialize<Dictionary<string, Rule>>(File.ReadAllText(_path)) ?? throw new JsonException()
        : [];

    public static string Key(string owner, Conversation chat)
    {
        if (owner.Length == 0 || chat.Group || chat.ID.Length == 0 ||
            string.IsNullOrEmpty(chat.Peer.ID) || chat.Peer.ID == owner) return "";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{owner}\n{chat.Peer.ID}\n{chat.ID}")));
    }

    public bool HasEnabled => Read().Values.Any(rule => rule.Enabled);

    public Rule Get(string key) => Read().GetValueOrDefault(key) ?? new();

    public void Set(string key, Rule rule)
    {
        if (key.Length == 0) throw new InvalidOperationException();
        var next = new Dictionary<string, Rule>(Read()) { [key] = rule };
        File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(next));
        File.Move(_path + ".tmp", _path, true);
        _rules = next;
    }

    internal enum Decision { Disabled, AlreadyAttempted, Unknown, Lit, Recovery, Manual, Exchanged, CountOnly, Due }

    public Decision Evaluate(string key, Conversation chat, string day)
    {
        if (key.Length == 0 || chat.Group || !Get(key).Enabled) return Decision.Disabled;
        if (string.CompareOrdinal(Get(key).Attempt, day) >= 0) return Decision.AlreadyAttempted;
        if (chat.Spark is not { } spark || spark.Day != day) return Decision.Unknown;
        if (spark.State == 1) return Decision.Lit;
        if (spark.State == 3) return Decision.Recovery;
        if (spark.ExchangedToday(chat, day)) return Decision.Exchanged;
        if (spark.State == 4) return Decision.CountOnly;
        if (spark.State != 2) return Decision.Unknown;
        return chat.Msgs?.Any(m => m.Mine && !m.Tip && m.Time != default && ChatSpark.ChinaDay(m.Time) == day &&
            m.Text is "[续火花吧]" or "[续火花]" or "[表情] 续火花吧" or "[表情] 续火花" or "[表情] [续火花吧]" or "[表情] [续火花]") == true
            ? Decision.Manual : Decision.Due;
    }

    public bool Due(string key, Conversation chat, string day) => Evaluate(key, chat, day) == Decision.Due;

    // Reserve before handing off to the IM service. A lost acknowledgement must not cause a retry.
    public bool Reserve(string key, Conversation chat, string day)
    {
        if (!Due(key, chat, day)) return false;
        Set(key, new(true, day));
        return true;
    }
}
