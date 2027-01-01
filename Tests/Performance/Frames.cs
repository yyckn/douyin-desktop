using System.Text;
using System.Text.Json;

namespace MyDouyin;

public sealed partial class MainWindow
{
    // Use many tiny reads, split multibyte characters and put multiple JSON
    // messages in the final read. Then keep the documents after buffer reuse.
    private sealed class FragmentStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, Position < 128 ? 1 : 1709)], token);
    }

    private static async Task CheckFraming()
    {
        var expected = new string('蓝', 355000) + "\n🙂";
        var content = "{\"id\":1,\"result\":\"回复\"}\n{\"id\":2,\"result\":\"" +
                      expected.Replace("\n","\\n") + "\"}\n{\"id\":3}\n{\"id\":4}\n";
        var frames = new List<JsonElement>();
        using var data = new FragmentStream(Encoding.UTF8.GetBytes(content));
        await foreach (var item in JsonFrames.Read(data)) frames.Add(item);
        if (frames.Count != 4 || frames[0].GetProperty("result").GetString() != "回复" ||
            frames[1].GetProperty("result").GetString() != expected ||
            !frames.Select(v => v.GetProperty("id").GetInt32()).SequenceEqual(new[] { 1, 2, 3, 4 }))
            throw new Exception("Damaged or missing JSON");
        using var truncated = new MemoryStream("{\"id\":5"u8.ToArray());
        try
        {
            await foreach (var _ in JsonFrames.Read(truncated)) { }
            throw new Exception("Truncated response went unnoticed");
        }
        catch (EndOfStreamException) { }
        using var invalid = new MemoryStream("{...}\n"u8.ToArray());
        try
        {
            await foreach (var _ in JsonFrames.Read(invalid)) { }
            throw new Exception("Invalid response went unnoticed");
        }
        catch (JsonException) { }
        Measurement.Mark("framingChecks", 6);
    }
}
