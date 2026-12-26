using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-600's acceptance, end to end through the real reader and the real
// overlay rule: a state file that goes bad turns the overlay on in fallback
// with no user action, and the next clean one turns it off again. Always and
// off are the controls that never move. The profile's app version and last
// launch reach the reader through DesktopLookNow.Facts, faked here.
//
// In the Settings collection because DesktopLookNow.Facts and the overlay's
// cache are process-wide.
[Collection("Settings")]
public sealed class DesktopLookRevalidationTests : IDisposable
{
    private const string Current = "20.3155.1";
    private static readonly DateTimeOffset Launch = DateTimeOffset.Parse("2026-12-25T02:00:00Z");

    private readonly string _settings = Path.Combine(Path.GetTempPath(), "cb600-" + Guid.NewGuid().ToString("N"));
    private readonly FakeFacts _facts = new();

    public DesktopLookRevalidationTests()
    {
        Directory.CreateDirectory(Path.Combine(_settings, "desktop-look", "state"));
        DesktopLookNow.Facts = _facts;
    }

    public void Dispose()
    {
        DesktopLookNow.Facts = DesktopLookNow.UnknownFacts.Instance;
        Directory.Delete(_settings, recursive: true);
    }

    private sealed class FakeFacts : IDesktopLookAppFacts
    {
        public string? Version = Current;
        public DateTimeOffset? Launched = Launch;
        public readonly List<string> Asked = new();

        public string? AppVersion(string profileFolder) { Asked.Add(profileFolder); return Version; }

        public DateTimeOffset? LastLaunch(string profileFolder) => Launched;
    }

    private static string State(
        string palette = "set", string sound = "off", string appVersion = Current,
        string at = "2026-12-25T02:13:12.042Z", bool drawn = true,
        string badge = "drawn", string backdrop = "set", string style = "set") =>
        $$"""
        {"version":1,"profile":"A","at":"{{at}}","appVersion":"{{appVersion}}","engineVersion":"2.1.358","surfaces":["desktop"],"drawn":{{(drawn ? "true" : "false")}},
         "layers":{"palette":"{{palette}}","badge":"{{badge}}","backdrop":"{{backdrop}}","style":"{{style}}","sound":"{{sound}}"},"problems":[]}
        """;

    private const string Unusable = """
        {"version":1,"profile":"A","at":"2026-12-25T02:13:12.042Z","appVersion":"20.3155.1","engineVersion":"2.1.358","surfaces":["desktop"],"drawn":true,
         "layers":{"palette":"unreadable","badge":"unreadable","backdrop":"unreadable","style":"unreadable","sound":"unreadable"},"problems":["look file unusable: the look file is not readable JSON"]}
        """;

    private DesktopLookReading Write(string json)
    {
        File.WriteAllText(Path.Combine(_settings, "desktop-look", "state", "A.json"), json);
        return DesktopLookNow.For("A", _settings);
    }

    private static bool Fallback(DesktopLookReading r) => DesktopOverlayRule.Shows(DesktopOverlayMode.Fallback, r);

    // CB-600's acceptance as amended by the lead: each case starts from a
    // clean, applied file (overlay off), goes bad, and recovers with the next
    // clean file (overlay off). A bad file that leaves nothing visibly drawn
    // turns the overlay on; a refused layer beside a palette that is still
    // set reads "layer dropped" and keeps the overlay off.
    public static TheoryData<string, string, bool> GoesBad() => new()
    {
        { nameof(DesktopLookStatus.NotSupported), "wont-paint", true },
        { nameof(DesktopLookStatus.NotSupported), "palette-refused-nothing-visible", true },
        { nameof(DesktopLookStatus.LayerDropped), "sound-refused-palette-set", false },
        { nameof(DesktopLookStatus.LayerDropped), "backdrop-refused-palette-set", false },
        { nameof(DesktopLookStatus.Rechecking), "app-updated", true },
        { nameof(DesktopLookStatus.WaitingForSession), "older-than-launch", true },
        { nameof(DesktopLookStatus.LookFileUnusable), "unusable", true },
    };

