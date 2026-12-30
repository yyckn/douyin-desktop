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

    public Rule Get(string key) => Read().GetValueOrDefault(key) ?? new();

    public void Set(string key, Rule rule)
    {
        if (key.Length == 0) throw new InvalidOperationException();
        var next = new Dictionary<string, Rule>(Read()) { [key] = rule };
        File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(next));
        File.Move(_path + ".tmp", _path, true);
        _rules = next;
    }

    public bool Due(string key, Conversation chat, string day)
    {
        if (key.Length == 0 || chat.Group || chat.Spark is not { State: 2 } spark || spark.Day != day) return false;
        var rule = Get(key);
        if (!rule.Enabled || string.CompareOrdinal(rule.Attempt, day) >= 0) return false;
        return chat.Msgs?.Any(m => m.Mine && !m.Tip && m.Time != default && ChatSpark.ChinaDay(m.Time) == day &&
            m.Text is "[续火花吧]" or "[续火花]" or "[表情] 续火花吧" or "[表情] 续火花" or "[表情] [续火花吧]" or "[表情] [续火花]") != true;
    }

    // Reserve before handing off to the IM service. A lost acknowledgement must not cause a retry.
    public bool Reserve(string key, Conversation chat, string day)
    {
        if (!Due(key, chat, day)) return false;
        Set(key, new(true, day));
        return true;
    }
}
