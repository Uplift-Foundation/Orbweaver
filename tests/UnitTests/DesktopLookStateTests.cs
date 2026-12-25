using Xunit;

namespace Orbweaver.Tests;

// CB-598: reading back the state file the orbweaver-account-look mod writes.
// One case per outcome, per malformed shape and per precedence pair, plus the
// real files the CB-594 and CB-597 proofs produced. Interpret() is the rule;
// Read() only adds the disk, so it has its own few cases against a scratch dir.
public class DesktopLookStateTests
{
    private const string Id = "A";
    private const string App = "20.3155.1";
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-25T02:13:12.042Z");

    // Real: a Proof 1 state file from the CB-597 live-proof evidence, profile A
    // on 20.3155.1, kept as written (it holds no ids to mask).
    private const string RealAppliedPc = """
        {
          "version": 1,
          "profile": "A",
          "at": "2026-12-25T02:13:12.042Z",
          "appVersion": "20.3155.1",
          "engineVersion": "2.1.358",
          "surfaces": [
            "desktop"
          ],
          "drawn": true,
          "layers": {
            "palette": "set",
            "badge": "drawn",
            "backdrop": "set",
            "style": "set",
            "sound": "off"
          },
          "problems": []
        }
        """;

    // Real: CB-597 stage 1 on the MacBook, a Desktop session with the old
    // attach-time not-asked line (problems do not stop a look being applied).
    private const string RealAppliedWithProblemMac = """{"version":1,"profile":"A","at":"2026-12-25T00:17:04.680Z","appVersion":"20.3155.1","engineVersion":"2.1.358","surfaces":["desktop"],"drawn":true,"layers":{"palette":"set","badge":"drawn","backdrop":"set","style":"set","sound":"off"},"problems":["backdrop accepted, but Desktop had not asked to draw it by session.attach"]}""";

    // Real: CB-594's session.start write, before CB-597 moved the first write
    // to the attach: nothing attached, not drawn.
    private const string RealStartWriteMac = """{"version":1,"profile":"A","at":"2026-12-25T00:24:52.410Z","appVersion":"20.3155.1","engineVersion":"2.1.358","surfaces":[],"drawn":false,"layers":{"palette":"set","badge":"not-asked","backdrop":"set","style":"set","sound":"off"},"problems":[]}""";

    private static string State(
        string palette = "set",
        string backdrop = "set",
        string style = "set",
        string sound = "off",
        bool drawn = true,
        string? appVersion = App,
        string extraLayers = "",
        string profile = Id,
        string at = "2026-12-25T02:13:12.042Z")
    {
        var app = appVersion is null ? "null" : $"\"{appVersion}\"";
        return $$"""
            {"version":1,"profile":"{{profile}}","at":"{{at}}","appVersion":{{app}},"engineVersion":"2.1.358",
             "surfaces":["desktop"],"drawn":{{(drawn ? "true" : "false")}},
             "layers":{"palette":"{{palette}}","badge":"drawn","backdrop":"{{backdrop}}","style":"{{style}}","sound":"{{sound}}"{{extraLayers}}},
             "problems":[]}
            """;
    }

    private static DesktopLookReading Of(string? json, string? current = App, DateTimeOffset? lastLaunch = null, DateTimeOffset? fileTime = null) =>
        DesktopLookState.Interpret(Id, json, fileTime, current, lastLaunch);

    // --- the real files ---

    [Fact]
    public void TheRealPcStateIsApplied()
    {
        var r = Of(RealAppliedPc);

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Null(r.Reason);
        Assert.Equal(App, r.AppVersion);
        Assert.Equal("2.1.358", r.EngineVersion);
        Assert.True(r.Drawn);
        Assert.Equal(new[] { "desktop" }, r.Surfaces);
        Assert.Equal("drawn", r.Layers["badge"]);
        Assert.Equal(5, r.Layers.Count);
        Assert.Empty(r.DroppedLayers);
        Assert.Empty(r.Problems);
        Assert.Empty(r.Unrecognised);
        Assert.Equal(At, r.WrittenAt);
        Assert.Equal(Id, r.ProfileId);
    }

