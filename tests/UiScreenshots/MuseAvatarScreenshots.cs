using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 addendum: the Muse agent's face on its orbs and in the chat panel header, through real
// Skia. The frames are a drawn stand-in (a head that turns across the clip) decoded through the
// real clip cache, so the orb and header step through exactly what a decoded video gives them;
// the real clips were looked at separately and are not committed. What an assertion cannot
// say is whether the face sits well in the ring at 72 px, whether the header reads as the same
// agent as its orb, and whether the tinted bubbles are readable on the dark panel.
[Collection("Settings")]
public class MuseAvatarScreenshots : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb521-avshot-" + Guid.NewGuid().ToString("N"));
    private readonly MuseClipCache _saved = MuseAvatars.Clips;

    // CI runners have the OS "reduce motion" on, which keeps the clips off by design.
    public MuseAvatarScreenshots() => MotionPolicy.ReduceMotionProbe = () => false;

    public void Dispose()
    {
        MotionPolicy.ReduceMotionProbe = null;
        ChatPanel.HideFor("muse:main");
        MuseAvatars.Clips = _saved;
        MuseAvatars.IsDark = () => false;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    // A head and shoulders on a light or dark ground; `turn` moves the head across the clip.
    private static byte[] Portrait(bool dark, int turn, int total)
    {
        using var bmp = new SKBitmap(new SKImageInfo(144, 144, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(dark ? new SKColor(0x14, 0x16, 0x1C) : new SKColor(0xF4, 0xEF, 0xE8));
        var dx = (turn - total / 2f) * 3f;
        using var hair = new SKPaint { Color = new SKColor(0xE6, 0xDD, 0xD0), IsAntialias = true };
        using var skin = new SKPaint { Color = new SKColor(0xF1, 0xC9, 0xA8), IsAntialias = true };
        using var shirt = new SKPaint { Color = new SKColor(0x1F, 0x5A, 0x48), IsAntialias = true };
        using var ink = new SKPaint { Color = new SKColor(0x2A, 0x2A, 0x2E), IsAntialias = true };
        canvas.DrawOval(72 + dx, 124, 52, 40, shirt);
        canvas.DrawOval(72 + dx, 62, 44, 50, hair);
        canvas.DrawOval(72 + dx * 1.4f, 66, 30, 38, skin);
        canvas.DrawCircle(62 + dx * 1.6f, 62, 3.2f, ink);
        canvas.DrawCircle(82 + dx * 1.6f, 62, 3.2f, ink);
        return bmp.Bytes;
    }

    private static string Still(string dir, string name, bool dark)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        using var img = SKImage.FromPixels(new SKImageInfo(144, 144, SKColorType.Bgra8888, SKAlphaType.Premul),
            SKData.CreateCopy(Portrait(dark, 3, 6)), 144 * 4);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private sealed class Decoder : IVideoFrameDecoder
    {
        public VideoFrames? Decode(string path, int maxFrames, int maxSide, int fps)
        {
            var dark = File.ReadAllBytes(path)[0] == 9;   // the gateway below serves 9 for the dark clip
            return new VideoFrames(144, 144, Enumerable.Range(0, 6).Select(i => Portrait(dark, i, 6)).ToList(), 120);
        }
    }

    private sealed class Gateway(Func<MuseRequest, MuseReply> answer) : IMuseGateway
    {
        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct) => Task.FromResult(answer(request));
        public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => throw new NotSupportedException();
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static MuseReply Ok(string result) => new(200, [], Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":" + result + "}"));

    private static MuseClips Clips() => new("r1", 1,
        new Dictionary<string, string> { ["idle"] = "workspace/idle.mp4" },
        new Dictionary<string, string> { ["idle"] = "workspace/idle-dark.mp4" });

    private void Identity()
    {
        // Run inline so a requested clip is decoded before the next look at it.
        MuseAvatars.Clips = new MuseClipCache(Path.Combine(_dir, "clips"),
            () => new Gateway(r => new MuseReply(200, [], r.Path.Contains("dark") ? [9, 9, 9] : [1, 2, 3])), () => new Decoder(), a => a(), () => { });
        MuseSessions.SetSnapshotForTests(new MuseSnapshot(MuseLinkState.Connected, "",
        [
            new MuseChat("p", "Main", true, false, false, "idle", "", 0, DateTime.UtcNow),
            new MuseChat("s1", "Side", false, false, false, "idle", "", 0, DateTime.UtcNow),
        ], [], new MuseIdentity("Juno", "#DBC6F1", Still(_dir, "l.png", false), Still(_dir, "d.png", true), Clips())));
    }

    private static SessionStatus Status(string title, SessionKind kind = SessionKind.Unknown) => new()
    {
        Source = SessionSource.Muse, State = "idle", Title = title, Cwd = "", Presence = OrbPresence.Present,
        MuseClipState = "idle", Kind = kind,
    };

    private static OrbWindow Shown(string key, SessionStatus status, int x)
    {
        var orb = new OrbWindow(key) { Position = new Avalonia.PixelPoint(x, 40) };
        orb.UpdateFrom(status);
        orb.UpdateFrom(status);   // the first request starts the clip; the second finds it decoded
        orb.Show();
        return orb;
    }

    [AvaloniaFact]
    public void TheMuseOrbsWearTheAgentsFaceInLightAndDarkNextToATaskGlyph()
    {
        Identity();
        MuseAvatars.IsDark = () => false;
        var light = Shown("muse:main", Status("Juno"), 40);
        var side = Shown("muse:s1", Status("Research"), 140);
        var task = Shown("muse:task:t", Status("Daily digest", SessionKind.Cron), 240);
        MuseAvatars.IsDark = () => true;
        var dark = Shown("muse:main2", Status("Juno"), 340);
        var orbs = new[] { light, side, task, dark };
        try
        {
            Assert.True(light.AvatarImage.IsVisible && light.AvatarAnimating);
            Assert.True(side.AvatarImage.IsVisible);
            Assert.True(task.Glyph.IsVisible);
            Assert.NotSame(light.AvatarImage.Source, dark.AvatarImage.Source);
            ScreenshotHelper.Flush();
            ScreenshotHelper.SideBySide(orbs, "muse-avatar-orbs.png");
        }
        finally { foreach (var o in orbs) o.Close(); }
    }

    private static string Ev(string name, long seq, string id, string text) =>
        $"{{\"event_name\":\"{name}\",\"seq\":{seq},\"message_id\":\"{id}\",\"display_text\":\"{text}\"," +
        $"\"reply_to_message_id\":\"\",\"occurred_at_ms\":{1795930213903 + seq * 60000}}}";

    private async Task<ChatPanel> Open()
    {
        var gw = new Gateway(_ => Ok("{\"has_more\":false,\"chat_events\":[" + string.Join(",",
            Ev("message.user", 1, "u1", "Morning! What is on today?"),
            Ev("message.assistant", 2, "a1", "Good morning. Three things: the market poster, the stall list, and a reminder to water the herbs."),
            Ev("message.user", 3, "u2", "Perfect, start with the poster."),
            Ev("message.assistant", 4, "a2", "On it. I will send a first take within the hour.")) + "]}"));
        var session = new MuseChatSession("muse:main", "Juno", () => gw, () => true, () => "0123456789abcdef", _dir, post: a => a());
        ChatPanel.OpenFor(new OrbWindow("muse:main"), session);
        ScreenshotHelper.Flush();
        await session.LoadInitialAsync(CancellationToken.None);
        var panel = ChatPanelTestAccess.Instance!;
        panel.Width = 420;
        panel.Height = 560;
        ScreenshotHelper.Flush();
        return panel;
    }

    [AvaloniaFact]
    public async Task TheChatHeaderShowsTheAgentsFaceAndNameWithTintedBubblesInLightAndDark()
    {
        Identity();
        MuseAvatars.IsDark = () => false;
        var panel = await Open();
        Assert.IsType<Avalonia.Media.ImageBrush>(panel.Avatar.Fill);
        Assert.False(panel.AvatarEmoji.IsVisible);
        var lightFill = ((Avalonia.Media.ImageBrush)panel.Avatar.Fill!).Source;
        ScreenshotHelper.CaptureAlreadyShown(panel, "muse-avatar-header-light.png");

        MuseAvatars.IsDark = () => true;
        MuseSessions.NotifyChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.NotSame(lightFill, ((Avalonia.Media.ImageBrush)panel.Avatar.Fill!).Source);
        ScreenshotHelper.CaptureAlreadyShown(panel, "muse-avatar-header-dark.png");
    }
}
