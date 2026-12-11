using Avalonia.Headless.XUnit;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-552: a CLI session's pictures in the panel. A reply listing three picture paths with the three pictures
// drawn under it, then a Read tool line with the picture it read. Whether a run of picture-only rows reads as
// belonging to the reply above it, on both renderers, is a judgement no assertion makes. The pictures are the
// bounded rendition every surface shows (ChatPictureSource), built from synthetic images.
[Collection("Settings")]
public class ChatPanelCliPicturesScreenshots : IDisposable
{
    private readonly List<string> _panelsToClean = new();

    public void Dispose()
    {
        foreach (var id in _panelsToClean) ChatPanel.HideFor(id);
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    private static byte[] Picture(SKColor background, SKColor shape, int w = 640, int h = 240)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(background);
            using var paint = new SKPaint { Color = shape, IsAntialias = true };
            canvas.DrawCircle(w * 0.35f, h * 0.5f, h * 0.3f, paint);
            paint.Color = SKColors.White.WithAlpha(200);
            canvas.DrawRect(w * 0.6f, h * 0.25f, w * 0.25f, h * 0.5f, paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return ChatPictureSource.FromBytes(data.ToArray())!.Bytes;
    }

    [AvaloniaFact]
    public void A_reply_listing_three_pictures_and_a_read_with_its_picture()
    {
        var reply = new ChatTurn
        {
            Role = ChatRole.Assistant, IsComplete = true, At = T0.AddMinutes(1),
            Text = "Here are the three options:\n- /Users/you/Pictures/option-01.png\n- /Users/you/Pictures/option-02.png\n- /Users/you/Pictures/option-03.png"
        };
        var pictures = ChatPicturePaths.PictureTurns(reply.Text, reply.At);
        Assert.Equal(3, pictures.Count);
        pictures[0].ImageBytes = Picture(new SKColor(52, 92, 160), new SKColor(250, 190, 60));
        pictures[1].ImageBytes = Picture(new SKColor(40, 130, 90), new SKColor(240, 90, 110));
        pictures[2].ImageBytes = Picture(new SKColor(120, 60, 150), new SKColor(120, 220, 230));

        var history = new List<ChatTurn>
        {
            new() { Role = ChatRole.User, Text = "Show me the three options you made.", IsComplete = true, At = T0, Mine = true },
            reply,
        };
        history.AddRange(pictures);
        history.Add(new ChatTurn { Role = ChatRole.System, Text = "· Read  option-02.png", IsComplete = true, At = T0.AddMinutes(2) });
        history.Add(new ChatTurn { Role = ChatRole.System, Text = "option-02.png", ImageAlt = "option-02.png", IsPicture = true, IsComplete = true, At = T0.AddMinutes(2),
            ImageBytes = Picture(new SKColor(40, 130, 90), new SKColor(240, 90, 110), 320, 120) });

        var id = "screenshot-cli-pictures-" + Guid.NewGuid();
        _panelsToClean.Add(id);
        var fake = new FakeChatSession(history) { SessionId = id, DisplayName = "claude-buddy" };
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), fake);
        ScreenshotHelper.Flush();

        var panel = ChatPanelTestAccess.Instance!;
        panel.Width = 460;
        panel.Height = 900;
        for (var i = 0; i < 20; i++) ScreenshotHelper.Flush();
        ScreenshotHelper.CaptureAlreadyShown(panel, "chat-panel-cli-pictures.png");
    }
}
