using Xunit;

namespace Orbweaver.UnitTests;

// CB-559: `claude agents --json` is launched per account only when something
// the listing is made of changed, or its last good answer is two minutes old,
// and callers that arrive together share one launch. Every launch is a
// keychain read (Claude Code reads its credentials through /usr/bin/security),
// and Orbweaver was making about 22 of them a minute.
public sealed class ClaudeAgentsListingTests : IDisposable
{
    private static AgentRoster.RunOutcome Ok(string json = "[]") => new(true, true, false, 0, json, null);

    private static readonly AgentRoster.RunOutcome TimedOut = new(true, true, true, 0, null, null);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb559-listing-" + Guid.NewGuid());

    public ClaudeAgentsListingTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Rig
    {
        public int Runs;
        public string Fingerprint = "a";
        public DateTime Now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        public Func<string?, AgentRoster.RunOutcome> Answer = _ => Ok("[1]");
        public readonly List<(string? Dir, string Reason, bool Good)> Log = [];
        public readonly ClaudeAgentsListing Listing;

        public Rig()
        {
            Listing = new ClaudeAgentsListing(
                dir => { Interlocked.Increment(ref Runs); return Answer(dir); },
                _ => Fingerprint,
                () => Now,
                TimeSpan.FromSeconds(120));
            Listing.Ran = (dir, reason, good) => { lock (Log) Log.Add((dir, reason, good)); };
        }
    }

    // --- reuse and refresh ---------------------------------------------------

    [Fact]
    public void An_unchanged_fingerprint_reuses_the_last_good_answer_without_launching()
    {
        var rig = new Rig();

        Assert.Equal("[1]", rig.Listing.Get(null).Stdout);
        for (var i = 0; i < 50; i++)
        {
            rig.Now = rig.Now.AddSeconds(2);                       // 100 s of polls, all inside the cap
            Assert.Equal("[1]", rig.Listing.Get(null).Stdout);
        }

        Assert.Equal(1, rig.Runs);
        Assert.Equal([(null, "first", true)], rig.Log);
    }

    [Fact]
    public void A_changed_fingerprint_launches_at_once_and_is_then_reused()
    {
        var rig = new Rig();
        rig.Listing.Get(null);

        rig.Fingerprint = "b";
        rig.Answer = _ => Ok("[2]");
        Assert.Equal("[2]", rig.Listing.Get(null).Stdout);       // the very next poll, not ten seconds later
        Assert.Equal("[2]", rig.Listing.Get(null).Stdout);

        Assert.Equal(2, rig.Runs);
        Assert.Equal("changed", rig.Log[1].Reason);
    }

    [Fact]
    public void The_hard_cap_launches_even_when_nothing_seems_to_have_changed()
    {
        var rig = new Rig();
        rig.Listing.Get(null);

        rig.Now = rig.Now.AddSeconds(119);
        rig.Listing.Get(null);
        Assert.Equal(1, rig.Runs);                               // just inside

        rig.Now = rig.Now.AddSeconds(1);                         // 120 s since the good run
        rig.Listing.Get(null);

        Assert.Equal(2, rig.Runs);
        Assert.Equal("cap", rig.Log[1].Reason);
    }

    // The control for the reuse cases: the same rig with an unchanged
    // fingerprint is only quiet because nothing changed, not because it never
    // looks.
    [Fact]
    public void Every_poll_reads_the_fingerprint_even_when_it_launches_nothing()
    {
        var reads = 0;
        var listing = new ClaudeAgentsListing(_ => Ok(), _ => { reads++; return "same"; });

        for (var i = 0; i < 5; i++) listing.Get(null);

        Assert.Equal(5, reads);
    }

    [Fact]
    public void A_failed_run_is_returned_as_it_happened_and_is_never_kept()
    {
        var rig = new Rig { Answer = _ => TimedOut };

        Assert.True(rig.Listing.Get(null).TimedOut);
        Assert.True(rig.Listing.Get(null).TimedOut);             // asked again, not served a cached failure
        Assert.Equal(2, rig.Runs);
        Assert.All(rig.Log, e => Assert.False(e.Good));

        rig.Answer = _ => Ok("[3]");
        Assert.Equal("[3]", rig.Listing.Get(null).Stdout);
    }

    [Fact]
    public void A_failure_after_a_good_run_drops_the_good_answer_so_it_is_not_served_stale()
    {
        var rig = new Rig();
        rig.Listing.Get(null);

        rig.Fingerprint = "b";
        rig.Answer = _ => TimedOut;
        Assert.True(rig.Listing.Get(null).TimedOut);

        rig.Answer = _ => Ok("[4]");
        Assert.Equal("[4]", rig.Listing.Get(null).Stdout);       // launched again, unchanged fingerprint or not
        Assert.Equal(3, rig.Runs);
    }

