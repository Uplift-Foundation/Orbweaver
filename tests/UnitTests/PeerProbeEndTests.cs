using Xunit;

namespace Orbweaver.UnitTests;

// CB-437: `peer-probe ... end`, and the far desk's `end` stamp on its roster.
public class PeerProbeEndTests
{
    private static readonly Func<string, string?> Allowed = k => k == PeerProbeEnd.AllowEndEnv ? "1" : null;

    private static MirrorProtocol.MirrorRosterEntry Entry(string name, string? route, int? end) =>
        new(name, "claude", true, true, Route: route, End: end);

    // ---- Parse ------------------------------------------------------------------------

    [Fact]
    public void A_target_with_the_switch_set_parses_and_force_is_read()
    {
        Assert.Equal(new PeerProbeEnd.Request("work", false), PeerProbeEnd.Parse(["work"], Allowed).Request);
        Assert.Equal(new PeerProbeEnd.Request("sid:x", true), PeerProbeEnd.Parse(["--force", "sid:x"], Allowed).Request);
    }

    [Theory]
    [InlineData(new string[0], "end needs a session name or a sid: route")]
    [InlineData(new[] { "  " }, "end needs a session name or a sid: route")]
    [InlineData(new[] { "a", "b" }, "end takes one session")]
    [InlineData(new[] { "--keep" }, "unknown option --keep")]
    public void Usage_errors_say_why(string[] args, string error)
    {
        var (request, why) = PeerProbeEnd.Parse(args, Allowed);
        Assert.Null(request);
        Assert.Equal(error, why);
    }

    [Fact]
    public void Without_the_switch_nothing_is_allowed()
    {
        var (request, why) = PeerProbeEnd.Parse(["work"], _ => null);
        Assert.Null(request);
        Assert.Contains(PeerProbeEnd.AllowEndEnv + "=1", why);
    }

    // ---- RunAsync ---------------------------------------------------------------------

    private sealed class Run
    {
        public readonly List<string> Said = [];
        public readonly List<string> Warned = [];
        public readonly List<string> Asked = [];
        public List<MirrorProtocol.MirrorRosterEntry> Roster = [];
        public PeerEndResult Answer = new(true, PeerEndCodes.Ended, null, 1);

        public Task<int> Go(string target, bool force = false) => PeerProbeEnd.RunAsync(
            new PeerProbeEnd.Seams(
                () => Task.FromResult<IReadOnlyList<MirrorProtocol.MirrorRosterEntry>>(Roster),
                route => { Asked.Add(route); return Task.FromResult(Answer); }),
            new PeerProbeEnd.Request(target, force), Said.Add, Warned.Add);
    }

    [Fact]
    public async Task A_named_endable_session_is_ended_by_its_route_and_the_answer_printed()
    {
        var run = new Run { Roster = [Entry("work", "sid:w", 1)] };

        Assert.Equal(0, await run.Go("work"));
        Assert.Equal(["sid:w"], run.Asked);
        Assert.Equal("target: work  cli=claude  route=sid:w  end=1", run.Said[0]);
        Assert.StartsWith("result: ok=True  code=ended  stopped=1  in ", run.Said[1]);
    }

    [Fact]
    public async Task A_route_matches_before_a_name_and_a_refusal_prints_its_sentence_and_exits_one()
    {
        var run = new Run
        {
            Roster = [Entry("sid:w", "sid:other", 1), Entry("x", "sid:w", 1)],
            Answer = PeerEndResult.Fail(PeerEndCodes.HostingDaemon, "busy"),
        };

        Assert.Equal(1, await run.Go("sid:w"));
        Assert.Equal(["sid:w"], run.Asked);
        Assert.StartsWith("result: ok=False  code=hosting_daemon  why=\"busy\"  in ", run.Said[1]);
    }

    [Fact]
    public async Task An_entry_without_end_is_not_sent_unless_forced_and_forced_reads_the_older_desks_silence()
    {
        var run = new Run { Roster = [Entry("old", "sid:o", null)], Answer = PeerEndResult.Fail(PeerEndCodes.NoAnswer) };

        Assert.Equal(4, await run.Go("old"));
        Assert.Empty(run.Asked);
        Assert.Contains("not offered", run.Warned.Single());
        Assert.Equal("target: old  cli=claude  route=sid:o  end=absent", run.Said.Single());

        Assert.Equal(1, await run.Go("old", force: true));
        Assert.Equal(["sid:o"], run.Asked);
        Assert.StartsWith("result: ok=False  code=no_answer  in ", run.Said[^1]);
    }

