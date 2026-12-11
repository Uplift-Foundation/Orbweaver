using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-552: the desk's half of frames-v25 (pictures on a Claude Code, Codex or Grok session's lines), replayed against
/// the committed frames-v25-vectors.json, copied from Orbweaver-Mobile feature/cli-session-pictures whose independent
/// check is check_v25_vectors.py. The backfill is built from parser-shaped turns by the shipped RelayCliPictures
/// lease, behind the shipped scope gate, and written by TranscriptWatch; every tail case is decided by the watcher's
/// every-row rule; the chat_image windows and the unknown_image refusal are written by the shipped frames; and every
/// sealed box is opened and written again under the ck the desk uses. The draw table is the phones' to prove and is not
/// read.
/// </summary>
public class RelayV25VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v25-vectors.json"))).RootElement;

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static string? Opt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string Compact(JsonElement e) => JsonSerializer.Serialize(e);
    private static string Norm(string json) => Compact(JsonDocument.Parse(json).RootElement);

    private static readonly JsonElement In = V.GetProperty("inputs");
    private static readonly string Session = Str(In, "session_id");
    private static readonly long T0 = In.GetProperty("t0").GetInt64();

    // The vectors' synthetic pictures, made by the recipe the file states.
    private static byte[] Picture(string name)
    {
        var p = In.GetProperty("pictures").GetProperty(name);
        var n = int.Parse(p.GetProperty("count").ToString()) / 32;
        var source = Str(p, "source");
        var label = source[(source.LastIndexOf("label ", StringComparison.Ordinal) + "label ".Length)..];
        return Enumerable.Range(0, n).SelectMany(i => SHA256.HashData(Encoding.UTF8.GetBytes($"{label}-{i}"))).ToArray();
    }

    [Fact]
    public void The_file_is_the_one_this_replay_was_written_for_and_its_pictures_are_the_recipe_it_states()
    {
        foreach (var section in new[] { "inputs", "window", "tails", "chat_image", "draw", "sealed" })
            Assert.True(V.TryGetProperty(section, out _), section);
        Assert.Equal(6, V.GetProperty("tails").GetArrayLength());
        Assert.Equal(11, V.GetProperty("sealed").GetProperty("boxes").GetArrayLength());
        foreach (var p in In.GetProperty("pictures").EnumerateObject())
        {
            var bytes = Picture(p.Name);
            Assert.Equal(int.Parse(p.Value.GetProperty("count").ToString()), bytes.Length);
            Assert.Equal(Str(p.Value, "sha256"), MusePictureOffer.HashOf(bytes));
        }
    }

    // ---- the backfill, from turns, through the lease and the scope gate ---------------------------------------------

    private sealed class Reader(FakeBrowseFileSystem fs) : IPeerFileSource
    {
        public PeerFileStat Stat(string canonical) =>
            fs.DirectoryExists(canonical) ? new PeerFileStat(PeerFileKind.Directory, 0, 0, false)
            : canonical.EndsWith(".png") ? new PeerFileStat(PeerFileKind.Regular, 1000, 1796025600000, false) : default;
        public Stream? Open(string canonical) => null;
    }

    [Fact]
    public void The_backfill_is_built_by_the_desk_from_the_parsers_turns_byte_for_byte()
    {
        var frame = V.GetProperty("window").GetProperty("frame");
        var lines = frame.GetProperty("lines").EnumerateArray().ToList();
        var reply = Str(lines[1], "text");
        const string A = "/Users/someone/Pictures/a.png";
        const string B = "/Users/someone/My Pictures/b.png";
        Assert.Contains(A, reply);
        Assert.Contains(B, reply);

        // The desk this backfill was offered by shares both folders; the picture a phone receives is the rendition the
        // encoder makes, which here is the vectors' bytes for each source.
        var fs = new FakeBrowseFileSystem("/Users/someone", false, ["/", "/Users"], [])
            .Add("/").Add("/Users").Add("/Users/someone").Add("/Users/someone/Pictures").Add(A, BrowseKind.File)
            .Add("/Users/someone/My Pictures").Add(B, BrowseKind.File);
        var env = new PeerFileEnv(new BrowseSettings(["/Users/someone/Pictures", "/Users/someone/My Pictures"], false), fs, new Reader(fs));
        var c = Picture("c");
        var pictures = new RelayCliPictures(new RelayCliPictures.Seams(new MusePictureOffer(),
            path => path == A ? Served(Picture("a")) : path == B ? Served(Picture("b")) : null,
            bytes => bytes.SequenceEqual(c) ? Served(c) : null));

        DateTimeOffset At(int s) => DateTimeOffset.FromUnixTimeSeconds(T0 + s);
        ChatTurn Turn(ChatRole role, string text, int s) => new() { Role = role, Text = text, IsComplete = true, At = At(s) };
        var turns = new List<ChatTurn>
        {
            Turn(ChatRole.User, Str(lines[0], "text"), 0),
            Turn(ChatRole.Assistant, reply, 5),
            new() { Role = ChatRole.Assistant, Text = "a.png", IsComplete = true, At = At(5), PicturePath = A, IsPicture = true },
            new() { Role = ChatRole.Assistant, Text = "b.png", IsComplete = true, At = At(5), PicturePath = B, IsPicture = true },
            Turn(ChatRole.System, Str(lines[4], "text"), 6),
            new() { Role = ChatRole.System, Text = "c.png", IsComplete = true, At = At(6), ImageBytes = c, IsPicture = true },
        };
        var wire = pictures.Watch(() => env, () => null).Lines(turns);
        Assert.Equal(Compact(frame), Norm(Assert.Single(TranscriptWatch.Backfill(Session, wire))));

        // And the same desk sharing nothing offers no path picture: those lines are not sent at all.
        var unshared = new PeerFileEnv(new BrowseSettings([], false), fs, new Reader(fs));
        var narrow = pictures.Watch(() => unshared, () => null).Lines(turns);
        Assert.Equal([null, null, null, Str(In.GetProperty("pictures").GetProperty("c"), "sha256")], narrow.Select(l => l.Img));
    }

    private static MusePictureOffer.Offered Served(byte[] bytes) => new(MusePictureOffer.HashOf(bytes), "image/jpeg", bytes);

    // ---- the tail rule, every row compared -----------------------------------------------------------------------

    private static TranscriptWatch.WireLine LineOf(JsonElement l) =>
        new(Str(l, "role"), Str(l, "text"), l.GetProperty("at").GetInt64(), l.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.True,
            false, Img: Opt(l, "img"));

    [Fact]
    public void Every_tail_case_is_the_windows_the_cli_watchers_rule_writes()
    {
        foreach (var c in V.GetProperty("tails").EnumerateArray())
        {
            var previous = c.GetProperty("previous").EnumerateArray().Select(LineOf).ToList();
            var rows = c.GetProperty("rows").EnumerateArray().Select(LineOf).ToList();
            var (change, from) = TranscriptWatch.DiffRows(previous, rows);
            var written = change switch
            {
                TranscriptWatch.Change.Reset => TranscriptWatch.Backfill(Session, rows, reset: true),
                TranscriptWatch.Change.Tail or TranscriptWatch.Change.Restate => TranscriptWatch.Tail(Session, rows, from),
                _ => [],
            };
            Assert.True(c.GetProperty("windows").EnumerateArray().Select(Compact).SequenceEqual(written.Select(Norm)), Str(c, "name"));
        }
    }

    // ---- chat_image -----------------------------------------------------------------------------------------------

    [Fact]
    public void The_chat_image_request_parses_and_its_windows_and_refusal_are_written_byte_for_byte()
    {
        var ci = V.GetProperty("chat_image");
        var a = Picture("a");
        var hash = MusePictureOffer.HashOf(a);
        Assert.Equal(new ChatImageRequest("r", hash), RelayRequests.Parse(JsonDocument.Parse(Str(ci, "request")).RootElement, "r"));
        Assert.Equal(ci.GetProperty("windows").EnumerateArray().Select(Compact), MusePictureFrames.Windows(hash, "image/jpeg", a).Select(Norm));

        var unknown = ci.GetProperty("unknown_image");
        var asked = RelayRequests.Parse(JsonDocument.Parse(Str(unknown, "request")).RootElement, "r");
        Assert.IsType<ChatImageRequest>(asked);
        var p = JsonDocument.Parse(Str(unknown, "plaintext")).RootElement;
        Assert.Equal(Str(unknown, "plaintext"), RelayReplies.Err(Str(p, "ref"), RelayReplies.UnknownImage));
    }

    // ---- the sealed boxes -----------------------------------------------------------------------------------------

    private static readonly JsonElement SealedIn = V.GetProperty("sealed").GetProperty("inputs");
    private static readonly byte[] Key = Convert.FromHexString(Str(SealedIn, "session_key_epoch0"));
    private static readonly byte[] CkKey = Convert.FromHexString(Str(SealedIn, "ck_key"));

    [Fact]
    public void Every_sealed_box_opens_and_is_written_again_by_the_desk_and_each_ck_is_the_one_the_desk_uses()
    {
        var desk = Str(SealedIn, "desktop_id");
        foreach (var box in V.GetProperty("sealed").GetProperty("boxes").EnumerateArray())
        {
            var name = Str(box, "name");
            var plaintext = Str(box, "plaintext");
            var direction = Str(box, "from") == desk ? DesktopToPhone : PhoneToDesktop;
            var aad = Convert.FromHexString(Str(box, "aad"));
            Assert.Equal(Aad(Str(box, "from"), Str(box, "to"), Str(box, "class")), aad);
            Assert.Equal(plaintext, Encoding.UTF8.GetString(Open(Key, Str(box, "ct"), aad, direction)!));
            Assert.Equal(Str(box, "ct"), Seal(Key, Convert.FromHexString(Str(box, "nonce")), Encoding.UTF8.GetBytes(plaintext), aad));

            var p = JsonDocument.Parse(plaintext).RootElement;
            var t = Str(p, "t");
            var expected = t switch
            {
                "window" => Ck(CkKey, Str(p, "session_id")),
                "chat_image" when p.TryGetProperty("data", out _) => Ck(CkKey, MusePictureFrames.CkFor(Str(p, "hash"))),
                "watch" or "chat_image" => "",
                _ => Opt(p, "session_id") is { } sid ? Ck(CkKey, sid) : "",
            };
            Assert.True(expected == Str(box, "ck"), $"{name}: ck");
            if (t == "err") Assert.Equal(plaintext, RelayReplies.Err(Str(p, "ref"), Str(p, "code"), Opt(p, "session_id"), Opt(p, "why")));
            else if (t is "watch" || (t == "chat_image" && !p.TryGetProperty("data", out _))) Assert.IsAssignableFrom<RelayRequest>(RelayRequests.Parse(p, "r"));
        }
    }
}
