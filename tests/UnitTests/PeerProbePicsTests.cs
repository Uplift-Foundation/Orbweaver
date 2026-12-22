using Xunit;

namespace Orbweaver.Tests;

// CB-583: `peer-probe ... pics`, the tool that does what the panel does after a paste so a real
// machine can be shown the feature without a click. Its arguments, its decisions and its printed
// lines are driven here through seams; the real client is the one the integration tests drive.
public class PeerProbePicsTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];

    [Fact]
    public void ASessionAndFilesParseWithAnOptionalCaption()
    {
        var (request, error) = PeerProbePics.Parse(["painter", "--text", "look", "/a/1.png", "/a/2.jpg"]);
        Assert.Null(error);
        Assert.Equal("painter", request!.Value.Session);
        Assert.Equal("look", request.Value.Text);
        Assert.Equal(["/a/1.png", "/a/2.jpg"], request.Value.Files);

        var (bare, _) = PeerProbePics.Parse(["painter", "/a/1.png"]);
        Assert.Equal("", bare!.Value.Text);
    }

    [Theory]
    [InlineData("--text", "needs a value")]
    [InlineData("--bogus", "unknown option")]
    public void AFlagWithNoValueOrAnUnknownOneIsAUsageError(string flag, string reason)
    {
        var (request, error) = PeerProbePics.Parse(flag == "--text" ? ["s", "/a.png", flag] : ["s", flag, "/a.png"]);
        Assert.Null(request);
        Assert.Contains(reason, error);
    }

    [Theory]
    [InlineData]
    [InlineData("only-a-session")]
    public void NoFilesIsAUsageError(params string[] args)
    {
        var (request, error) = PeerProbePics.Parse(args);
        Assert.Null(request);
        Assert.Contains("at least one file", error);
    }

    private sealed class Rig
    {
        public bool Takes = true;
        public string? Pic = MirrorProtocol.PicYes;
        public Dictionary<string, byte[]> Disk = new() { ["/a/1.png"] = Png, ["/a/2.png"] = [0x89, 0x50, 0x4E, 0x47, 9] };
        public bool ReadThrows;
        public RemoteMirrorClient.PicturesOutcome Outcome =
            new(null, MirrorProtocol.ViaTyped, null, null, [], ["/far/p1.png", "/far/p2.png"]);
        public RemoteMirrorClient.InputOutcome TextOutcome = new(null, MirrorProtocol.ViaTyped, null);
        public readonly List<(string Text, int Count)> PicturesSent = new();
        public readonly List<string> TextsSent = new();
        public readonly List<string> Said = new();

        public Task<int> Run(string text, params string[] files) =>
            PeerProbePics.RunAsync(new PeerProbePics.Seams(
                Takes, Pic,
                path => Disk.TryGetValue(path, out var b) ? b.Length : -1,
                path => ReadThrows ? throw new IOException("denied") : Task.FromResult(Disk[path]),
                (t, bytes) => { PicturesSent.Add((t, bytes.Count)); return Task.FromResult(Outcome); },
                t => { TextsSent.Add(t); return Task.FromResult(TextOutcome); }),
                new PeerProbePics.Request("painter", text, files), Said.Add);
    }

    [Fact]
    public async Task AFarSideThatTakesPicturesGetsThemAndTheProbePrintsWhatCameBack()
    {
        var rig = new Rig();

        var exit = await rig.Run("look", "/a/1.png", "/a/2.png");

        Assert.Equal(0, exit);
        Assert.Equal([("look", 2)], rig.PicturesSent);
        Assert.Empty(rig.TextsSent);
        Assert.Contains("plan=send", rig.Said);
        Assert.Contains("pics_sent=yes", rig.Said);
        Assert.Contains("outcome=ok", rig.Said);
        Assert.Contains("via=typed", rig.Said);
        Assert.Contains("path1=/far/p1.png", rig.Said);
        Assert.Contains("path2=/far/p2.png", rig.Said);
        Assert.Contains($"file1_sha256={PeerProbeFile.Sha256(Png)}", rig.Said);
        Assert.DoesNotContain(rig.Said, l => l.StartsWith("refused="));
    }

    [Theory]
    [InlineData(false, "yes", "too_old")]
    [InlineData(true, "desktop", "desktop")]
    [InlineData(true, null, "not_said")]
    public async Task ASideThatCannotTakePicturesIsSentTheCaptionAloneAndNoPicsFrame(bool takes, string? pic, string plan)
    {
        var rig = new Rig { Takes = takes, Pic = pic };

        var exit = await rig.Run("hello", "/a/1.png");

        Assert.Equal(0, exit);
        Assert.Contains($"plan={plan}", rig.Said);
        Assert.Contains("pics_sent=no", rig.Said);
        Assert.Contains("text_sent=yes", rig.Said);
        Assert.Contains(rig.Said, l => l.StartsWith("note=Pictures"));
        Assert.Empty(rig.PicturesSent);
        Assert.Equal(["hello"], rig.TextsSent);
    }

    [Fact]
    public async Task ACaptionlessProbeToASideThatCannotTakePicturesSendsNothingAndSaysSo()
    {
        var rig = new Rig { Takes = false };

        Assert.Equal(1, await rig.Run("  ", "/a/1.png"));
        Assert.Contains("text_sent=no", rig.Said);
        Assert.Empty(rig.TextsSent);
        Assert.Empty(rig.PicturesSent);
    }

    [Fact]
    public async Task ATextAloneThatTheFarSideRefusesIsAFailure()
    {
        var rig = new Rig { Takes = false, TextOutcome = new(MirrorProtocol.ErrNoPane, null, null) };

        Assert.Equal(1, await rig.Run("hello", "/a/1.png"));
        Assert.Contains("text_sent=no", rig.Said);
        Assert.Contains($"code={MirrorProtocol.ErrNoPane}", rig.Said);
    }

    [Fact]
    public async Task AFileThatIsMissingOrUnreadableIsRefusedHereAndTheRestGo()
    {
        var rig = new Rig();

        var exit = await rig.Run("look", "/a/1.png", "/a/missing.png");

        Assert.Equal(0, exit);
        Assert.Equal([("look", 1)], rig.PicturesSent);
        Assert.Contains("refused=1:unreadable", rig.Said);
    }

    [Fact]
    public async Task AFileThatCannotBeReadAfterItsSizeWasKnownIsRefusedToo()
    {
        var rig = new Rig { ReadThrows = true };

        var exit = await rig.Run("words", "/a/1.png");

        Assert.Equal(0, exit);   // the caption still goes, alone
        Assert.Contains("refused=0:unreadable", rig.Said);
        Assert.Contains("pics_sent=no", rig.Said);
        Assert.Equal(["words"], rig.TextsSent);
    }

    [Fact]
    public async Task AnOverLimitFileIsRefusedByTheNearCheckBeforeAnythingCrosses()
    {
        var rig = new Rig();
        rig.Disk["/a/huge.png"] = [0x89];
        var sizes = new Dictionary<string, long> { ["/a/1.png"] = 8, ["/a/huge.png"] = PeerPictures.MaxPictureBytes + 1 };

        var exit = await PeerProbePics.RunAsync(new PeerProbePics.Seams(
            true, MirrorProtocol.PicYes, p => sizes[p], p => Task.FromResult(rig.Disk[p]),
            (t, b) => { rig.PicturesSent.Add((t, b.Count)); return Task.FromResult(rig.Outcome); },
            t => Task.FromResult(rig.TextOutcome)),
            new PeerProbePics.Request("painter", "x", ["/a/1.png", "/a/huge.png"]), rig.Said.Add);

        Assert.Equal(0, exit);
        Assert.Equal([("x", 1)], rig.PicturesSent);
        Assert.Contains("refused=1:too_large", rig.Said);
    }

    [Fact]
    public async Task ThePicturesTheFarSideRefusedAreNamedByThePositionTheyWerePastedIn()
    {
        var rig = new Rig
        {
            Outcome = new(null, MirrorProtocol.ViaMessage, null, null, [(1, PeerPictures.NotPicture)], ["/far/p1.png"])
        };

        var exit = await rig.Run("two", "/a/missing.png", "/a/1.png", "/a/2.png");

        // Pasted positions: 0 missing (refused here), 1 and 2 sent, and the far side refused its second.
        Assert.Equal(0, exit);
        Assert.Contains("refused=0:unreadable,2:not_picture", rig.Said);
        Assert.Contains("via=msg", rig.Said);
    }

    [Fact]
    public async Task AFarRefusalOfTheWholeMessageIsPrintedAsItsCodeAndReasonAndIsAFailure()
    {
        var rig = new Rig { Outcome = new(MirrorProtocol.ErrReplyOff, null, null, "replying is off", [], []) };

        Assert.Equal(1, await rig.Run("x", "/a/1.png"));
        Assert.Contains("outcome=err", rig.Said);
        Assert.Contains($"code={MirrorProtocol.ErrReplyOff}", rig.Said);
        Assert.Contains("reason=replying is off", rig.Said);
    }

    [Fact]
    public async Task AFarRefusalWithNoReasonPrintsOnlyTheCode()
    {
        var rig = new Rig { Outcome = new(MirrorProtocol.ErrNoPane, null, null, null, [], []) };

        Assert.Equal(1, await rig.Run("x", "/a/1.png"));
        Assert.DoesNotContain(rig.Said, l => l.StartsWith("reason="));
    }

    [Theory]
    [InlineData(RemotePictures.Plan.Send, "send")]
    [InlineData(RemotePictures.Plan.TooOld, "too_old")]
    [InlineData(RemotePictures.Plan.Desktop, "desktop")]
    [InlineData(RemotePictures.Plan.Muse, "muse")]
    [InlineData(RemotePictures.Plan.NoLiveView, "no_live_view")]
    [InlineData(RemotePictures.Plan.NotSaid, "not_said")]
    public void EveryPlanHasAWord(object plan, string word) =>
        Assert.Equal(word, PeerProbePics.PlanWord((RemotePictures.Plan)plan));
}