    [Fact]
    public async Task A_route_not_in_the_roster_is_sent_only_when_forced()
    {
        var run = new Run();

        Assert.Equal(4, await run.Go("sid:ghost"));
        Assert.Equal("target: sid:ghost  (not in the roster)", run.Said.Single());
        Assert.Empty(run.Asked);

        Assert.Equal(0, await run.Go("sid:ghost", force: true));
        Assert.Equal(["sid:ghost"], run.Asked);
    }

    [Fact]
    public async Task A_name_not_in_the_roster_or_an_entry_without_a_route_is_never_sent()
    {
        var run = new Run { Roster = [Entry("routeless", null, 1)] };

        Assert.Equal(4, await run.Go("nobody"));
        Assert.Equal(4, await run.Go("routeless", force: true));
        Assert.Contains("route=(none)", run.Said.Single());
        Assert.Empty(run.Asked);
        Assert.Equal(2, run.Warned.Count);
    }

    // ---- the far desk's roster stamp --------------------------------------------------

    // CB-556: `warn` is stamped by route, only for a Claude Code session in a pane
    // that could not find tmux; every other entry is returned as it was.
    [Fact]
    public void WithWarnField_stamps_only_the_unreachable_sessions()
    {
        var sessions = new List<(string, SessionStatus)>
        {
            ("lost", new SessionStatus { Source = SessionSource.ClaudeCode, TmuxPane = "%3", TmuxMissing = true }),
            ("found", new SessionStatus { Source = SessionSource.ClaudeCode, TmuxPane = "%4" }),
            ("codex", new SessionStatus { Source = SessionSource.Codex, TmuxPane = "%5", TmuxMissing = true }),
        };
        var entries = new List<MirrorProtocol.MirrorRosterEntry>
        {
            Entry("a", RemoteMirrorServer.RouteFor("lost"), null),
            Entry("b", RemoteMirrorServer.RouteFor("found"), null),
            Entry("c", RemoteMirrorServer.RouteFor("codex"), null),
            Entry("d", RemoteMirrorServer.RouteFor("not-here"), null),
            Entry("e", null, null),
        };

        var stamped = RemoteMirrorServer.WithWarnField(entries, sessions);

        Assert.Equal(new string?[] { "tmux_unreachable", null, null, null, null }, stamped.Select(e => e.Warn).ToArray());
    }

    [Fact]
    public void WithEndField_stamps_only_the_entries_this_desk_could_end_itself()
    {
        var sessions = new List<(string, SessionStatus)>
        {
            ("live", new SessionStatus { Source = SessionSource.ClaudeCode, SessionPid = 42 }),
            ("pidless", new SessionStatus { Source = SessionSource.ClaudeCode, SessionPid = 0 }),
            ("gateway", new SessionStatus { Source = SessionSource.OpenClaw, SessionPid = 43 }),
            ("codex", new SessionStatus { Source = SessionSource.Codex, SessionPid = 44 }),
            ("grok", new SessionStatus { Source = SessionSource.Grok, SessionPid = 45 }),
        };
        var entries = new List<MirrorProtocol.MirrorRosterEntry>
        {
            Entry("a", RemoteMirrorServer.RouteFor("live"), null),
            Entry("b", RemoteMirrorServer.RouteFor("pidless"), null),
            Entry("c", RemoteMirrorServer.RouteFor("gateway"), null),
            Entry("d", RemoteMirrorServer.RouteFor("not-here"), null),
            Entry("e", null, null),
            Entry("f", RemoteMirrorServer.RouteFor("codex"), null),
            Entry("g", RemoteMirrorServer.RouteFor("grok"), null),
        };

        var stamped = RemoteMirrorServer.WithEndField(entries, sessions);

        Assert.Equal(new int?[] { 1, null, null, null, null, 1, 1 }, stamped.Select(e => e.End).ToArray());
    }
}