    [Fact]
    public void AProblemLineAloneDoesNotStopTheLookBeingApplied()
    {
        var r = Of(RealAppliedWithProblemMac);

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Single(r.Problems);
    }

    [Fact]
    public void TheOldStartWriteWaitsForADrawingClient()
    {
        var r = Of(RealStartWriteMac);

        Assert.Equal(DesktopLookStatus.WaitingForSession, r.Status);
        Assert.Equal("no drawing client attached yet", r.Reason);
        Assert.False(r.Drawn);
        Assert.Empty(r.Surfaces);
        Assert.Equal("not-asked", r.Layers["badge"]);
    }

    // --- each outcome ---

    [Theory]
    [InlineData("wont-paint")]
    [InlineData("refused")]
    public void APaletteThatIsNotTakenIsNotSupported(string palette)
    {
        var r = Of(State(palette: palette));

        Assert.Equal(DesktopLookStatus.NotSupported, r.Status);
        Assert.Null(r.Reason);
    }

    [Fact]
    public void ARefusedLayerIsDroppedAndNamedInTheFilesOrder()
    {
        var r = Of(State(style: "refused", backdrop: "refused"));

        Assert.Equal(DesktopLookStatus.LayerDropped, r.Status);
        Assert.Equal(new[] { "backdrop", "style" }, r.DroppedLayers);
    }

    [Fact]
    public void ALayerSwitchedOffIsNotDropped()
    {
        var r = Of(State(backdrop: "off", style: "off", sound: "off"));

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Empty(r.DroppedLayers);
    }

    [Fact]
    public void AnotherAppVersionIsRechecking()
    {
        var r = Of(State(appVersion: "20.3100.0"));

        Assert.Equal(DesktopLookStatus.Rechecking, r.Status);
        Assert.Equal("the look was last checked on 20.3100.0; this profile now runs 20.3155.1", r.Reason);
    }

    [Fact]
    public void AFileWithNoAppVersionRechecksAgainstAKnownOne()
    {
        var r = Of(State(appVersion: null));

        Assert.Equal(DesktopLookStatus.Rechecking, r.Status);
        Assert.Contains("did not start", r.Reason);
        Assert.Null(r.AppVersion);
    }

    [Fact]
    public void AnUnknownCurrentVersionNeverRechecks()
    {
        Assert.Equal(DesktopLookStatus.Applied, Of(State(appVersion: "20.3100.0"), current: null).Status);
        Assert.Equal(DesktopLookStatus.Applied, Of(State(appVersion: null), current: null).Status);
    }

    // --- precedence ---

    [Fact]
    public void RecheckingWinsOverNotSupported()
    {
        Assert.Equal(DesktopLookStatus.Rechecking, Of(State(palette: "wont-paint", appVersion: "20.3100.0")).Status);
    }

    [Fact]
    public void NotSupportedWinsOverADroppedLayer()
    {
        Assert.Equal(DesktopLookStatus.NotSupported, Of(State(palette: "refused", style: "refused")).Status);
    }

    [Fact]
    public void ADroppedLayerIsReportedWhetherOrNotDrawn()
    {
        Assert.Equal(DesktopLookStatus.LayerDropped, Of(State(style: "refused", drawn: false)).Status);
    }

    [Fact]
    public void NotSupportedIsReportedWhetherOrNotDrawn()
    {
        Assert.Equal(DesktopLookStatus.NotSupported, Of(State(palette: "wont-paint", drawn: false)).Status);
    }

    // --- unknown names and values are kept ---

    [Fact]
    public void AnUnknownLayerAndAnUnknownValueAreKeptAndReported()
    {
        var r = Of(State(style: "shimmering", extraLayers: ""","glow":"set" """));

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Equal("shimmering", r.Layers["style"]);
        Assert.Equal("set", r.Layers["glow"]);
        Assert.Equal(new[] { "style=shimmering", "glow=set" }, r.Unrecognised);
    }

    [Fact]
    public void WontPaintOnALayerOtherThanThePaletteIsUnrecognised()
    {
        var r = Of(State(style: "wont-paint"));

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Equal(new[] { "style=wont-paint" }, r.Unrecognised);
    }

