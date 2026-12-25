using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-592: the desktop's half of frames-v32 (the account's colour on the `usage` frame), pinned against the committed
/// frames-v32-vectors.json, whose independent check is Orbweaver-Mobile's check_v32_vectors.py. Every frame is rebuilt from
/// its accounts through RelayUsage.Frame and must equal the phone's plaintext byte for byte, and every string in the grammar
/// table is sent only if the phone would use it. The table's non-string values cannot reach the desktop's string field, and
/// the merge table is the phones' to prove; neither is read.
/// </summary>
public class RelayV32VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v32-vectors.json"))).RootElement;

    private static IEnumerable<JsonElement> Frames => V.GetProperty("frames").EnumerateArray();

    public static TheoryData<string> FrameNames()
    {
        var data = new TheoryData<string>();
        foreach (var f in Frames) data.Add(f.GetProperty("name").GetString()!);
        return data;
    }

    public static TheoryData<string, bool> StringGrammar()
    {
        var data = new TheoryData<string, bool>();
        foreach (var g in V.GetProperty("grammar").EnumerateArray())
            if (g.GetProperty("value").ValueKind == JsonValueKind.String)
                data.Add(g.GetProperty("value").GetString()!, g.GetProperty("used").GetBoolean());
        return data;
    }

    [Fact]
    public void The_vectors_are_version_32_and_color_is_the_last_key()
    {
        Assert.Equal(32, V.GetProperty("version").GetInt32());
        Assert.Equal("color", V.GetProperty("account_order").EnumerateArray().Last().GetString());
    }

    private static string? S(JsonElement a, string name) => a.TryGetProperty(name, out var v) ? v.GetString() : null;
    private static long? N(JsonElement a, string name) => a.TryGetProperty(name, out var v) ? v.GetInt64() : null;

    private static RelayUsage.Account From(JsonElement a) => new(
        S(a, "name")!, S(a, "cli")!, S(a, "plan")!,
        (int?)N(a, "window_5h_pct"), N(a, "resets_at"), (int?)N(a, "weekly_pct"), N(a, "weekly_resets_at"), N(a, "as_of")!.Value, true,
        AccountId: S(a, "account_id"), DisplayName: S(a, "display_name"), Initials: S(a, "initials"),
        IconHash: S(a, "icon_hash"), OverrideUpdatedAt: N(a, "override_updated_at"), Color: S(a, "color"));

    [Theory]
    [MemberData(nameof(FrameNames))]
    public void Every_frame_is_rebuilt_byte_for_byte(string name)
    {
        var frame = Frames.First(f => f.GetProperty("name").GetString() == name);
        var accounts = frame.GetProperty("accounts").EnumerateArray().Select(From).ToList();

        Assert.Equal(frame.GetProperty("plaintext").GetString(), RelayUsage.Frame(accounts));
    }

    [Theory]
    [MemberData(nameof(StringGrammar))]
    public void The_desktop_sends_a_colour_only_when_the_phone_would_use_it(string value, bool used)
    {
        Assert.Equal(used, RelayUsage.IsColor(value));
    }

    // What the desktop actually emits for every colour a profile or account can
    // be given meets that grammar.
    [Fact]
    public void Every_offered_colour_is_sent_in_the_phones_grammar()
    {
        foreach (var name in ClaudeDesktopColors.Names)
            Assert.True(RelayUsage.IsColor(ClaudeDesktopColors.HashHexOf(name)), name);
    }
}
