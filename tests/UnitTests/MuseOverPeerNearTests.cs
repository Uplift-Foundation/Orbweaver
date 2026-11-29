using Xunit;

namespace Orbweaver.UnitTests;

// CB-521 round 2: the near desktop's pure rules for another desktop's Muse orb.
public class MuseOverPeerNearTests
{
    [Theory]
    [InlineData((int)MuseLinkState.Off, true)]
    [InlineData((int)MuseLinkState.Connecting, false)]
    [InlineData((int)MuseLinkState.Connected, false)]
    [InlineData((int)MuseLinkState.Waking, false)]
    [InlineData((int)MuseLinkState.SignInExpired, false)]
    [InlineData((int)MuseLinkState.Unreachable, false)]
    public void APeersMuseOrbsAreDrawnOnlyWhileThisDesktopsOwnLinkIsOff(int link, bool draws) =>
        Assert.Equal(draws, MuseOverPeer.ShouldDraw((MuseLinkState)link));

    [Theory]
    [InlineData("cron", SessionKind.Cron)]
    [InlineData("heartbeat", SessionKind.Cron)]
    [InlineData("chat", SessionKind.Remote)]
    [InlineData(null, SessionKind.Remote)]
    public void ATaskWearsTheCronMarkAndAChatTheRemoteMark(string? kind, SessionKind expected) =>
        Assert.Equal(expected, MuseOverPeer.KindFor(kind is null ? null : new MirrorProtocol.PeerMuse(kind)));

    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private static long Unix(DateTime t) => new DateTimeOffset(t).ToUnixTimeSeconds();

    [Fact]
    public void AChatsHoverIsItsDetailAndNothingElse()
    {
        Assert.Empty(MuseOverPeer.HoverLines(null, Now));
        Assert.Empty(MuseOverPeer.HoverLines(new MirrorProtocol.PeerMuse("chat", "  "), Now));
        Assert.Equal(new[] { "why" }, MuseOverPeer.HoverLines(new MirrorProtocol.PeerMuse("chat", "why", NextRun: Unix(Now)), Now));
    }

    [Fact]
    public void ATasksCountdownIsWordedAgainstTheNearClock()
    {
        var muse = new MirrorProtocol.PeerMuse("cron", "on a schedule", NextRun: Unix(Now.AddHours(2)),
            LastRun: Unix(Now.AddMinutes(-30)), LastStatus: "completed", LastSummary: "did it");

        var lines = MuseOverPeer.HoverLines(muse, Now);

        Assert.Equal(new[]
        {
            "on a schedule", "next run in " + PaperclipHover.Span(TimeSpan.FromHours(2)),
            "last run completed " + PaperclipHover.Ago(TimeSpan.FromMinutes(30)), "did it",
        }, lines);

        // A minute later the same numbers read differently, which is the point of sending numbers.
        Assert.NotEqual(lines[1], MuseOverPeer.HoverLines(muse, Now.AddHours(1))[1]);
    }

    [Fact]
    public void ADueTaskAndAStatusWithNoTimeReadPlainly()
    {
        var lines = MuseOverPeer.HoverLines(new MirrorProtocol.PeerMuse("heartbeat", null, NextRun: Unix(Now.AddMinutes(-1)), LastStatus: "failed"), Now);
        Assert.Equal(new[] { "next run due", "last run failed" }, lines);
    }

    [Fact]
    public void ATaskWithNothingToSayHasNoLines() =>
        Assert.Empty(MuseOverPeer.HoverLines(new MirrorProtocol.PeerMuse("cron"), Now));

    [Fact]
    public void TheDetailForAChatIsItsSnippetAndForATaskTheCadenceWordsNeverACountdown()
    {
        var chat = new SessionStatus { Source = SessionSource.Muse, StatusDetail = "hello there" };
        Assert.Equal("hello there", MuseOverPeer.DetailFor(chat, null));

        var taskStatus = new SessionStatus { Source = SessionSource.Muse, Kind = SessionKind.Cron, StatusDetail = "next run in 3 min" };
        var task = new MuseTask("t1", "Digest", true, false, "cron", Now, "completed", "did it", Now);
        Assert.Equal("on a schedule", MuseOverPeer.DetailFor(taskStatus, task));
        Assert.Null(MuseOverPeer.DetailFor(taskStatus, task with { CadenceKind = "" }));
        Assert.Null(MuseOverPeer.DetailFor(taskStatus, null));
    }

    [Fact]
    public void ATaskIsFoundInTheSnapshotByItsKeyAndAChatKeyFindsNone()
    {
        var task = new MuseTask("t1", "Digest", true, false, "cron", null, null, null, null);
        var snapshot = MuseSnapshot.Empty with { Tasks = new[] { task } };
        Assert.Equal(task, MuseOverPeer.TaskFor(MuseScan.TaskKeyFor("t1"), snapshot));
        Assert.Null(MuseOverPeer.TaskFor(MuseScan.TaskKeyFor("t2"), snapshot));
        Assert.Null(MuseOverPeer.TaskFor(MuseScan.MainKey, snapshot));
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
