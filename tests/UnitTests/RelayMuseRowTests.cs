using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-521 round 2: a Muse chat or task is a roster row on the relay. The projection, the optional task and dim
/// markers on the wire (provisional names), and the two places a Muse row is deliberately kept quiet: the done
/// push and the activity snapshot.
/// </summary>
public class RelayMuseRowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);

    private static (string, SessionStatus) M(string id, string state = "idle", string title = "Muse", string lead = "",
        SessionKind kind = SessionKind.Unknown, OrbPresence presence = OrbPresence.Present) =>
        (id, new SessionStatus { Source = SessionSource.Muse, State = state, Title = title, Lead = lead, Kind = kind, Presence = presence, Cwd = "" });

    [Fact]
    public void A_muse_main_chat_side_chat_and_task_are_rows_with_the_muse_cli_and_no_cwd()
    {
        var rows = RelayMuseRowTests_Project(
            M("muse:main"), M("muse:chat:1", "generating", lead: "muse:main"), M("muse:task:9", kind: SessionKind.Cron, lead: "muse:main"));
        Assert.All(rows, r => { Assert.Equal("muse", r.Cli); Assert.Equal("", r.Cwd); });
        var byId = rows.ToDictionary(r => r.SessionId);
        Assert.Null(byId["muse:main"].ParentSessionId);
        Assert.Equal("muse:main", byId["muse:chat:1"].ParentSessionId);
        Assert.Equal("generating", byId["muse:chat:1"].State);
        Assert.True(byId["muse:task:9"].MuseTask);
        Assert.False(byId["muse:chat:1"].MuseTask);
    }

    [Fact]
    public void A_lead_that_is_not_a_row_leaves_the_muse_row_a_root()
    {
        var rows = RelayMuseRowTests_Project(M("muse:chat:1", lead: "muse:main"));
        Assert.Null(rows[0].ParentSessionId);
    }

    [Fact]
    public void A_parked_muse_orb_is_dim_and_a_present_one_is_not()
    {
        var rows = RelayMuseRowTests_Project(M("muse:main", presence: OrbPresence.Parked), M("muse:chat:1"));
        Assert.True(rows.Single(r => r.SessionId == "muse:main").MuseDim);
        Assert.False(rows.Single(r => r.SessionId == "muse:chat:1").MuseDim);
    }

    [Fact]
    public void The_muse_cli_name_is_stable_and_is_not_a_local_cli()
    {
        Assert.Equal("muse", MirrorProtocol.CliFor(SessionSource.Muse));
        Assert.False(new SessionStatus { Source = SessionSource.Muse }.IsLocalCli);
    }

    [Fact]
    public void Roster_json_carries_the_muse_markers_only_when_set()
    {
        var plain = new RelaySession("muse:main", "muse", "Muse", "", "idle", null, null) { Since = T0 };
        var task = plain with { SessionId = "muse:task:1", MuseTask = true, MuseDim = true };
        var json = JsonDocument.Parse(RelayRoster.RosterJson(1, [plain, task])).RootElement.GetProperty("sessions");
        Assert.False(json[0].TryGetProperty("muse_task", out _));
        Assert.False(json[0].TryGetProperty("muse_dim", out _));
        Assert.True(json[1].GetProperty("muse_task").GetBoolean());
        Assert.True(json[1].GetProperty("muse_dim").GetBoolean());
    }

    [Fact]
    public void A_change_of_task_or_dim_is_a_new_shape_so_the_phone_gets_a_roster()
    {
        var a = new RelaySession("m", "muse", "Muse", "", "idle", null, null);
        Assert.True(a.SameShape(a with { }));
        Assert.False(a.SameShape(a with { MuseTask = true }));
        Assert.False(a.SameShape(a with { MuseDim = true }));
    }

    [Fact]
    public void A_muse_row_finishing_a_reply_sends_no_done_push_but_a_claude_row_still_does()
    {
        var book = new RelayRoster.RelaySessionBook();
        var muse = new RelaySession("m", "muse", "Muse", "", "generating", null, null);
        var claude = new RelaySession("c", "claude", "p", "/c", "generating", null, null);
        book.Update([muse, claude], T0);
        var update = book.Update([muse with { State = "idle" }, claude with { State = "idle" }], T0.AddSeconds(5));
        Assert.Null(update.Deltas.Single(d => d.SessionId == "m").From);
        Assert.Equal("generating", update.Deltas.Single(d => d.SessionId == "c").From);
    }

    [Fact]
    public void A_muse_row_never_moves_the_island()
    {
        RelaySession Row(string cli, string state) => new("x-" + cli + state, cli, "t", "", state, null, null) { Since = T0 };
        var s = RelayActivity.Snapshot(
            [Row("muse", "waiting"), Row("muse", "generating"), Row("muse", "idle"), Row("claude", "generating")],
            _ => null, "MacBook");
        Assert.Equal(("MacBook", 0, 1, 0), (s.Machine, s.Amber, s.Working, s.Idle));
    }

    private static IReadOnlyList<RelaySession> RelayMuseRowTests_Project(params (string, SessionStatus)[] sessions) =>
        RelayRoster.Project(sessions);
}
