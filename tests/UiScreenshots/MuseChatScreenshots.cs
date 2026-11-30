using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Xunit;

namespace Orbweaver.Tests;

// CB-521: the panel a Muse orb opens, through real Skia. One image of a conversation that
// carries a picture the agent made and a card shown as its fallback text, with the box
// ready; one of the same conversation read-only, where the box is replaced by the note.
// Whether the picture sits well between the bubbles and whether the read-only note reads as
// a choice rather than a fault are judgements no assertion makes.
[Collection("Settings")]
public class MuseChatScreenshots : IDisposable
{
    private readonly List<string> _panelsToClean = new();
    private readonly string _media = Path.Combine(Path.GetTempPath(), "cb521-shot-" + Guid.NewGuid());

    public void Dispose()
    {
        foreach (var id in _panelsToClean) ChatPanel.HideFor(id);
        try { Directory.Delete(_media, recursive: true); } catch { }
    }

    private sealed class Gateway(Func<MuseRequest, MuseReply> answer) : IMuseGateway
    {
        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct) => Task.FromResult(answer(request));
        public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => throw new NotSupportedException();
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static MuseReply Ok(string result) =>
        new(200, [], Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":" + result + "}"));

    // A real PNG, so the panel draws a picture rather than an empty frame: a diagonal gradient.
    private static byte[] Picture()
    {
        using var bmp = new WriteableBitmap(new PixelSize(240, 150), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
        {
            var px = new byte[fb.RowBytes * fb.Size.Height];
            for (var y = 0; y < fb.Size.Height; y++)
                for (var x = 0; x < fb.Size.Width; x++)
                {
                    var o = y * fb.RowBytes + x * 4;
                    px[o] = (byte)(60 + x * 150 / fb.Size.Width);        // B
                    px[o + 1] = (byte)(40 + y * 160 / fb.Size.Height);   // G
                    px[o + 2] = 200;                                     // R
                    px[o + 3] = 255;
                }
            System.Runtime.InteropServices.Marshal.Copy(px, 0, fb.Address, px.Length);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms);
        return ms.ToArray();
    }

    private static string Ev(string name, long seq, string id, string text, string extra = "") =>
        $"{{\"event_name\":\"{name}\",\"seq\":{seq},\"message_id\":\"{id}\",\"display_text\":\"{text}\"," +
        $"\"reply_to_message_id\":\"\",\"occurred_at_ms\":{1795930213903 + seq * 60000}{extra}}}";

    private async Task<ChatPanel> Open(bool reply)
    {
        var png = Picture();
        var gw = new Gateway(r => r.Path.StartsWith("/media/raw/")
            ? new MuseReply(200, [], png)
            : Ok("{\"has_more\":false,\"chat_events\":[" + string.Join(",",
                Ev("message.user", 1, "u1", "Can you sketch a poster for the Saturday market?"),
                Ev("message.assistant", 2, "a1", "Here is a first take. I kept it warm, with the date large.",
                    ",\"resources\":[{\"kind\":\"image\",\"label\":\"poster\",\"mime_type\":\"image/png\",\"uri\":\"workspace/poster.png\"}]"),
                Ev("delta.presentation", 3, "p1", "",
                    ",\"payload\":{\"fallback_text\":\"Saturday market: stall list. Bread, honey, flowers (3 of 12 confirmed).\"}"),
                Ev("message.user", 4, "u2", "Great, thank you."),
                Ev("message.assistant", 5, "a2", "Glad you like it. I will check the stall list again tomorrow morning.")) + "]}"));
        var session = new MuseChatSession("muse:main", "Muse", () => gw, () => reply, () => "0123456789abcdef", _media,
            post: a => a());
        _panelsToClean.Add(session.SessionId);
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        ScreenshotHelper.Flush();
        // Awaited, not blocked on: the load resumes on the UI thread, which a GetResult would hold.
        await session.LoadInitialAsync(CancellationToken.None);
        var panel = ChatPanelTestAccess.Instance!;
        panel.Width = 420;
        panel.Height = 600;
        ScreenshotHelper.Flush();
        return panel;
    }

    [AvaloniaFact]
    public async Task AConversationWithAPictureAndACardShownAsItsFallbackText()
    {
        var panel = await Open(reply: true);
        Assert.True(panel.FindControl<Avalonia.Controls.Control>("ComposerRow")!.IsVisible);
        ScreenshotHelper.CaptureAlreadyShown(panel, "muse-chat-panel.png");
    }

    [AvaloniaFact]
    public async Task TheSameConversationReadOnlyWithTheNoteInPlaceOfTheBox()
    {
        var panel = await Open(reply: false);
        Assert.False(panel.FindControl<Avalonia.Controls.Control>("ComposerRow")!.IsVisible);
        Assert.Contains("Replying from Orbweaver is off", panel.FindControl<Avalonia.Controls.TextBlock>("ReadOnlyNote")!.Text);
        ScreenshotHelper.CaptureAlreadyShown(panel, "muse-chat-panel-read-only.png");
    }
}
