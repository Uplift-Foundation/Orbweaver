using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-583: a message sent to a remote session whose machine cannot take pictures. The words went, with a thumbnail
// of the first picture on the bubble; a note beside them says why the pictures did not go; and the composer's strip
// still holds them, so the person can remove them or send them again after updating that machine. Whether the note
// reads as belonging to the message above it, and the strip as theirs to act on, on both renderers, is a judgement
// no assertion makes.
[Collection("Settings")]
public class ChatPanelPastedPicturesScreenshots : IDisposable
{
    private readonly List<string> _panelsToClean = new();

    public void Dispose()
    {
        foreach (var id in _panelsToClean) ChatPanel.HideFor(id);
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    private static byte[] Picture(SKColor background, SKColor shape)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(320, 200, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(background);
            using var paint = new SKPaint { Color = shape, IsAntialias = true };
            canvas.DrawCircle(110, 100, 60, paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [AvaloniaFact]
    public void TheTextWentTheNoteSaysWhyAndThePicturesAreStillInTheStrip()
    {
        var first = Picture(new SKColor(52, 92, 160), new SKColor(250, 190, 60));
        var second = Picture(new SKColor(40, 130, 90), new SKColor(240, 90, 110));

        var id = "screenshot-pasted-pictures-" + Guid.NewGuid();
        _panelsToClean.Add(id);
        var fake = new FakeChatSession(new[]
        {
            new ChatTurn { Role = ChatRole.User, Text = "Here are the two mock-ups", IsComplete = true, At = T0, Mine = true, ImageBytes = first },
            new ChatTurn
            {
                Role = ChatRole.System, IsComplete = true, At = T0.AddSeconds(1),
                Text = RemotePictures.CannotNote(RemotePictures.Plan.TooOld, "orbweaver on the mini", delivered: true),
            },
        })
        { SessionId = id, DisplayName = "orbweaver" };

        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), fake);
        ScreenshotHelper.Flush();

        var panel = ChatPanelTestAccess.Instance!;
        panel.Width = 460;
        panel.Height = 380;

        var held = new List<ChatPanel.PendingImage>
        {
            new("/tmp/one.png", new Bitmap(new MemoryStream(first))),
            new("/tmp/two.png", new Bitmap(new MemoryStream(second))),
        };
        panel.RestorePictures(fake, held, held.Select(h => h.Path).ToList());
        for (var i = 0; i < 20; i++) ScreenshotHelper.Flush();

        ScreenshotHelper.CaptureAlreadyShown(panel, "chat-panel-pasted-pictures-kept.png");
    }
}
