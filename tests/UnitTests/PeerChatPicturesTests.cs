using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 surface B: a CLI chat's pictures over the peer mirror, as decisions with no link and no real disk.
// The far side names a turn's picture with the `i` a Muse turn already carries; what is decided here is
// which turns get one (the FILE request's own scope rule for a path, none for inline bytes), what is put
// in the store (only the window that was sent), and that a frame without pictures is byte for byte what
// it was. The real disk, the real link and the real near session are MirrorRoundTripTests.Pictures.cs's.
public class PeerChatPicturesTests
{
    private const string Home = "/Users/dev";
    private const string Cwd = "/Users/dev/Source/app";
    private const string InCwd = "/Users/dev/Source/app/shot.png";
    private const string InRoot = "/Users/dev/Pictures/cat.png";
    private const string Outside = "/Users/dev/Documents/tax.png";
    private const string InHome = "/Users/dev/face.png";

    private static FakeBrowseFileSystem Fs(bool windows = false) =>
        new FakeBrowseFileSystem(Home, windows, ["/", "/Users"], ["/System", "/Users/dev/Library"])
            .Add("/").Add("/Users").Add(Home).Add("/Users/dev/Source").Add(Cwd)
            .Add(InCwd, BrowseKind.File)
            .Add("/Users/dev/Pictures").Add(InRoot, BrowseKind.File)
            .Add("/Users/dev/Documents").Add(Outside, BrowseKind.File)
            .Add(InHome, BrowseKind.File)
            .Add("/Users/dev/Library").Add("/Users/dev/Library/x.png", BrowseKind.File)
            .Add("/System");

    // Every file the fake disk holds is a regular file of a few bytes; a directory is a directory.
    private sealed class Reader(FakeBrowseFileSystem fs) : IPeerFileSource
    {
        public PeerFileStat Stat(string canonical) =>
            fs.DirectoryExists(canonical) ? new PeerFileStat(PeerFileKind.Directory, 0, 0, false)
            : canonical.EndsWith(".png") && canonical != "/Users/dev/Source/app/gone.png"
                ? new PeerFileStat(PeerFileKind.Regular, 10, 1700000000000, false)
                : default;

        public Stream? Open(string canonical) => null;
    }

    private static PeerFileEnv Env(BrowseSettings? settings = null, FakeBrowseFileSystem? fs = null)
    {
        fs ??= Fs();
        return new PeerFileEnv(settings ?? new BrowseSettings(["/Users/dev/Pictures"], false), fs, new Reader(fs));
    }

    // A rendition that says which path it was asked for, so a test can see the canonical path was used.
    private static byte[] RenditionOf(string path) => Encoding.UTF8.GetBytes("jpeg of " + path);

    private sealed class Counting
    {
        public readonly List<string> Paths = [];
        public int InlineCalls;
        public Func<byte[], byte[]?> Inline;

        public Counting() => Inline = b => { InlineCalls++; return [.. "small "u8, .. b]; };

        public byte[]? Path(string p) { Paths.Add(p); return RenditionOf(p); }
    }

    private static (PeerChatPictures Pictures, PeerMuseMedia Store, Counting Calls) Make(Func<PeerFileEnv>? files)
    {
        var store = new PeerMuseMedia(PeerMuseMedia.PictureCapacity);
        var calls = new Counting();
        return (new PeerChatPictures(store, files, calls.Path, b => calls.Inline(b)), store, calls);
    }

    // As the parsers make one: marked, and captioned with the picture's file name (CB-552's caption ruling).
    private static ChatTurn PathTurn(string path) =>
        new() { Role = ChatRole.Assistant, Text = Caption(path), PicturePath = path, IsPicture = true };

    private static string Caption(string path) => path.Split('/', '\\')[^1];

    private static ChatTurn ReadTurn(byte[] bytes, string name = "option-01.png") =>
        new() { Role = ChatRole.System, Text = name, ImageBytes = bytes, IsPicture = true };

