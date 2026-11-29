using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// The desk's own host (CB-521): what SignalOf says about a chat or task, and that the live host serves a chat
// only while Muse is on, signed in and connected. Process-wide Muse state, so the Muse tests' collection.
[Collection("MuseSessions")]
public sealed class MuseRemoteHostLiveTests : IDisposable
{
    private static readonly DateTime At = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly Func<IMuseGateway?> _gateway = SessionManager.MuseGatewayProvider;
    private readonly bool _enabled = OrbweaverSettings.MuseEnabled;
    private readonly bool _reply = OrbweaverSettings.MuseReplyEnabled;

    public void Dispose()
    {
        SessionManager.MuseGatewayProvider = _gateway;
        OrbweaverSettings.MuseEnabled = _enabled;
        OrbweaverSettings.MuseReplyEnabled = _reply;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    private static MuseSnapshot Snapshot(MuseLinkState link = MuseLinkState.Connected) => new(link, "", 
        [new MuseChat("S1", "Side", false, false, false, "generating", "snip", 2, At),
         new MuseChat("P", "Main", true, false, false, "idle", "hello", 0, At.AddMinutes(1))],
        [new MuseTask("T1", "Digest", true, false, "cron", null, "ok", "done", At)]);

    [Fact]
    public void ASignalNamesTheStateOfTheChatOrTaskItWatches()
    {
        MuseSessions.SetSnapshotForTests(Snapshot());

        Assert.Equal($"idle|hello|0|{At.AddMinutes(1).Ticks}", MuseRemoteThreads.SignalOf("muse:main"));          // the primary chat
        Assert.Equal($"generating|snip|2|{At.Ticks}", MuseRemoteThreads.SignalOf("muse:S1"));                      // by prefixed id
        Assert.Equal($"generating|snip|2|{At.Ticks}", MuseRemoteThreads.SignalOf("S1"));                           // by bare id
        Assert.Equal($"ok|{At.Ticks}|done", MuseRemoteThreads.SignalOf("muse:task:T1"));                           // a task's last run
        Assert.Null(MuseRemoteThreads.SignalOf("muse:gone"));
        Assert.Null(MuseRemoteThreads.SignalOf("muse:task:gone"));
    }

    [Fact]
    public void TheLiveHostServesOnlyWhileMuseIsOnSignedInAndConnected()
    {
        var gw = new MuseRemoteThreadTests.World(3, "muse:main").Gw!;
        var live = MuseRemoteThreads.Live;
        SessionManager.MuseGatewayProvider = () => gw;
        MuseSessions.SetSnapshotForTests(Snapshot());

        OrbweaverSettings.MuseEnabled = false;
        Assert.False(live.Available);
        Assert.Null(live.Acquire("muse:main"));

        OrbweaverSettings.MuseEnabled = true;
        Assert.True(live.Available);
        MuseSessions.SetSnapshotForTests(Snapshot(MuseLinkState.SignInExpired));
        Assert.False(live.Available);
        MuseSessions.SetSnapshotForTests(Snapshot());
        SessionManager.MuseGatewayProvider = () => null;
        Assert.False(live.Available);
        SessionManager.MuseGatewayProvider = () => gw;

        OrbweaverSettings.MuseReplyEnabled = false;
        Assert.False(live.SendEnabled);
        OrbweaverSettings.MuseReplyEnabled = true;
        Assert.True(live.SendEnabled);
    }

    [Fact]
    public async Task AnAcquiredLiveThreadReadsThroughTheDesksGatewayAndStopsListeningWhenReleased()
    {
        var gw = new MuseRemoteThreadTests.World(3, "muse:main").Gw!;
        SessionManager.MuseGatewayProvider = () => gw;
        OrbweaverSettings.MuseEnabled = true;
        MuseSessions.SetSnapshotForTests(Snapshot());

        var thread = MuseRemoteThreads.Live.Acquire("muse:main");
        Assert.NotNull(thread);
        try
        {
            await MuseRemoteThreadTests.World.WaitAsync(() => thread!.Current().Version > 0);   // it read through the gateway
            Assert.True(gw.Count("/chat/history") >= 1);
        }
        finally { thread!.Release(); }
        Assert.Equal(0, thread.Holders);
    }
}
