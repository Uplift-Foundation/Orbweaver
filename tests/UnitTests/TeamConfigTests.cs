using Xunit;

namespace Orbweaver.Tests;

// CB-568: a team's config.json, and which session is which member.
public class TeamConfigTests
{
    // The shape of a real one (Claude Code 2.1.348), with made-up values.
    private const string Real = """
        {"name":"session-cba65096","createdAt":1,"leadAgentId":"team-lead@session-cba65096","leadSessionId":"cba65096-be73","leadProcess":{"pid":45571,"pidSpace":"a.local","claimedAt":1},
         "members":[{"agentId":"team-lead@session-cba65096","name":"team-lead","backendType":"in-process"},{"name":"tina","tmuxPaneId":"%4","backendType":"tmux","isActive":false},{"backendType":"tmux"},7]}
        """;

    [Fact]
    public void TheLeadItsProcessAndTheMembersAreRead()
    {
        var c = TeamConfig.Parse(Real)!;
        Assert.Equal(("cba65096-be73", 45571), (c.LeadSessionId, c.LeadPid));
        Assert.Equal([new("team-lead", "in-process"), new("tina", "tmux")], c.Members);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("{\"leadSessionId\":")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"leadSessionId\":\"../x\"}")]
    public void AConfigThatNamesNoUsableLeadIsNone(string? json) => Assert.Null(TeamConfig.Parse(json));

    [Theory]
    [InlineData("")]
    [InlineData(",\"leadProcess\":7")]
    [InlineData(",\"leadProcess\":{}")]
    [InlineData(",\"leadProcess\":{\"pid\":\"9\"}")]
    [InlineData(",\"leadProcess\":{\"pid\":1.5}")]
    [InlineData(",\"leadProcess\":{\"pid\":-1},\"members\":{}")]
    public void ALeadWithNoUsableProcessHasPidZero(string rest)
    {
        var c = TeamConfig.Parse("{\"leadSessionId\":\"lead\"" + rest + "}")!;
        Assert.Equal(0, c.LeadPid);
        Assert.Empty(c.Members);
    }

    private static string Head(string team, string agent) => $"{{\"type\":\"mode\"}}\n{{\"teamName\":\"{team}\",\"agentName\":\"{agent}\",\"type\":\"user\"}}\n";

    [Fact]
    public void AMemberIsFoundByItsTranscriptsOwnWordsAndTheNewestSessionWins()
    {
        var heads = new Dictionary<string, string?> { ["old"] = Head("t1", "tina"), ["new"] = Head("t1", "tina"), ["omar"] = Head("t1", "omar"), ["else"] = Head("t2", "tina"), ["lead"] = null };
        var reads = new List<string>();
        var day = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
        var all = heads.Keys.Select((k, i) => new TeammateSessions.Known("id-" + k, k, k == "old" ? day : day.AddHours(1 + i))).ToList();
        var sessions = new TeammateSessions(() => all, p => { reads.Add(p); return heads[p]; });
        var team = Path.Combine("cfg", "teams", "t1");

        Assert.Equal("id-new", sessions.SessionOf(team, "tina"));
        Assert.Equal("id-omar", sessions.SessionOf(team, "omar"));
        Assert.Null(sessions.SessionOf(team, "nobody"));

        // Who a transcript belongs to is read once; one that has not said is asked again.
        reads.Clear();
        heads["lead"] = Head("t1", "nobody");
        Assert.Equal("id-lead", sessions.SessionOf(team, "nobody"));
        Assert.Equal(["lead"], reads);
    }

    [Fact]
    public void TheMemoryOfWhoIsWhoIsBounded()
    {
        var reads = 0;
        var all = Enumerable.Range(0, 257).Select(i => new TeammateSessions.Known("s" + i, "p" + i, DateTime.UnixEpoch.AddSeconds(-i))).ToList();
        var sessions = new TeammateSessions(() => all, p => { reads++; return Head("t1", p); });
        Assert.Equal("s256", sessions.SessionOf("t1", "p256"));
        Assert.Equal("s0", sessions.SessionOf("t1", "p0"));
        Assert.Equal(258, reads);
    }

    [Fact]
    public void EveryAccountIsListenedInOnceAndAnUnknownOneIsLearntFromItsSessions()
    {
        static string P(params string[] parts) => Path.Combine(parts);
        TeammateSessions.Known S(string path) => new("s", path, default);
        var known = P("home", ".claude");

        var folders = TeammateSessions.TeamsFolders([known, P("home", ".claude-b") + "/"],
            [S(P(known, "projects", "p", "a.jsonl")), S(P("home", ".claude-new", "projects", "p", "b.jsonl")), S(P("elsewhere", "p", "c.jsonl")), S("d.jsonl")]);

        Assert.Equal([P(known, "teams"), P("home", ".claude-b", "teams"), P("home", ".claude-new", "teams")], folders);
    }

    [Fact]
    public void AProcessSaysWhenItStartedAndOneThatIsNotThereSaysNothing()
    {
        var mine = TeammateSessions.StartedAt(Environment.ProcessId)!.Value;
        Assert.InRange(mine, DateTimeOffset.Now.AddHours(-6), DateTimeOffset.Now.AddSeconds(2));
        Assert.Null(TeammateSessions.StartedAt(int.MaxValue));
    }
}