    // --- the scope gate: a picture is offered exactly when a click would be served --------------

    [Fact]
    public void APathInTheSessionsFolderOrABrowseRootIsOfferedFromItsCanonicalPath()
    {
        var (pictures, _, calls) = Make(() => Env());
        var batch = pictures.Begin(Cwd);

        Assert.Equal(MirrorProtocol.AvatarIdOf(RenditionOf(InCwd)), batch.IdFor(PathTurn(InCwd)));
        Assert.Equal(MirrorProtocol.AvatarIdOf(RenditionOf(InRoot)), batch.IdFor(PathTurn(InRoot)));
        Assert.Equal([InCwd, InRoot], calls.Paths);
    }

    [Theory]
    [InlineData(Outside)]                          // a real file, in no root and not under the session's folder
    [InlineData(InHome)]                           // home itself is never a root unless home is switched on
    [InlineData("/Users/dev/Library/x.png")]       // a system folder
    [InlineData("/Users/dev/Source/app/gone.png")] // in scope, but not there
    [InlineData("/Users/dev/Source/app")]          // in scope, a folder
    [InlineData("shot.png")]                       // relative: never judged against anything
    [InlineData("/Users/dev/Source/app/\u202egnp.png")] // a format character: the FILE shape rule refuses it
    public void APathAClickWouldBeRefusedIsNotOfferedAndNothingIsEncoded(string path)
    {
        var (pictures, _, calls) = Make(() => Env());
        var batch = pictures.Begin(Cwd);

        Assert.Null(batch.IdFor(PathTurn(path)));
        Assert.Empty(calls.Paths);

        // Control: the same batch and settings offer a path a click would be served, so the refusal is the
        // rule's and not an empty setup.
        Assert.NotNull(batch.IdFor(PathTurn(InCwd)));
    }

    [Fact]
    public void TheSessionsFolderCountsOnlyForThatSession()
    {
        var (pictures, _, _) = Make(() => Env());

        Assert.Null(pictures.Begin(sessionCwd: null).IdFor(PathTurn(InCwd)));
        Assert.Null(pictures.Begin("/Users/dev/Documents/elsewhere").IdFor(PathTurn(InCwd)));
        Assert.NotNull(pictures.Begin(Cwd).IdFor(PathTurn(InCwd)));
    }

    [Fact]
    public void HomeSwitchedOnServesAPathUnderHome()
    {
        var (pictures, _, _) = Make(() => Env(new BrowseSettings([], Home: true)));
        Assert.NotNull(pictures.Begin(null).IdFor(PathTurn(InHome)));
    }

    [Fact]
    public void ATildePathIsExpandedAgainstTheServedFilesystemsHomeAndThenJudgedTheSameWay()
    {
        var (pictures, _, calls) = Make(() => Env());
        var batch = pictures.Begin(Cwd);

        Assert.NotNull(batch.IdFor(PathTurn("~/Source/app/shot.png")));
        Assert.Equal([InCwd], calls.Paths);
        Assert.Null(batch.IdFor(PathTurn("~/Documents/tax.png")));
    }