    [Fact]
    public void AnUnknownLayerThatWasRefusedIsDropped()
    {
        var r = Of(State(extraLayers: ""","glow":"refused" """));

        Assert.Equal(DesktopLookStatus.LayerDropped, r.Status);
        Assert.Equal(new[] { "glow" }, r.DroppedLayers);
        Assert.Equal(new[] { "glow=refused" }, r.Unrecognised);
    }

    [Fact]
    public void ALayerValueThatIsNotAStringIsReportedAndLeftOut()
    {
        var r = Of(State(extraLayers: ""","glow":3"""));

        Assert.False(r.Layers.ContainsKey("glow"));
        Assert.Equal(new[] { "glow: not a string" }, r.Unrecognised);
    }

    [Fact]
    public void NonStringSurfacesAndProblemsAreSkippedAndAWrongShapeIsEmpty()
    {
        var json = """{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"surfaces":["desktop",4],"problems":"x","layers":{"palette":"set"}}""";
        var r = Of(json);

        Assert.Equal(new[] { "desktop" }, r.Surfaces);
        Assert.Empty(r.Problems);
        Assert.Null(r.EngineVersion);
        Assert.Null(r.WrittenAt);
        Assert.Equal(DesktopLookStatus.Applied, r.Status);
    }

    [Fact]
    public void ADrawnValueThatIsNotTrueIsNotDrawn()
    {
        var json = """{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":"true","layers":{"palette":"set"}}""";

        Assert.False(Of(json).Drawn);
        Assert.Equal(DesktopLookStatus.WaitingForSession, Of(json).Status);
    }

    [Fact]
    public void AFileWithNoDrawnKeyIsNotDrawn()
    {
        var json = """{"version":1,"profile":"A","appVersion":"20.3155.1","layers":{"palette":"set"}}""";

        Assert.False(Of(json).Drawn);
        Assert.Equal(DesktopLookStatus.WaitingForSession, Of(json).Status);
    }

    // --- files that cannot be trusted for this launch ---

    [Theory]
    [InlineData(null, "no session has written a state file yet")]
    [InlineData("", "the state file is empty, perhaps still being written")]
    [InlineData("   \n", "the state file is empty, perhaps still being written")]
    [InlineData("""{"version":1,"profile":"A","layers":{"pal""", "the state file is not readable JSON, perhaps still being written")]
    [InlineData("[1,2]", "the state file is not a JSON object")]
    [InlineData("""{"profile":"A","layers":{}}""", "the state file is not look contract version 1")]
    [InlineData("""{"version":2,"profile":"A","layers":{}}""", "the state file is not look contract version 1")]
    [InlineData("""{"version":"1","profile":"A","layers":{}}""", "the state file is not look contract version 1")]
    [InlineData("""{"version":1.5,"profile":"A","layers":{}}""", "the state file is not look contract version 1")]
    [InlineData("""{"version":1,"profile":"B","layers":{}}""", "the state file is for profile \"B\", not \"A\"")]
    [InlineData("""{"version":1,"layers":{}}""", "the state file is for profile \"\", not \"A\"")]
    [InlineData("""{"version":1,"profile":"A"}""", "the state file has no layers")]
    [InlineData("""{"version":1,"profile":"A","layers":[]}""", "the state file has no layers")]
    public void AFileThatCannotBeTrustedIsWaitingWithTheReason(string? json, string reason)
    {
        var r = Of(json);

        Assert.Equal(DesktopLookStatus.WaitingForSession, r.Status);
        Assert.Equal(reason, r.Reason);
        Assert.Null(r.AppVersion);
        Assert.False(r.Drawn);
        Assert.Empty(r.Layers);
        Assert.Empty(r.Surfaces);
        Assert.Empty(r.DroppedLayers);
        Assert.Empty(r.Problems);
        Assert.Empty(r.Unrecognised);
        Assert.Null(r.WrittenAt);
    }

    [Fact]
    public void AFileWrittenBeforeTheLastLaunchIsNoFile()
    {
        var r = Of(RealAppliedPc, lastLaunch: At.AddSeconds(1));

        Assert.Equal(DesktopLookStatus.WaitingForSession, r.Status);
        Assert.Equal("the state file is from before the profile's last launch", r.Reason);
    }

