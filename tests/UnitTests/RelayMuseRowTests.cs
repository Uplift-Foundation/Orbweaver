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
        Assert.Equal("cron", byId["muse:task:9"].MuseKind);
        Assert.Null(byId["muse:task:9"].ParentSessionId);   // never on a task row
        Assert.Null(byId["muse:chat:1"].MuseKind);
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
    public void Roster_json_carries_the_muse_keys_after_persona_in_contract_order_and_only_when_set()
    {
        var plain = new RelaySession("muse:main", "muse", "Muse", "", "idle", null, null) { Since = T0 };
        var full = new RelaySession("muse:task:1", "muse", "Daily", "", "idle", null,
            new RelayPersona("Muse", "Mu", null, "id", new string('a', 64), new string('b', 64), new string('c', 64), "#aabbcc"),
            MuseKind: "heartbeat", MuseDim: true, MuseDetail: "Muse sign-in expired", MuseClip: "waking") { Since = T0 };
        var rows = JsonDocument.Parse(RelayRoster.RosterJson(1, [plain, full])).RootElement.GetProperty("sessions");
        Assert.Equal(["session_id", "cli", "title", "cwd", "state", "since"], rows[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(["session_id", "cli", "title", "cwd", "state", "since", "persona", "kind", "dim", "detail", "clip"],
            rows[1].EnumerateObject().Select(p => p.Name));
        Assert.Equal(["name", "initials", "id", "image_hash", "clips", "tint"], rows[1].GetProperty("persona").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["waking", "working"], rows[1].GetProperty("persona").GetProperty("clips").EnumerateObject().Select(p => p.Name));
        Assert.Equal("#aabbcc", rows[1].GetProperty("persona").GetProperty("tint").GetString());
        // One clip alone, and tint alone, are each written as themselves.
        var one = new RelaySession("m", "muse", "M", "", "idle", null, new RelayPersona("M", "M", null, null, null, null, new string('c', 64))) { Since = T0 };
        var onlyWorking = JsonDocument.Parse(RelayRoster.RosterJson(1, [one])).RootElement.GetProperty("sessions")[0].GetProperty("persona");
        Assert.Equal(["working"], onlyWorking.GetProperty("clips").EnumerateObject().Select(p => p.Name));
        Assert.False(onlyWorking.TryGetProperty("tint", out _));
    }

    [Fact]
    public void A_change_of_any_muse_key_is_a_new_shape_so_the_phone_gets_a_roster()
    {
        var a = new RelaySession("m", "muse", "Muse", "", "idle", null, null);
        Assert.True(a.SameShape(a with { }));
        Assert.False(a.SameShape(a with { MuseKind = "cron" }));
        Assert.False(a.SameShape(a with { MuseDim = true }));
        Assert.False(a.SameShape(a with { MuseDetail = "x" }));
        Assert.False(a.SameShape(a with { MuseClip = "working" }));
    }

    [Fact]
    public void Kind_is_heartbeat_for_a_heartbeat_task_and_detail_is_cut_to_two_hundred_bytes()
    {
        var hb = ("muse:task:2", new SessionStatus { Source = SessionSource.Muse, Kind = SessionKind.Cron, Heartbeat = true, StatusDetail = new string('é', 150), Cwd = "", Presence = OrbPresence.Parked });
        var row = RelayMuseRowTests_Project(hb)[0];
        Assert.Equal("heartbeat", row.MuseKind);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(row.MuseDetail!) <= 200);
        Assert.EndsWith("\u2026", row.MuseDetail);
        Assert.Equal("short", RelayRoster.MuseDetailOf("short"));
        Assert.Null(RelayRoster.MuseDetailOf(""));
        Assert.Null(RelayRoster.MuseDetailOf(null));
        // A live orb carries no detail: its hover line is a snippet that changes with every message.
        var live = RelayMuseRowTests_Project(("muse:main", new SessionStatus { Source = SessionSource.Muse, StatusDetail = "a snippet", Cwd = "" }))[0];
        Assert.Null(live.MuseDetail);
    }

    [Theory]
    [InlineData("waking", "idle", "waking")]
    [InlineData("waiting_for_subagents", "idle", "working")]
    [InlineData("working", "idle", "working")]
    [InlineData("working", "generating", null)]     // the state already implies working
    [InlineData("idle", "idle", null)]
    [InlineData(null, "idle", null)]
    [InlineData("waking", "generating", "waking")]
    public void Clip_is_written_only_when_it_is_not_what_the_state_implies(string? clip, string state, string? expected) =>
        Assert.Equal(expected, RelayRoster.MuseClipOf(new SessionStatus { Source = SessionSource.Muse, MuseClipState = clip, State = state }));

    [Fact]
    public void Without_muse_rows_a_phone_is_sent_the_roster_it_always_was()
    {
        var claude = new RelaySession("c", "claude", "p", "/c", "idle", null, null);
        var muse = new RelaySession("muse:main", "muse", "Muse", "", "idle", null, null);
        var unchanged = new List<RelaySession> { claude };
        Assert.Same(unchanged, RelayRoster.ForPhone(unchanged, false));   // no allocation when there is nothing to take out
        Assert.Equal(["c"], RelayRoster.ForPhone([claude, muse], false).Select(r => r.SessionId));
        Assert.Equal(["c", "muse:main"], RelayRoster.ForPhone([claude, muse], false, museRows: true).Select(r => r.SessionId));
        Assert.True(RelayRoster.IsMuseKey("muse:task:1"));
        Assert.False(RelayRoster.IsMuseKey("a1b2c3"));
    }

    [Fact]
    public void The_muse_rows_pref_is_read_stored_and_defaults_to_off()
    {
        Assert.False(AlertPrefs.Default.MuseRows);
        Assert.True(AlertPrefs.Parse(JsonDocument.Parse("{\"done_alerts\":\"all\",\"muse_rows\":true}").RootElement)!.Value.MuseRows);
        Assert.False(AlertPrefs.Parse(JsonDocument.Parse("{\"done_alerts\":\"all\",\"muse_rows\":\"yes\"}").RootElement)!.Value.MuseRows);
        Assert.False(AlertPrefs.Parse(JsonDocument.Parse("{\"done_alerts\":\"all\"}").RootElement)!.Value.MuseRows);
        Assert.True(AlertPrefs.FromStored("all", true, museRows: true)!.Value.MuseRows);
        Assert.False(AlertPrefs.FromStored("all", true)!.Value.MuseRows);
    }

    [Fact]
    public void A_muse_row_finishing_a_reply_sends_no_done_push_but_a_claude_row_still_does()
    {
        var book = new RelaySessionBook();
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
