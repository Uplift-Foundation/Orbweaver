using Xunit;

namespace Orbweaver.Tests;

// `peer-probe ... launch` (CB-551). It starts a real process on another
// machine, so the refusal is as important as the run; and the run is checked
// step by step against fakes, because the real one is a QA measurement on two
// machines, not something a suite can do.
public class PeerProbeLaunchTests
{
    private static string? NoEnv(string _) => null;
    private static string? Allowed(string name) => name == PeerProbeLaunch.AllowLaunchEnv ? "1" : null;

    // --- arguments ------------------------------------------------------------------------

    [Fact]
    public void AFolderAloneIsAClaudeLaunchUnderTheDefaultAccountThatEnds()
    {
        var (request, error) = PeerProbeLaunch.Parse(["/tmp/scratch"], Allowed);

        Assert.Null(error);
        Assert.Equal(new PeerProbeLaunch.Request("/tmp/scratch", "claude", null, false), request);
    }

    [Fact]
    public void EveryOptionIsRead()
    {
        var (request, _) = PeerProbeLaunch.Parse(["--cli", "codex", "C:\\work", "--account", "work", "--keep"], Allowed);

        Assert.Equal(new PeerProbeLaunch.Request("C:\\work", "codex", "work", true), request);
    }

    // Refused without the switch, and the reason names it.
    [Fact]
    public void ALaunchNeedsTheEnvironmentSwitch()
    {
        var (request, error) = PeerProbeLaunch.Parse(["/tmp/scratch"], NoEnv);

        Assert.Null(request);
        Assert.Contains("launch is refused", error);
        Assert.Contains(PeerProbeLaunch.AllowLaunchEnv, error);
    }

    [Theory]
    [InlineData(new string[0], "launch needs a folder on the far machine")]
    [InlineData(new[] { "  " }, "launch needs a folder on the far machine")]
    [InlineData(new[] { "/a", "/b" }, "launch takes one folder")]
    [InlineData(new[] { "/a", "--cli" }, "--cli needs claude, codex or grok")]
    [InlineData(new[] { "/a", "--cli", "bash" }, "'bash' is not claude, codex or grok")]
    [InlineData(new[] { "/a", "--account" }, "--account needs an account id")]
    [InlineData(new[] { "/a", "--force" }, "unknown option --force")]
    public void BadArgumentsAreUsageErrors(string[] args, string expected)
    {
        var (request, error) = PeerProbeLaunch.Parse(args, Allowed);

        Assert.Null(request);
        Assert.Equal(expected, error);
    }

    // --- the account -----------------------------------------------------------------------

    private static PeerLaunchInfo Info(bool allowed = true, IReadOnlyList<PeerLaunchAccount>? accounts = null) =>
        new(allowed, "windows", null, true,
            [new PeerLaunchCli("claude", true), new PeerLaunchCli("codex", false)],
            accounts ?? [new PeerLaunchAccount("codex", "cx", "Codex"), new PeerLaunchAccount("claude", "main", "Main")],
            ["C:\\a", "C:\\b"]);

    [Fact]
    public void TheAccountIsTheOneAskedForElseTheFarDesksFirstForThatCliElseDefault()
    {
        Assert.Equal("asked", PeerProbeLaunch.AccountFor(new("/a", "claude", "asked", false), Info()));
        Assert.Equal("main", PeerProbeLaunch.AccountFor(new("/a", "CLAUDE", null, false), Info()));
        Assert.Equal("default", PeerProbeLaunch.AccountFor(new("/a", "grok", null, false), Info()));
        Assert.Equal("default", PeerProbeLaunch.AccountFor(new("/a", "claude", null, false), Info() with { Accounts = null }));
    }

    [Fact]
    public void TheInfoLineCountsAndNamesOnlyInstalledClis()
    {
        Assert.Equal("info allowed=yes os=windows clis=claude accounts=2 recents=2", PeerProbeLaunch.DescribeInfo(Info()));
        Assert.Equal("info allowed=no os=macos clis= accounts=0 recents=0",
            PeerProbeLaunch.DescribeInfo(new PeerLaunchInfo(false, "macos")));
    }

    [Fact]
    public void TheResultLineSaysWhyOnlyWhenThereIsAReason()
    {
        Assert.Equal("launch ok=yes code=launched session=s1 took_ms=1500",
            PeerProbeLaunch.DescribeResult(new PeerLaunchResult(true, "launched", "s1", null), TimeSpan.FromMilliseconds(1500)));
        Assert.Equal("launch ok=no code=bad_signature session=none took_ms=2 why=pin",
            PeerProbeLaunch.DescribeResult(new PeerLaunchResult(false, "bad_signature", null, "pin"), TimeSpan.FromMilliseconds(2)));
    }

    // --- the run ----------------------------------------------------------------------------

    private sealed class World
    {
        public PeerLaunchInfo? Info = PeerProbeLaunchTests.Info();
        public PeerLaunchResult Result = new(true, "launched", "s1", null);
        public int ListedAfter = 2;          // polls before the route appears; -1 never
        public string? EndError;
        public PeerLaunchSpec? Launched;
        public string? Ended;
        public int Polls;
        public DateTime Clock = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        public readonly List<string> Printed = new();
        public readonly List<string> Failed = new();

