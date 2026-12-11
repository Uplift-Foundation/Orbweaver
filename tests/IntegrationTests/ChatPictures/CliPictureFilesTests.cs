using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 against real files: a transcript naming pictures of every supported format plus one impostor, parsed by
// the real parser, resolved by the real ChatPictureSource over the real disk, the way LocalCliChatSession does it.
public class CliPictureFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb552-files-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    private static byte[] Encoded(SKEncodedImageFormat format, int w = 64, int h = 48)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(new SKColor(90, 140, 60));
        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    // Skia does not encode GIF, so a real one-pixel GIF89a, byte for byte.
    private static readonly byte[] Gif = Convert.FromBase64String("R0lGODlhAQABAIAAAP///wAAACwAAAAAAQABAAACAkQBADs=");

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string Reply(string text) =>
        "{\"type\":\"assistant\",\"uuid\":\"a1\",\"timestamp\":\"2026-12-11T18:09:00Z\",\"message\":{\"role\":\"assistant\",\"content\":"
        + "[{\"type\":\"text\",\"text\":" + System.Text.Json.JsonSerializer.Serialize(text) + "}]}}";

    private static List<(ChatTurn Turn, byte[]? Bytes)> Resolve(string reply, ChatPictureSource source)
    {
        var rows = ChatPicturePaths.KeyPictureRows(ChatTranscript.Map([reply]));
        Assert.Equal(rows.Count, rows.Select(r => r.Uuid).Distinct().Count());   // every picture row has its own key
        return LocalCliChatSession.ResolveAll(LocalCliChatSession.PendingPictures(rows.Select(r => r.Turn)), source);
    }

    [Fact]
    public void Every_format_resolves_and_an_impostor_does_not()
    {
        var png = Write("a.png", Encoded(SKEncodedImageFormat.Png));
        var jpg = Write("b.jpg", Encoded(SKEncodedImageFormat.Jpeg));
        var gif = Write("c.gif", Gif);
        var webp = Write("d.webp", Encoded(SKEncodedImageFormat.Webp));
        var fake = Write("e.png", "this is not a picture"u8.ToArray());

        var resolved = Resolve(Reply(string.Join("\n", png, jpg, gif, webp, fake)), new ChatPictureSource());

        Assert.Equal([png, jpg, gif, webp, fake], resolved.Select(r => r.Turn.PicturePath));
        Assert.All(resolved.Take(4), r =>
        {
            using var back = SKBitmap.Decode(r.Bytes);
            Assert.NotNull(back);
            Assert.True(r.Bytes!.Length <= MusePictureOffer.MaxBytes);
        });
        Assert.Null(resolved[4].Bytes);
    }

    [Fact]
    public void A_deleted_file_resolves_to_nothing_and_a_replaced_one_to_its_new_contents()
    {
        var path = Write("p.png", Encoded(SKEncodedImageFormat.Png, 64, 48));
        var source = new ChatPictureSource();
        var reply = Reply("Here: " + path);

        var first = Assert.Single(Resolve(reply, source)).Bytes!;

        File.Delete(path);
        Assert.Null(Assert.Single(Resolve(reply, source)).Bytes);

        File.WriteAllBytes(path, Encoded(SKEncodedImageFormat.Png, 200, 100));
        var replaced = Assert.Single(Resolve(reply, source)).Bytes!;
        Assert.NotEqual(first, replaced);
        using var back = SKBitmap.Decode(replaced);
        Assert.Equal(200, back.Width);
    }

    // The Windows leg writes a real C:\ (or whichever drive the temp folder is on) path into the reply and draws
    // it. Off Windows, a drive-shaped path names nothing on this machine and resolves to nothing, even when a file
    // of that exact relative name is sitting in the current directory.
    [Fact]
    public void A_drive_path_resolves_on_Windows_and_to_nothing_elsewhere()
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Write("w.png", Encoded(SKEncodedImageFormat.Png));
            Assert.Matches(@"^[A-Za-z]:\\", path);
            var resolved = Assert.Single(Resolve(Reply("Saved to " + path), new ChatPictureSource()));
            Assert.Equal(path, resolved.Turn.PicturePath);
            Assert.NotNull(resolved.Bytes);
        }
        else
        {
            var drivePath = @"C:\cb552\w.png";
            var resolved = Assert.Single(Resolve(Reply("Saved to " + drivePath), new ChatPictureSource()));
            Assert.Equal(drivePath, resolved.Turn.PicturePath);
            Assert.Null(resolved.Bytes);
        }
    }

    // A path with spaces, delimited (backticks, or a line of its own), resolves from a real folder with a space in
    // its name: a drive path on the Windows leg, a rooted one elsewhere.
    [Fact]
    public void A_delimited_path_with_spaces_resolves_from_disk()
    {
        Directory.CreateDirectory(Path.Combine(_root, "My Pictures"));
        var path = Write(Path.Combine("My Pictures", "spaced one.png"), Encoded(SKEncodedImageFormat.Png));
        Assert.Contains(' ', path);

        var ticked = Assert.Single(Resolve(Reply($"Saved `{path}` for you"), new ChatPictureSource()));
        Assert.Equal(path, ticked.Turn.PicturePath);
        Assert.NotNull(ticked.Bytes);

        var ownLine = Assert.Single(Resolve(Reply("Saved:\n" + path), new ChatPictureSource()));
        Assert.NotNull(ownLine.Bytes);

        // Mid-sentence and undelimited, its end is ambiguous: no picture.
        Assert.Empty(Resolve(Reply($"Saved {path} for you"), new ChatPictureSource()));
    }
}
