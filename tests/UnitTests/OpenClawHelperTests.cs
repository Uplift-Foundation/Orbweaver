using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-591: which rows are helpers, which are still running, where one hangs and
// what its label calls it, and what Parse does with all of that. Rows are shaped
// like the live sessions.list ones (2026.11.2), ids and text invented. The live
// rows were all finished, so the running shape is assumed until captured.
[Collection("Settings")]
public class OpenClawHelperTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    private readonly ClusterMode _heartbeats = OrbweaverSettings.OpenClawHeartbeatMode;
    private readonly ClusterMode _crons = OrbweaverSettings.OpenClawCronMode;
    private readonly ClusterMode _native = OrbweaverSettings.OpenClawNativeMode;
    private readonly int _within = OrbweaverSettings.OpenClawActiveWithinMinutes;

    public void Dispose()
    {
        OrbweaverSettings.OpenClawHeartbeatMode = _heartbeats;
        OrbweaverSettings.OpenClawCronMode = _crons;
        OrbweaverSettings.OpenClawNativeMode = _native;
        OrbweaverSettings.OpenClawActiveWithinMinutes = _within;
        OpenClawSessions.ForgetRunningForTests();
        OpenClawSessions.SetSnapshotForTests(Array.Empty<OpenClawSessions.Session>());
        OpenClawSessions.Parse(Json("""{"sessions":[]}"""), Now);
        OpenClawHelperPersonas.Clear();
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static long Ms(DateTime when) => new DateTimeOffset(when).ToUnixTimeMilliseconds();

    private static long Recent => Ms(Now.AddSeconds(-5));
    private static long Old => Ms(Now.AddDays(-2));

    // --- what is a helper ---

    [Theory]
    [InlineData("agent:a:subagent:u1", null, true)]
    [InlineData("agent:a:dashboard:u1", "subagent", true)]
    [InlineData("agent:a:dashboard:u1", "dashboard", false)]
    [InlineData("agent:a:subagent", null, false)]
    [InlineData("other:a:subagent:u1", null, false)]
    public void AHelperIsNamedByItsClassificationOrItsKey(string key, string? classification, bool expected) =>
        Assert.Equal(expected, OpenClawHelper.Is(key, classification));

    [Theory]
    [InlineData("""{"spawnedBy":"agent:a:main","parentSessionKey":"agent:b:main"}""", "agent:a:main")]
    [InlineData("""{"parentSessionKey":"agent:a:dashboard:d"}""", "agent:a:dashboard:d")]
    [InlineData("""{"controlOwnerSessionKey":"agent:a:discord:channel:1"}""", "agent:a:discord:channel:1")]
    [InlineData("""{"parentSessionKey":"agent:a:cron:c1:run:r1"}""", "agent:a:cron:c1")]
    [InlineData("""{"parentSessionKey":""}""", null)]
    [InlineData("""{"parentSessionKey":7}""", null)]
    [InlineData("""{}""", null)]
    public void TheParentIsTheSessionThatStartedIt(string row, string? expected) =>
        Assert.Equal(expected, OpenClawHelper.ParentOf(Json(row)));

    // --- whether it is running ---

    [Theory]
    [InlineData("""{"hasActiveSubagentRun":true,"status":"done","endedAt":1000}""", true)]
    [InlineData("""{"hasActiveRun":true,"status":"killed"}""", true)]
    [InlineData("""{"status":"done","hasActiveSubagentRun":false,"hasActiveRun":false,"endedAt":1000}""", false)]
    [InlineData("""{"status":"killed","hasActiveRun":false}""", false)]
    [InlineData("""{"status":"interrupted"}""", false)]
    [InlineData("""{"status":"failed"}""", false)]
    [InlineData("""{"endedAt":1000}""", false)]
    [InlineData("""{"subagentRunState":"historical"}""", false)]
    [InlineData("""{"status":"running","hasActiveSubagentRun":false,"hasActiveRun":false}""", false)]
    [InlineData("""{"status":"Running"}""", true)]
    [InlineData("""{"status":"queued","hasActiveRun":false}""", true)]
    [InlineData("""{}""", true)]
    [InlineData("""{"endedAt":"soon","hasActiveRun":"yes"}""", true)]
    public void TheRowSaysWhetherTheRunIsOver(string row, bool running) =>
        Assert.Equal(running, OpenClawHelper.RowSaysRunning(Json(row)));

    [Fact]
    public void ALiveEventNewerThanTheRowsEndMeansItIsRunningAgain()
    {
        var row = Json($$"""{"status":"done","endedAt":{{Ms(Now)}}}""");

        Assert.False(OpenClawHelper.IsRunning(row, null));
        Assert.False(OpenClawHelper.IsRunning(row, Now.AddSeconds(-1)));
        Assert.True(OpenClawHelper.IsRunning(row, Now.AddSeconds(1)));
    }

    [Fact]
    public void WithoutAnEndTimeTheRowsOwnActivityDates()
    {
        Assert.True(OpenClawHelper.IsRunning(
            Json($$"""{"status":"killed","lastActivityAt":{{Ms(Now)}}}"""), Now.AddSeconds(1)));
        Assert.True(OpenClawHelper.IsRunning(
            Json($$"""{"status":"killed","updatedAt":{{Ms(Now)}}}"""), Now.AddSeconds(1)));
        Assert.False(OpenClawHelper.IsRunning(Json("""{"status":"killed"}"""), Now));
        Assert.True(OpenClawHelper.IsRunning(Json("{}"), null));
    }

    // --- the label ---

    [Theory]
    [InlineData("Mags: team check-in", "Mags", "mags")]
    [InlineData("Mary Jane Ó: x", "Mary Jane Ó", "mary-jane")]
    [InlineData("../../etc: x", "../../etc", "etc")]
    [InlineData("  June  : x", "June", "june")]
    public void ALabelBeforeAColonIsASlug(string label, string name, string slug) =>
        Assert.Equal((name, slug), OpenClawHelper.NameFromLabel(label));

    [Theory]
    [InlineData(null)]
    [InlineData("Research attorneys")]
    [InlineData(": x")]
    [InlineData("//: x")]
    [InlineData("this is far too long to be anybody's name at all, so it is not one: x")]
    public void OtherLabelsNameNobody(string? label) => Assert.Null(OpenClawHelper.NameFromLabel(label));

    // --- where it hangs ---

    private static (bool Hidden, string? Lead) Place(
        Dictionary<string, string?> parents, string[]? finished = null, string[]? hidden = null,
        string[]? shownHelpers = null, params (string Key, DateTime Activity)[] drawn) =>
        OpenClawHelper.Place("agent:a:subagent:h", parents,
            (finished ?? []).ToHashSet(), (hidden ?? []).ToHashSet(), (shownHelpers ?? []).ToHashSet(), drawn);

    private static Dictionary<string, string?> Under(string? parent) =>
        new() { ["agent:a:subagent:h"] = parent };

    [Fact]
    public void ItHangsUnderItsParentsOrb() =>
        Assert.Equal((false, "agent:a:main"), Place(Under("agent:a:main"), drawn: ("agent:a:main", Now)));

    [Fact]
    public void AHelpersHelperHangsUnderTheHelper()
    {
        var parents = Under("agent:a:subagent:mid");
        parents["agent:a:subagent:mid"] = "agent:a:main";

        Assert.Equal((false, "agent:a:subagent:mid"),
            Place(parents, shownHelpers: ["agent:a:subagent:mid"], drawn: ("agent:a:main", Now)));
        // ...and past a middle one that has finished.
        Assert.Equal((false, "agent:a:main"),
            Place(parents, finished: ["agent:a:subagent:mid"], drawn: ("agent:a:main", Now)));
    }

    [Fact]
    public void AHiddenAncestorHidesIt()
    {
        var parents = Under("agent:a:subagent:mid");
        parents["agent:a:subagent:mid"] = "agent:a:main";

        Assert.Equal((true, (string?)null), Place(parents, hidden: ["agent:a:main"]));
        Assert.Equal((true, (string?)null), Place(Under("agent:a:main"), hidden: ["agent:a:main"]));
    }

    [Fact]
    public void AParentWithNoRowLeavesItWithThatAgentsMostRecentOrb()
    {
        (string, DateTime)[] drawn =
        [
            ("agent:b:main", Now), ("agent:a:dashboard:old", Now.AddHours(-1)),
            ("agent:a:dashboard:new", Now.AddMinutes(-1)),
        ];

        Assert.Equal((false, "agent:a:dashboard:new"), Place(Under("agent:a:cron:gone"), drawn: drawn));
        // No parent named at all: the helper's own agent.
        Assert.Equal((false, "agent:a:dashboard:new"), Place(Under(null), drawn: drawn));
        Assert.Equal((false, (string?)null), Place(Under("agent:c:main"), drawn: drawn));
    }

    [Fact]
    public void ACycleEndsRatherThanLooping()
    {
        var parents = Under("agent:a:subagent:mid");
        parents["agent:a:subagent:mid"] = "agent:a:subagent:h";

        Assert.Equal((false, "agent:a:subagent:mid"), Place(parents, shownHelpers: ["agent:a:subagent:mid"]));
        Assert.Equal(new HashSet<string> { "agent:a:subagent:mid", "agent:a:subagent:h" },
            OpenClawHelper.Ancestors(["agent:a:subagent:h"], parents));
    }

    // --- Parse ---

    private static string Row(string key, long at, string extra = "") =>
        $$"""{"key":"{{key}}","lastActivityAt":{{at}}{{(extra.Length > 0 ? "," : "")}}{{extra}}}""";

    private static string Running(string key, string parent, string label = "Mags: check-in", long? at = null) =>
        Row(key, at ?? Recent,
            $$""" "classification":"subagent","label":"{{label}}","parentSessionKey":"{{parent}}","spawnedBy":"{{parent}}","hasActiveSubagentRun":true,"hasActiveRun":true,"status":"running" """);

    private static string Done(string key, string parent) =>
        Row(key, Recent,
            $$""" "classification":"subagent","label":"June: notes","parentSessionKey":"{{parent}}","status":"done","hasActiveSubagentRun":false,"endedAt":{{Recent}},"subagentRunState":"historical" """);

    private static IReadOnlyList<OpenClawSessions.Session> Parse(
        int within = OrbweaverSettings.OpenClawActiveWithinAll,
        ClusterMode heartbeats = ClusterMode.WithChats, ClusterMode crons = ClusterMode.WithChats,
        params string[] rows)
    {
        OrbweaverSettings.OpenClawHeartbeatMode = heartbeats;
        OrbweaverSettings.OpenClawCronMode = crons;
        OrbweaverSettings.OpenClawNativeMode = ClusterMode.WithChats;
        OrbweaverSettings.OpenClawActiveWithinMinutes = within;

        var (sessions, _) = OpenClawSessions.Parse(
            Json($$"""{"sessions":[{{string.Join(",", rows)}}]}"""), Now);
        OpenClawSessions.SetSnapshotForTests(sessions);
        return sessions;
    }

    private const string Parent = "agent:a:dashboard:p";
    private const string Helper = "agent:a:subagent:h";

    [Fact]
    public void ARunningHelperIsLinkedAndAFinishedOneIsNotDrawn()
    {
        var sessions = Parse(rows: [Row(Parent, Recent), Running(Helper, Parent), Done("agent:a:subagent:d", Parent)]);

        var helper = sessions.Single(s => s.Key == Helper);
        Assert.True(helper.IsHelper);
        Assert.Equal(Parent, helper.LeadKey);
        Assert.Equal("generating", helper.State);
        Assert.Equal("Mags: check-in", helper.Title);
        Assert.True(helper.KeptRegardlessOfAge);
        Assert.True(sessions.Single(s => s.Key == Parent).HoldsHelper);
        Assert.DoesNotContain(sessions, s => s.Key == "agent:a:subagent:d");
    }

    [Fact]
    public void AQuietParentWithARunningHelperStaysAndOneWithoutDoesNot()
    {
        var sessions = Parse(within: 60, rows:
            [Row(Parent, Old), Running(Helper, Parent, at: Old), Row("agent:a:dashboard:q", Old)]);

        Assert.Equal([Parent, Helper], sessions.Select(s => s.Key).Order());
        Assert.True(sessions.Single(s => s.Key == Parent).KeptRegardlessOfAge);
    }

    [Fact]
    public void ACronRunsHelperHangsUnderTheCronsOrb()
    {
        var sessions = Parse(rows: [Row("agent:a:cron:c1", Recent), Running(Helper, "agent:a:cron:c1:run:r9")]);

        Assert.Equal("agent:a:cron:c1", sessions.Single(s => s.Key == Helper).LeadKey);
    }

    [Theory]
    [InlineData("agent:a:main", true)]
    [InlineData("agent:a:cron:c1", false)]
    public void AParentTheSettingsHideTakesItsHelperWithIt(string parent, bool heartbeat)
    {
        var sessions = Parse(
            heartbeats: heartbeat ? ClusterMode.Hidden : ClusterMode.WithChats,
            crons: heartbeat ? ClusterMode.WithChats : ClusterMode.Hidden,
            rows: [Row(parent, Recent), Running(Helper, parent), Running("agent:a:subagent:g", Helper)]);

        Assert.Empty(sessions);
    }

    [Fact]
    public void AnUnlistedParentFallsBackAndWithNothingItIsStillDrawn()
    {
        Assert.Equal(Parent, Parse(rows: [Row(Parent, Recent), Running(Helper, "agent:a:dashboard:gone")])
            .Single(s => s.Key == Helper).LeadKey);

        var alone = Assert.Single(Parse(rows: [Running(Helper, "agent:a:dashboard:gone")]));
        Assert.Null(alone.LeadKey);
    }

    [Fact]
    public void AnEventNewerThanTheRowsEndKeepsItAndAnOlderOneDoesNot()
    {
        OpenClawSessions.SetRunningForTests("agent:a:subagent:d", DateTime.UtcNow);
        Assert.DoesNotContain(
            Parse(rows: [Row("agent:a:subagent:d", Recent, $$""" "status":"done","endedAt":{{Ms(DateTime.UtcNow.AddHours(1))}} """)]),
            s => s.IsHelper);
        Assert.Contains(Parse(rows: [Done("agent:a:subagent:d", Parent)]), s => s.IsHelper);
    }

    [Fact]
    public void AnArchivedHelperIsNeverAHelper()
    {
        var sessions = Parse(rows: [Row(Parent, Old), Row(Helper, Recent,
            $$""" "archived":true,"hasActiveRun":true,"parentSessionKey":"{{Parent}}" """)], within: 60);

        Assert.Empty(sessions);
    }

    [Fact]
    public void OrdinarySessionsAreAsTheyWere()
    {
        var one = Assert.Single(Parse(rows: [Row("agent:a:discord:direct:1", Recent, "\"label\":\"Hello\"")]));

        Assert.False(one.IsHelper);
        Assert.Null(one.LeadKey);
        Assert.False(one.HoldsHelper);
        Assert.Equal("a — Hello", one.Title);
        Assert.Equal("idle", one.State);
    }

    // --- who it is ---

    [Fact]
    public void AHelperIsItsLabelUntilItsPersonaIsFoundAndNeverItsAgent()
    {
        OpenClawSessions.SetIdentitiesForTests(new Dictionary<string, OpenClawSessions.AgentIdentity>
        {
            ["a"] = new("Grace", "🌸", new byte[] { 1 }, "grace-voice", 1.5),
        });
        try
        {
            Parse(rows: [Row(Parent, Recent), Running(Helper, Parent), Done("agent:a:subagent:d", Parent)]);

            var pending = OpenClawSessions.IdentityForSession("openclaw:" + Helper)!;
            Assert.Equal("Mags: check-in", pending.Name);
            Assert.Null(pending.Emoji);
            Assert.Null(pending.Avatar);
            Assert.Null(pending.Voice);
            Assert.Equal("Mags: check-in", OpenClawSessions.HelperNameOf("openclaw:" + Helper));
            // A finished one keeps its name for a panel still open on it.
            Assert.Equal("June: notes", OpenClawSessions.HelperNameOf("openclaw:agent:a:subagent:d"));

            OpenClawHelperPersonas.SetForTests("a", "mags",
                new("Mags Delgado", "af_sky", 1.2, new byte[] { 2 }));

            var found = OpenClawSessions.IdentityForSession(Helper)!;
            Assert.Equal("Mags Delgado", found.Name);
            Assert.Equal("af_sky", found.Voice);
            Assert.Equal(new byte[] { 2 }, found.Avatar);
            Assert.Equal("Mags Delgado", OpenClawSessions.HelperNameOf(Helper));

            // A helper nobody has listed has no name and borrows nobody's.
            Assert.Null(OpenClawSessions.IdentityForSession("openclaw:agent:a:subagent:unknown"));
            Assert.Null(OpenClawSessions.HelperNameOf("openclaw:agent:a:main"));
            Assert.Null(OpenClawSessions.HelperNameOf("openclaw:room:discord:1"));
            Assert.Equal("Grace", OpenClawSessions.IdentityForSession("openclaw:agent:a:main")!.Name);
        }
        finally
        {
            OpenClawSessions.SetIdentitiesForTests(new Dictionary<string, OpenClawSessions.AgentIdentity>());
        }
    }

    [Fact]
    public void AHelperDoesNotReachThePhone()
    {
        var rows = RelayRoster.Project([("openclaw:" + Helper, new SessionStatus
        {
            Source = SessionSource.OpenClaw, State = "generating", Title = "Mags", Agent = "Mags",
            Lead = "openclaw:" + Parent,
        })]);

        Assert.Empty(rows);
    }
}
