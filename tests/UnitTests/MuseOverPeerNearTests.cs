using Xunit;

namespace Orbweaver.UnitTests;

// CB-521 round 2: the near desktop's pure rules for another desktop's Muse orb.
public class MuseOverPeerNearTests
{
    [Theory]
    [InlineData(MuseLinkState.Off, true)]
    [InlineData(MuseLinkState.Connecting, false)]
    [InlineData(MuseLinkState.Connected, false)]
    [InlineData(MuseLinkState.Waking, false)]
    [InlineData(MuseLinkState.SignInExpired, false)]
    [InlineData(MuseLinkState.Unreachable, false)]
    public void APeersMuseOrbsAreDrawnOnlyWhileThisDesktopsOwnLinkIsOff(MuseLinkState link, bool draws) =>
        Assert.Equal(draws, MuseOverPeer.ShouldDraw(link));

    [Theory]
    [InlineData("cron", SessionKind.Cron)]
    [InlineData("heartbeat", SessionKind.Cron)]
    [InlineData("chat", SessionKind.Remote)]
    [InlineData(null, SessionKind.Remote)]
    public void ATaskWearsTheCronMarkAndAChatTheRemoteMark(string? kind, SessionKind expected) =>
        Assert.Equal(expected, MuseOverPeer.KindFor(kind is null ? null : new MirrorProtocol.PeerMuse(kind)));

    [Fact]
    public void OnlyADimmedOrbsDetailBecomesAHoverLine()
    {
        Assert.Empty(MuseOverPeer.HoverLines(null));
        Assert.Empty(MuseOverPeer.HoverLines(new MirrorProtocol.PeerMuse("chat", "  ")));
        Assert.Equal(new[] { "why" }, MuseOverPeer.HoverLines(new MirrorProtocol.PeerMuse("chat", "why")));
    }

    [Fact]
    public void TheRosterCarriesTheMuseMemberToTheRemoteRow()
    {
        var muse = new MirrorProtocol.PeerMuse("cron", null, null, "waking");
        var rows = RemoteControlSessions.RemotesFromRoster(".claude", new[]
        {
            ("mini", new MirrorProtocol.MirrorRosterEntry("Digest", MirrorProtocol.CliMuse, false, false, Route: "muse:task:t1", Muse: muse)),
        }, DateTime.UtcNow);

        Assert.Equal(muse, Assert.Single(rows).Muse);
    }
}