    [Theory]
    [MemberData(nameof(GoesBad))]
    public void AFileThatGoesBadMovesTheOverlayOnlyWhenNothingVisibleIsDrawnAndTheNextCleanOneTurnsItOff(string expected, string how, bool overlayOn)
    {
        var clean = Write(State());
        Assert.Equal(DesktopLookStatus.Applied, clean.Status);
        Assert.False(Fallback(clean));

        var bad = how switch
        {
            "wont-paint" => Write(State(palette: "wont-paint")),
            "palette-refused-nothing-visible" => Write(State(palette: "refused", badge: "not-asked", backdrop: "off", style: "off")),
            "sound-refused-palette-set" => Write(State(sound: "refused")),
            "backdrop-refused-palette-set" => Write(State(backdrop: "refused")),
            // The app updated under a file written by the old one.
            "app-updated" => Write(State(appVersion: "20.3100.0")),
            // Relaunched, and the new launch has not written yet.
            "older-than-launch" => Write(State(at: "2026-12-25T01:59:00.000Z")),
            _ => Write(Unusable),
        };
        Assert.Equal(Enum.Parse<DesktopLookStatus>(expected), bad.Status);
        Assert.Equal(overlayOn, Fallback(bad));
        Assert.True(DesktopOverlayRule.Shows(DesktopOverlayMode.Always, bad));
        Assert.False(DesktopOverlayRule.Shows(DesktopOverlayMode.Off, bad));

        var recovered = Write(State(at: "2026-12-25T02:20:00.000Z"));
        Assert.Equal(DesktopLookStatus.Applied, recovered.Status);
        Assert.False(Fallback(recovered));
        Assert.True(DesktopOverlayRule.Shows(DesktopOverlayMode.Always, recovered));
        Assert.False(DesktopOverlayRule.Shows(DesktopOverlayMode.Off, recovered));
    }

    [Fact]
    public void ADesktopUpdateTurnsTheOverlayOnUntilTheNewAppWritesAgain()
    {
        // Same file; the profile's app moved on underneath it.
        Write(State());
        _facts.Version = "20.3200.0";
        var updated = DesktopLookNow.For("A", _settings);
        Assert.Equal(DesktopLookStatus.Rechecking, updated.Status);
        Assert.True(Fallback(updated));

        // The new app's own session writes its file: applied again.
        var rewritten = Write(State(appVersion: "20.3200.0"));
        Assert.Equal(DesktopLookStatus.Applied, rewritten.Status);
        Assert.False(Fallback(rewritten));
    }

    [Fact]
    public void AnAppThatPredatesModsKeepsTheOverlayAndIsReportedAsSuchNotBroken()
    {
        _facts.Version = "20.3000.0";
        var none = DesktopLookNow.For("A", _settings);

        Assert.Equal(DesktopLookStatus.AppPredatesMods, none.Status);
        Assert.True(Fallback(none));
    }

    [Fact]
    public void UnknownFactsReadAStaleFileAsAppliedWhichIsWhatTheFactsAreFor()
    {
        // The control for the cases above: the same stale file with nothing
        // known about the app reads Applied, and the overlay would hide.
        DesktopLookNow.Facts = DesktopLookNow.UnknownFacts.Instance;

        var stale = Write(State(appVersion: "20.3100.0", at: "2026-12-25T01:00:00.000Z"));

        Assert.Equal(DesktopLookStatus.Applied, stale.Status);
        Assert.Null(DesktopLookNow.UnknownFacts.Instance.AppVersion("A"));
        Assert.Null(DesktopLookNow.UnknownFacts.Instance.LastLaunch("A"));
    }

    [Fact]
    public void TheFactsAreAskedForTheProfilesOwnFolder()
    {
        File.WriteAllText(Path.Combine(_settings, "desktop-look", "state", "A.json"), State());
        DesktopLookNow.For("A", _settings);

        Assert.Equal(new[] { "A" }, _facts.Asked);
    }

    // Through the overlay itself, with no lookup handed in: TintTarget's own
    // cache reads through DesktopLookNow under the settings directory.
    [Fact]
    public void TheOverlaysOwnReadingUsesTheFacts()
    {
        var folder = "cb600-" + Guid.NewGuid().ToString("N")[..8];
        OrbweaverSettings.ReloadForTests();
        OrbweaverSettings.Update(folder, p => p.Overlay = DesktopOverlayMode.Fallback);
        var state = DesktopLookPaths.StateFile(OrbweaverSettings.Directory, folder);
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, State().Replace("\"profile\":\"A\"", $"\"profile\":\"{folder}\""));
        _facts.Version = "20.3200.0";

        var profile = new ProfileView(folder, "/tmp/" + folder, false, true, 4321, ProfileActivity.None, null, "system");
        try
        {
            // Applied by the file alone, but the app has moved on: re-checking,
            // so fallback keeps the overlay.
            Assert.NotNull(ClaudeDesktopOverlay.TintTarget(new[] { profile }, 4321));
        }
        finally
        {
            File.Delete(state);
            OrbweaverSettings.RemoveProfile(folder);
        }
    }
}
