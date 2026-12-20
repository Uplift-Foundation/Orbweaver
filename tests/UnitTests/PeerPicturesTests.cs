using System.Text;
using Xunit;

namespace Orbweaver.Tests;

// CB-583: the limits, the byte check and the container a pasted picture travels in. Pure, so every
// refusal is a case and each has the control that the same input is accepted when it is within the
// limit.
public class PeerPicturesTests
{
    private static readonly byte[] PngHead = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private const long Mb = 1024 * 1024;

    [Fact]
    public void ThePlansLimitsAreTheTicketsNumbers()
    {
        Assert.Equal(8, PeerPictures.MaxPictures);
        Assert.Equal(20 * Mb, PeerPictures.MaxPictureBytes);
        Assert.Equal(50 * Mb, PeerPictures.MaxMessageBytes);
    }

    [Fact]
    public void PicturesWithinEveryLimitAreAllTaken()
    {
        Assert.All(PeerPictures.Screen([1, 20 * Mb, 20 * Mb, 10 * Mb]), r => Assert.Null(r));
        Assert.Empty(PeerPictures.Screen([]));
    }

    [Fact]
    public void AnEighthPictureIsTakenAndANinthIsTooMany()
    {
        var eight = Enumerable.Repeat(1L, 8).ToList();
        Assert.All(PeerPictures.Screen(eight), r => Assert.Null(r));

        var nine = Enumerable.Repeat(1L, 9).ToList();
        var reasons = PeerPictures.Screen(nine);
        Assert.All(reasons.Take(8), r => Assert.Null(r));
        Assert.Equal(PeerPictures.TooMany, reasons[8]);
    }

    [Fact]
    public void APictureOverTwentyMegabytesIsTooLargeAndTakesNothingFromTheBudget()
    {
        var reasons = PeerPictures.Screen([20 * Mb + 1, 20 * Mb, 20 * Mb, 10 * Mb]);

        Assert.Equal(PeerPictures.TooLarge, reasons[0]);
        // The three that remain are exactly 50 MB, so the refused one cost the rest nothing.
        Assert.Null(reasons[1]);
        Assert.Null(reasons[2]);
        Assert.Null(reasons[3]);
    }

    [Fact]
    public void ThePictureThatWouldPassFiftyMegabytesIsOverTheMessageAndALaterSmallerOneStillFits()
    {
        var reasons = PeerPictures.Screen([20 * Mb, 20 * Mb, 10 * Mb, 1, 5]);

        Assert.Null(reasons[0]);
        Assert.Null(reasons[1]);
        Assert.Null(reasons[2]);                                 // exactly 50 MB: taken
        Assert.Equal(PeerPictures.OverMessage, reasons[3]);      // one byte over: refused
        Assert.Equal(PeerPictures.OverMessage, reasons[4]);

        var later = PeerPictures.Screen([20 * Mb, 20 * Mb, 15 * Mb, 15 * Mb, 5 * Mb]);
        Assert.Equal(PeerPictures.OverMessage, later[3]);
        Assert.Null(later[4]);                                    // 5 MB still fits under 50
    }

    [Fact]
    public void ThePictureKindIsReadOffItsBytesAndNeverItsName()
    {
        Assert.Equal("png", PeerPictures.KindOf(PngHead));
        Assert.Equal("jpg", PeerPictures.KindOf([0xFF, 0xD8, 0xFF, 0xE0, 0]));

        // The negative controls: text, a GIF, an empty and a too-short stream are none of them
        // pictures this app keeps, whatever they were called.
        Assert.Null(PeerPictures.KindOf(Encoding.ASCII.GetBytes("not a picture at all")));
        Assert.Null(PeerPictures.KindOf(Encoding.ASCII.GetBytes("GIF89a......")));
        Assert.Null(PeerPictures.KindOf([]));
        Assert.Null(PeerPictures.KindOf(PngHead.AsSpan(0, 8)));
        Assert.Null(PeerPictures.KindOf([0xFF, 0xD8]));
        Assert.Null(PeerPictures.KindOf([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0B, 1]));
    }

    [Theory]
    [InlineData("look", new[] { "/a/1.png", "/a/2.jpg" }, "look /a/1.png /a/2.jpg")]
    [InlineData("  look  ", new[] { "/a/1.png" }, "look /a/1.png")]
    [InlineData("", new[] { "/a/1.png", "/a/2.png" }, "/a/1.png /a/2.png")]
    [InlineData("just words", new string[0], "just words")]
    [InlineData("", new string[0], "")]
    public void TheTypedLineIsTheCaptionThenEveryPathAsItsOwnWord(string caption, string[] paths, string expected) =>
        Assert.Equal(expected, PeerPictures.TypedLine(caption, paths));

    [Fact]
    public void AContainerCarriesTheCaptionAndEveryPictureByteForByte()
    {
        byte[] a = [1, 2, 3];
        byte[] b = [];
        byte[] c = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();

        var decoded = PeerPictures.Decode(PeerPictures.Encode("a caption — with ünïcode", [a, b, c]));

        Assert.NotNull(decoded);
        Assert.Equal("a caption — with ünïcode", decoded.Value.Caption);
        Assert.Equal(3, decoded.Value.Pictures.Count);
        Assert.Equal(a, decoded.Value.Pictures[0]);
        Assert.Equal(b, decoded.Value.Pictures[1]);
        Assert.Equal(c, decoded.Value.Pictures[2]);
    }

