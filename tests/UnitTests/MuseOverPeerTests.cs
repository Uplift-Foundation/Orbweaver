using Xunit;

namespace Orbweaver.UnitTests;

// CB-521 round 2: the pure pieces of serving Muse over the peer link.
[Collection("Settings")]
public class MuseOverPeerTests
{
    [Fact]
    public void MuseHasItsOwnCliLabel() =>
        Assert.Equal(MirrorProtocol.CliMuse, MirrorProtocol.CliFor(SessionSource.Muse));

    [Theory]
    [InlineData("muse", true)]
    [InlineData("MUSE", true)]
    [InlineData("claude", false)]
    public void ARosterEntryWithNeitherTranscriptNorPaneShowsOnlyForMuse(string cli, bool shows) =>
        Assert.Equal(shows, RemoteMirrorClient.Shows(new MirrorProtocol.MirrorRosterEntry(cli, cli, false, false)));

    [Fact]
    public void AnEntryWithATranscriptStillShows() =>
        Assert.True(RemoteMirrorClient.Shows(new MirrorProtocol.MirrorRosterEntry("a", "claude", true, false)));

    [Fact]
    public void MuseSendsAnswerToTheMuseSwitchAndNothingElse()
    {
        var before = OrbweaverSettings.MuseReplyEnabled;
        try
        {
            OrbweaverSettings.MuseReplyEnabled = false;
            Assert.False(RemoteMirrorServer.ReplyEnabledFor(SessionSource.Muse));
            OrbweaverSettings.MuseReplyEnabled = true;
            Assert.True(RemoteMirrorServer.ReplyEnabledFor(SessionSource.Muse));
            Assert.Equal(
                CliChatFormat.ClaudeCode.ReplyEnabled(), RemoteMirrorServer.ReplyEnabledFor(SessionSource.ClaudeCode));
        }
        finally { OrbweaverSettings.MuseReplyEnabled = before; }
    }

    [Fact]
    public void NothingIsOfferedWhileMuseIsOff()
    {
        var before = OrbweaverSettings.MuseEnabled;
        try
        {
            OrbweaverSettings.MuseEnabled = false;
            Assert.Empty(RemoteMirrorServer.LiveMuseSessions());
        }
        finally { OrbweaverSettings.MuseEnabled = before; }
    }

    [Fact]
    public void WhileMuseIsOnTheOffersAreTheScansOwnRows()
    {
        var before = OrbweaverSettings.MuseEnabled;
        var signed = SessionManager.MuseSignedInProvider;
        try
        {
            OrbweaverSettings.MuseEnabled = true;
            SessionManager.MuseSignedInProvider = () => true;
            MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty with { Link = MuseLinkState.Unreachable });
            // With no list read yet the scan still draws the main orb from a stand-in.
            var offered = RemoteMirrorServer.LiveMuseSessions();
            Assert.Contains(offered, o => o.SessionId == MuseScan.MainKey && o.Status.Source == SessionSource.Muse);
        }
        finally
        {
            OrbweaverSettings.MuseEnabled = before;
            SessionManager.MuseSignedInProvider = signed;
            MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        }
    }
}
