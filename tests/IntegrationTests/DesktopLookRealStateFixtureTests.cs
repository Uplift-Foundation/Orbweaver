using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-600: every real state file the mod wrote on a machine so far, read
// through the real path (state/<id>.json under a settings directory, through
// DesktopLookNow and the real reader) with the app version and engine version
// it carries, then judged by the overlay rule. Seven files from two runs,
// all from app 20.3155.1 and engine 2.1.358, the only versions seen yet: the
// CB-597 Windows PC session (proof1, proof3, launch4, launch5) and CB-598-qa's
// CB-594 runs (real-*). A new engine's files join this folder when one is seen.
[Collection("Settings")]
public sealed class DesktopLookRealStateFixtureTests : IDisposable
{
    private readonly string _settings = Path.Combine(Path.GetTempPath(), "cb600-fixtures-" + Guid.NewGuid().ToString("N"));
    private readonly Facts _facts = new();
    private readonly IDesktopLookAppFacts _found = DesktopLookNow.Facts;

    public DesktopLookRealStateFixtureTests()
    {
        Directory.CreateDirectory(Path.Combine(_settings, "desktop-look", "state"));
        DesktopLookNow.Facts = _facts;
    }

    public void Dispose()
    {
        DesktopLookNow.Facts = _found;
        Directory.Delete(_settings, recursive: true);
    }

    private sealed class Facts : IDesktopLookAppFacts
    {
        public string? Version;
        public DateTimeOffset? Launched;

        public string? AppVersion(ProfileView profile) => Version;

        public DateTimeOffset? LastLaunch(ProfileView profile) => Launched;
    }

    public static TheoryData<string> Files()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(FixtureDirectory, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(file));
        }

        return data;
    }

    private static string FixtureDirectory => Path.Combine(AppContext.BaseDirectory, "DesktopLookStateFixtures");

    [Fact]
    public void AllSevenRealFilesAreHere()
    {
        Assert.Equal(7, Directory.GetFiles(FixtureDirectory, "*.json").Length);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void ARealFileReadsAsItsOwnLaunchAndAppSawIt(string name)
    {
        var json = File.ReadAllText(Path.Combine(FixtureDirectory, name));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var id = root.GetProperty("profile").GetString()!;
        var app = root.GetProperty("appVersion").GetString()!;
        var at = DateTimeOffset.Parse(root.GetProperty("at").GetString()!);
        var drawn = root.GetProperty("drawn").GetBoolean();
        File.WriteAllText(DesktopLookPaths.StateFile(_settings, id), json);
        var profile = new ProfileView(id, "/tmp/" + id, false, true, 4242, ProfileActivity.None, null, "system");

        // The launch that wrote it, on the app it names.
        _facts.Version = app;
        _facts.Launched = at.AddSeconds(-30);
        var now = DesktopLookNow.For(profile, settingsDirectory: _settings);

        Assert.Equal(app, now.AppVersion);
        Assert.Equal("2.1.358", now.EngineVersion);
        Assert.Equal(drawn ? DesktopLookStatus.Applied : DesktopLookStatus.WaitingForSession, now.Status);
        Assert.Equal(!drawn, DesktopOverlayRule.Shows(DesktopOverlayMode.Fallback, now));

        // The same file after Claude Desktop updates: re-checking, overlay on.
        _facts.Version = "20.3200.0";
        var updated = DesktopLookNow.For(profile, settingsDirectory: _settings);
        Assert.Equal(DesktopLookStatus.Rechecking, updated.Status);
        Assert.True(DesktopOverlayRule.Shows(DesktopOverlayMode.Fallback, updated));

        // The same file after a relaunch that has not written yet: waiting,
        // overlay on.
        _facts.Version = app;
        _facts.Launched = at.AddMinutes(5);
        var relaunched = DesktopLookNow.For(profile, settingsDirectory: _settings);
        Assert.Equal(DesktopLookStatus.WaitingForSession, relaunched.Status);
        Assert.True(DesktopOverlayRule.Shows(DesktopOverlayMode.Fallback, relaunched));

        // Off never draws, always always does, whichever reading.
        foreach (var reading in new[] { now, updated, relaunched })
        {
            Assert.False(DesktopOverlayRule.Shows(DesktopOverlayMode.Off, reading));
            Assert.True(DesktopOverlayRule.Shows(DesktopOverlayMode.Always, reading));
        }
    }
}
