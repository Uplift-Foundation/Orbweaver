using System.Reflection;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2: another desktop's Muse orbs through a real scan. The far roster is published the way the
// link publishes it; what is asserted is what an orb wears.
[Collection("Settings")]
public class MuseOverPeerScanTests : IDisposable
{
    private readonly string _statusDir = Path.Combine(Path.GetTempPath(), "cb-museoverpeer-" + Guid.NewGuid());
    private readonly SettingsDirScope _settings = new();

    public MuseOverPeerScanTests()
    {
        Directory.CreateDirectory(_statusDir);
        OrbweaverSettings.PeerLinkEnabled = true;
    }

    public void Dispose()
    {
        RemoteControlSessions.SetSnapshotForTests(Array.Empty<RemoteControlSessions.Remote>());
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        try { Directory.Delete(_statusDir, recursive: true); } catch { }
        _settings.Dispose();
    }

    private SessionManager NewManager()
    {
        var ctor = typeof(SessionManager).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, new[] { typeof(string) })!;
        return (SessionManager)ctor.Invoke(new object[] { _statusDir });
    }

    private static Dictionary<string, OrbWindow> Windows(SessionManager m) =>
        new((Dictionary<string, OrbWindow>)typeof(SessionManager).GetField("_windows", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m)!);

    private static RemoteControlSessions.Remote Far(string route, string name, MirrorProtocol.PeerMuse muse,
        string? lead = null, bool parked = false) =>
        new(name, "mini", "idle", DateTime.UtcNow, ".claude", Route: route, Cli: MirrorProtocol.CliMuse,
            LeadRoute: lead, Parked: parked, Muse: muse);

    private const string Main = "rc:.claude:muse:main", Side = "rc:.claude:muse:c1", Task = "rc:.claude:muse:task:t1";

    private static void Publish(bool dimmed = false) => RemoteControlSessions.SetSnapshotForTests(new[]
    {
        Far("muse:main", "Aria", new MirrorProtocol.PeerMuse("chat", dimmed ? "Muse sign-in expired. Sign in again in Settings" : null), parked: dimmed),
        Far("muse:c1", "Side", new MirrorProtocol.PeerMuse("chat"), lead: "muse:main"),
        Far("muse:task:t1", "Digest", new MirrorProtocol.PeerMuse("cron")),
    });

    [AvaloniaFact]
    public void AnotherDesktopsMuseOrbsAreDrawnWithTheMuseBadgeAndTheirKindMarks()
    {
        Publish();
        var m = NewManager();
        m.ScanAndUpdate();

        var orbs = Windows(m);
        Assert.Equal(new[] { Main, Side, Task }.OrderBy(x => x), orbs.Keys.OrderBy(x => x));
        Assert.All(orbs.Values, o => Assert.Equal("muse", o.CliMarkName));
        Assert.Equal("another machine", orbs[Main].KindLabel);
        Assert.Equal("cron", orbs[Task].KindLabel);
        Assert.True(m.LeadsATeam(Main));
    }

    [AvaloniaFact]
    public void ADimmedFarMuseOrbSaysWhyInItsTip()
    {
        Publish(dimmed: true);
        var m = NewManager();
        m.ScanAndUpdate();

        var tip = (string?)typeof(OrbWindow).GetField("_lastTipPath", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Windows(m)[Main]);
        Assert.Equal("Muse sign-in expired. Sign in again in Settings", tip);
    }

    [AvaloniaFact]
    public void AFarTasksTipCountsDownAgainstThisClock()
    {
        var now = DateTimeOffset.UtcNow;
        RemoteControlSessions.SetSnapshotForTests(new[]
        {
            Far("muse:task:t1", "Digest", new MirrorProtocol.PeerMuse("cron", "on a schedule",
                NextRun: now.AddHours(3).ToUnixTimeSeconds(), LastRun: now.AddMinutes(-20).ToUnixTimeSeconds(),
                LastStatus: "completed", LastSummary: "did it")),
        });
        var m = NewManager();
        m.ScanAndUpdate();

        var tip = (string?)typeof(OrbWindow).GetField("_lastTipPath", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(Windows(m)["rc:.claude:muse:task:t1"]);
        var lines = tip!.Split('\n');
        Assert.Equal("on a schedule", lines[0]);
        Assert.StartsWith("next run in ", lines[1]);
        Assert.StartsWith("last run completed ", lines[2]);
        Assert.Equal("did it", lines[3]);
    }

    [AvaloniaFact]
    public void ThisDesktopsOwnMuseLinkHidesThePeersOrbsSoNothingIsDrawnTwice()
    {
        Publish();
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty with { Link = MuseLinkState.Connected });
        var m = NewManager();
        m.ScanAndUpdate();

        Assert.Empty(Windows(m));

        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        m.ScanAndUpdate();
        Assert.Equal(3, Windows(m).Count);
    }

    [AvaloniaFact]
    public void AFarHeartbeatDrawsAsAHeartbeatAndAFarCronDoesNot()
    {
        RemoteControlSessions.SetSnapshotForTests(new[]
        {
            Far("muse:task:beat", "Beat", new MirrorProtocol.PeerMuse("heartbeat")),
            Far("muse:task:cron", "Digest", new MirrorProtocol.PeerMuse("cron")),
        });
        var m = NewManager();
        m.ScanAndUpdate();

        var orbs = Windows(m);
        Assert.True(orbs["rc:.claude:muse:task:beat"].IsHeartbeat);
        Assert.False(orbs["rc:.claude:muse:task:cron"].IsHeartbeat);
        Assert.Equal("cron", orbs["rc:.claude:muse:task:beat"].KindLabel);
    }

    [AvaloniaFact]
    public void AnOrdinaryFarOrbKeepsItsRemoteMarkAndNoMuseBadge()
    {
        RemoteControlSessions.SetSnapshotForTests(new[]
        {
            new RemoteControlSessions.Remote("job", "mini", "idle", DateTime.UtcNow, ".claude", Route: "sid:a"),
        });
        var m = NewManager();
        m.ScanAndUpdate();

        var orb = Assert.Single(Windows(m)).Value;
        Assert.NotEqual("muse", orb.CliMarkName);
        Assert.Equal("another machine", orb.KindLabel);
    }
}
