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

    // --- a palette reset the engine refused or did not draw (CB-598, #650) ---

    private static string WithProblems(string json, params string[] problems) =>
        json.Replace("\"problems\":[]", "\"problems\":[" + string.Join(",", problems.Select(p => "\"" + p + "\"")) + "]");

    // The person turned the colours off; the mod sent the empty palette that
    // clears ours and the engine refused it, so the mod kept palette `set` to
    // retry. The app is still painting our colours: that is not Applied.
    [Fact]
    public void ARefusedPaletteResetIsNotAppliedAndCarriesTheModsLine()
    {
        const string line = "palette reset refused: Error: the theme was not accepted";
        var r = Of(WithProblems(State(backdrop: "off", style: "off"), line));

        Assert.Equal(DesktopLookStatus.LayerDropped, r.Status);
        Assert.Equal(line, r.Reason);
        Assert.Empty(r.DroppedLayers);
        Assert.True(r.Drawn);
    }

    [Fact]
    public void AnUndrawnPaletteResetIsNotAppliedOrWaitingEither()
    {
        const string line = "palette reset not drawn: the engine took the empty palette but reported no client drawing it";
        var r = Of(WithProblems(State(backdrop: "off", style: "off", drawn: false), line));

        Assert.Equal(DesktopLookStatus.LayerDropped, r.Status);
        Assert.Equal(line, r.Reason);
        Assert.False(r.Drawn);
    }

    // A reset refused beside another refused layer keeps both: the line as the
    // reason, the layer in DroppedLayers.
    [Fact]
    public void AResetRefusedBesideADroppedLayerKeepsBoth()
    {
        var r = Of(WithProblems(State(sound: "refused"), "palette reset refused: Error: no", "sound refused: Error: no"));

        Assert.Equal(DesktopLookStatus.LayerDropped, r.Status);
        Assert.Equal("palette reset refused: Error: no", r.Reason);
        Assert.Equal(new[] { "sound" }, r.DroppedLayers);
    }

    // The precedence above it still wins: a file about another app version is
    // re-checked, whatever its problems say.
    [Fact]
    public void AResetLineUnderAnUpdateIsStillRechecking()
    {
        var r = Of(WithProblems(State(), "palette reset refused: Error: no"), current: "20.3200.0");

        Assert.Equal(DesktopLookStatus.Rechecking, r.Status);
    }

    // The rest of the precedence above a reset, pinned case by case (CB-598-qa).
    // The mod writes a reset line only for a usable look file whose palette is
    // off, so it should never sit beside these; the cases pin the order anyway.
    [Fact]
    public void AResetLineBesideAnUnusableLookFileIsStillLookFileUnusable()
    {
        var r = Of(WithProblems(
            State(palette: "unreadable", backdrop: "unreadable", style: "unreadable", sound: "unreadable"),
            "look file unusable: the look file is not readable JSON", "palette reset refused: Error: no"));

        Assert.Equal(DesktopLookStatus.LookFileUnusable, r.Status);
        Assert.Equal("the look file is not readable JSON", r.Reason);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("wont-paint")]
    public void AResetLineBesideARefusedPaletteIsStillNotSupported(string palette)
    {
        var r = Of(WithProblems(State(palette: palette), "palette reset refused: Error: no"));

        Assert.Equal(DesktopLookStatus.NotSupported, r.Status);
        Assert.Null(r.Reason);
    }

    // A file written at the old version would itself prove mods run there and
    // so never reads AppPredatesMods; one that does not show mods at that
    // version (appVersion null, as AnUnusableFileStillYieldsToAppPredatesMods
    // uses) pins the order.
    [Fact]
    public void AResetLineUnderAnAppThatPredatesModsIsStillAppPredatesMods()
    {
        var r = Of(WithProblems(State(appVersion: null), "palette reset refused: Error: no"), current: "20.3000.0");

        Assert.Equal(DesktopLookStatus.AppPredatesMods, r.Status);
    }

    // Only the prefix counts: another problems line is not a reset, and the
    // two known lines both begin with the prefix the reader matches.
    [Fact]
    public void OnlyALineBeginningPaletteResetCounts()
    {
        Assert.Equal(DesktopLookStatus.Applied, Of(WithProblems(State(), "palette refused: Error: no reset here")).Status);
        Assert.Equal(DesktopLookStatus.Applied, Of(WithProblems(State(), "a palette reset refused: mid-line")).Status);
        Assert.StartsWith(DesktopLookState.PaletteResetPrefix, DesktopLookState.PaletteResetRefusedPrefix);
        Assert.StartsWith(DesktopLookState.PaletteResetPrefix, DesktopLookState.PaletteResetNotDrawnPrefix);
    }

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
    public void ARefusedLayerIsDroppedAndNamedInTableOrder()
    {
        var r = Of(State(style: "refused", backdrop: "refused"));

        Assert.Equal(DesktopLookStatus.LayerDropped, r.Status);
        Assert.Equal(new[] { "backdrop", "style" }, r.DroppedLayers);
    }

    [Fact]
    public void DroppedLayersKeepTableOrderHoweverTheFileOrdersItsKeysWithUnknownOnesLastInFileOrder()
    {
        var json = """{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"zeta":"refused","sound":"refused","glow":"refused","palette":"set","badge":"refused"}}""";

        Assert.Equal(new[] { "badge", "sound", "zeta", "glow" }, Of(json).DroppedLayers);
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
    public void AFileWithNoAppVersionIsNeverRechecking()
    {
        // The desktop app did not start that session (the phone drew it): an
        // unknown version is not a different one, so it reads by the rest.
        var r = Of(State(appVersion: null));

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Null(r.AppVersion);
        Assert.Equal(DesktopLookStatus.LayerDropped, Of(State(appVersion: null, style: "refused")).Status);
    }

    [Fact]
    public void TheSameVersionWrittenDifferentlyIsNotRechecking()
    {
        Assert.Equal(DesktopLookStatus.Applied, Of(State(appVersion: "20.3155.01")).Status);
        Assert.Equal(DesktopLookStatus.Applied, Of(State(appVersion: "20.3155.1.0")).Status);
    }

    [Fact]
    public void AnUnparsableVersionIsComparedAsText()
    {
        Assert.Equal(DesktopLookStatus.Applied, Of(State(appVersion: "beta-7"), current: "beta-7").Status);
        Assert.Equal(DesktopLookStatus.Rechecking, Of(State(appVersion: "beta-7"), current: "beta-8").Status);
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
    public void RecheckingWinsOverADroppedLayerAndStillListsIt()
    {
        var r = Of(State(style: "refused", appVersion: "20.3100.0"));

        Assert.Equal(DesktopLookStatus.Rechecking, r.Status);
        Assert.Equal(new[] { "style" }, r.DroppedLayers);
    }

    [Theory]
    [InlineData("badge")]
    [InlineData("backdrop")]
    [InlineData("style")]
    [InlineData("sound")]
    public void EachLayerRefusedAloneIsDroppedByName(string layer)
    {
        var json = $$$"""{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"palette":"set","{{{layer}}}":"refused"}}""";
        var r = Of(json);

        Assert.Equal(DesktopLookStatus.LayerDropped, r.Status);
        Assert.Equal(new[] { layer }, r.DroppedLayers);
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

    // --- QA's real files: the CB-594 Windows proof, one session ---

    private const string QaFirstAttachUndrawn = """{ "version": 1, "profile": "A", "at": "2026-12-25T00:53:49.542Z", "appVersion": "20.3155.1", "engineVersion": "2.1.358", "surfaces": [], "drawn": false, "layers": { "palette": "set", "badge": "not-asked", "backdrop": "off", "style": "off", "sound": "off" }, "problems": []}""";
    private const string QaDrawnBadgeNotAsked = """{ "version": 1, "profile": "A", "at": "2026-12-25T00:54:04.316Z", "appVersion": "20.3155.1", "engineVersion": "2.1.358", "surfaces": [ "desktop" ], "drawn": true, "layers": { "palette": "set", "badge": "not-asked", "backdrop": "off", "style": "off", "sound": "off" }, "problems": []}""";
    private const string QaBadgeDrawn = """{ "version": 1, "profile": "A", "at": "2026-12-25T00:54:10.776Z", "appVersion": "20.3155.1", "engineVersion": "2.1.358", "surfaces": [ "desktop" ], "drawn": true, "layers": { "palette": "set", "badge": "drawn", "backdrop": "off", "style": "off", "sound": "off" }, "problems": []}""";

    [Theory]
    [InlineData(QaFirstAttachUndrawn, "WaitingForSession")]
    [InlineData(QaDrawnBadgeNotAsked, "Applied")]
    [InlineData(QaBadgeDrawn, "Applied")]
    public void QasRealFilesReadThroughTheRealPath(string json, string status)
    {
        var expected = Enum.Parse<DesktopLookStatus>(status);
        var settings = Scratch();
        var path = DesktopLookPaths.StateFile(settings, Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);

        var r = DesktopLookState.Read(settings, Id, App, null);

        Assert.Equal(expected, r.Status);
        Assert.Equal(App, r.AppVersion);
        Assert.Equal("2.1.358", r.EngineVersion);
        Assert.Empty(r.Problems);
        Assert.Empty(r.DroppedLayers);
    }

    // --- an unusable look file (contract v1 addendum) ---

    // What the mod writes for a look file that was there but was not a look.
    private static string Unusable(string? problem = "look file unusable: the look file is not readable JSON", string? appVersion = App) =>
        $$"""{"version":1,"profile":"A","at":"2026-12-25T04:00:00.000Z","appVersion":{{(appVersion is null ? "null" : $"\"{appVersion}\"")}},"engineVersion":"2.1.358","surfaces":["desktop"],"drawn":true,"layers":{"palette":"unreadable","badge":"unreadable","backdrop":"unreadable","style":"unreadable","sound":"unreadable"},"problems":[{{(problem is null ? "" : $"\"{problem}\"")}}]}""";

    [Theory]
    [InlineData("the look file is not readable JSON")]
    [InlineData("the look file is not a JSON object")]
    [InlineData("the look file is not look contract version 1")]
    [InlineData("the look file names no usable profile id")]
    public void AnUnusableLookFileReadsAsUnusableWithTheModsReason(string reason)
    {
        var r = Of(Unusable("look file unusable: " + reason));

        Assert.Equal(DesktopLookStatus.LookFileUnusable, r.Status);
        Assert.Equal(reason, r.Reason);
        Assert.Empty(r.DroppedLayers);
        Assert.Empty(r.Unrecognised);
        Assert.Equal("unreadable", r.Layers["sound"]);
    }

    [Fact]
    public void AnUnusableLookFileWithNoReasonLineHasAnEmptyReason()
    {
        var r = Of(Unusable(problem: null));

        Assert.Equal(DesktopLookStatus.LookFileUnusable, r.Status);
        Assert.Equal("", r.Reason);
    }

    [Fact]
    public void OnlyTheUnusableLineGivesTheReason()
    {
        var json = Unusable().Replace("\"problems\":[", "\"problems\":[\"something else\",");

        Assert.Equal("the look file is not readable JSON", Of(json).Reason);
    }

    [Fact]
    public void UnusableComesAfterRecheckingAndBeforeNotSupported()
    {
        Assert.Equal(DesktopLookStatus.Rechecking, Of(Unusable(), current: "20.3200.0").Status);
        Assert.Equal(DesktopLookStatus.LookFileUnusable, Of(Unusable(appVersion: null), current: "20.3200.0").Status);
    }

    [Fact]
    public void AnUnusableFileStillYieldsToAppPredatesMods()
    {
        // No file shows mods working at or below this old version (null appVersion
        // is no evidence), so the app is too old whatever the file says.
        Assert.Equal(DesktopLookStatus.AppPredatesMods, Of(Unusable(appVersion: null), current: "20.3000.0").Status);
    }

    [Fact]
    public void ThePaletteOnlyFileThe1cd70e894ModWroteDropsNothingAndReadsAsNotSupported()
    {
        // The mod at 1cd70e894 (never released) wrote only the palette, refused.
        // The missing keys are not reported: never dropped, never an error.
        var json = """{"version":1,"profile":"A","at":"2026-12-25T04:00:00.000Z","appVersion":"20.3155.1","engineVersion":"2.1.358","surfaces":["desktop"],"drawn":true,"layers":{"palette":"refused"},"problems":["palette refused: the look file is not readable JSON"]}""";

        var r = Of(json);

        Assert.Equal(DesktopLookStatus.NotSupported, r.Status);
        Assert.Empty(r.DroppedLayers);
        Assert.Empty(r.Unrecognised);
        Assert.False(r.Layers.ContainsKey("badge"));
    }

    [Fact]
    public void AMissingLayerKeyIsNotReportedAndAnAppliedFileStaysApplied()
    {
        var json = """{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"palette":"set"},"problems":[]}""";

        var r = Of(json);

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Empty(r.DroppedLayers);
        Assert.Single(r.Layers);
    }

    [Fact]
    public void AnUnknownPaletteValueIsNotReportedAndNeverASupportVerdict()
    {
        var r = Of(State(palette: "glittering"));

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Equal(new[] { "palette=glittering" }, r.Unrecognised);
    }

    [Fact]
    public void UnreadableIsAKnownValueOnEveryLayer()
    {
        var r = Of(State(backdrop: "unreadable", style: "unreadable", sound: "unreadable"));

        Assert.Empty(r.Unrecognised);
        Assert.Empty(r.DroppedLayers);
    }

    // --- the PC session's real files at 323c6eec3 (CB-601-windows) ---

    private const string PcProof3 = """{ "version": 1, "profile": "A", "at": "2026-12-25T02:17:44.204Z", "appVersion": "20.3155.1", "engineVersion": "2.1.358", "surfaces": [ "desktop" ], "drawn": true, "layers": { "palette": "set", "badge": "drawn", "backdrop": "set", "style": "set", "sound": "off" }, "problems": []}""";
    private const string PcLaunch4 = """{ "version": 1, "profile": "A", "at": "2026-12-25T02:22:26.034Z", "appVersion": "20.3155.1", "engineVersion": "2.1.358", "surfaces": [ "desktop" ], "drawn": true, "layers": { "palette": "set", "badge": "drawn", "backdrop": "off", "style": "off", "sound": "set" }, "problems": []}""";
    private const string PcLaunch5 = """{ "version": 1, "profile": "A", "at": "2026-12-25T02:24:00.362Z", "appVersion": "20.3155.1", "engineVersion": "2.1.358", "surfaces": [ "desktop" ], "drawn": true, "layers": { "palette": "set", "badge": "drawn", "backdrop": "set", "style": "off", "sound": "off" }, "problems": []}""";

    [Theory]
    [InlineData(PcProof3, "set", "set", "off")]
    [InlineData(PcLaunch4, "off", "off", "set")]
    [InlineData(PcLaunch5, "set", "off", "off")]
    public void ThePcSessionsRealFilesAreAppliedWithTheirSwitches(string json, string backdrop, string style, string sound)
    {
        var r = Of(json);

        Assert.Equal(DesktopLookStatus.Applied, r.Status);
        Assert.Equal("set", r.Layers["palette"]);
        Assert.Equal(backdrop, r.Layers["backdrop"]);
        Assert.Equal(style, r.Layers["style"]);
        Assert.Equal(sound, r.Layers["sound"]);
        Assert.Empty(r.DroppedLayers);
        Assert.Empty(r.Unrecognised);
    }

    // --- hostile ids: never a throw, never a file outside state/ ---

    // id, and whether the rule refuses it on every system (otherwise only on
    // Windows, where it could root the path or name a second file).
    [Theory]
    [InlineData("..", true)]
    [InlineData("../x", true)]
    [InlineData("../A", true)]
    [InlineData("a/b", true)]
    [InlineData("a\\b", true)]
    [InlineData("", true)]
    [InlineData("A\0B", true)]
    [InlineData("/abs", true)]
    [InlineData("C:\\abs", true)]
    [InlineData("   ", false)]
    [InlineData("C:x", false)]
    [InlineData("C:A", false)]
    public void AHostileIdIsWaitingAndNeverReadsADecoyOutsideState(string id, bool refusedEverywhere)
    {
        // Decoys a traversing or rooted id would land on: valid applied bodies
        // for that id, beside state/ and above it.
        var settings = Scratch();
        var look = DesktopLookPaths.Directory(settings);
        Directory.CreateDirectory(Path.Combine(look, "state"));
        foreach (var decoy in new[] { Path.Combine(look, "A.json"), Path.Combine(look, "x.json"), Path.Combine(settings, "A.json"), Path.Combine(settings, "x.json") })
        {
            File.WriteAllText(decoy, State(profile: id));
        }

        var r = DesktopLookState.Read(settings, id, App, null);

        Assert.Equal(DesktopLookStatus.WaitingForSession, r.Status);
        if (refusedEverywhere || OperatingSystem.IsWindows())
        {
            Assert.EndsWith("is not a profile folder name", r.Reason);
        }
        else
        {
            // A legal name here: read as itself, under state/, where there is
            // no file for it.
            Assert.DoesNotContain("not a profile folder name", r.Reason);
        }
    }

    // A lone surrogate passes the id rule (it is no control character), so it
    // reaches the file system. Whatever the platform makes of the name, Read
    // must answer with a reading, never throw, and never open a decoy outside
    // state/. Kept out of InlineData so discovery never serialises one; the
    // Windows CI leg is what proves it on NTFS.
    [Fact]
    public void ALoneSurrogateIdReadsWithoutThrowingAndNeverLeavesState()
    {
        var id = "A\ud800";
        var settings = Scratch();
        var look = DesktopLookPaths.Directory(settings);
        Directory.CreateDirectory(Path.Combine(look, "state"));
        foreach (var decoy in new[] { Path.Combine(look, "A.json"), Path.Combine(settings, "A.json"), Path.Combine(look, "state", "A.json") })
        {
            File.WriteAllText(decoy, State(profile: "A"));
        }

        var r = DesktopLookState.Read(settings, id, App, null);

        Assert.Equal(id, r.ProfileId);
        Assert.Equal(DesktopLookStatus.WaitingForSession, r.Status);
        Assert.DoesNotContain("not a profile folder name", r.Reason);
        Assert.StartsWith(Path.Combine(look, "state") + Path.DirectorySeparatorChar, DesktopLookPaths.StateFile(settings, id));
    }

    [Fact]
    public void APlainIdBesideTheDecoysReadsItsOwnFile()
    {
        var settings = Scratch();
        var path = DesktopLookPaths.StateFile(settings, Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, State());
        File.WriteAllText(Path.Combine(DesktopLookPaths.Directory(settings), "A.json"), State(palette: "refused"));

        Assert.Equal(DesktopLookStatus.Applied, DesktopLookState.Read(settings, Id, App, null).Status);
    }

    // --- tolerated encodings ---

    [Fact]
    public void AByteOrderMarkCrlfAndATrailingNewlineAreTolerated()
    {
        var json = "\uFEFF" + RealAppliedPc.Replace("\n", "\r\n") + "\r\n";

        Assert.Equal(DesktopLookStatus.Applied, Of(json).Status);
    }

    // --- an app that predates mods (CB-600) ---

    private const string Old = "20.3100.0";

    [Fact]
    public void AnOldAppWithNoFileIsAppPredatesMods()
    {
        var r = Of(null, current: Old);

        Assert.Equal(DesktopLookStatus.AppPredatesMods, r.Status);
        Assert.Equal("this profile runs Claude 20.3100.0, older than 20.3155.1, the oldest build known to run mods", r.Reason);
    }

    [Fact]
    public void AnOldAppWithAFileItCannotTrustIsStillAppPredatesMods()
    {
        Assert.Equal(DesktopLookStatus.AppPredatesMods, Of("{", current: Old).Status);
        Assert.Equal(DesktopLookStatus.AppPredatesMods, Of(State(profile: "B", appVersion: Old), current: Old).Status);
    }

    [Fact]
    public void AStateFileWrittenAtTheOldVersionBeatsTheConstant()
    {
        Assert.Equal(DesktopLookStatus.Applied, Of(State(appVersion: Old), current: Old).Status);
    }

    [Fact]
    public void AStateFileFromAnOlderVersionStillShowsModsWorkAndRechecks()
    {
        Assert.Equal(DesktopLookStatus.Rechecking, Of(State(appVersion: "20.3000.0"), current: Old).Status);
    }

    [Fact]
    public void AStateFileFromAHigherVersionIsNoEvidenceForADowngrade()
    {
        Assert.Equal(DesktopLookStatus.AppPredatesMods, Of(State(appVersion: App), current: Old).Status);
    }

    [Fact]
    public void AStateFileWithNoAppVersionIsNoEvidenceEitherWay()
    {
        Assert.Equal(DesktopLookStatus.AppPredatesMods, Of(State(appVersion: null), current: Old).Status);
    }

    [Fact]
    public void AnUnparsableFileVersionIsNoEvidence()
    {
        Assert.Equal(DesktopLookStatus.AppPredatesMods, Of(State(appVersion: "beta-7"), current: Old).Status);
    }

    [Fact]
    public void AFileTooOldForThisLaunchStillCountsAsEvidenceAndThenWaits()
    {
        var r = Of(State(appVersion: Old), current: Old, lastLaunch: At.AddSeconds(1));

        Assert.Equal(DesktopLookStatus.WaitingForSession, r.Status);
        Assert.Equal("the state file is from before the profile's last launch", r.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("beta-7")]
    [InlineData("20.3155.1")]
    [InlineData("21.0.0")]
    public void AnUnknownUnparsableOrNewEnoughAppIsNeverAppPredatesMods(string? current)
    {
        Assert.NotEqual(DesktopLookStatus.AppPredatesMods, Of(null, current: current).Status);
    }

    [Theory]
    [InlineData("20.3155.1", "20.3155.10", -1)]
    [InlineData("20.3155", "20.3155.0", 0)]
    [InlineData("21", "20.9999.9", 1)]
    [InlineData("20.3155.01", "20.3155.1", 0)]
    public void VersionsCompareNumericallyPerComponent(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(DesktopLookState.CompareVersions(a, b)!.Value));
    }

    [Theory]
    [InlineData("20.x")]
    [InlineData("")]
    [InlineData("1..2")]
    [InlineData("-1.2")]
    [InlineData("99999999999999999999.1")]
    public void AVersionThatIsNotDigitsAndDotsDoesNotCompare(string version)
    {
        Assert.Null(DesktopLookState.CompareVersions(version, "20.3155.1"));
        Assert.Null(DesktopLookState.CompareVersions("20.3155.1", version));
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
