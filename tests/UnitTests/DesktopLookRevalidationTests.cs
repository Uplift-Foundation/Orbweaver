using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-600's acceptance, end to end through the real reader and the real
// overlay rule: a state file that goes bad turns the overlay on in fallback
// with no user action, and the next clean one turns it off again. Always and
// off are the controls that never move. The profile's app version and last
// launch reach the reader through DesktopLookNow.Facts. Here that is the real
// DesktopLookAppFacts with its seams for the version and the process start
// time: on macOS the version is read from the profile's own clone under a
// scratch bundle root, on Windows from a package list.
//
// In the Settings collection because DesktopLookNow.Facts, the bundle root
// and the overlay's cache are process-wide. Each test puts back the facts it
// found, so every test starts from the production facts, which one case pins.
[Collection("Settings")]
public sealed class DesktopLookRevalidationTests : IDisposable
{
    private const string Current = "20.3155.1";
    private static readonly DateTimeOffset Launch = DateTimeOffset.Parse("2026-12-25T02:00:00Z");

    private const int Pid = 4321;

    private readonly string _settings = Path.Combine(Path.GetTempPath(), "cb600-" + Guid.NewGuid().ToString("N"));
    private readonly IDesktopLookAppFacts _found = DesktopLookNow.Facts;
    private readonly string? _bundleRoot = Environment.GetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT");
    private readonly DesktopLookAppFacts _facts;
    private readonly ProfileView _a;

    // What the seams answer: the profile's app version and its process start.
    private string? _version = Current;
    private DateTimeOffset? _launched = Launch;
    private readonly List<string> _versionReadFrom = new();

    public DesktopLookRevalidationTests()
    {
        Directory.CreateDirectory(Path.Combine(_settings, "desktop-look", "state"));
        Environment.SetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT", Path.Combine(_settings, "bundles"));
        _a = Running("A");
        _facts = new DesktopLookAppFacts(
            startTimeOf: pid => pid == Pid ? _launched : null,
            macVersionOf: app => { _versionReadFrom.Add(app); return _version; },
            windowsPackages: () => _version is null ? [] : [$"Claude_{_version}.0_x64__p"]);
        DesktopLookNow.Facts = _facts;
    }

    public void Dispose()
    {
        DesktopLookNow.Facts = _found;
        Environment.SetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT", _bundleRoot);
        Directory.Delete(_settings, recursive: true);
    }

    // A running profile with its own clone, so the macOS version is read from
    // the clone under the scratch bundle root rather than the installed app.
    private static ProfileView Running(string folder)
    {
        Directory.CreateDirectory(ClaudeDesktopBundles.PathFor(folder));
        return new ProfileView(folder, "/tmp/" + folder, false, true, Pid, ProfileActivity.None, null, "system");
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
        return DesktopLookNow.For(_a, settingsDirectory: _settings);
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
        _version = "20.3200.0";
        var updated = DesktopLookNow.For(_a, settingsDirectory: _settings);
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
        _version = "20.3000.0";
        var none = DesktopLookNow.For(_a, settingsDirectory: _settings);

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
        Assert.Null(DesktopLookNow.UnknownFacts.Instance.AppVersion(_a));
        Assert.Null(DesktopLookNow.UnknownFacts.Instance.LastLaunch(_a));
    }

    // The real facts read the profile's own app: its clone on macOS, the one
    // package on Windows, and the start time of the profile's own process.
    [Fact]
    public void TheFactsAreTheProfilesOwnAppAndProcess()
    {
        Assert.Equal(Current, _facts.AppVersion(_a));
        Assert.Equal(Launch, _facts.LastLaunch(_a));
        Assert.Null(_facts.LastLaunch(_a with { IsRunning = false }));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(new[] { ClaudeDesktopBundles.PathFor("A") }, _versionReadFrom);
        }
    }

    // The wiring itself. The reader starts with the real machine's facts, not
    // UnknownFacts: every test here puts back what it found, so what this test
    // found is the production default. A change that drops the assignment
    // fails here, and the test's own facts are the ones in force meanwhile.
    [Fact]
    public void TheProductionReaderUsesTheRealAppFactsAndTestsUseTheirOwn()
    {
        Assert.IsType<DesktopLookAppFacts>(DesktopLookNow.Production);
        Assert.Same(DesktopLookNow.Production, _found);
        Assert.Same(_facts, DesktopLookNow.Facts);
    }

    // The Settings look page reads through the same path with the same facts:
    // its default state source, handed no facts of its own, sees the update
    // the overlay sees.
    [Fact]
    public void TheSettingsPageReadsThroughTheSameFacts()
    {
        var folder = "cb600-page-" + Guid.NewGuid().ToString("N")[..8];
        var state = DesktopLookPaths.StateFile(OrbweaverSettings.Directory, folder);
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, State().Replace("\"profile\":\"A\"", $"\"profile\":\"{folder}\""));
        try
        {
            var profile = Running(folder);
            Assert.Equal(DesktopLookStatus.Applied, new DiskDesktopLookStateSource().Read(profile).Status);

            _version = "20.3200.0";
            Assert.Equal(DesktopLookStatus.Rechecking, new DiskDesktopLookStateSource().Read(profile).Status);
            Assert.Equal(DesktopLookStatus.Rechecking, DesktopLookNow.For(profile).Status);
        }
        finally
        {
            File.Delete(state);
        }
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
        _version = "20.3200.0";

        var profile = Running(folder);
        try
        {
            // Applied by the file alone, but the app has moved on: re-checking,
            // so fallback keeps the overlay.
            Assert.NotNull(ClaudeDesktopOverlay.TintTarget(new[] { profile }, Pid));
        }
        finally
        {
            File.Delete(state);
            OrbweaverSettings.RemoveProfile(folder);
        }
    }
}
