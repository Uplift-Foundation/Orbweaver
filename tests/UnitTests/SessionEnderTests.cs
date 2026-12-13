using Xunit;

namespace Orbweaver.Tests;

// CB-437: the one ending rule local, peer and phone share. Every seam is a
// fake, so nothing on the machine running this is read or signalled.
public class SessionEnderTests
{
    private const int LeadPid = 2_000_001;

    private sealed class Desk
    {
        public readonly List<(string Id, SessionStatus Status)> Sessions = [];
        public readonly List<int> Read = [];
        public readonly List<int> Killed = [];
        public readonly List<string> Stopped = [];
        public readonly List<string> Log = [];
        public Dictionary<string, string>? Jobs = new();
        public Func<int, SessionDependents.Verdict> Dependents = _ => SessionDependents.Nothing;
        public Func<string, bool> StopJob = _ => true;
        public Action<int>? OnKill;
        public HashSet<int> Alive = [];
        public int Polls;
        public Func<TimeSpan, Task>? DelayHook;

        public SessionEnder Ender() => new(new SessionEnder.Seams(
            () => Sessions.ToList(),
            pid => { lock (Read) Read.Add(pid); return Dependents(pid); },
            () => Jobs,
            (id, _) => { lock (Stopped) Stopped.Add(id); return StopJob(id); },
            (pid, _) => { lock (Killed) Killed.Add(pid); OnKill?.Invoke(pid); },
            pid => Alive.Contains(pid),
            d => { Polls++; return DelayHook?.Invoke(d) ?? Task.CompletedTask; })
        {
            Log = Log.Add,
        });

        public Desk With(string id, int pid, string lead = "", SessionSource source = SessionSource.ClaudeCode,
            string? transcript = null)
        {
            Sessions.Add((id, new SessionStatus { Source = source, SessionPid = pid, Lead = lead, TranscriptPath = transcript }));
            return this;
        }
    }

    [Fact]
    public async Task An_id_not_in_the_snapshot_is_unknown_and_touches_nothing()
    {
        var desk = new Desk().With("lead", LeadPid);

        var r = await desk.Ender().EndAsync("nope");

        Assert.Equal(new SessionEnder.EndOutcome(PeerEndCodes.UnknownSession, null, 0), r);
        Assert.Empty(desk.Read);
    }

    [Theory]
    [InlineData(SessionSource.OpenClaw, LeadPid)]
    [InlineData(SessionSource.ClaudeCode, 0)]
    public async Task A_session_the_local_menu_would_not_end_is_not_endable(SessionSource source, int pid)
    {
        var desk = new Desk().With("s", pid, source: source);

        var r = await desk.Ender().EndAsync("s");

        Assert.Equal(PeerEndCodes.NotEndable, r.Code);
        Assert.Equal(SessionEnder.NotEndableWhy, r.Why);
        Assert.False(r.Ended);
        Assert.Empty(desk.Read);
    }

    [Fact]
    public async Task A_husk_hosting_the_daemon_is_refused_in_its_own_words_and_nothing_is_signalled()
    {
        var desk = new Desk { Dependents = _ => new SessionDependents.Verdict(true, 3) }.With("husk", LeadPid);

        var r = await desk.Ender().EndAsync("husk");

        Assert.Equal(PeerEndCodes.HostingDaemon, r.Code);
        Assert.Equal("It is hosting the background daemon and 3 background jobs, so ending it would stop them.", r.Why);
        Assert.Empty(desk.Killed);
        Assert.Empty(desk.Stopped);
    }

    [Theory]
    [InlineData(0, "It is hosting the background daemon, so ending it would stop the jobs that run under it.")]
    [InlineData(1, "It is hosting the background daemon and 1 background job, so ending it would stop that job.")]
    [InlineData(4, "It is hosting the background daemon and 4 background jobs, so ending it would stop them.")]
    public void The_hosting_sentence_is_neutral_and_counts_the_jobs(int jobs, string expected) =>
        Assert.Equal(expected, SessionEnder.HostingWhy(new SessionDependents.Verdict(true, jobs)));

    // QA batch 2 B: a far Codex or Grok session is ended by id like a Claude
    // one: terminated, with the daemon never asked (it is Claude Code's).
    [Theory]
    [InlineData(SessionSource.Codex)]
    [InlineData(SessionSource.Grok)]
    public async Task A_codex_or_grok_session_is_ended_by_id_and_never_asks_the_daemon(SessionSource source)
    {
        var desk = new Desk { Jobs = null }.With("s", LeadPid, source: source);

        var r = await desk.Ender().EndAsync("s");

        Assert.True(r.Ended);
        Assert.Equal([LeadPid], desk.Killed);
        Assert.Empty(desk.Stopped);
    }

