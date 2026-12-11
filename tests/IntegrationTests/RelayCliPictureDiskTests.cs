using System.Security.Cryptography;
using System.Text.Json;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 (frames-v25) against a real disk: a large, noisy PNG in a CLI session's working folder, named in a reply,
// goes through the real browse file system, the real scope gate, the real file source and the real encoder, and the
// phone that asks for it gets a JPEG of at most 600,000 bytes and 1280 px in at most thirteen 48,000-byte windows,
// reassembling to the bytes its hash names. The paired negative: the same picture one folder outside the session's
// folder, with nothing shared, is not sent at all, and asking for its hash is unknown_image.
public sealed class RelayCliPictureDiskTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb552-cli-pictures-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private sealed class Sent : IRemoteSender
    {
        public readonly List<JsonElement> Replies = [];
        public readonly List<JsonElement> Windows = [];
        public readonly List<JsonElement> Pictures = [];
        private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add(J(plaintext)); }
        public void Window(string phoneId, string sessionId, string plaintext) { lock (this) Windows.Add(J(plaintext)); }
        public void Run(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => true;
        public bool ChatImageWindow(string phoneId, string hash, string plaintext) { lock (this) Pictures.Add(J(plaintext)); return true; }
    }

    // Gradient plus per-pixel noise: a PNG that compresses badly, so the encoder's ladder has real work to do.
    private static byte[] NoisyPng(int width, int height, int seed = 552)
    {
        var random = new Random(seed);
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.SetPixel(x, y, new SKColor((byte)(x * 255 / width ^ random.Next(48)), (byte)(y * 255 / height ^ random.Next(48)),
                    (byte)random.Next(256)));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public async Task A_large_picture_in_the_sessions_folder_reaches_the_phone_bounded_and_one_outside_it_does_not()
    {
        var cwd = Directory.CreateDirectory(Path.Combine(_root, "Source", "app")).FullName;
        var outsideDir = Directory.CreateDirectory(Path.Combine(_root, "Documents")).FullName;
        var png = NoisyPng(1600, 1000);
        Assert.InRange(png.Length, 1_000_000, MusePictureOffer.MaxSourceBytes);
        var inside = Path.Combine(cwd, "chart.png");
        var outside = Path.Combine(outsideDir, "other.png");
        File.WriteAllBytes(inside, png);
        File.WriteAllBytes(outside, NoisyPng(800, 500, seed: 553));

        var at = DateTimeOffset.FromUnixTimeSeconds(1796025600);
        var turns = new List<ChatTurn>
        {
            new() { Role = ChatRole.User, Text = "plot it", IsComplete = true, At = at },
            new() { Role = ChatRole.Assistant, Text = $"Saved {inside} and {outside}", IsComplete = true, At = at },
            new() { Role = ChatRole.Assistant, Text = "chart.png", IsComplete = true, At = at, PicturePath = inside, IsPicture = true },
            new() { Role = ChatRole.Assistant, Text = "other.png", IsComplete = true, At = at, PicturePath = outside, IsPicture = true },
        };
        var source = new ChatPictureSource();
        var pictures = new RelayCliPictures(new RelayCliPictures.Seams(new MusePictureOffer(), p => source.Resolve(p), b => ChatPictureSource.FromBytes(b)));
        var fs = new BrowseFileSystem(_root, [], []);
        var sent = new Sent();
        var remote = new RelayRemote(new RelayRemote.Seams(
            () => at,
            _ => Task.CompletedTask,
            _ => new TranscriptWatcher.Seams(() => "/t", p => new TranscriptWatcher.Stamp(p, 1, DateTime.UnixEpoch), _ => null) { Turns = _ => turns },
            new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
            new RelayRemote.LaunchSeams(false, _ => null, _ => true, () => "", (_, _) => (null, null), _ => null),
            _ => { })
        {
            ChatImages = pictures.ByHash,
            CliPictures = pictures,
            Browse = new RelayRemote.BrowseSeams(fs, () => new BrowseSettings([], false), TimeSpan.FromSeconds(5)),
        }, sent, new NonceWindow());
        remote.OnStatuses([("s1", new SessionStatus { Source = SessionSource.ClaudeCode, TranscriptPath = "/t", Cwd = cwd })]);

        await remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        var lines = Assert.Single(sent.Windows).GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal(3, lines.Count);                                               // the outside picture is not sent at all
        var hash = lines[2].GetProperty("img").GetString()!;
        Assert.Equal("chart.png", lines[2].GetProperty("text").GetString());   // the caption; the outside one's never crosses

        await remote.HandleAsync("ph", [], new ChatImageRequest("r2", hash));
        var windows = sent.Pictures;
        Assert.InRange(windows.Count, 1, 13);
        var total = windows[0].GetProperty("bytes_total").GetInt32();
        Assert.InRange(total, 1, MusePictureOffer.MaxBytes);
        var assembled = windows.SelectMany(w => Convert.FromBase64String(Base64(w.GetProperty("data").GetString()!))).ToArray();
        Assert.Equal(total, assembled.Length);
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(assembled)).ToLowerInvariant());
        Assert.All(windows, w => Assert.Equal("image/jpeg", w.GetProperty("mime").GetString()));
        using (var decoded = SKBitmap.Decode(assembled))
        {
            Assert.NotNull(decoded);
            Assert.True(Math.Max(decoded.Width, decoded.Height) <= 1280, $"{decoded.Width}x{decoded.Height}");
        }

        // The paired negative: the outside picture is a real picture the encoder makes a hash for when asked directly, so
        // it is the scope gate that left it out, not the decoder. A phone that asks for that hash anyway is told
        // unknown_image, and no window is sent.
        var foreign = source.Resolve(outside);
        Assert.NotNull(foreign);
        Assert.NotEqual(hash, foreign.Hash);
        await remote.HandleAsync("ph", [], new ChatImageRequest("r3", foreign.Hash));
        Assert.Equal("unknown_image", sent.Replies.Last().GetProperty("code").GetString());
        Assert.Equal(windows.Count, sent.Pictures.Count);
    }

    // The real chain end to end: a Claude Code transcript on disk whose reply names a picture in the session's folder
    // and whose Read result carries one inline, read by the shipped TranscriptWatcher.For and offered by the shipped
    // RelayCliPictures.Shared over the real encoder. Without a picture host the same file's picture turns are left out.
    [Fact]
    public async Task A_real_claude_transcript_offers_its_reply_path_and_read_picture_and_without_a_host_sends_neither()
    {
        var cwd = Directory.CreateDirectory(Path.Combine(_root, "Source", "app")).FullName;
        var picture = Path.Combine(cwd, "plot.png");
        File.WriteAllBytes(picture, NoisyPng(320, 200, seed: 7));
        var read = Convert.ToBase64String(NoisyPng(64, 48, seed: 8));
        static string J(object o) => JsonSerializer.Serialize(o);
        var transcript = Path.Combine(_root, "session.jsonl");
        File.WriteAllLines(transcript,
        [
            J(new { type = "user", uuid = "u1", timestamp = "2026-12-11T18:08:00Z", message = new { role = "user", content = "plot it" } }),
            J(new
            {
                type = "assistant", uuid = "a1", timestamp = "2026-12-11T18:08:30Z",
                message = new { role = "assistant", content = new object[] { new { type = "text", text = "Saved " + picture } } }
            }),
            J(new
            {
                type = "user", uuid = "r1", timestamp = "2026-12-11T18:08:41Z",
                message = new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "tool_result", tool_use_id = "toolu_cb552_noname_" + Guid.NewGuid().ToString("N"), content = new object[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data = read } } } },
                    },
                },
            }),
        ]);
        var status = new SessionStatus { Source = SessionSource.ClaudeCode, TranscriptPath = transcript, Cwd = cwd };

        var sent = new Sent();
        var remote = new RelayRemote(new RelayRemote.Seams(
            () => DateTimeOffset.UtcNow,
            _ => Task.CompletedTask,
            TranscriptWatcher.For,
            new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
            new RelayRemote.LaunchSeams(false, _ => null, _ => true, () => "", (_, _) => (null, null), _ => null),
            _ => { })
        {
            ChatImages = RelayCliPictures.Shared.ByHash,
            CliPictures = RelayCliPictures.Shared,
            Browse = new RelayRemote.BrowseSeams(new BrowseFileSystem(_root, [], []), () => new BrowseSettings([], false), TimeSpan.FromSeconds(5)),
        }, sent, new NonceWindow());
        remote.OnStatuses([("s1", status)]);
        await remote.HandleAsync("ph", [], new WatchRequest("r1", "s1", null));
        var lines = Assert.Single(sent.Windows).GetProperty("lines").EnumerateArray().ToList();
        string? Img(JsonElement l) => l.TryGetProperty("img", out var i) ? i.GetString() : null;
        Assert.Equal(["user", "assistant", "assistant", "system"], lines.Select(l => l.GetProperty("role").GetString()));
        Assert.All(new[] { lines[2], lines[3] }, l => Assert.Matches("^[0-9a-f]{64}$", Img(l)!));
        // The parser's captions cross as the lines' text: the reply path's name, and "image" for a Read with no file named.
        Assert.Equal(["plot.png", "image"], new[] { lines[2], lines[3] }.Select(l => l.GetProperty("text").GetString()));
        Assert.Null(Img(lines[0]));
        Assert.Null(Img(lines[1]));
        remote.Disconnected();

        var plain = TranscriptWatcher.ParseFile(transcript, SessionSource.ClaudeCode)!;
        Assert.Equal(["plot it", "Saved " + picture], plain.Select(l => l.Text));
    }

    private static string Base64(string url)
    {
        var s = url.Replace('-', '+').Replace('_', '/');
        return s + new string('=', (4 - s.Length % 4) % 4);
    }
}
