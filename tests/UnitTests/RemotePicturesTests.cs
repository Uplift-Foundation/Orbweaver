using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-583: the decisions behind a picture pasted into a remote panel, and the pieces on the far side
// that serve them: the roster's `pic`, the saved file, the notes. No session, link or window.
public class RemotePicturesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb583-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // --- what to do with a paste --------------------------------------------------------

    [Theory]
    // mirroring, muse, farTakes, pic -> plan
    [InlineData(true, false, true, "yes", "Send")]
    [InlineData(true, false, true, "desktop", "Desktop")]
    [InlineData(true, false, true, null, "NotSaid")]
    [InlineData(true, false, true, "something-new", "NotSaid")]
    // A far Buddy without ps=1 is too old whatever the roster says, so no PICS is ever sent.
    [InlineData(true, false, false, "yes", "TooOld")]
    [InlineData(true, false, false, null, "TooOld")]
    [InlineData(true, true, true, "yes", "Muse")]
    [InlineData(false, false, true, "yes", "NoLiveView")]
    [InlineData(false, true, false, null, "NoLiveView")]
    public void EachPasteHasOneAnswer(bool mirroring, bool muse, bool takes, string? pic, string expected) =>
        Assert.Equal(expected, RemotePictures.PlanFor(mirroring, muse, takes, pic).ToString());

    [Fact]
    public void AFileThatCannotBeReadHasNoSizeAndARealOneHasItsLength()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "a.png");
        File.WriteAllBytes(path, new byte[1234]);

        Assert.Equal(1234, RemotePictures.SizeOf(path));
        Assert.Equal(-1, RemotePictures.SizeOf(Path.Combine(_dir, "gone.png")));
    }

    [Theory]
    [InlineData("unsupported", true)]
    [InlineData("bad-hash", true)]
    [InlineData("bad_frame", true)]
    [InlineData("too_large", true)]
    // A verdict on the line itself: the text would meet the same one, so it is not resent.
    [InlineData("busy", false)]
    [InlineData("no-pane", false)]
    [InlineData("not-at-prompt", false)]
    [InlineData("reply-off", false)]
    [InlineData("type-failed", false)]
    [InlineData("deliver-failed", false)]
    [InlineData("no-session", false)]
    [InlineData("bad-picture", false)]
    [InlineData(null, false)]
    public void OnlyAnUploadThatNeverReachedTheTextCanBeFollowedByTheTextAlone(string? code, bool expected) =>
        Assert.Equal(expected, RemotePictures.UploadFailed(code));

    // --- the words ------------------------------------------------------------------------

    [Fact]
    public void EveryCannotNoteSaysWhyAndWhetherTheTextWent()
    {
        foreach (var plan in Enum.GetValues<RemotePictures.Plan>().Where(p => p != RemotePictures.Plan.Send))
        {
            var sent = RemotePictures.CannotNote(plan, "painter", delivered: true);
            var held = RemotePictures.CannotNote(plan, "painter", delivered: false);

            Assert.Contains("Your message was sent without them, and they're still here.", sent);
            Assert.DoesNotContain("sent without them", held);
            Assert.EndsWith("They're still here.", held);
            Assert.Contains("painter", sent);
        }

        Assert.Contains("version of", RemotePictures.CannotNote(RemotePictures.Plan.TooOld, "p", true));
        Assert.Contains("Claude Desktop", RemotePictures.CannotNote(RemotePictures.Plan.Desktop, "p", true));
        Assert.Contains("Muse", RemotePictures.CannotNote(RemotePictures.Plan.Muse, "p", true));
        Assert.Contains("no live view", RemotePictures.CannotNote(RemotePictures.Plan.NoLiveView, "p", true));
        Assert.Contains("doesn't say", RemotePictures.CannotNote(RemotePictures.Plan.NotSaid, "p", true));
    }

    [Fact]
    public void ARejectedNoteNamesEachPictureByItsPlaceAndItsReasonInTheOrderPasted()
    {
        var note = RemotePictures.RejectedNote("painter",
            [(2, PeerPictures.NotPicture), (0, PeerPictures.TooLarge)], delivered: true);

        Assert.Equal("Not sent to painter: picture 1 (over 20 MB), picture 3 (not a PNG or JPEG). "
            + "Everything else went, and these are still here.", note);

        Assert.Equal("Nothing was sent to painter: picture 2 (couldn't be read). They're still here.",
            RemotePictures.RejectedNote("painter", [(1, PeerPictures.Unreadable)], delivered: false));
    }

    [Theory]
    [InlineData(PeerPictures.TooMany, "more than 8 in one message")]
    [InlineData(PeerPictures.TooLarge, "over 20 MB")]
    [InlineData(PeerPictures.OverMessage, "the message would pass 50 MB")]
    [InlineData(PeerPictures.NotPicture, "not a PNG or JPEG")]
    [InlineData(PeerPictures.Unreadable, "couldn't be read")]
    [InlineData(PeerPictures.Unsaved, "couldn't be saved on the other machine")]
    [InlineData(PeerPictures.NoPictures, "that session takes none")]
    [InlineData("anything-else", "not accepted")]
    public void EveryReasonHasWords(string code, string words) =>
        Assert.Equal(words, RemotePictures.ReasonWords(code));

    [Fact]
    public void AnUploadFailureNoteSaysWhichPicturesAreStillHereAndWhetherTheTextWent()
    {
        Assert.Equal("The pictures didn't reach painter, so only your message went. The picture is still here.",
            RemotePictures.UploadFailedNote("painter", 1, delivered: true));
        Assert.Equal("The pictures didn't reach painter, and nothing was sent. All 3 pictures are still here.",
            RemotePictures.UploadFailedNote("painter", 3, delivered: false));
    }

    // --- the far side's roster field ---------------------------------------------------------

    private static MirrorProtocol.MirrorRosterEntry Entry(string name, string? route) =>
        new(name, "claude", true, true, Route: route);

    [Fact]
    public void ThePicFieldSaysYesForACliSessionAndDesktopForOneClaudeDesktopHosts()
    {
        var sessions = new List<(string, SessionStatus)>
        {
            ("cli", new SessionStatus { Source = SessionSource.ClaudeCode }),
            ("hosted", new SessionStatus { Source = SessionSource.ClaudeCode, Entrypoint = SessionStatus.DesktopEntrypoint }),
            ("codex", new SessionStatus { Source = SessionSource.Codex }),
            ("grok", new SessionStatus { Source = SessionSource.Grok }),
            ("gateway", new SessionStatus { Source = SessionSource.OpenClaw }),
        };
        var entries = new List<MirrorProtocol.MirrorRosterEntry>
        {
            Entry("a", RemoteMirrorServer.RouteFor("cli")),
            Entry("b", RemoteMirrorServer.RouteFor("hosted")),
            Entry("c", RemoteMirrorServer.RouteFor("codex")),
            Entry("d", RemoteMirrorServer.RouteFor("grok")),
            Entry("e", RemoteMirrorServer.RouteFor("gateway")),
            Entry("f", RemoteMirrorServer.RouteFor("not-here")),
            Entry("g", null),
        };

        var stamped = RemoteMirrorServer.WithPicField(entries, sessions);

        Assert.Equal(new string?[] { "yes", "desktop", "yes", "yes", null, null, null }, stamped.Select(e => e.Pic).ToArray());
    }

    [Fact]
    public void APicFieldTravelsInTheRosterAndAnEntryWithoutOneIsTheSameBytesAsBefore()
    {
        var with = MirrorProtocol.RosterBytes([Entry("a", "r") with { Pic = "yes" }]);
        var without = MirrorProtocol.RosterBytes([Entry("a", "r")]);

        Assert.Contains("\"pic\":\"yes\"", System.Text.Encoding.UTF8.GetString(with));
        Assert.DoesNotContain("pic", System.Text.Encoding.UTF8.GetString(without));
    }

    // --- the saved file ---------------------------------------------------------------------

    private static byte[] Picture(SKEncodedImageFormat format, int width = 7, int height = 5)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(new SKColor(200, 30, 60));
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(format, 90).ToArray();
    }

    private static (int Width, int Height) SizeOfFile(string path)
    {
        using var bitmap = SKBitmap.Decode(path);
        return (bitmap.Width, bitmap.Height);
    }

    private static bool Contains(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    [Fact]
    public void AReceivedPictureIsSavedAsANewPngUnderANameMadeHereWhateverKindArrived()
    {
        var png = Picture(SKEncodedImageFormat.Png);
        var jpg = Picture(SKEncodedImageFormat.Jpeg);

        var first = ChatAttachments.SaveBytes(_dir, png, "png")!;
        var second = ChatAttachments.SaveBytes(_dir, png, "png")!;
        var fromJpg = ChatAttachments.SaveBytes(_dir, jpg, "jpg")!;

        Assert.NotEqual(first, second);
        Assert.Equal(_dir, Path.GetDirectoryName(first));
        Assert.StartsWith("paste-", Path.GetFileName(first));
        Assert.EndsWith(".png", first);
        Assert.EndsWith(".png", fromJpg);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, File.ReadAllBytes(fromJpg).Take(4).ToArray());
        Assert.Equal((7, 5), SizeOfFile(fromJpg));
    }

    [Fact]
    public void BytesAfterAPngsEndAreNotInTheSavedFile()
    {
        byte[] trailing = System.Text.Encoding.ASCII.GetBytes("SECRET-TRAILER-0123456789");
        var bytes = Picture(SKEncodedImageFormat.Png, 9, 4).Concat(trailing).ToArray();

        var path = ChatAttachments.SaveBytes(_dir, bytes, "png")!;

        Assert.Equal((9, 4), SizeOfFile(path));
        Assert.False(Contains(File.ReadAllBytes(path), trailing));
    }

    [Fact]
    public void AnExifSegmentInAJpegIsNotInTheSavedFile()
    {
        var plain = Picture(SKEncodedImageFormat.Jpeg, 11, 6);
        byte[] exif = [.. System.Text.Encoding.ASCII.GetBytes("Exif\0\0"), .. System.Text.Encoding.ASCII.GetBytes("GPS-SECRET-LAT-12.345")];
        var length = exif.Length + 2;
        // SOI, then an APP1 segment (marker, big-endian length that counts itself), then the rest.
        byte[] withExif = [.. plain[..2], 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. exif, .. plain[2..]];
        Assert.True(Contains(withExif, exif));

        var path = ChatAttachments.SaveBytes(_dir, withExif, "jpg")!;

        Assert.Equal((11, 6), SizeOfFile(path));
        var saved = File.ReadAllBytes(path);
        Assert.False(Contains(saved, System.Text.Encoding.ASCII.GetBytes("GPS-SECRET")));
        Assert.False(Contains(saved, System.Text.Encoding.ASCII.GetBytes("Exif")));
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpg")]
    public void ARealHeaderOverACorruptBodyIsNotSavedAndLeavesNoFile(string kind)
    {
        byte[] header = kind == "png"
            ? [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]
            : [0xFF, 0xD8, 0xFF, 0xE0];
        var bytes = header.Concat(Enumerable.Repeat((byte)0x5A, 200)).ToArray();

        Assert.Null(ChatAttachments.SaveBytes(_dir, bytes, kind));
        Assert.Null(ChatAttachments.SaveBytes(_dir, [], kind));
        Assert.True(!Directory.Exists(_dir) || !Directory.EnumerateFiles(_dir).Any());
    }

    [Fact]
    public void ASavedPictureIsSweptAfterSixHoursLikeALocalPaste()
    {
        var png = Picture(SKEncodedImageFormat.Png);
        var old = ChatAttachments.SaveBytes(_dir, png, "png")!;
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - TimeSpan.FromHours(7));
        var fresh = ChatAttachments.SaveBytes(_dir, png, "png")!;
        File.SetLastWriteTimeUtc(fresh, DateTime.UtcNow - TimeSpan.FromHours(5));

        var next = ChatAttachments.SaveBytes(_dir, png, "png")!;

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(next));
    }

    [Fact]
    public void TheDefaultSaveWritesWhereALocalPasteDoes()
    {
        var path = ChatAttachments.SaveBytes(Picture(SKEncodedImageFormat.Png), "png")!;
        try
        {
            Assert.Equal(Path.Combine(Path.GetTempPath(), $"{Brand.StatusFolderName}_pasted_images"), Path.GetDirectoryName(path));
            Assert.True(File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    // --- a session that has never heard of CB-583 ----------------------------------------------

    private sealed class OldImages(ChatSendOutcome outcome) : IRemoteChatImages
    {
        public Task<ChatSendOutcome> SendWithImagesAsync(string text, IReadOnlyList<string> imagePaths) =>
            Task.FromResult(outcome);
    }

    [Fact]
    public async Task ASessionWithOnlyTheOldMethodKeepsNothingWhenItSentAndEverythingWhenItFailed()
    {
        IRemoteChatImages sent = new OldImages(ChatSendOutcome.Sent);
        IRemoteChatImages failed = new OldImages(ChatSendOutcome.Failed);

        var went = await sent.SendPicturesAsync("x", ["/a.png", "/b.png"]);
        var stayed = await failed.SendPicturesAsync("x", ["/a.png", "/b.png"]);

        Assert.Equal(ChatSendOutcome.Sent, went.Outcome);
        Assert.Empty(went.Kept);
        Assert.Equal(ChatSendOutcome.Failed, stayed.Outcome);
        Assert.Equal(["/a.png", "/b.png"], stayed.Kept);
        Assert.True(sent.CanSendImages);
    }
}