        public PeerProbeLaunch.Seams Seams() => new(
            Info: () => Task.FromResult(Info),
            Launch: spec => { Launched = spec; Clock += TimeSpan.FromSeconds(3); return Task.FromResult(Result); },
            Listed: route => { Polls++; return Task.FromResult(ListedAfter >= 0 && Polls > ListedAfter && route == PeerProbeLaunch.RouteOf("s1")); },
            End: route => { Ended = route; return Task.FromResult(EndError); },
            Pause: d => { Clock += d; return Task.CompletedTask; })
        {
            ListedWait = TimeSpan.FromSeconds(5),
            ListedEvery = TimeSpan.FromSeconds(1),
            Now = () => Clock,
        };

        public Task<int> Run(PeerProbeLaunch.Request request) =>
            PeerProbeLaunch.RunAsync(Seams(), request, Printed.Add, Failed.Add);
    }

    private static readonly PeerProbeLaunch.Request Scratch = new("/tmp/scratch", "claude", null, false);

    [Fact]
    public async Task AFullRunLaunchesWaitsForTheRosterThenEndsTheSession()
    {
        var world = new World();

        Assert.Equal(0, await world.Run(Scratch));

        Assert.Equal(new PeerLaunchSpec("claude", "/tmp/scratch", "main"), world.Launched);
        Assert.Equal(3, world.Polls);
        Assert.Equal(PeerProbeLaunch.RouteOf("s1"), world.Ended);
        Assert.Empty(world.Failed);
        Assert.Equal(
        [
            "info allowed=yes os=windows clis=claude accounts=2 recents=2",
            "launching cli=claude account=main",
            "launch ok=yes code=launched session=s1 took_ms=3000",
            $"listed=yes route={PeerProbeLaunch.RouteOf("s1")} took_ms=5000",
            "end outcome=sent",
        ], world.Printed);
    }

    [Fact]
    public async Task KeepLeavesTheSessionRunning()
    {
        var world = new World { ListedAfter = 0 };

        Assert.Equal(0, await world.Run(Scratch with { Keep = true }));

        Assert.Null(world.Ended);
        Assert.Contains("kept: the session is still running on the far machine.", world.Printed);
    }

    [Fact]
    public async Task AnEndThatIsRefusedFailsTheRun()
    {
        var world = new World { ListedAfter = 0, EndError = "no_pane" };

        Assert.Equal(1, await world.Run(Scratch));
        Assert.Contains("end outcome=no_pane", world.Printed);
        Assert.Contains("could not end session s1", Assert.Single(world.Failed));
    }

    [Fact]
    public async Task NoInfoMeansNoLaunch()
    {
        var world = new World { Info = null };

        Assert.Equal(1, await world.Run(Scratch));
        Assert.Null(world.Launched);
        Assert.Contains("no answer to launch-info", Assert.Single(world.Failed));
    }

    [Fact]
    public async Task AFarDeskThatDoesNotAllowLaunchesIsNotAsked()
    {
        var world = new World { Info = Info(allowed: false) };

        Assert.Equal(1, await world.Run(Scratch));
        Assert.Null(world.Launched);
        Assert.Contains("does not allow launches", Assert.Single(world.Failed));
    }

    [Fact]
    public async Task ARefusedLaunchIsReportedAndNothingIsEnded()
    {
        var world = new World { Result = new PeerLaunchResult(false, "bad_signature", null, "pin") };

        Assert.Equal(1, await world.Run(Scratch));
        Assert.Null(world.Ended);
        Assert.Equal(0, world.Polls);
        Assert.Equal("the launch did not land.", Assert.Single(world.Failed));
    }

    [Fact]
    public async Task ATrustQuestionSaysHowToAnswerIt()
    {
        var world = new World { Result = new PeerLaunchResult(false, PeerLaunchCodes.TrustNeeded, null, null) };

        Assert.Equal(1, await world.Run(Scratch));
        Assert.Contains("trust that folder", Assert.Single(world.Failed));
    }

    // The route is the far desk's, not the bare session id: comparing against
    // the id is the bug QA's first real run found.
    [Fact]
    public void TheRouteIsTheFarDesksPrefixedRoute()
    {
        Assert.Equal(RemoteMirrorServer.RouteFor("s1"), PeerProbeLaunch.RouteOf("s1"));
        Assert.NotEqual("s1", PeerProbeLaunch.RouteOf("s1"));
    }

    // A session that never appears is reported, and still ended: the launch
    // landed, so something is running over there either way.
    [Fact]
    public async Task ASessionThatNeverAppearsIsReportedAndStillEnded()
    {
        var world = new World { ListedAfter = -1 };

        Assert.Equal(1, await world.Run(Scratch));
        Assert.Equal(PeerProbeLaunch.RouteOf("s1"), world.Ended);
        Assert.Contains($"listed=no route={PeerProbeLaunch.RouteOf("s1")} took_ms=8000", world.Printed);
        Assert.Contains("end outcome=sent", world.Printed);
        Assert.Contains("never appeared in the far roster within 5s", Assert.Single(world.Failed));
    }

    // If that end is refused too, the session id is named so a person can.
    [Fact]
    public async Task AnUnlistedSessionThatCannotBeEndedIsNamed()
    {
        var world = new World { ListedAfter = -1, EndError = "unknown" };

        Assert.Equal(1, await world.Run(Scratch));
        Assert.Equal(2, world.Failed.Count);
        Assert.Contains("could not end session s1 on the far machine (unknown)", world.Failed[0]);
    }

    // --keep only keeps a session the probe saw listed.
    [Fact]
    public async Task KeepDoesNotKeepASessionThatWasNeverListed()
    {
        var world = new World { ListedAfter = -1 };

        Assert.Equal(1, await world.Run(Scratch with { Keep = true }));
        Assert.Equal(PeerProbeLaunch.RouteOf("s1"), world.Ended);
    }
}
