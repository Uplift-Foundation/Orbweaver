using Xunit;

namespace Orbweaver.Tests;

// The places outside Muse/ that needed their own Muse arm (CB-521), each pinned
// so a later "tidy up" of a Paperclip-shaped list cannot quietly drop it.
[Collection("Settings")]
public class MuseIntegrationPointsTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_muse_orb_has_no_local_persona_candidates_even_with_a_real_directory()
    {
        var files = LocalPersona.CandidateFiles(Path.GetTempPath(), [Path.GetTempPath()], SessionSource.Muse);
        Assert.Empty(files);
    }

    [Fact]
    public void Dictation_at_a_muse_orb_opens_its_panel_rather_than_typing_into_a_pane()
    {
        Assert.True(ClickRouting.DictationOpensPanel(new SessionStatus { Source = SessionSource.Muse }));
        Assert.False(ClickRouting.OpensInABrowser(new SessionStatus { Source = SessionSource.Muse }));
    }

    // v1 kept Muse off the relay; CB-521 round 2 admits it as a row of its own. A Muse orb is still not a local
    // CLI session, so nothing that types into a pane or reads a transcript can reach it.
    [Fact]
    public void A_muse_orb_is_not_a_local_cli_but_is_a_phone_roster_row()
    {
        var muse = new SessionStatus { Source = SessionSource.Muse, Title = "Muse" };
        Assert.False(muse.IsLocalCli);
        Assert.Equal("muse", Assert.Single(RelayRoster.Project([("muse:main", muse)])).Cli);
    }

    private static SessionManager.ScanVerdict Judge(SessionStatus s, DateTime written) =>
        SessionManager.JudgeLiveness("muse:x", s, written, Now, TimeSpan.FromHours(1),
            new HashSet<string>(), _ => true, () => false);

    [Fact]
    public void Retention_keeps_the_durable_muse_orbs_and_lets_an_unpinned_side_chat_age_out()
    {
        var old = Now.AddDays(-40);
        Assert.Equal(SessionManager.ScanVerdict.Keep,
            Judge(new SessionStatus { Source = SessionSource.Muse, KeptRegardlessOfAge = true }, old));
        Assert.Equal(SessionManager.ScanVerdict.Keep,
            Judge(new SessionStatus { Source = SessionSource.Muse, KeptRegardlessOfAge = true }, DateTime.MinValue));
        Assert.Equal(SessionManager.ScanVerdict.Expired,
            Judge(new SessionStatus { Source = SessionSource.Muse }, old));
    }

    [Fact]
    public void The_scans_task_row_for_a_never_run_task_survives_the_retention_rule()
    {
        var snap = new MuseSnapshot(MuseLinkState.Connected, "", [],
            [new MuseTask("t", "T", true, false, "daily", null, null, null, null)]);
        var task = MuseScan.Entries(snap, true, ClusterMode.WithChats, Now).Single(e => e.SessionId == "muse:task:t");
        Assert.Equal(SessionManager.ScanVerdict.Keep, Judge(task.Status, task.Written));
    }
}
