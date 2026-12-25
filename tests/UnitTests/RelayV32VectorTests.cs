using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-592: the desktop's half of frames-v32 (the account's colour on the `usage` frame), pinned against the committed
/// frames-v32-vectors.json, whose independent check is Orbweaver-Mobile's check_v32_vectors.py. The copy is pinned by its git
/// blob hash, 0986240cd08de02da20df454d1e0a13f0ef20805, read from Orbweaver-Mobile #225 at 725c6cfd9 (see SOURCE.md); the
/// first test fails if the committed bytes are not that blob. Every frame is rebuilt from its accounts through RelayUsage.Frame
/// and must equal the phone's plaintext byte for byte, every string in the grammar table is sent only if the phone would use
/// it, and both sealed usage boxes open under session-vectors.json's epoch-0 key, re-seal to the same bytes, carry the ck the
/// desktop derives for usage, and hold exactly what RelayUsage.Frame writes. The grammar table's non-string values cannot reach
/// the desktop's string field, the merge table is the phones' to prove and the blindness table the relay's; none is read.
/// </summary>
public class RelayV32VectorTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", name);

    private static readonly JsonElement V = JsonDocument.Parse(File.ReadAllText(Fixture("frames-v32-vectors.json"))).RootElement;
    private static readonly JsonElement Session = JsonDocument.Parse(File.ReadAllText(Fixture("session-vectors.json"))).RootElement;

    private const string PinnedBlob = "0986240cd08de02da20df454d1e0a13f0ef20805";

    // git's blob hash: sha1 over "blob <length>\0" and the bytes, the same id
    // `git hash-object` prints and GitHub shows for the file at any commit.
    [Fact]
    public void The_copy_is_the_pinned_blob()
    {
        var bytes = File.ReadAllBytes(Fixture("frames-v32-vectors.json"));
        var header = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
        var blob = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData([.. header, .. bytes]));
        Assert.Equal(PinnedBlob, blob);
    }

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

    // ---- the sealed usage boxes ---------------------------------------------------------------

    [Theory]
    [InlineData("usage_color", true)]
    [InlineData("usage_no_color", false)]
    public void The_sealed_usage_boxes_open_reseal_and_hold_what_the_desktop_writes(string name, bool coloured)
    {
        var sealedBoxes = V.GetProperty("sealed");
        var box = sealedBoxes.GetProperty(name);
        var key = Convert.FromHexString(Session.GetProperty("epoch_keys").EnumerateArray().First(k => k.GetProperty("epoch").GetInt32() == 0).GetProperty("key").GetString()!);
        string Str(string field) => box.GetProperty(field).GetString()!;

        var aad = Convert.FromHexString(Str("aad"));
        Assert.Equal(Aad(Str("from"), Str("to"), Str("class")), aad);
        var plaintext = Str("plaintext");
        Assert.Equal(box.GetProperty("plaintext_bytes").GetInt32(), Encoding.UTF8.GetByteCount(plaintext));
        Assert.Equal(plaintext, Encoding.UTF8.GetString(Open(key, Str("ct"), aad, DesktopToPhone)!));
        Assert.Equal(Str("ct"), Seal(key, Convert.FromHexString(Str("nonce")), Encoding.UTF8.GetBytes(plaintext), aad));

        // The ck the desktop seals every usage frame under.
        Assert.Equal(Str("ck"), Ck(Convert.FromHexString(Session.GetProperty("ck_key").GetString()!), RelayLink.UsageCk));
        Assert.Equal(sealedBoxes.GetProperty("ck_usage").GetString(), Str("ck"));

        // The plaintext is what RelayUsage writes for the accounts in it.
        var accounts = JsonDocument.Parse(plaintext).RootElement.GetProperty("accounts").EnumerateArray().Select(From).ToList();
        Assert.Equal(plaintext, RelayUsage.Frame(accounts));
        Assert.Equal(coloured, plaintext.Contains("\"color\":", StringComparison.Ordinal));
    }
}