    [Fact]
    public void Invalidate_makes_the_next_call_launch_and_is_harmless_for_an_account_never_asked()
    {
        var rig = new Rig();
        rig.Listing.Get(null);

        rig.Listing.Invalidate(null);
        rig.Listing.Invalidate("/never/asked");
        rig.Listing.Get(null);

        Assert.Equal(2, rig.Runs);
    }

    [Fact]
    public void Each_account_has_its_own_answer_and_the_inherited_one_is_its_own_account()
    {
        var rig = new Rig { Answer = dir => Ok(dir ?? "inherited") };

        Assert.Equal("inherited", rig.Listing.Get(null).Stdout);
        Assert.Equal("/a", rig.Listing.Get("/a").Stdout);
        Assert.Equal("/b", rig.Listing.Get("/b").Stdout);
        Assert.Equal("inherited", rig.Listing.Get(null).Stdout);
        Assert.Equal("/a", rig.Listing.Get("/a").Stdout);

        Assert.Equal(3, rig.Runs);
    }

    // Callers that arrive together share one launch. The run holds on a gate
    // until released, so every caller is either inside the one launch or
    // queued behind it, and the count cannot depend on timing.
    [Fact]
    public async Task Callers_that_arrive_together_share_one_launch()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var runs = 0;
        var listing = new ClaudeAgentsListing(
            _ => { Interlocked.Increment(ref runs); started.Set(); release.Wait(); return Ok("[5]"); },
            _ => "same");

        var callers = Enumerable.Range(0, 8).Select(_ => Task.Run(() => listing.Get("/a").Stdout)).ToArray();

        Assert.True(started.Wait(TimeSpan.FromSeconds(30)), "no caller reached the launch");
        release.Set();