    [Fact]
    public void AContainerWithNoPicturesAndNoCaptionStillDecodes()
    {
        var decoded = PeerPictures.Decode(PeerPictures.Encode("", []));
        Assert.Equal(("", 0), (decoded!.Value.Caption, decoded.Value.Pictures.Count));
    }

    [Fact]
    public void AContainerThatIsNotOneIsNullHoweverItFails()
    {
        var good = PeerPictures.Encode("hi", [[9, 9]]);
        Assert.NotNull(PeerPictures.Decode(good));

        // Wrong magic and too short to have any.
        Assert.Null(PeerPictures.Decode(Encoding.ASCII.GetBytes("NOPE1" + new string('x', 20))));
        Assert.Null(PeerPictures.Decode([1, 2]));
        // Bytes left over after the last picture.
        Assert.Null(PeerPictures.Decode([.. good, 0]));
        // Cut anywhere: the caption length, the caption, the count, a picture's length, its bytes.
        for (var cut = 5; cut < good.Length; cut++) Assert.Null(PeerPictures.Decode(good[..cut]));
    }

    [Fact]
    public void ALyingLengthIsRefusedBeforeAnythingIsAllocated()
    {
        // A caption length of int.MaxValue, a negative one, and a picture length past the end.
        byte[] magic = Encoding.ASCII.GetBytes("PICS1");
        Assert.Null(PeerPictures.Decode([.. magic, 0x7F, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0]));
        Assert.Null(PeerPictures.Decode([.. magic, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0]));
        Assert.Null(PeerPictures.Decode([.. magic, 0, 0, 0, 0, 0, 0, 0, 1, 0x7F, 0xFF, 0xFF, 0xFF]));
        // A count only a hostile peer sends: more than twice what the limits could ever need.
        Assert.Null(PeerPictures.Decode([.. magic, 0, 0, 0, 0, 0, 0, 0, 17]));
        // ...and the largest count that is still read (the limits then answer for the excess).
        Assert.NotNull(PeerPictures.Decode(PeerPictures.Encode("", Enumerable.Repeat(new byte[] { 1 }, 16).ToList())));
    }

    [Fact]
    public void TheMostPiecesAMessageWithinTheLimitsCanTakeIsAboutTwoHundred()
    {
        var needed = (PeerPictures.MaxMessageBytes + MirrorProtocol.PictureChunkBytes - 1) / MirrorProtocol.PictureChunkBytes;
        Assert.True(PeerPictures.MaxPieces >= needed);
        Assert.True(PeerPictures.MaxPieces <= needed + 8);
    }

    [Fact]
    public void RejectedPicturesRoundTripByPositionAndReason()
    {
        var field = PeerPictures.EncodeRejected([(0, PeerPictures.TooLarge), (2, PeerPictures.NotPicture)]);
        Assert.Equal("0:too_large,2:not_picture", field);
        Assert.Equal([(0, PeerPictures.TooLarge), (2, PeerPictures.NotPicture)], PeerPictures.ParseRejected(field));

        Assert.Empty(PeerPictures.ParseRejected(null));
        Assert.Empty(PeerPictures.ParseRejected(""));
    }

    [Fact]
    public void AnUnreadableRejectionIsSkippedAndAnUnknownReasonReadsAsNotAPicture()
    {
        // No index, no colon, a negative-looking index: skipped. A reason this build has no word for
        // is read as the safe one rather than carried into a sentence.
        Assert.Equal([(3, PeerPictures.NotPicture)], PeerPictures.ParseRejected("x:too_large,nocolon,:oops,-1:too_large,3:something_new"));
        Assert.True(PeerPictures.IsKnownReason(PeerPictures.Unsaved));
        Assert.False(PeerPictures.IsKnownReason("something_new"));
        Assert.False(PeerPictures.IsKnownReason(null));
    }

    [Fact]
    public void PathsRoundTripAndNothingIsNoPaths()
    {
        string[] paths = ["/tmp/a/paste-1.png", "/tmp/a/paste-2.jpg"];
        Assert.Equal(paths, PeerPictures.ParsePaths(PeerPictures.EncodePaths(paths)));
        Assert.Empty(PeerPictures.ParsePaths(null));
        Assert.Empty(PeerPictures.ParsePaths(""));
    }

    [Fact]
    public void TheHelloFlagIsOnlyOneAndAMissingFieldIsNo()
    {
        Assert.True(MirrorProtocol.SaysItTakesPictures(new Dictionary<string, string> { ["ps"] = "1" }));
        Assert.False(MirrorProtocol.SaysItTakesPictures(new Dictionary<string, string> { ["ps"] = "0" }));
        Assert.False(MirrorProtocol.SaysItTakesPictures(new Dictionary<string, string> { ["rf"] = "1" }));
        Assert.False(MirrorProtocol.SaysItTakesPictures(null));
    }
}
