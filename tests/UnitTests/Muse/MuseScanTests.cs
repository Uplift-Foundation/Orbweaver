using Xunit;

namespace Orbweaver.Tests;

public class MuseScanTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    private static MuseChat Chat(string id, bool primary = false, bool pinned = false, bool archived = false,
        string state = "idle", string title = "T", string snippet = "", DateTime? at = null) =>
        new(id, title, primary, pinned, archived, state, snippet, 0, at ?? Now.AddHours(-1));

    private static MuseTask Task(string id, bool enabled = true, bool heartbeat = false, string cadence = "daily",
        DateTime? next = null, string? status = null, string? summary = null, DateTime? last = null) =>
        new(id, "Task " + id, enabled, heartbeat, cadence, next, status, summary, last);

    private static MuseSnapshot Snap(MuseLinkState link, MuseChat[] chats, MuseTask[]? tasks = null) =>
        new(link, "", chats, tasks ?? []);

    private static IReadOnlyList<SessionManager.ScanEntry> Rows(MuseSnapshot s, bool side = true,
        ClusterMode cron = ClusterMode.WithChats) => MuseScan.Entries(s, side, cron, Now);

    private static List<SessionManager.ScanEntry> TaskRows(MuseSnapshot s, ClusterMode cron = ClusterMode.WithChats) =>
        Rows(s, cron: cron).Where(r => r.SessionId.StartsWith("muse:task:", StringComparison.Ordinal)).ToList();

    [Fact]
    public void An_empty_snapshot_draws_nothing() =>
        Assert.Empty(Rows(MuseSnapshot.Empty));

    [Fact]
    public void The_main_chat_is_kept_regardless_of_age_and_a_blank_title_reads_Muse()
    {
        var row = Rows(Snap(MuseLinkState.Connected, [Chat("m", primary: true, title: " ")]))[0];
        Assert.Equal("muse:main", row.SessionId);
        Assert.Equal(SessionSource.Muse, row.Status.Source);
        Assert.True(row.Status.KeptRegardlessOfAge);
        Assert.Equal("Muse", row.Status.Title);
        Assert.Equal("", row.Status.Lead);
    }

    [Fact]
    public void A_main_chat_with_its_own_title_keeps_it_and_its_snippet_is_the_hover()
    {
        var s = Rows(Snap(MuseLinkState.Connected, [Chat("m", primary: true, title: "Home", snippet: "hello")]))[0].Status;
        Assert.Equal("Home", s.Title);
        Assert.Equal(["hello"], s.HoverLines);
        Assert.Equal("hello", s.StatusDetail);
    }

    [Fact]
    public void A_generating_chat_is_generating_and_anything_else_is_idle()
    {
        var rows = Rows(Snap(MuseLinkState.Connected,
            [Chat("m", primary: true, state: "generating"), Chat("s", state: "completed")]));
        Assert.Equal("generating", rows[0].Status.State);
        Assert.Equal("idle", rows[1].Status.State);
        Assert.Null(rows[1].Status.StatusDetail);
    }

    [Fact]
    public void Side_chats_point_at_the_main_chat_and_pinned_ones_are_kept_the_rest_age_out()
    {
        var at = Now.AddDays(-3);
        var rows = Rows(Snap(MuseLinkState.Connected,
            [Chat("m", primary: true), Chat("a", pinned: true, at: at), Chat("b", at: at)]));
        Assert.Equal(["muse:main", "muse:a", "muse:b"], rows.Select(r => r.SessionId));
        Assert.Equal("muse:main", rows[1].Status.Lead);
        Assert.True(rows[1].Status.KeptRegardlessOfAge);
        Assert.False(rows[2].Status.KeptRegardlessOfAge);
        Assert.Equal(at, rows[2].Written);
    }

    [Fact]
    public void Archived_side_chats_and_all_side_chats_when_the_setting_is_off_are_not_drawn()
    {
        var snap = Snap(MuseLinkState.Connected, [Chat("m", primary: true), Chat("a", archived: true), Chat("b")]);
        Assert.Equal(["muse:main", "muse:b"], Rows(snap).Select(r => r.SessionId));
        Assert.Equal(["muse:main"], Rows(snap, side: false).Select(r => r.SessionId));
    }

    [Fact]
    public void Side_chats_with_no_main_chat_have_no_lead()
    {
        var rows = Rows(Snap(MuseLinkState.Connected, [Chat("b")]));
        Assert.Equal("", rows[0].Status.Lead);
    }

    [Fact]
    public void Only_enabled_tasks_are_drawn_as_cron_orbs_and_the_heartbeat_one_wears_the_heart()
    {
        var rows = TaskRows(Snap(MuseLinkState.Connected, [], [Task("on"), Task("off", enabled: false), Task("hb", heartbeat: true)]));
        Assert.Equal(["muse:task:on", "muse:task:hb"], rows.Select(r => r.SessionId));
        Assert.All(rows, r => Assert.Equal(SessionKind.Cron, r.Status.Kind));
        Assert.All(rows, r => Assert.Equal(SessionSource.Muse, r.Status.Source));
        Assert.False(rows[0].Status.Heartbeat);
        Assert.True(rows[1].Status.Heartbeat);
        Assert.Equal("Task on", rows[0].Status.Title);
    }

    [Fact]
    public void A_hidden_cron_mode_draws_no_task_orbs() =>
        Assert.Empty(TaskRows(Snap(MuseLinkState.Connected, [], [Task("on")]), ClusterMode.Hidden));

    [Fact]
    public void A_task_hover_says_cadence_next_run_and_the_last_run()
    {
        var t = Task("a", cadence: "interval", next: Now.AddMinutes(5), status: "succeeded",
            summary: "did a thing", last: Now.AddHours(-2));
        var row = TaskRows(Snap(MuseLinkState.Connected, [], [t]))[0];
        Assert.Equal(["repeats on an interval", "next run in 5 m", "last run succeeded 2 h ago", "did a thing"], row.Status.HoverLines);
        Assert.Equal("repeats on an interval", row.Status.StatusDetail);
        Assert.Equal(Now.AddHours(-2), row.Written);
    }

    [Fact]
    public void A_task_with_nothing_to_say_has_no_hover_and_an_overdue_one_says_due()
    {
        var bare = Task("a", cadence: "");
        var row = TaskRows(Snap(MuseLinkState.Connected, [], [bare]))[0];
        Assert.Empty(row.Status.HoverLines);
        Assert.Null(row.Status.StatusDetail);
        Assert.Equal(DateTime.MinValue, row.Written);

        Assert.Equal(["daily", "next run due", "last run failed"],
            MuseScan.TaskLines(Task("b", next: Now.AddSeconds(-1), status: "failed"), Now));
    }

    [Fact]
    public void An_expired_sign_in_leaves_only_the_main_orb_dimmed_and_saying_why()
    {
        var rows = Rows(Snap(MuseLinkState.SignInExpired,
            [Chat("m", primary: true, state: "generating", snippet: "old"), Chat("s")], [Task("t")]));
        var only = Assert.Single(rows);
        Assert.Equal(OrbPresence.Parked, only.Status.Presence);
        Assert.Equal("idle", only.Status.State);
        Assert.Equal([MuseScan.ExpiredLine], only.Status.HoverLines);
    }

    [Fact]
    public void An_expired_sign_in_with_no_listed_main_chat_still_draws_the_main_orb_alone()
    {
        var only = Assert.Single(Rows(Snap(MuseLinkState.SignInExpired, [Chat("s")])));
        Assert.Equal("muse:main", only.SessionId);
        Assert.Equal([MuseScan.ExpiredLine], only.Status.HoverLines);
    }

    [Fact]
    public void A_cold_start_that_met_a_dead_link_draws_a_main_orb_saying_why()
    {
        var expired = Assert.Single(Rows(Snap(MuseLinkState.SignInExpired, [])));
        Assert.Equal(OrbPresence.Parked, expired.Status.Presence);
        Assert.Equal("Muse", expired.Status.Title);
        Assert.True(expired.Status.KeptRegardlessOfAge);
        Assert.Equal([MuseScan.ExpiredLine], expired.Status.HoverLines);

        var waking = Assert.Single(Rows(Snap(MuseLinkState.Waking, [])));
        Assert.Equal([MuseScan.WakingLine], waking.Status.HoverLines);
        Assert.Equal(OrbPresence.Present, waking.Status.Presence);

        var unreachable = Assert.Single(Rows(Snap(MuseLinkState.Unreachable, [])));
        Assert.Equal("muse:main", unreachable.SessionId);
        Assert.Empty(unreachable.Status.HoverLines);
    }

    [Fact]
    public void Side_chats_lead_to_the_fixed_main_key_even_when_the_main_chat_was_not_listed()
    {
        var rows = Rows(Snap(MuseLinkState.Connected, [Chat("s")]));
        Assert.Equal(["muse:main", "muse:s"], rows.Select(r => r.SessionId));
        Assert.Equal("muse:main", rows[1].Status.Lead);
    }

    [Fact]
    public void An_empty_store_says_not_signed_in_not_expired_on_the_main_orb()
    {
        var rows = MuseScan.Entries(Snap(MuseLinkState.SignInExpired, []), true, ClusterMode.WithChats, Now, signedIn: false);
        Assert.Equal([MuseScan.NotSignedInLine], Assert.Single(rows).Status.HoverLines);
        Assert.DoesNotContain("expired", MuseScan.NotSignedInLine, StringComparison.OrdinalIgnoreCase);
        // and a stored sign-in that has lapsed still says expired
        var lapsed = MuseScan.Entries(Snap(MuseLinkState.SignInExpired, []), true, ClusterMode.WithChats, Now, signedIn: true);
        Assert.Equal([MuseScan.ExpiredLine], Assert.Single(lapsed).Status.HoverLines);
    }

    [Fact]
    public void The_status_line_says_not_signed_in_for_an_empty_store_and_otherwise_the_snapshots_text()
    {
        var s = new MuseSnapshot(MuseLinkState.SignInExpired, "Muse sign-in expired. Sign in again below", [], []);
        Assert.Equal("Not signed in", MuseScan.StatusLine(s, signedIn: false));
        Assert.Equal("Muse sign-in expired. Sign in again below", MuseScan.StatusLine(s, signedIn: true));
    }

    [Fact]
    public void Task_orbs_are_kept_whether_they_never_ran_or_ran_long_ago()
    {
        var rows = Rows(Snap(MuseLinkState.Connected, [],
            [Task("never"), Task("old", last: Now.AddDays(-40), status: "completed")]));
        Assert.All(rows, r => Assert.True(r.Status.KeptRegardlessOfAge));
        Assert.Equal(DateTime.MinValue, rows[0].Written);
    }

    [Fact]
    public void Cadence_kinds_read_as_words_and_an_unknown_one_is_shown_as_sent()
    {
        Assert.Equal("runs once", MuseScan.CadenceWords("runonce"));
        Assert.Equal("repeats on an interval", MuseScan.CadenceWords("Interval"));
        Assert.Equal("on a schedule", MuseScan.CadenceWords("cron"));
        Assert.Equal("daily", MuseScan.CadenceWords("daily"));
        Assert.Equal(["runs once"], MuseScan.TaskLines(Task("t", cadence: "runonce"), Now));
    }

    [Fact]
    public void While_waking_the_main_orb_says_so_and_the_others_keep_their_snippets()
    {
        var rows = Rows(Snap(MuseLinkState.Waking, [Chat("m", primary: true, snippet: "x"), Chat("s", snippet: "y")]));
        Assert.Equal([MuseScan.WakingLine], rows[0].Status.HoverLines);
        Assert.Equal(["y"], rows[1].Status.HoverLines);
        Assert.Equal(OrbPresence.Present, rows[0].Status.Presence);
    }

    // ---- what the relay and the peer link send (contract 2.13 and 2.14) ----------------------

    [Fact]
    public void A_live_chats_detail_is_its_snippet_and_a_parked_ones_is_the_sentence_saying_why()
    {
        var live = Rows(Snap(MuseLinkState.Connected, [Chat("m", primary: true, snippet: "hello there")]))[0].Status;
        Assert.Equal("hello there", live.MuseDetail);
        var parked = MuseScan.Entries(Snap(MuseLinkState.SignInExpired, [Chat("m", primary: true)]), true, ClusterMode.WithChats, Now, signedIn: true)[0].Status;
        Assert.Equal(MuseScan.ExpiredLine, parked.MuseDetail);
        var never = MuseScan.Entries(Snap(MuseLinkState.SignInExpired, [Chat("m", primary: true)]), true, ClusterMode.WithChats, Now, signedIn: false)[0].Status;
        Assert.Equal(MuseScan.NotSignedInLine, never.MuseDetail);
        Assert.Null(Rows(Snap(MuseLinkState.Connected, [Chat("m", primary: true)]))[0].Status.MuseDetail);
    }

    [Fact]
    public void A_tasks_detail_is_its_cadence_words_and_never_a_line_that_moves_with_the_clock()
    {
        var next = Now.AddHours(3);
        var row = TaskRows(Snap(MuseLinkState.Connected, [], [Task("t", cadence: "cron", next: next, status: "ok", summary: "did it", last: Now.AddHours(-2))]))[0].Status;
        Assert.Equal("on a schedule", row.MuseDetail);
        Assert.DoesNotContain("next run", row.MuseDetail);
        Assert.DoesNotContain("ago", row.MuseDetail);
        Assert.Equal((next, Now.AddHours(-2), "ok", "did it"), (row.MuseNextRun, row.MuseLastRun, row.MuseLastStatus, row.MuseLastSummary));
        // Two scans a minute apart say the same thing about the same task: nothing the relay sends moves.
        var later = MuseScan.Entries(Snap(MuseLinkState.Connected, [], [Task("t", cadence: "cron", next: next, status: "ok", summary: "did it", last: Now.AddHours(-2))]),
            true, ClusterMode.WithChats, Now.AddMinutes(1)).Single(r => r.SessionId == "muse:task:t").Status;
        Assert.Equal((row.MuseDetail, row.MuseNextRun, row.MuseLastRun, row.MuseLastStatus, row.MuseLastSummary),
            (later.MuseDetail, later.MuseNextRun, later.MuseLastRun, later.MuseLastStatus, later.MuseLastSummary));
        var bare = TaskRows(Snap(MuseLinkState.Connected, [], [Task("b", cadence: "")]))[0].Status;
        Assert.Equal((null, null, null, null, null), (bare.MuseDetail, bare.MuseNextRun, bare.MuseLastRun, bare.MuseLastStatus, bare.MuseLastSummary));
    }
}