        Assert.All(await Task.WhenAll(callers), s => Assert.Equal("[5]", s));
        Assert.Equal(1, runs);
    }

    [Theory]
    [InlineData(true, true, false, 0, "[]", null, true)]
    [InlineData(false, false, false, 0, null, null, false)]      // no binary
    [InlineData(true, false, false, 0, null, null, false)]       // would not start
    [InlineData(true, true, true, 0, null, null, false)]         // timed out
    [InlineData(true, true, false, 1, "[]", null, false)]        // non-zero exit
    [InlineData(true, true, false, 0, null, null, false)]        // no output
    [InlineData(true, true, false, 0, "[]", "IOException", false)]
    public void Only_a_clean_run_with_output_is_good(
        bool binary, bool started, bool timedOut, int exit, string? stdout, string? threw, bool expected) =>
        Assert.Equal(expected, ClaudeAgentsListing.Good(new AgentRoster.RunOutcome(binary, started, timedOut, exit, stdout, threw)));

    [Fact]
    public void The_inherited_account_is_the_env_value_else_dot_claude_under_home()
    {
        Assert.Equal(Path.Combine("/h", ".claude"), ClaudeAgentsListing.DefaultDir(null, "/h"));
        Assert.Equal(Path.Combine("/h", ".claude"), ClaudeAgentsListing.DefaultDir("  ", "/h"));
        Assert.Equal("/x/acct", ClaudeAgentsListing.DefaultDir(" /x/acct/ ", "/h"));
    }

    // --- the fingerprint --------------------------------------------------------

    private void Job(string id, string json)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "jobs", id));
        File.WriteAllText(Path.Combine(_dir, "jobs", id, "state.json"), json);
    }

    private void Session(int pid, string json)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));
        File.WriteAllText(Path.Combine(_dir, "sessions", pid + ".json"), json);
    }

    private void Roster(string json)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "daemon"));
        File.WriteAllText(Path.Combine(_dir, "daemon", "roster.json"), json);
    }

    private string Print(Func<int, bool>? alive = null) =>
        ClaudeAgentsListing.Fingerprint(_dir, alive ?? (_ => true));

    [Fact]
    public void A_job_changing_state_session_or_name_changes_the_fingerprint()
    {
        Job("aa", """{"state":"working","sessionId":"s1","name":"n"}""");
        var before = Print();

        Job("aa", """{"state":"blocked","sessionId":"s1","name":"n"}""");
        var blocked = Print();
        Job("aa", """{"state":"blocked","sessionId":"s2","name":"n"}""");
        var moved = Print();
        Job("aa", """{"state":"blocked","sessionId":"s2","name":"renamed"}""");
        var renamed = Print();

        Assert.Equal(4, new[] { before, blocked, moved, renamed }.Distinct().Count());
    }

    // The property the whole design rests on: a working job rewrites its
    // state.json every few seconds, and none of that is in the listing.
    [Fact]
    public void A_busy_job_rewriting_fields_the_listing_does_not_carry_does_not_change_it()
    {
        Job("aa", """{"state":"working","sessionId":"s1","name":"n","detail":"step 1","inFlight":{"tasks":3}}""");
        Session(10, """{"sessionId":"s9","name":"me","status":"busy","updatedAt":1}""");
        var before = Print();

        Job("aa", """{"state":"working","sessionId":"s1","name":"n","detail":"step 2","inFlight":{"tasks":5},"updatedAt":99}""");
        Session(10, """{"sessionId":"s9","name":"me","status":"busy","updatedAt":2,"statusUpdatedAt":7}""");
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "jobs", "aa", "state.json"), DateTime.UtcNow.AddHours(1));

        Assert.Equal(before, Print());
    }

    // CB-554's record check and the typing gates read a session's status.
    [Fact]
    public void A_session_going_from_busy_to_idle_or_being_renamed_changes_it()
    {
        Session(10, """{"sessionId":"s9","name":"me","status":"busy"}""");
        var busy = Print();

        Session(10, """{"sessionId":"s9","name":"me","status":"idle"}""");
        var idle = Print();
        Session(10, """{"sessionId":"s9","name":"you","status":"idle"}""");
        var renamed = Print();

        Assert.Equal(3, new[] { busy, idle, renamed }.Distinct().Count());
    }

    [Fact]
    public void A_session_whose_pid_died_a_session_added_and_a_session_removed_each_change_it()
    {
        Session(10, """{"sessionId":"s9","name":"me","status":"idle"}""");
        var alive = Print();
        var dead = Print(pid => pid != 10);

        Session(11, """{"sessionId":"s8","name":"other","status":"idle"}""");
        var added = Print();

        File.Delete(Path.Combine(_dir, "sessions", "11.json"));
        File.Delete(Path.Combine(_dir, "sessions", "10.json"));
        var removed = Print();

        Assert.Equal(4, new[] { alive, dead, added, removed }.Distinct().Count());
    }

    [Fact]
    public void The_daemons_roster_changes_it_when_a_worker_comes_goes_or_dies()
    {
        Roster("""{"supervisorPid":5,"workers":{"aa":{"pid":7,"sessionId":"s1"}}}""");
        var one = Print();

        Roster("""{"supervisorPid":5,"workers":{"aa":{"pid":7,"sessionId":"s1"},"bb":{"pid":8,"sessionId":"s2"}}}""");
        var two = Print();
        var died = Print(pid => pid != 8);
        var supervisorGone = Print(pid => pid != 5);

        Roster("""{"supervisorPid":5,"workers":{}}""");
        var none = Print();

        Assert.Equal(5, new[] { one, two, died, supervisorGone, none }.Distinct().Count());
    }

    [Fact]
    public void A_missing_directory_and_unreadable_files_still_give_a_stable_string_that_moves_when_fixed()
    {
        var missing = ClaudeAgentsListing.Fingerprint(Path.Combine(_dir, "nowhere"), _ => true);
        Assert.Equal(missing, ClaudeAgentsListing.Fingerprint(Path.Combine(_dir, "nowhere"), _ => true));

        Job("aa", "{ not json");
        Session(10, "[1,2]");
        Session(12, """{"sessionId":"x","name":"y","status":"idle"}""");
        File.WriteAllText(Path.Combine(_dir, "sessions", "notapid.json"), "{}");
        Roster("{ broken");
        var broken = Print();
        Assert.Equal(broken, Print());                              // stable while broken

        Job("aa", """{"state":"done","sessionId":"s","name":"n"}""");
        Assert.NotEqual(broken, Print());                           // and moves once it is whole
    }
    [Fact]
    public void A_directory_the_process_may_not_list_reads_as_empty_and_moves_when_it_opens()
    {
        // Windows has no mode bits to take away; the arm is covered on the
        // macOS and Linux legs and the Windows leg returns here.
        if (OperatingSystem.IsWindows()) return;

        Job("aa", """{"state":"running","sessionId":"s","name":"n"}""");
        Session(10, """{"sessionId":"x","name":"y","status":"idle"}""");
        var open = Print();

        var jobs = Path.Combine(_dir, "jobs");
        var sessions = Path.Combine(_dir, "sessions");
        File.SetUnixFileMode(jobs, UnixFileMode.None);
        File.SetUnixFileMode(sessions, UnixFileMode.None);
        try
        {
            var shut = Print();
            Assert.NotEqual(open, shut);
            Assert.Equal(shut, Print());
        }
        finally
        {
            File.SetUnixFileMode(jobs, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(sessions, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(open, Print());
    }
}