    [Fact]
    public void ABackslashTildeIsHomeOnlyOnAWindowsFilesystem()
    {
        var env = Env();
        Assert.Null(PeerChatPictures.Servable(@"~\Source\app\shot.png", Cwd, env));

        var windows = new FakeBrowseFileSystem(@"C:\Users\dev", true, [@"C:\"], [@"C:\Windows"])
            .Add(@"C:\").Add(@"C:\Users").Add(@"C:\Users\dev").Add(@"C:\Users\dev\proj")
            .Add(@"C:\Users\dev\proj\a.png", BrowseKind.File);
        var winEnv = new PeerFileEnv(new BrowseSettings([], false), windows, new Reader(windows));

        Assert.Equal(@"C:\Users\dev\proj\a.png", PeerChatPictures.Servable(@"~\proj\a.png", @"C:\Users\dev\proj", winEnv));
        Assert.Equal(@"C:\Users\dev\proj\a.png", PeerChatPictures.Servable("~/proj/a.png", @"C:\Users\dev\proj", winEnv));
        Assert.Equal(@"C:\Users\dev\proj\a.png", PeerChatPictures.Servable(@"C:\Users\dev\proj\a.png", @"C:\Users\dev\proj", winEnv));
        Assert.Null(PeerChatPictures.Servable(@"C:\Users\dev\proj\a.png", null, winEnv));
    }

    [Fact]
    public void AServerThatDoesNotServeFilesOffersNoPathPictureButStillOffersInlineBytes()
    {
        var (pictures, _, calls) = Make(files: null);
        var batch = pictures.Begin(Cwd);

        Assert.Null(batch.IdFor(PathTurn(InCwd)));
        Assert.Empty(calls.Paths);
        Assert.NotNull(batch.IdFor(ReadTurn([1, 2, 3])));
    }

    [Fact]
    public void TheSettingsAreReadOncePerBatchSoAChangeCountsFromTheNextRead()
    {
        var reads = 0;
        var settings = new BrowseSettings([], false);
        var (pictures, _, _) = Make(() => { reads++; return Env(settings); });

        var first = pictures.Begin(null);
        Assert.Null(first.IdFor(PathTurn(InRoot)));
        Assert.Null(first.IdFor(PathTurn(InRoot)));
        Assert.Equal(1, reads);

        settings = new BrowseSettings(["/Users/dev/Pictures"], false);
        Assert.Null(first.IdFor(PathTurn(InRoot)));         // the batch keeps the env it read
        Assert.NotNull(pictures.Begin(null).IdFor(PathTurn(InRoot)));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void APathThatDoesNotDecodeIsNotOffered()
    {
        var store = new PeerMuseMedia(PeerMuseMedia.PictureCapacity);
        var pictures = new PeerChatPictures(store, () => Env(), _ => null, b => b);
        Assert.Null(pictures.Begin(Cwd).IdFor(PathTurn(InCwd)));
    }

    // --- inline bytes: no gate, encoded once ------------------------------------------------------------

    [Fact]
    public void InlineBytesNeedNoScopeAndAreEncodedOnceHoweverOftenTheWindowIsReparsed()
    {
        var (pictures, _, calls) = Make(files: null);
        var turn = ReadTurn([9, 8, 7]);

        var id = pictures.Begin(null).IdFor(turn);
        Assert.Equal(MirrorProtocol.AvatarIdOf([.. "small "u8, 9, 8, 7]), id);
        Assert.Equal(id, pictures.Begin(null).IdFor(ReadTurn([9, 8, 7])));
        Assert.Equal(1, calls.InlineCalls);
    }

    [Fact]
    public void InlineBytesThatDoNotDecodeAreNotOfferedAndTheAnswerIsRemembered()
    {
        var calls = 0;
        var pictures = new PeerChatPictures(new PeerMuseMedia(), null, _ => null, _ => { calls++; return null; });

        Assert.Null(pictures.Begin(null).IdFor(ReadTurn([1])));
        Assert.Null(pictures.Begin(null).IdFor(ReadTurn([1])));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void TheInlineCacheIsBoundedAndForgetsTheOldestFirst()
    {
        var (pictures, _, calls) = Make(files: null);
        for (var i = 0; i <= PeerMuseMedia.PictureCapacity; i++)
            pictures.Begin(null).IdFor(ReadTurn([(byte)i, 1]));
        Assert.Equal(PeerMuseMedia.PictureCapacity + 1, calls.InlineCalls);

        pictures.Begin(null).IdFor(ReadTurn([(byte)PeerMuseMedia.PictureCapacity, 1]));
        Assert.Equal(PeerMuseMedia.PictureCapacity + 1, calls.InlineCalls);   // the newest is still held

        pictures.Begin(null).IdFor(ReadTurn([0, 1]));
        Assert.Equal(PeerMuseMedia.PictureCapacity + 2, calls.InlineCalls);   // the first was forgotten
    }

    [Fact]
    public void ATurnWithNoPictureGetsNoIdAndAnEmptyPathOrEmptyBytesIsNoPicture()
    {
        var (pictures, _, calls) = Make(() => Env());
        var batch = pictures.Begin(Cwd);

        Assert.Null(batch.IdFor(new ChatTurn { Role = ChatRole.Assistant, Text = "hello " + InCwd }));
        Assert.Null(batch.IdFor(new ChatTurn { Text = "image", PicturePath = "", IsPicture = true }));
        Assert.Null(batch.IdFor(ReadTurn([])));
        Assert.Empty(calls.Paths);
        Assert.Equal(0, calls.InlineCalls);
    }

    [Fact]
    public void APathPictureWinsOverBytesAlreadyOnTheTurn()
    {
        var (pictures, _, _) = Make(() => Env());
        var id = pictures.Begin(Cwd).IdFor(new ChatTurn { Text = "shot.png", PicturePath = InCwd, ImageBytes = [1], IsPicture = true });
        Assert.Equal(MirrorProtocol.AvatarIdOf(RenditionOf(InCwd)), id);
    }

    // --- the store: only what was sent --------------------------------------------------------------

    [Fact]
    public void OnlyThePicturesOfTheWindowActuallySentAreOffered()
    {
        var (pictures, store, _) = Make(() => Env());
        var batch = pictures.Begin(Cwd);

        // The tail search found both, then sent a smaller window holding only the second.
        var dropped = batch.IdFor(PathTurn(InCwd))!;
        var kept = batch.IdFor(PathTurn(InRoot))!;
        batch.OfferUsed([
            new MirrorProtocol.MirrorTurn("a", "text"),
            new MirrorProtocol.MirrorTurn("a", "", Picture: kept),
            new MirrorProtocol.MirrorTurn("a", "", Picture: "not-one-of-ours:3"),
        ]);

        Assert.Null(store.ById(dropped));
        Assert.Equal(RenditionOf(InRoot), store.ById(kept));
        Assert.Null(store.ById("not-one-of-ours:3"));
    }

    [Fact]
    public void ThePictureStoreHoldsSixtyFourAndTheSixtyFifthEvictsTheFirst()
    {
        var store = new PeerMuseMedia(PeerMuseMedia.PictureCapacity);
        var ids = Enumerable.Range(0, PeerMuseMedia.PictureCapacity + 1)
            .Select(i => store.Offer(Encoding.UTF8.GetBytes("picture " + i))).ToList();

        Assert.Null(store.ById(ids[0]));
        Assert.NotNull(store.ById(ids[1]));
        Assert.NotNull(store.ById(ids[^1]));
        Assert.Equal(64, PeerMuseMedia.PictureCapacity);
    }

    [Fact]
    public void TheAvatarAndClipStoreKeepsItsOwnSmallerCapacity()
    {
        var store = new PeerMuseMedia();
        var ids = Enumerable.Range(0, PeerMuseMedia.Capacity + 1)
            .Select(i => store.Offer(Encoding.UTF8.GetBytes("clip " + i))).ToList();
        Assert.Null(store.ById(ids[0]));
        Assert.NotNull(store.ById(ids[1]));
    }

    [Fact]
    public void OfferingAnIdTheStoreHoldsMakesItTheNewest()
    {
        var store = new PeerMuseMedia(PeerMuseMedia.PictureCapacity);
        var ids = Enumerable.Range(0, PeerMuseMedia.PictureCapacity)
            .Select(i => store.Offer(Encoding.UTF8.GetBytes("picture " + i))).ToList();

        Assert.Equal(ids[0], store.Offer(Encoding.UTF8.GetBytes("picture 0")));   // refreshed, not added twice
        store.Offer("one more"u8.ToArray());

        Assert.NotNull(store.ById(ids[0]));
        Assert.Null(store.ById(ids[1]));
    }

    // qa-mini N-5's nit, measured: a session with 65 pictures, its newest 32 in the tail window and the other 33
    // in the older page. Opened twice. Each send must push out only as many pictures as it adds, never one it is
    // about to send itself: offered in order, re-adding the one missing id evicted the next held id of the same
    // window, and so on down it, so a near side fetching during the send missed more than the one that cannot fit.
    [Fact]
    public void ReopeningASessionWithMorePicturesThanTheStoreHoldsLosesOnlyTheOneThatDoesNotFit()
    {
        var store = new PeerMuseMedia(PeerMuseMedia.PictureCapacity);
        var pictures = new PeerChatPictures(store, null, _ => null, b => b);
        var count = PeerMuseMedia.PictureCapacity + 1;

        List<MirrorProtocol.MirrorTurn> Turns(PeerChatPictures.Batch batch, IEnumerable<int> which) =>
            which.Select(i => new MirrorProtocol.MirrorTurn("s", "",
                Picture: batch.IdFor(ReadTurn(Encoding.UTF8.GetBytes("pic " + i), $"pic-{i}.png")))).ToList();

        var tail = Enumerable.Range(count - 32, 32).ToList();
        var page = Enumerable.Range(0, count - 32).ToList();

        for (var open = 0; open < 2; open++)
        {
            foreach (var part in new[] { tail, page })
            {
                var batch = pictures.Begin(null);
                var turns = Turns(batch, part);
                var missing = turns.Count(t => store.ById(t.Picture) is null);
                var free = PeerMuseMedia.PictureCapacity - Held(store, count);
                var before = store.Evicted;

                batch.OfferUsed(turns);

                Assert.All(turns, t => Assert.NotNull(store.ById(t.Picture)));
                Assert.Equal(Math.Max(0, missing - free), store.Evicted - before);
            }
        }

        Assert.Equal(count - 1, Held(store, count));
    }

    private static int Held(PeerMuseMedia store, int count) =>
        Enumerable.Range(0, count).Count(i => store.ById(MirrorProtocol.AvatarIdOf(Encoding.UTF8.GetBytes("pic " + i))) is not null);

    // --- a window never names more pictures than the store holds -------------------------------------

    private static MirrorProtocol.SentTurn Pic(int i) =>
        new(new MirrorProtocol.MirrorTurn("a", $"p{i}.png", "r" + i / 20, Picture: $"id{i}:1"), true);

    private static MirrorProtocol.SentTurn Say(string text, string? picture = null) =>
        new(new MirrorProtocol.MirrorTurn("a", text, Picture: picture), false);

    [Fact]
    public void AWindowOfAHundredPicturesKeepsTheNewestTheStoreCanHoldAndDropsTheOlderPictureTurnsWhole()
    {
        var (pictures, _, _) = Make(files: null);
        var turns = new List<MirrorProtocol.SentTurn>();
        for (var reply = 0; reply < 5; reply++)
        {
            turns.Add(Say("reply " + reply));
            turns.AddRange(Enumerable.Range(reply * 20, 20).Select(Pic));
        }

        var fitted = pictures.Begin(null).Fit(turns);

        var kept = fitted.Where(t => t.Turn.Picture is not null).Select(t => t.Turn.Picture).ToList();
        Assert.Equal(PeerMuseMedia.PictureCapacity, kept.Count);
        Assert.Equal(Enumerable.Range(100 - PeerMuseMedia.PictureCapacity, PeerMuseMedia.PictureCapacity).Select(i => $"id{i}:1"), kept);
        Assert.Equal(5, fitted.Count(t => !t.IsPicture));                              // every reply's text is still there
        Assert.DoesNotContain(fitted, t => t.IsPicture && t.Turn.Picture is null);      // never caption-only
    }

    [Fact]
    public void AnOrdinaryTurnBeyondTheBoundKeepsItsTextAndLosesOnlyItsPicture()
    {
        var pictures = new PeerChatPictures(new PeerMuseMedia(2), null, _ => null, b => b);
        List<MirrorProtocol.SentTurn> turns = [Say("pasted", "old:1"), Pic(1), Pic(2)];

        var fitted = pictures.Begin(null).Fit(turns);

        Assert.Equal(3, fitted.Count);
        Assert.Equal(("pasted", (string?)null), (fitted[0].Turn.Text, fitted[0].Turn.Picture));
        Assert.Equal(["id1:1", "id2:1"], fitted.Skip(1).Select(t => t.Turn.Picture));
    }

    [Fact]
    public void AWindowWithinTheBoundIsSentAsItIsAndARepeatedIdCountsOnce()
    {
        var pictures = new PeerChatPictures(new PeerMuseMedia(2), null, _ => null, b => b);
        List<MirrorProtocol.SentTurn> turns = [Pic(1), Say("again", "id1:1"), Pic(2), Say("no picture")];

        Assert.Same(turns, pictures.Begin(null).Fit(turns));
    }

    // --- the wire: `i` on picture turns, nothing else moves -----------------------------------------

    private const string At = "2026-12-11T10:00:00.000Z";

    private static string Assistant(string uuid, string text) =>
        $"{{\"type\":\"assistant\",\"uuid\":\"{uuid}\",\"timestamp\":\"{At}\",\"message\":{{\"role\":\"assistant\",\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}}}";

    private static string User(string uuid, string text) =>
        $"{{\"type\":\"user\",\"uuid\":\"{uuid}\",\"timestamp\":\"{At}\",\"message\":{{\"role\":\"user\",\"content\":\"{text}\"}}}}";

    private static readonly string[] Rows = [User("u1", "show me"), Assistant("a1", "here"), Assistant("a2", "and more")];

    [Fact]
    public void TurnsFromPutsTheIdOnlyOnTheTurnsThePictureFunctionNames()
    {
        var turns = MirrorProtocol.TurnsFrom(Rows, MirrorProtocol.CliClaudeCode, t => t.Text == "here" ? "abc:3" : null);

        Assert.Equal([null, "abc:3", null], turns.Select(t => t.Picture));
        Assert.Equal(["show me", "here", "and more"], turns.Select(t => t.Text));
    }

    [Fact]
    public void WithoutAPictureFunctionTheFrameIsByteForByteWhatItWas()
    {
        var before = MirrorProtocol.TurnsFrom(Rows, MirrorProtocol.CliClaudeCode);
        var none = MirrorProtocol.TurnsFrom(Rows, MirrorProtocol.CliClaudeCode, _ => null);

        Assert.All(before, t => Assert.Null(t.Picture));
        Assert.Equal(MirrorProtocol.EncodeTurns(before), MirrorProtocol.EncodeTurns(none));

        // And no "i" key at all, so a receiver of any age reads what it always read.
        var json = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(before,
            new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
        Assert.DoesNotContain("\"i\"", json);
        Assert.DoesNotContain("\"p\"", json);
    }

    [Fact]
    public void ACaptionedPictureTurnSurvivesTheWireAndAdoptionWithItsId()
    {
        var sent = new List<MirrorProtocol.MirrorTurn>
        {
            new("a", "Here are the shots:\n" + InCwd, "a1", 1765447200),
            new("a", "shot.png", "a1", 1765447200, Picture: "abc:3", IsPicture: true),
            new("s", "option-01.png", "r1", 1765447200, Picture: "def:3", IsPicture: true),
        };

        var back = MirrorProtocol.DecodeTurns(MirrorProtocol.EncodeTurns(sent))!;
        var rows = MirrorProtocol.AdoptTurns(back);

        Assert.Equal(3, rows.Count);
        Assert.Equal(["a1", "a1#1", "r1"], rows.Select(r => r.Key));
        Assert.Equal([null, "abc:3", "def:3"], rows.Select(r => r.Picture));
        Assert.Equal(["shot.png", "option-01.png"], rows.Skip(1).Select(r => r.Turn.Text));
        Assert.Equal([false, true, true], rows.Select(r => r.Turn.IsPicture));   // a caption, as on the local panel
        Assert.Equal(ChatRole.Assistant, rows[1].Turn.Role);
        Assert.Equal(ChatRole.System, rows[2].Turn.Role);

        // The near side is never handed a path: what it draws comes by id from the machine that owns the file.
        Assert.All(rows, r => Assert.Null(r.Turn.PicturePath));
        Assert.All(rows, r => Assert.Null(r.Turn.ImageBytes));
    }

    // Whatever the parser captions a picture turn with, a picture turn without an id is not sent at all: not as an
    // empty bubble, and not as a caption-only row repeating a path the reply already links. Decided by the parser's
    // marker, never by the text.
    [Fact]
    public void APictureTurnWithNoIdIsNotSentEvenWithItsCaptionButTheReplyThatNamesItIs()
    {
        string[] rows = [Assistant("a1", "Saved it to " + InCwd)];
        var picture = Assert.Single(ChatTranscript.Map(rows).Select(r => r.Turn), t => t.IsPicture);

        var none = MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode);
        var text = Assert.Single(none);
        Assert.Contains(InCwd, text.Text);
        Assert.Null(text.Picture);

        // Control: the same picture turn crosses, caption and all, once it has an id.
        var with = MirrorProtocol.MirroredTurnsFrom(rows, MirrorProtocol.CliClaudeCode, t => t.IsPicture ? "abc:3" : null);
        Assert.Equal([false, true], with.Select(t => t.IsPicture));
        Assert.Equal([null, true], with.Select(t => t.Turn.IsPicture));          // and the marker crosses as `p`
        Assert.Equal((picture.Text, "abc:3", "a1"), (with[1].Turn.Text, with[1].Turn.Picture, with[1].Turn.Uuid));
    }

    // A turn that names a picture in its text but was not made as a picture turn is conversation, and is sent
    // whether or not anything gives it an id: the drop rule reads the marker, not the text.
    [Fact]
    public void ATurnThatIsNotMarkedAsAPictureIsAlwaysSent()
    {
        string[] rows = [User("u1", "option-01.png"), Assistant("a1", "option-01.png")];

        var sent = MirrorProtocol.MirroredTurnsFrom(rows, MirrorProtocol.CliClaudeCode, _ => null);

        Assert.Equal(["option-01.png", "option-01.png"], sent.Select(t => t.Turn.Text));
        Assert.All(sent, t => Assert.False(t.IsPicture));
    }

    // What a near Buddy built before CB-521 decodes a frame into: the same keys, no `i`.
    private sealed record OlderTurn(
        [property: JsonPropertyName("r")] string Role,
        [property: JsonPropertyName("t")] string Text,
        [property: JsonPropertyName("u")] string? Uuid = null);

    [Fact]
    public void AnOlderNearBuddyReadsAPictureTurnAsTextAndNothingFails()
    {
        var sent = new List<MirrorProtocol.MirrorTurn>
        {
            new("a", "see " + InCwd, "a1"), new("a", "shot.png", "a1", Picture: "abc:3", IsPicture: true),
        };
        var gz = MirrorProtocol.EncodeTurns(sent);

        using var input = new System.IO.Compression.GZipStream(new MemoryStream(gz), System.IO.Compression.CompressionMode.Decompress);
        var old = JsonSerializer.Deserialize<List<OlderTurn>>(input)!;

        // It draws the caption as the turn's text: the file name, never a blank bubble.
        Assert.Equal(["see " + InCwd, "shot.png"], old.Select(t => t.Text));
    }
}
