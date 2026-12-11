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

    private static ChatTurn PathTurn(string path) => new() { Role = ChatRole.Assistant, Text = "", PicturePath = path };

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
        Assert.NotNull(batch.IdFor(new ChatTurn { Role = ChatRole.System, Text = "", ImageBytes = [1, 2, 3] }));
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
        var turn = new ChatTurn { Role = ChatRole.System, Text = "", ImageBytes = [9, 8, 7] };

        var id = pictures.Begin(null).IdFor(turn);
        Assert.Equal(MirrorProtocol.AvatarIdOf([.. "small "u8, 9, 8, 7]), id);
        Assert.Equal(id, pictures.Begin(null).IdFor(new ChatTurn { Role = ChatRole.System, Text = "", ImageBytes = [9, 8, 7] }));
        Assert.Equal(1, calls.InlineCalls);
    }

    [Fact]
    public void InlineBytesThatDoNotDecodeAreNotOfferedAndTheAnswerIsRemembered()
    {
        var calls = 0;
        var pictures = new PeerChatPictures(new PeerMuseMedia(), null, _ => null, _ => { calls++; return null; });

        Assert.Null(pictures.Begin(null).IdFor(new ChatTurn { Text = "", ImageBytes = [1] }));
        Assert.Null(pictures.Begin(null).IdFor(new ChatTurn { Text = "", ImageBytes = [1] }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void TheInlineCacheIsBoundedAndForgetsTheOldestFirst()
    {
        var (pictures, _, calls) = Make(files: null);
        for (var i = 0; i <= PeerMuseMedia.PictureCapacity; i++)
            pictures.Begin(null).IdFor(new ChatTurn { Text = "", ImageBytes = [(byte)i, 1] });
        Assert.Equal(PeerMuseMedia.PictureCapacity + 1, calls.InlineCalls);

        pictures.Begin(null).IdFor(new ChatTurn { Text = "", ImageBytes = [(byte)PeerMuseMedia.PictureCapacity, 1] });
        Assert.Equal(PeerMuseMedia.PictureCapacity + 1, calls.InlineCalls);   // the newest is still held

        pictures.Begin(null).IdFor(new ChatTurn { Text = "", ImageBytes = [0, 1] });
        Assert.Equal(PeerMuseMedia.PictureCapacity + 2, calls.InlineCalls);   // the first was forgotten
    }

    [Fact]
    public void ATurnWithNoPictureGetsNoIdAndAnEmptyPathOrEmptyBytesIsNoPicture()
    {
        var (pictures, _, calls) = Make(() => Env());
        var batch = pictures.Begin(Cwd);

        Assert.Null(batch.IdFor(new ChatTurn { Role = ChatRole.Assistant, Text = "hello " + InCwd }));
        Assert.Null(batch.IdFor(new ChatTurn { Text = "", PicturePath = "" }));
        Assert.Null(batch.IdFor(new ChatTurn { Text = "", ImageBytes = [] }));
        Assert.Empty(calls.Paths);
        Assert.Equal(0, calls.InlineCalls);
    }

    [Fact]
    public void APathPictureWinsOverBytesAlreadyOnTheTurn()
    {
        var (pictures, _, _) = Make(() => Env());
        var id = pictures.Begin(Cwd).IdFor(new ChatTurn { Text = "", PicturePath = InCwd, ImageBytes = [1] });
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
                Picture: batch.IdFor(new ChatTurn { Text = "", ImageBytes = Encoding.UTF8.GetBytes("pic " + i) }))).ToList();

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

    // With captions present, a Read picture (inline bytes) with no id goes nowhere: not a caption-only line.
    [Fact]
    public void AnInlinePictureTurnWithNoIdIsDroppedWholeCaptionAndAll()
    {
        string[] rows =
        [
            JsonSerializer.Serialize(new { type = "assistant", uuid = "c1", timestamp = "2026-12-11T18:00:00Z",
                message = new { role = "assistant", content = new object[] { new { type = "tool_use", id = "peer-read-1", name = "Read", input = new { file_path = InCwd } } } } }),
            JsonSerializer.Serialize(new { type = "user", uuid = "r1", timestamp = "2026-12-11T18:00:01Z",
                message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "peer-read-1", content = new object[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data = "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR4nGM4oaEBRwzEcQDRQxGBSNLB6wAAAABJRU5ErkJggg==" } } } } } } }),
        ];
        var none = MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode);
        Assert.DoesNotContain(none, t => t.Text == "shot.png");

        // Control: given an id, the same picture goes, captioned.
        var with = MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode, t => t.IsPicture ? "abc:3" : null);
        Assert.Contains(with, t => t is { Text: "shot.png", Picture: "abc:3" });
    }

    [Fact]
    public void ConversationCountsTurnsWithTextAndNotPictureTurns()
    {
        Assert.Equal(2, RemoteMirrorServer.ConversationIn([
            new("a", "here they are"), new("a", "a.png", Picture: "x:1"), new("s", "image", Picture: "y:1"), new("u", "thanks"),
        ]));
        Assert.Equal(0, RemoteMirrorServer.ConversationIn([]));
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
    }

    [Fact]
    public void AnEmptyTextPictureTurnSurvivesTheWireAndAdoptionWithItsId()
    {
        var sent = new List<MirrorProtocol.MirrorTurn>
        {
            new("a", "Here are the shots:\n" + InCwd, "a1", 1765447200),
            new("a", "", "a1", 1765447200, Picture: "abc:3"),
            new("s", "", "r1", 1765447200, Picture: "def:3"),
        };

        var back = MirrorProtocol.DecodeTurns(MirrorProtocol.EncodeTurns(sent))!;
        var rows = MirrorProtocol.AdoptTurns(back);

        Assert.Equal(3, rows.Count);
        Assert.Equal(["a1", "a1#1", "r1"], rows.Select(r => r.Key));
        Assert.Equal([null, "abc:3", "def:3"], rows.Select(r => r.Picture));
        Assert.Equal("", rows[1].Turn.Text);
        Assert.Equal(ChatRole.Assistant, rows[1].Turn.Role);
        Assert.Equal(ChatRole.System, rows[2].Turn.Role);

        // The near side is never handed a path: what it draws comes by id from the machine that owns the file.
        Assert.All(rows, r => Assert.Null(r.Turn.PicturePath));
        Assert.All(rows, r => Assert.Null(r.Turn.ImageBytes));
    }

    [Fact]
    public void APathPictureTurnWithNoIdIsNotSentButTheReplyThatNamesItIs()
    {
        string[] rows = [Assistant("a1", "Saved it to " + InCwd)];

        var none = MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode);
        var text = Assert.Single(none);
        Assert.Contains(InCwd, text.Text);
        Assert.Null(text.Picture);

        // Control: the parser did emit a picture turn, which an id lets through right after its reply.
        var with = MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode, t => t.PicturePath is null ? null : "abc:3");
        Assert.Equal(2, with.Count);
        Assert.Equal(("shot.png", "abc:3"), (with[1].Text, with[1].Picture));
        Assert.Equal("a1", with[1].Uuid);
    }

    [Fact]
    public void OnlyAnEmptyTurnNamingAPathIsAPathPictureOnly()
    {
        // By the marker, with the caption present: text no longer decides it.
        Assert.True(MirrorProtocol.IsPathPictureOnly(new ChatTurn { Text = "shot.png", PicturePath = InCwd, IsPicture = true }));
        Assert.False(MirrorProtocol.IsPathPictureOnly(new ChatTurn { Text = "", PicturePath = InCwd }));
        Assert.False(MirrorProtocol.IsPathPictureOnly(new ChatTurn { Text = "a.png", PicturePath = "", IsPicture = true }));
        Assert.False(MirrorProtocol.IsPathPictureOnly(new ChatTurn { Text = "image", ImageBytes = [1], IsPicture = true }));
    }

    // What a near Buddy built before CB-521 decodes a frame into: the same keys, no `i`.
    private sealed record OlderTurn(
        [property: JsonPropertyName("r")] string Role,
        [property: JsonPropertyName("t")] string Text,
        [property: JsonPropertyName("u")] string? Uuid = null);

    [Fact]
    public void AnOlderNearBuddyReadsAPictureTurnAsTextAndNothingFails()
    {
        var sent = new List<MirrorProtocol.MirrorTurn> { new("a", "see " + InCwd, "a1"), new("a", "", "a1", Picture: "abc:3") };
        var gz = MirrorProtocol.EncodeTurns(sent);

        using var input = new System.IO.Compression.GZipStream(new MemoryStream(gz), System.IO.Compression.CompressionMode.Decompress);
        var old = JsonSerializer.Deserialize<List<OlderTurn>>(input)!;

        Assert.Equal(["see " + InCwd, ""], old.Select(t => t.Text));
    }
}
