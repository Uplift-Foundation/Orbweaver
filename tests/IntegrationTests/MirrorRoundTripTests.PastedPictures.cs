using System.Text;
using Xunit;

namespace Orbweaver.Tests;

// CB-583: a message with pictures pasted into it, end to end over the peer link's frames: the real
// RemoteMirrorClient cutting it into pieces, the real RemoteMirrorServer gathering them, the real
// PictureSendHandler checking and keeping them, and a fake terminal and messaging socket under it.
// Only the two SendFrame delegates stand in for PeerLink, as in the rest of this class.
//
// Every refusal is paired with the same send going through, so a refusal cannot be a broken setup,
// and each one asserts that the text arrived anyway.
public partial class MirrorRoundTripTests
{
    private static byte[] PngOf(int length, byte fill = 5)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, fill);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        return bytes;
    }

    private static byte[] JpgOf(int length)
    {
        var bytes = new byte[length];
        new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(bytes, 0);
        return bytes;
    }

    // Saves under the test's own folder, so nothing lands in the real pasted-pictures directory.
    private string SavePictureInDir(byte[] bytes, string kind)
    {
        var path = Path.Combine(_dir, $"far-{Guid.NewGuid():N}.{kind}");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private async Task<Harness> PicturesHarnessAsync(
        bool wireDelivery = false, bool ungated = false, Func<byte[], string, string?>? save = null,
        Action<SessionStatus>? shape = null, bool replyEnabled = true, string name = "painter", bool typeFails = false)
    {
        var harness = new Harness(_dir, wireDelivery: wireDelivery, ungated: ungated,
            savePicture: save ?? SavePictureInDir) { ReplyEnabled = replyEnabled, TypeFails = typeFails };
        harness.AddSession(name, WriteTranscript($"pics-{Guid.NewGuid():N}.jsonl", Conversation(2)), shape);
        Assert.True(await harness.HandshakeAsync(name));
        return harness;
    }

    private static MirrorProtocol.MirrorFrame LastReplyTo(Harness harness) =>
        MirrorProtocol.TryParseFrame(harness.ToClient.Last())!;

    // --- the claim ------------------------------------------------------------------------

    // A message larger than one piece crosses as several under one id, arrives byte for byte, is kept
    // as files under names the far side made, and is typed as the caption then the paths.
    [Fact]
    public async Task APictureMessageCrossesInPiecesAndIsTypedAsTheCaptionThenTheFarPaths()
    {
        var harness = await PicturesHarnessAsync();
        var big = PngOf(MirrorProtocol.PictureChunkBytes * 2 + 100);
        var small = JpgOf(300);

        Assert.True(harness.Client.SpeaksPictures("painter"));
        Assert.Equal(MirrorProtocol.PicYes, harness.Client.StateFor("painter").Entry!.Pic);

        var outcome = await harness.Client.SendPicturesAsync("painter", "look at these", [big, small]);

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaTyped, outcome.Via);
        Assert.Empty(outcome.Rejected);
        Assert.Equal(2, outcome.Paths.Count);
        Assert.True(harness.PicsFrames >= 3, "the message was cut into pieces");
        Assert.Equal($"look at these {outcome.Paths[0]} {outcome.Paths[1]}", harness.Typed.Single().Text);
        Assert.Equal(big, File.ReadAllBytes(outcome.Paths[0]));
        Assert.Equal(small, File.ReadAllBytes(outcome.Paths[1]));
        Assert.EndsWith(".png", outcome.Paths[0]);
        Assert.EndsWith(".jpg", outcome.Paths[1]);
    }

    // Control for the older-far-side case just below: the same session, with the flag, is told it can.
    // Without it the near side has no business sending a PICS at all, and a Buddy that old would
    // never answer one.
    [Fact]
    public async Task AFarSideWithoutTheFlagIsNotToldItCanTakePicturesAndNeverSeesAPicsFrame()
    {
        var harness = new Harness(_dir, savePicture: SavePictureInDir) { FarPredatesPictures = true };
        harness.AddSession("painter", WriteTranscript("pics-old.jsonl", Conversation(2)));
        Assert.True(await harness.HandshakeAsync("painter"));

        Assert.False(harness.Client.SpeaksPictures("painter"));
        Assert.Equal(0, harness.PicsFrames);

        // Its text still goes, by the request it does know.
        var text = await harness.Client.SendInputDetailedAsync("painter", "just words");
        Assert.Null(text.Error);
        Assert.Equal("just words", harness.Typed.Single().Text);
    }

    [Fact]
    public async Task AFarSideThatNeverSavesPicturesDoesNotSayItAndRefusesAPicsAsUnsupported()
    {
        var harness = new Harness(_dir);
        harness.AddSession("painter", WriteTranscript("pics-none.jsonl", Conversation(2)));
        Assert.True(await harness.HandshakeAsync("painter"));

        Assert.False(harness.Client.SpeaksPictures("painter"));
        Assert.Null(harness.Client.StateFor("painter").Entry!.Pic);

        var forced = await harness.Client.SendPicturesAsync("painter", "x", [PngOf(20)]);

        Assert.Equal(MirrorProtocol.ErrUnsupported, forced.Error);
        Assert.Empty(harness.Typed);
    }

    // --- a session that takes none ------------------------------------------------------------

    [Fact]
    public async Task ADesktopHostedSessionSaysDesktopAndGetsTheTextAloneWhateverThePicturesAre()
    {
        var harness = await PicturesHarnessAsync(wireDelivery: true, shape: s => s.Entrypoint = SessionStatus.DesktopEntrypoint);
        harness.Paneless.Add("painter");
        harness.CanDeliverAnswer = true;

        Assert.Equal(MirrorProtocol.PicDesktop, harness.Client.StateFor("painter").Entry!.Pic);

        // A near side that ignored `pic` and sent anyway: the far side still refuses every picture
        // and still delivers the words.
        var outcome = await harness.Client.SendPicturesAsync("painter", "hello desktop", [PngOf(40), JpgOf(40)]);

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaMessage, outcome.Via);
        Assert.Equal([(0, PeerPictures.NoPictures), (1, PeerPictures.NoPictures)], outcome.Rejected);
        Assert.Empty(outcome.Paths);
        Assert.Equal("hello desktop", harness.Delivered.Single().Text);
        Assert.Empty(Directory.GetFiles(_dir, "far-*"));
    }

    // --- a picture that fails the far check ---------------------------------------------------------

    [Fact]
    public async Task ANonPictureByteStreamSentAsAPngIsRefusedByItsBytesAndTheTextAndTheGoodPictureStillArrive()
    {
        var harness = await PicturesHarnessAsync();
        var text = Encoding.UTF8.GetBytes("#!/bin/sh\nrm -rf nothing\n");

        var outcome = await harness.Client.SendPicturesAsync("painter", "one is not", [text, PngOf(64)]);

        Assert.Null(outcome.Error);
        Assert.Equal([(0, PeerPictures.NotPicture)], outcome.Rejected);
        Assert.Equal($"one is not {outcome.Paths.Single()}", harness.Typed.Single().Text);
        Assert.Single(Directory.GetFiles(_dir, "far-*"));
    }

    [Fact]
    public async Task AnOverLimitPictureIsNamedAndTheTextAndTheOthersArriveAndOneWithinTheLimitIsKept()
    {
        var harness = await PicturesHarnessAsync();
        var over = PngOf((int)PeerPictures.MaxPictureBytes + 1);

        var outcome = await harness.Client.SendPicturesAsync("painter", "big one", [over, PngOf(64)]);

        Assert.Null(outcome.Error);
        Assert.Equal([(0, PeerPictures.TooLarge)], outcome.Rejected);
        Assert.Equal($"big one {outcome.Paths.Single()}", harness.Typed.Single().Text);

        // Control: a picture exactly at the limit is kept.
        var at = await harness.Client.SendPicturesAsync("painter", "at the limit", [PngOf((int)PeerPictures.MaxPictureBytes)]);
        Assert.Empty(at.Rejected);
        Assert.Single(at.Paths);
    }

    [Fact]
    public async Task ANinthPictureIsTooManyAndTheEightBeforeItAreKept()
    {
        var harness = await PicturesHarnessAsync();
        var nine = Enumerable.Range(0, 9).Select(i => PngOf(32, (byte)i)).ToList();

        var outcome = await harness.Client.SendPicturesAsync("painter", "nine", nine);

        Assert.Null(outcome.Error);
        Assert.Equal([(8, PeerPictures.TooMany)], outcome.Rejected);
        Assert.Equal(8, outcome.Paths.Count);
        Assert.StartsWith("nine ", harness.Typed.Single().Text);
    }

    // --- a partial failure ---------------------------------------------------------------------------

    [Fact]
    public async Task APictureTheFarSideCannotKeepIsNamedWhileTheTextAndTheOthersGo()
    {
        var saves = 0;
        var harness = await PicturesHarnessAsync(save: (bytes, kind) =>
            ++saves == 2 ? null : SavePictureInDir(bytes, kind));

        var outcome = await harness.Client.SendPicturesAsync("painter", "three", [PngOf(30), PngOf(31), PngOf(32)]);

        Assert.Null(outcome.Error);
        Assert.Equal([(1, PeerPictures.Unsaved)], outcome.Rejected);
        Assert.Equal(2, outcome.Paths.Count);
        Assert.Equal($"three {outcome.Paths[0]} {outcome.Paths[1]}", harness.Typed.Single().Text);
    }

    // CB-583: the real save seam re-encodes, so a picture with a valid header over a corrupt body is
    // reported back as unsaved while the caption and a good picture are still typed.
    [Fact]
    public async Task APictureThatDoesNotDecodeIsReportedUnsavedWhileTheCaptionAndAGoodOneAreTyped()
    {
        using var bitmap = new SkiaSharp.SKBitmap(6, 4);
        bitmap.Erase(SkiaSharp.SKColors.Teal);
        using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
        var good = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray();
        var corrupt = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }
            .Concat(Enumerable.Repeat((byte)0x5A, 120)).ToArray();
        var harness = await PicturesHarnessAsync(save: (bytes, kind) => ChatAttachments.SaveBytes(_dir, bytes, kind));

        var outcome = await harness.Client.SendPicturesAsync("painter", "one is broken", [corrupt, good]);

        Assert.Null(outcome.Error);
        Assert.Equal([(0, PeerPictures.Unsaved)], outcome.Rejected);
        Assert.Single(outcome.Paths);
        Assert.EndsWith(".png", outcome.Paths[0]);
        Assert.Equal($"one is broken {outcome.Paths[0]}", harness.Typed.Single().Text);
    }

    [Fact]
    public async Task NothingToTypeIsRefusedAsABadPictureAndNothingIsTyped()
    {
        var harness = await PicturesHarnessAsync();

        var outcome = await harness.Client.SendPicturesAsync("painter", "", [Encoding.UTF8.GetBytes("not a picture")]);

        Assert.Equal(MirrorProtocol.ErrBadPicture, outcome.Error);
        Assert.Equal([(0, PeerPictures.NotPicture)], outcome.Rejected);
        Assert.Empty(harness.Typed);
    }

    // --- the text always gets through: each route hands to the next ----------------------------------

    [Fact]
    public async Task ATerminalThatRefusesTheTextHandsTheSameLineToTheMessagingSocket()
    {
        var harness = await PicturesHarnessAsync(wireDelivery: true, typeFails: true);
        harness.CanDeliverAnswer = true;
        harness.DeliverAgentStatus = "working";

        var outcome = await harness.Client.SendPicturesAsync("painter", "by the other route", [PngOf(50)]);

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaMessage, outcome.Via);
        Assert.Equal("working", outcome.AgentStatus);
        Assert.Single(harness.Typed);
        Assert.Equal(harness.Typed.Single().Text, harness.Delivered.Single().Text);
        Assert.Equal($"by the other route {outcome.Paths.Single()}", harness.Delivered.Single().Text);
    }

    [Fact]
    public async Task AScreenNotAtItsPromptHandsOverToTheMessagingSocketToo()
    {
        var harness = await PicturesHarnessAsync(wireDelivery: true);
        harness.CanDeliverAnswer = true;
        harness.Screen = PaneFixtures.MiniExitDialog;

        var outcome = await harness.Client.SendPicturesAsync("painter", "behind a dialog", [PngOf(50)]);

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaMessage, outcome.Via);
        Assert.Empty(harness.Typed);
        Assert.Contains("behind a dialog", harness.Delivered.Single().Text);
    }

    [Fact]
    public async Task WhenEveryRouteRefusesTheErrorIsTheTerminalsAndTheKeptPicturesAreNamedInTheRejectionsOfNone()
    {
        var harness = await PicturesHarnessAsync(wireDelivery: true, typeFails: true);
        harness.CanDeliverAnswer = true;
        harness.DeliverResult = DeliveryResult.SocketRefused;

        var outcome = await harness.Client.SendPicturesAsync("painter", "nowhere", [PngOf(50), Encoding.UTF8.GetBytes("nope")]);

        Assert.Equal(MirrorProtocol.ErrTypeFailed, outcome.Error);
        // The refusal of the line is not a verdict on the pictures, but the one that was not a
        // picture still says so.
        Assert.Equal([(1, PeerPictures.NotPicture)], outcome.Rejected);
        Assert.Empty(outcome.Paths);
    }

    [Fact]
    public async Task ATerminalThatThrowsWhileTypingIsAFailedRouteAndTheLineGoesToTheSocket()
    {
        var harness = await PicturesHarnessAsync(wireDelivery: true);
        harness.CanDeliverAnswer = true;
        harness.TypeThrows = true;

        var outcome = await harness.Client.SendPicturesAsync("painter", "past the gate", [PngOf(50)]);

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaMessage, outcome.Via);
        Assert.Empty(harness.Typed);
        Assert.StartsWith("past the gate ", harness.Delivered.Single().Text);

        // And with no socket to hand to, the same throw is an ordinary refusal of the terminal.
        var alone = await PicturesHarnessAsync();
        alone.TypeThrows = true;
        Assert.Equal(MirrorProtocol.ErrTypeFailed, (await alone.Client.SendPicturesAsync("painter", "x", [PngOf(50)])).Error);
    }

    [Fact]
    public async Task ASessionWithOnlyAMessagingSocketThatHasNoRegistryEntryIsNotRegistered()
    {
        var harness = await PicturesHarnessAsync(wireDelivery: true);
        harness.Paneless.Add("painter");
        harness.CanDeliverAnswer = true;
        harness.DeliverResult = DeliveryResult.NoRegistryEntry;

        var outcome = await harness.Client.SendPicturesAsync("painter", "gone", [PngOf(50)]);

        Assert.Equal(MirrorProtocol.ErrNotRegistered, outcome.Error);
    }

    [Fact]
    public async Task AMessagingSocketThatThrowsIsADeliveryFailureNotACrash()
    {
        var harness = await PicturesHarnessAsync(wireDelivery: true);
        harness.Paneless.Add("painter");
        harness.CanDeliverAnswer = true;
        harness.DeliverThrows = true;

        var outcome = await harness.Client.SendPicturesAsync("painter", "boom", [PngOf(50)]);

        Assert.Equal(MirrorProtocol.ErrDeliverFailed, outcome.Error);
    }

    [Fact]
    public async Task ASessionWithNoPaneAndNoSocketHasNowhereToTypeAndSaysSo()
    {
        var harness = await PicturesHarnessAsync();
        harness.Paneless.Add("painter");

        var outcome = await harness.Client.SendPicturesAsync("painter", "x", [PngOf(50)]);

        Assert.Equal(MirrorProtocol.ErrNoPane, outcome.Error);
    }

    [Fact]
    public async Task AFarMachineWithReplyingOffRefusesAndKeepsNothing()
    {
        var harness = await PicturesHarnessAsync(replyEnabled: false);

        var outcome = await harness.Client.SendPicturesAsync("painter", "x", [PngOf(50)]);

        Assert.Equal(MirrorProtocol.ErrReplyOff, outcome.Error);
        Assert.Empty(harness.Typed);
        Assert.Empty(Directory.GetFiles(_dir, "far-*"));
    }

    [Fact]
    public async Task ASessionTheFarSideDoesNotKnowIsNoSessionAndOneTheNearSideDoesNotKnowNeverLeaves()
    {
        var harness = await PicturesHarnessAsync();

        Assert.Equal(MirrorProtocol.ErrNoSession, (await harness.Client.SendPicturesAsync("never-heard", "x", [PngOf(50)])).Error);
        Assert.Equal(0, harness.PicsFrames);

        // The far side forgot it between the roster and the request.
        var forgotten = MirrorProtocol.BuildFrame(MirrorProtocol.Pics, "id-forgotten",
            new Dictionary<string, string>
            {
                ["n"] = MirrorProtocol.Encode("ghost"), ["seq"] = "0", ["of"] = "1",
                ["H"] = MirrorProtocol.Hash(PeerPictures.Encode("x", []))
            }, PeerPictures.Encode("x", []));
        harness.ToClient.Clear();
        await harness.Server.HandleAsync(Harness.NearRelay, MirrorProtocol.TryParseFrame(forgotten)!);
        await harness.Server.PicsInFlight;

        var reply = LastReplyTo(harness);
        Assert.Equal(MirrorProtocol.Err, reply.Type);
        Assert.Equal(MirrorProtocol.ErrNoSession, reply.Get("code"));
    }

    // --- silence and a courier that fails -------------------------------------------------------------

    [Fact]
    public async Task AnAnswerThatNeverComesIsNoReplyBecauseTheFarSideMayWellHaveTypedIt()
    {
        var harness = await PicturesHarnessAsync();
        harness.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(300);
        harness.DropReplies = true;

        var outcome = await harness.Client.SendPicturesAsync("painter", "did it go", [PngOf(50)]);

        Assert.Equal(MirrorProtocol.ErrNoReply, outcome.Error);
        // It did: the far side typed it and only the answer was lost.
        Assert.StartsWith("did it go ", harness.Typed.Single().Text);
    }

    [Fact]
    public async Task ACourierThatFailsBeforeTheLastPieceLeavesNothingTypedAndTheSendUnsent()
    {
        var harness = await PicturesHarnessAsync();
        harness.CourierThrows = true;

        var outcome = await harness.Client.SendPicturesAsync("painter", "x", [PngOf(MirrorProtocol.PictureChunkBytes * 2)]);

        Assert.Equal(MirrorProtocol.ErrUnsupported, outcome.Error);
        Assert.Empty(harness.Typed);
    }

    // --- the far side's own checks on what arrives ---------------------------------------------------------

    private static MirrorProtocol.MirrorFrame Piece(
        string id, int seq, int of, byte[] payload, string? whole = null, string name = "painter",
        string? route = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["n"] = route ?? MirrorProtocol.Encode(name),
            ["seq"] = seq.ToString(),
            ["of"] = of.ToString()
        };
        if (whole is not null) fields["H"] = whole;
        return MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(MirrorProtocol.Pics, id, fields, payload))!;
    }

    private async Task<MirrorProtocol.MirrorFrame> ServeAsync(Harness harness, MirrorProtocol.MirrorFrame frame)
    {
        harness.ToClient.Clear();
        await harness.Server.HandleAsync(Harness.NearRelay, frame);
        await harness.Server.PicsInFlight;
        return LastReplyTo(harness);
    }

    [Fact]
    public async Task AFrameWithNoSessionNameAMalformedHeaderOrTooManyPiecesIsRefusedBeforeAnythingIsBuffered()
    {
        var harness = await PicturesHarnessAsync();
        var body = PeerPictures.Encode("x", []);

        var noName = MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(MirrorProtocol.Pics, "i1",
            new Dictionary<string, string> { ["seq"] = "0", ["of"] = "1" }, body))!;
        Assert.Equal(MirrorProtocol.ErrNoSession, (await ServeAsync(harness, noName)).Get("code"));

        Assert.Equal(MirrorProtocol.ErrBadFrame, (await ServeAsync(harness, Piece("i2", 1, 1, body))).Get("code"));
        Assert.Equal(MirrorProtocol.ErrBadFrame, (await ServeAsync(harness, Piece("i3", -1, 1, body))).Get("code"));
        Assert.Equal(MirrorProtocol.ErrBadFrame, (await ServeAsync(harness, Piece("i4", 0, 0, body))).Get("code"));
        Assert.Equal(MirrorProtocol.ErrBadFrame,
            (await ServeAsync(harness, Piece("i5", 0, PeerPictures.MaxPieces + 1, body))).Get("code"));

        // A piece over the piece size is refused too.
        var fat = new byte[MirrorProtocol.PictureChunkBytes + 1];
        Assert.Equal(MirrorProtocol.ErrBadFrame, (await ServeAsync(harness, Piece("i6", 0, 2, fat))).Get("code"));

        // Control: the same container, well-formed, is served.
        Assert.Equal(MirrorProtocol.Ok, (await ServeAsync(harness, Piece("i7", 0, 1, body, MirrorProtocol.Hash(body)))).Type);
        Assert.Equal("x", harness.Typed.Single().Text);
    }

    [Fact]
    public async Task APieceThatFailsItsHashIsRefusedAsBadHashAndTypesNothing()
    {
        var harness = await PicturesHarnessAsync();
        var body = PeerPictures.Encode("x", []);
        var line = MirrorProtocol.BuildFrame(MirrorProtocol.Pics, "bad1",
            new Dictionary<string, string> { ["n"] = MirrorProtocol.Encode("painter"), ["seq"] = "0", ["of"] = "1", ["H"] = MirrorProtocol.Hash(body) }, body);
        var start = line.IndexOf(";p=", StringComparison.Ordinal);
        var end = line.IndexOf(";h=", StringComparison.Ordinal);
        var mangled = line[..(start + 3)] + Convert.ToBase64String(Encoding.UTF8.GetBytes("something else")) + line[end..];

        var reply = await ServeAsync(harness, MirrorProtocol.TryParseFrame(mangled)!);

        Assert.Equal(MirrorProtocol.ErrBadHash, reply.Get("code"));
        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task APayloadThatIsNotAContainerOrChangesItsPieceCountIsBadFrameAndNothingIsTyped()
    {
        var harness = await PicturesHarnessAsync();
        var junk = Encoding.UTF8.GetBytes("this verifies and is still not a PICS container");

        // Verifies, completes, and is not a container.
        var notContainer = await ServeAsync(harness, Piece("j1", 0, 1, junk, MirrorProtocol.Hash(junk)));
        Assert.Equal(MirrorProtocol.ErrBadFrame, notContainer.Get("code"));

        // The piece count changes mid-transfer.
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("j2", 0, 2, junk));
        var changed = await ServeAsync(harness, Piece("j2", 1, 3, junk));
        Assert.Equal(MirrorProtocol.ErrBadFrame, changed.Get("code"));

        // The whole-message hash is wrong although every piece verified.
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("j3", 0, 2, junk));
        var wrongWhole = await ServeAsync(harness, Piece("j3", 1, 2, junk, MirrorProtocol.Hash(Encoding.UTF8.GetBytes("different"))));
        Assert.Equal(MirrorProtocol.ErrBadFrame, wrongWhole.Get("code"));

        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task AMessageThatBuffersMoreThanItsCeilingIsTooLargeAndOneAtTheCeilingIsServed()
    {
        var harness = await PicturesHarnessAsync();
        harness.Server.PicsBufferCap = 150;
        var body = PeerPictures.Encode("x", [PngOf(60)]);
        var half = body.Length / 2;

        await harness.Server.HandleAsync(Harness.NearRelay, Piece("k1", 0, 2, body[..half]));
        var over = await ServeAsync(harness, Piece("k1", 1, 2, [.. new byte[200]]));
        Assert.Equal(MirrorProtocol.ErrTooLarge, over.Get("code"));

        // Control: the same message within the ceiling.
        harness.Server.PicsBufferCap = 10_000;
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("k2", 0, 2, body[..half]));
        var ok = await ServeAsync(harness, Piece("k2", 1, 2, body[half..], MirrorProtocol.Hash(body)));
        Assert.Equal(MirrorProtocol.Ok, ok.Type);
    }

    [Fact]
    public async Task TwoMessagesCanArriveAtOnceAThirdEvictsTheOldestAndNeitherOfTheTwoIsRefusedAsBusy()
    {
        var harness = await PicturesHarnessAsync();
        var body = PeerPictures.Encode("x", []);
        var half = body.Length / 2;
        string Hash(byte[] b) => MirrorProtocol.Hash(b);

        await harness.Server.HandleAsync(Harness.NearRelay, Piece("p1", 0, 2, body[..half]));
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("p2", 0, 2, body[..half]));
        Assert.Equal(2, harness.Server.PicsInboundCount);

        // A third starts: the oldest (p1) is dropped to make room and answered with an ERR, never busy.
        harness.ToClient.Clear();
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("p3", 0, 2, body[..half]));
        Assert.Equal(2, harness.Server.PicsInboundCount);
        var evicted = LastReplyTo(harness);
        Assert.Equal(MirrorProtocol.Err, evicted.Type);
        Assert.Equal("p1", evicted.Id);
        Assert.Equal(MirrorProtocol.ErrBadFrame, evicted.Get("code"));

        // The two that remain both complete and both type.
        Assert.Equal(MirrorProtocol.Ok, (await ServeAsync(harness, Piece("p2", 1, 2, body[half..], Hash(body)))).Type);
        Assert.Equal(MirrorProtocol.Ok, (await ServeAsync(harness, Piece("p3", 1, 2, body[half..], Hash(body)))).Type);
        Assert.Equal(["x", "x"], harness.Typed.Select(t => t.Text));
        Assert.Equal(0, harness.Server.PicsInboundCount);

        // The evicted one was answered with an ERR the near side reads as a failed upload, and its
        // late piece starts no message: it neither takes a slot nor evicts a live one.
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("p4", 0, 2, body[..half]));
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("p5", 0, 2, body[..half]));
        harness.ToClient.Clear();
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("p1", 1, 2, body[half..], Hash(body)));
        await harness.Server.PicsInFlight;
        var late = LastReplyTo(harness);
        Assert.Equal(MirrorProtocol.Err, late.Type);
        Assert.Equal("p1", late.Id);
        Assert.Equal(MirrorProtocol.ErrBadFrame, late.Get("code"));
        Assert.Equal(2, harness.Server.PicsInboundCount);
        Assert.Equal(2, harness.Typed.Count);
    }

    [Fact]
    public async Task AMessageThatNeverFinishesIsDroppedWhenItsPeerSendsAgainAfterTheArrivalLimit()
    {
        var harness = await PicturesHarnessAsync();
        var now = DateTime.UtcNow;
        harness.Server.Now = () => now;
        var body = PeerPictures.Encode("x", []);

        await harness.Server.HandleAsync(Harness.NearRelay, Piece("q1", 0, 2, body));
        Assert.Equal(1, harness.Server.PicsInboundCount);

        now += RemoteMirrorServer.PicsArrivalLimit + TimeSpan.FromSeconds(1);
        harness.ToClient.Clear();
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("q2", 0, 1, body, MirrorProtocol.Hash(body)));
        await harness.Server.PicsInFlight;

        // The swept message is answered, so its sender types the text alone.
        var swept = harness.ToClient.Select(l => MirrorProtocol.TryParseFrame(l)!).First(f => f.Id == "q1");
        Assert.Equal(MirrorProtocol.Err, swept.Type);
        Assert.Equal(MirrorProtocol.ErrBadFrame, swept.Get("code"));
        var served = LastReplyTo(harness);

        Assert.Equal(MirrorProtocol.Ok, served.Type);
        Assert.Equal(0, harness.Server.PicsInboundCount);
        Assert.Equal("x", harness.Typed.Single().Text);
    }

    [Fact]
    public async Task AMessageWhosePiecesArriveOverLongerThanTheLimitWithNoGapThatLongIsStillServedAndTyped()
    {
        var harness = await PicturesHarnessAsync();
        var now = DateTime.UtcNow;
        harness.Server.Now = () => now;
        var body = PeerPictures.Encode("slow", []);
        var third = body.Length / 3;
        var gap = RemoteMirrorServer.PicsArrivalLimit * 0.6;

        await harness.Server.HandleAsync(Harness.NearRelay, Piece("s1", 0, 3, body[..third]));
        now += gap;
        await harness.Server.HandleAsync(Harness.NearRelay, Piece("s1", 1, 3, body[third..(2 * third)]));
        now += gap;
        Assert.True(now - DateTime.UtcNow > RemoteMirrorServer.PicsArrivalLimit);

        var served = await ServeAsync(harness, Piece("s1", 2, 3, body[(2 * third)..], MirrorProtocol.Hash(body)));

        Assert.Equal(MirrorProtocol.Ok, served.Type);
        Assert.Equal("slow", harness.Typed.Single().Text);
    }

    [Fact]
    public async Task AFarSideThatThrowsWhileTypingStillAnswersWithAnErrorInsteadOfLeavingTheNearSideToTimeOut()
    {
        var harness = await PicturesHarnessAsync(save: (_, _) => throw new InvalidOperationException("disk gone"));

        // The handler reads a throwing save as an unsaved picture, so this is a delivery of the text.
        var outcome = await harness.Client.SendPicturesAsync("painter", "words", [PngOf(50)]);
        Assert.Null(outcome.Error);
        Assert.Equal([(0, PeerPictures.Unsaved)], outcome.Rejected);

        // And a session lookup that throws is answered, not left.
        var broken = new Harness(_dir, savePicture: SavePictureInDir) { AgentsThrow = false };
        broken.AddSession("painter", WriteTranscript("pics-throw.jsonl", Conversation(2)));
        Assert.True(await broken.HandshakeAsync("painter"));
        broken.AgentsThrow = true;
        var reply = await ServeAsync(broken, Piece("t1", 0, 1, PeerPictures.Encode("x", []), MirrorProtocol.Hash(PeerPictures.Encode("x", []))));
        Assert.Equal(MirrorProtocol.Err, reply.Type);
        Assert.Equal(MirrorProtocol.ErrTypeFailed, reply.Get("code"));
    }

    // The probe's own entry point sends through this same client method; CB-583's `pics` command is
    // tested in PeerProbePicsTests (unit) and run on the real machines by QA.
}
