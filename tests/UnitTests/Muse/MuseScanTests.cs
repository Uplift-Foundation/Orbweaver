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

    [Fact]
    public void An_empty_snapshot_draws_nothing() =>
        Assert.Empty(Rows(MuseSnapshot.Empty));

    [Fact]
    public void The_main_chat_is_kept_regardless_of_age_and_a_blank_title_reads_Muse()
    {
        var row = Rows(Snap(MuseLinkState.Connected, [Chat("m", primary: true, title: " ")]))[0];
        Assert.Equal("muse:m", row.SessionId);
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
        Assert.Equal(["muse:m", "muse:a", "muse:b"], rows.Select(r => r.SessionId));
        Assert.Equal("muse:m", rows[1].Status.Lead);
        Assert.True(rows[1].Status.KeptRegardlessOfAge);
        Assert.False(rows[2].Status.KeptRegardlessOfAge);
        Assert.Equal(at, rows[2].Written);
    }

    [Fact]
    public void Archived_side_chats_and_all_side_chats_when_the_setting_is_off_are_not_drawn()
    {
        var snap = Snap(MuseLinkState.Connected, [Chat("m", primary: true), Chat("a", archived: true), Chat("b")]);
        Assert.Equal(["muse:m", "muse:b"], Rows(snap).Select(r => r.SessionId));
        Assert.Equal(["muse:m"], Rows(snap, side: false).Select(r => r.SessionId));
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
        var rows = Rows(Snap(MuseLinkState.Connected, [], [Task("on"), Task("off", enabled: false), Task("hb", heartbeat: true)]));
        Assert.Equal(["muse:task:on", "muse:task:hb"], rows.Select(r => r.SessionId));
        Assert.All(rows, r => Assert.Equal(SessionKind.Cron, r.Status.Kind));
        Assert.All(rows, r => Assert.Equal(SessionSource.Muse, r.Status.Source));
        Assert.False(rows[0].Status.Heartbeat);
        Assert.True(rows[1].Status.Heartbeat);
        Assert.Equal("Task on", rows[0].Status.Title);
    }

    [Fact]
    public void A_hidden_cron_mode_draws_no_task_orbs() =>
        Assert.Empty(Rows(Snap(MuseLinkState.Connected, [], [Task("on")]), cron: ClusterMode.Hidden));

    [Fact]
    public void A_task_hover_says_cadence_next_run_and_the_last_run()
    {
        var t = Task("a", cadence: "interval", next: Now.AddMinutes(5), status: "succeeded",
            summary: "did a thing", last: Now.AddHours(-2));
        var row = Rows(Snap(MuseLinkState.Connected, [], [t]))[0];
        Assert.Equal(["interval", "next run in 5 m", "last run succeeded 2 h ago", "did a thing"], row.Status.HoverLines);
        Assert.Equal("interval", row.Status.StatusDetail);
        Assert.Equal(Now.AddHours(-2), row.Written);
    }

    [Fact]
    public void A_task_with_nothing_to_say_has_no_hover_and_an_overdue_one_says_due()
    {
        var bare = Task("a", cadence: "");
        var row = Rows(Snap(MuseLinkState.Connected, [], [bare]))[0];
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
    public void An_expired_sign_in_with_no_main_chat_draws_nothing() =>
        Assert.Empty(Rows(Snap(MuseLinkState.SignInExpired, [Chat("s")])));

    [Fact]
    public void While_waking_the_main_orb_says_so_and_the_others_keep_their_snippets()
    {
        var rows = Rows(Snap(MuseLinkState.Waking, [Chat("m", primary: true, snippet: "x"), Chat("s", snippet: "y")]));
        Assert.Equal([MuseScan.WakingLine], rows[0].Status.HoverLines);
        Assert.Equal(["y"], rows[1].Status.HoverLines);
        Assert.Equal(OrbPresence.Present, rows[0].Status.Presence);
    }
}