    // QA batch 2 E2: a teammate that changed under its own read is not
    // signalled and does not count.
    [Fact]
    public async Task A_teammate_that_changed_during_its_read_is_not_signalled_or_counted()
    {
        var desk = new Desk().With("lead", LeadPid).With("m1", LeadPid + 1, lead: "lead");
        desk.Dependents = pid =>
        {
            if (pid == LeadPid + 1)
            {
                desk.Sessions.RemoveAll(s => s.Id == "m1");
                desk.With("m1", LeadPid + 9, lead: "lead");
            }
            return SessionDependents.Nothing;
        };

        var r = await desk.Ender().EndAsync("lead");

        Assert.True(r.Ended);
        Assert.Equal(0, r.TeammatesStopped);
        Assert.Equal([LeadPid], desk.Killed);
    }

    [Fact]
    public async Task A_terminal_session_is_terminated_without_asking_the_daemon()
    {
        var desk = new Desk { Jobs = new() { ["someone-else"] = "blocked" } }.With("t", LeadPid);

        var r = await desk.Ender().EndAsync("t");

        Assert.Equal(new SessionEnder.EndOutcome(PeerEndCodes.Ended, null, 0), r);
        Assert.Equal([LeadPid], desk.Killed);
        Assert.Empty(desk.Stopped);
    }

    [Fact]
    public async Task A_background_job_is_stopped_by_its_daemon_and_never_signalled()
    {
        var desk = new Desk { Jobs = new() { ["job"] = "blocked" } }.With("job", LeadPid, transcript: "/x/job.jsonl");

        var r = await desk.Ender().EndAsync("job");

        Assert.True(r.Ended);
        Assert.Equal(["job"], desk.Stopped);
        Assert.Empty(desk.Killed);
    }

    [Fact]
    public async Task A_daemon_that_could_not_stop_it_falls_back_to_the_signal()
    {
        var desk = new Desk { Jobs = new() { ["job"] = "blocked" }, StopJob = _ => false }.With("job", LeadPid);

        var r = await desk.Ender().EndAsync("job");

        Assert.True(r.Ended);
        Assert.Equal(["job"], desk.Stopped);
        Assert.Equal([LeadPid], desk.Killed);
    }

    [Theory]
    [InlineData("dropped")]
    [InlineData("new pid")]
    [InlineData("no longer endable")]
    public async Task A_session_that_changed_during_the_read_is_not_signalled(string change)
    {
        var desk = new Desk();
        desk.With("s", LeadPid);
        desk.Dependents = _ =>
        {
            desk.Sessions.Clear();
            if (change == "new pid") desk.With("s", LeadPid + 1);
            if (change == "no longer endable") desk.With("s", LeadPid, source: SessionSource.OpenClaw);
            return SessionDependents.Nothing;
        };

        var r = await desk.Ender().EndAsync("s");

        Assert.Equal(PeerEndCodes.UnknownSession, r.Code);
        Assert.Equal(SessionEnder.ChangedWhy, r.Why);
        Assert.Empty(desk.Killed);
    }

    [Fact]
    public async Task A_session_that_changed_while_the_daemon_was_asked_is_not_signalled()
    {
        var desk = new Desk { Jobs = new() { ["job"] = "blocked" } };
        desk.With("job", LeadPid);
        desk.StopJob = _ =>
        {
            desk.Sessions.Clear();
            desk.With("job", LeadPid + 1);
            return false;
        };

        var r = await desk.Ender().EndAsync("job");

        Assert.Equal(PeerEndCodes.UnknownSession, r.Code);
        Assert.Empty(desk.Killed);
    }

    [Fact]
    public async Task A_read_that_throws_escapes_before_anything_is_signalled()
    {
        var desk = new Desk { Dependents = _ => throw new InvalidOperationException("no WMI") }.With("s", LeadPid);
        var ender = desk.Ender();

        await Assert.ThrowsAsync<InvalidOperationException>(() => ender.EndAsync("s"));
        Assert.Empty(desk.Killed);

        // ...and the guard is released, so the next request is not swallowed.
        desk.Dependents = _ => SessionDependents.Nothing;
        Assert.True((await ender.EndAsync("s")).Ended);
    }

    [Fact]
    public async Task Teammates_are_stopped_with_the_lead_including_nested_teams_and_the_count_says_so()
    {
        var desk = new Desk()
            .With("lead", LeadPid)
            .With("m1", LeadPid + 1, lead: "lead")
            .With("m2", LeadPid + 2, lead: "m1")      // a member of a member
            .With("other", LeadPid + 3)               // no team
            .With("theirs", LeadPid + 4, lead: "other");

        var r = await desk.Ender().EndAsync("lead");

        Assert.Equal(new SessionEnder.EndOutcome(PeerEndCodes.Ended, null, 2), r);
        Assert.Equal([LeadPid, LeadPid + 1, LeadPid + 2], desk.Killed);
    }

