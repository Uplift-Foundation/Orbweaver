using System.Text.Json;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-584: a phone's pictures end to end through the real reader. The phone is relay-probe's stand-in (PhonePictureSend writes
/// the frames the way a phone does), the desk is the real RelayRemote with the real RelayInput typing gate and the real
/// ChatAttachments.SaveBytes writing to a real folder, and the session is a fake CLI that gets exactly what a terminal gets: the
/// one typed line. The test then does what Claude Code does with that line: it opens each path. The pixels it finds are compared
/// with the pixels that were sent (compared as pixels, because every picture is re-encoded to a PNG on its way in).
/// </summary>
public class RelayPhonePicturesTests : IDisposable
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v31-vectors.json"))).RootElement;

    private readonly string _dir = Directory.CreateTempSubdirectory("cb584-it-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private sealed class Sent : IRemoteSender
    {
        public readonly List<JsonElement> Replies = [];
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add(JsonDocument.Parse(plaintext).RootElement); }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public void Run(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => true;
    }

    // The session: a terminal that takes a typed line.
    private sealed class FakeCli
    {
        public readonly List<string> Lines = [];
        public readonly SessionStatus Status = new() { Source = SessionSource.ClaudeCode, Cwd = "/w", SessionId = "s1" };
        public RelayRemote Remote = null!;
        public readonly Sent Sent = new();

        public FakeCli(string saveDir)
        {
            var input = new RelayInput(new RelayInput.Seams(
                _ => TerminalTyping.Route.Tmux,
                _ => Task.FromResult<string?>(PaneFixtures.MacPromptAfterEsc),
                (_, line) => { Lines.Add(line); return Task.FromResult(true); },
                _ => Task.CompletedTask));
            Remote = new RelayRemote(new RelayRemote.Seams(
                () => DateTimeOffset.UtcNow, _ => Task.CompletedTask,
                _ => new TranscriptWatcher.Seams(() => null, _ => null, _ => null),
                input,
                new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/zsh", (_, _) => (null, null), _ => null),
                _ => { })
            {
                SavePicture = (bytes, kind) => ChatAttachments.SaveBytes(saveDir, bytes, kind),
            }, Sent, new NonceWindow());
            Remote.OnStatuses([("s1", Status)]);
        }

        // The phone's side of one message: the header, then the parts of whatever the desk asked for.
        public async Task<JsonElement> SendAsync(PhonePictureSend send)
        {
            var header = RelayRequests.Parse(JsonDocument.Parse(send.Header()).RootElement, "ref-1");
            await Remote.HandleAsync("ph", [], header);
            var want = PhonePictureSend.Want(Sent.Replies[^1]) ?? throw new InvalidOperationException("the header was refused");
            foreach (var part in send.PartsFor("ref-1", want))
                await Remote.HandleAsync("ph", [], RelayRequests.Parse(JsonDocument.Parse(part).RootElement, "e"));
            return Sent.Replies[^1];
        }
    }

    // Noise, so the PNG does not compress and the picture needs several parts: 220x160 is well over 100,000 bytes.
    private static byte[] NoisePng(int seed)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(220, 160, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var rng = new Random(seed);
        for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
                bitmap.SetPixel(x, y, new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static SKColor[] Pixels(byte[] encoded)
    {
        using var bitmap = SKBitmap.Decode(encoded);
        return bitmap.Pixels;
    }

    [Fact]
    public async Task A_photo_and_a_caption_reach_the_session_as_one_line_whose_paths_hold_the_pixels_that_were_sent()
    {
        var cli = new FakeCli(_dir);
        var noise = NoisePng(584);
        var photo = Convert.FromBase64String(V.GetProperty("picture").GetProperty("bytes_b64").GetString()!);
        var send = new PhonePictureSend("s1", "what is in these", [PhonePictureSend.Of(noise), PhonePictureSend.Of(photo)]);
        Assert.True(PhonePictureSend.Parts("r", send.Pictures[0]).Count() >= 3);   // really chunked

        var final = await cli.SendAsync(send);

        Assert.Equal(("ok", "pic_sent"), (final.GetProperty("t").GetString(), final.GetProperty("code").GetString()));
        Assert.False(final.TryGetProperty("failed", out _));

        // What the terminal got: one line, the caption and then a path for each picture, in the order attached.
        var line = Assert.Single(cli.Lines);
        Assert.StartsWith("what is in these ", line);
        var paths = line["what is in these ".Length..].Split(' ');
        Assert.Equal(2, paths.Length);
        Assert.All(paths, p => { Assert.True(File.Exists(p)); Assert.StartsWith(_dir, p); Assert.EndsWith(".png", p); });

        // What the CLI finds when it opens them.
        var first = Pixels(File.ReadAllBytes(paths[0]));
        var second = Pixels(File.ReadAllBytes(paths[1]));
        Assert.Equal(Pixels(noise), first);
        Assert.Equal(Pixels(photo), second);
        // The control: the comparison can fail. The two pictures are not the same pixels, and one is not the other's file.
        Assert.NotEqual(first.Length == second.Length ? first : [], second);
        Assert.NotEqual(Pixels(photo), first);
    }

    [Fact]
    public async Task A_text_file_sent_as_a_picture_saves_nothing_and_the_caption_still_arrives()
    {
        var cli = new FakeCli(_dir);
        var send = new PhonePictureSend("s1", "look", [PhonePictureSend.Of("this is text, not a picture"u8.ToArray(), "image/png")]);

        var final = await cli.SendAsync(send);

        Assert.Equal("pic_sent", final.GetProperty("code").GetString());
        Assert.Equal("not_picture", final.GetProperty("failed")[0].GetProperty("code").GetString());
        Assert.Equal(["look"], cli.Lines);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task A_header_with_nothing_wanted_delivers_the_caption_at_once_and_asks_for_no_parts()
    {
        var cli = new FakeCli(_dir);
        var gif = PhonePictureSend.Of("GIF89a"u8.ToArray(), "image/gif");
        var send = new PhonePictureSend("s1", "look", [gif]);

        await cli.Remote.HandleAsync("ph", [], RelayRequests.Parse(JsonDocument.Parse(send.Header()).RootElement, "ref-1"));

        Assert.Empty(PhonePictureSend.Want(cli.Sent.Replies[0])!);                  // nothing asked for, so nothing to upload
        var final = cli.Sent.Replies[1];
        Assert.Equal("pic_sent", final.GetProperty("code").GetString());
        Assert.Equal("not_picture", final.GetProperty("failed")[0].GetProperty("code").GetString());
        Assert.Equal(["look"], cli.Lines);                                           // the caption went with the header
    }
}