    [Fact]
    public void AFileWrittenAtOrAfterTheLastLaunchCounts()
    {
        Assert.Equal(DesktopLookStatus.Applied, Of(RealAppliedPc, lastLaunch: At).Status);
        Assert.Equal(DesktopLookStatus.Applied, Of(RealAppliedPc, lastLaunch: At.AddSeconds(-30)).Status);
    }

    [Fact]
    public void WithoutAReadableAtTheFilesOwnWriteTimeDecidesItsAge()
    {
        var json = State(at: "not a time");

        Assert.Equal(DesktopLookStatus.WaitingForSession, Of(json, lastLaunch: At, fileTime: At.AddSeconds(-1)).Status);
        Assert.Equal(DesktopLookStatus.Applied, Of(json, lastLaunch: At, fileTime: At.AddSeconds(1)).Status);
        Assert.Null(Of(json).WrittenAt);
    }

    [Fact]
    public void AReadableAtWinsOverTheFilesWriteTime()
    {
        // A copy or a restore can leave a fresh write time on an old file.
        Assert.Equal(DesktopLookStatus.WaitingForSession, Of(RealAppliedPc, lastLaunch: At.AddSeconds(1), fileTime: At.AddHours(1)).Status);
    }

    [Fact]
    public void WithNoTimeAtAllTheLastLaunchCannotRuleItOut()
    {
        var json = State(at: "not a time");

        Assert.Equal(DesktopLookStatus.Applied, Of(json, lastLaunch: At).Status);
    }

    // --- Read(): the disk ---

    [Fact]
    public void ReadFindsTheStateFileUnderTheSettingsDirectoryAndUsesItsWriteTime()
    {
        var settings = Scratch();
        var path = DesktopLookPaths.StateFile(settings, Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, State(at: "not a time"));
        File.SetLastWriteTimeUtc(path, At.UtcDateTime);

        Assert.Equal(DesktopLookStatus.Applied, DesktopLookState.Read(settings, Id, App, At.AddSeconds(-1)).Status);
        Assert.Equal(DesktopLookStatus.WaitingForSession, DesktopLookState.Read(settings, Id, App, At.AddSeconds(1)).Status);
    }

    [Fact]
    public void ReadWithNoFileOrNoFolderIsWaiting()
    {
        var settings = Scratch();

        Assert.Equal("no session has written a state file yet", DesktopLookState.Read(settings, Id, App, null).Reason);
        Directory.CreateDirectory(Path.Combine(DesktopLookPaths.Directory(settings), "state"));
        Assert.Equal("no session has written a state file yet", DesktopLookState.Read(settings, Id, App, null).Reason);
    }

    [Fact]
    public void ReadOfAPathThatCannotBeReadIsWaitingWithTheReason()
    {
        // A directory where the file should be: an IOException or an
        // access error depending on the platform, never thrown.
        var settings = Scratch();
        Directory.CreateDirectory(DesktopLookPaths.StateFile(settings, Id));

        var r = DesktopLookState.Read(settings, Id, App, null);

        Assert.Equal(DesktopLookStatus.WaitingForSession, r.Status);
        Assert.StartsWith("the state file could not be read: ", r.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("a/b")]
    public void ReadOfAnIdThatIsNotAFolderNameIsWaitingNotThrown(string id)
    {
        var r = DesktopLookState.Read(Scratch(), id, App, null);

        Assert.Equal(DesktopLookStatus.WaitingForSession, r.Status);
        Assert.EndsWith("is not a profile folder name", r.Reason);
    }

    [Fact]
    public void TheOverloadWithoutADirectoryReadsTheSettingsDirectory()
    {
        // TestBootstrap points ORBWEAVER_SETTINGS_DIR at a scratch directory.
        var id = "cb598-" + Guid.NewGuid().ToString("N");
        var path = DesktopLookPaths.StateFile(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, State(profile: id));
        try
        {
            Assert.Equal(DesktopLookStatus.Applied, DesktopLookState.Read(id, App, null).Status);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string Scratch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb598-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