    [Fact]
    public async Task StopTeam_false_ends_the_lead_alone()
    {
        var desk = new Desk().With("lead", LeadPid).With("m1", LeadPid + 1, lead: "lead");

        var r = await desk.Ender().EndAsync("lead", stopTeam: false);

        Assert.Equal(0, r.TeammatesStopped);
        Assert.Equal([LeadPid], desk.Killed);
    }

    [Fact]
    public void A_lead_cycle_or_a_dangling_lead_ends_the_walk_without_hanging()
    {
        var sessions = new List<(string, SessionStatus)>
        {
            ("a", new SessionStatus { Source = SessionSource.ClaudeCode, SessionPid = 10, Lead = "b" }),
            ("b", new SessionStatus { Source = SessionSource.ClaudeCode, SessionPid = 11, Lead = "a" }),
            ("c", new SessionStatus { Source = SessionSource.ClaudeCode, SessionPid = 12, Lead = "gone" }),
            ("d", new SessionStatus { Source = SessionSource.ClaudeCode, SessionPid = 13, Lead = "lead" }),
            ("e", new SessionStatus { Source = SessionSource.OpenClaw, SessionPid = 14, Lead = "lead" }),
        };

        var members = SessionEnder.MembersOf("lead", sessions);

        // Only d: a and b loop on each other, c points at nothing, e is not endable.
        Assert.Equal(["d"], members.Select(m => m.SessionId));
    }

    [Fact]
    public async Task One_teammate_that_fails_does_not_keep_the_others_running()
    {
        var desk = new Desk()
            .With("lead", LeadPid)
            .With("bad", LeadPid + 1, lead: "lead")
            .With("husk", LeadPid + 2, lead: "lead")
            .With("good", LeadPid + 3, lead: "lead");
        desk.Dependents = pid => pid switch
        {
            LeadPid + 1 => throw new InvalidOperationException("ps failed"),
            LeadPid + 2 => new SessionDependents.Verdict(true, 0),
            _ => SessionDependents.Nothing,
        };

        var r = await desk.Ender().EndAsync("lead");

        Assert.True(r.Ended);
        Assert.Equal(1, r.TeammatesStopped);
        Assert.Equal([LeadPid, LeadPid + 3], desk.Killed);
        Assert.Equal(["teammate not stopped: InvalidOperationException", "teammate not stopped: hosting_daemon"], desk.Log);
    }

    [Fact]
    public async Task A_pid_that_goes_within_the_cap_is_ended_after_polling()
    {
        var desk = new Desk().With("s", LeadPid);
        desk.Alive.Add(LeadPid);
        var polls = 0;
        desk.DelayHook = _ => { if (++polls == 3) desk.Alive.Clear(); return Task.CompletedTask; };

        var r = await desk.Ender().EndAsync("s");

        Assert.True(r.Ended);
        Assert.Equal(3, desk.Polls);
    }

    [Fact]
    public async Task A_pid_still_alive_at_the_cap_is_end_failed()
    {
        var desk = new Desk().With("s", LeadPid);
        desk.Alive.Add(LeadPid);

        var r = await desk.Ender().EndAsync("s");

        Assert.Equal(new SessionEnder.EndOutcome(PeerEndCodes.EndFailed, SessionEnder.StillRunningWhy, 0), r);
        Assert.Equal((int)(SessionEnder.PollCap / SessionEnder.PollStep), desk.Polls);
    }

    [Fact]
    public async Task A_second_request_while_the_first_is_out_joins_it_and_kills_once()
    {
        var desk = new Desk().With("s", LeadPid);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desk.Alive.Add(LeadPid);
        desk.DelayHook = async _ => { await release.Task; desk.Alive.Clear(); };
        var ender = desk.Ender();

        var first = ender.EndAsync("s");
        var second = ender.EndAsync("s");
        Assert.False(second.IsCompleted);
        release.SetResult();

        Assert.Equal(await first, await second);
        Assert.Single(desk.Killed);

        // Released once it finished: the next gesture runs again.
        await ender.EndAsync("s");
        Assert.Equal(2, desk.Killed.Count);
    }

    [Fact]
    public async Task A_second_request_joining_one_that_throws_sees_the_same_failure()
    {
        var desk = new Desk().With("s", LeadPid);
        var gate = new ManualResetEventSlim(false);
        desk.Dependents = _ => { gate.Wait(TimeSpan.FromSeconds(10)); throw new InvalidOperationException("no WMI"); };
        var ender = desk.Ender();

        var first = ender.EndAsync("s");
        var second = ender.EndAsync("s");
        gate.Set();

        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);
    }
}
