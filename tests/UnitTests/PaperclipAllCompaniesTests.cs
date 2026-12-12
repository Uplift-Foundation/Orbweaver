using Xunit;
using static Orbweaver.PaperclipSessions;

namespace Orbweaver.Tests;

// CB-459: every company the key can see is polled and drawn at once, each as its own team. StepAllAsync runs the
// one-company StepAsync per company and combines; the router sends each answer to the company it belongs to.
[Collection("Settings")]
public class PaperclipAllCompaniesTests
{
    private static readonly DateTime T0 = PaperclipFx.Now;

    private static PaperclipConfig Cfg(bool enabled = true, DateTime? expires = null) =>
        new(enabled, PaperclipFx.Base, "", "KEY", expires, "fold");

    private const string Triage = "[{\"id\":\"orb\",\"name\":\"Orbweaver Bug Triage\",\"issuePrefix\":\"ORB\"}";
    private const string Fix = "{\"id\":\"qaf\",\"name\":\"Orbweaver Bug Fix\",\"issuePrefix\":\"QAF\"}";
    private const string Both = Triage + "," + Fix + "]";

    private static string P(string co, string tail) => $"/api/companies/{co}/{tail}";

    private static string Agents(params string[] ids) =>
        "[" + string.Join(",", ids.Select(id =>
            $"{{\"id\":\"{id}\",\"name\":\"CEO\",\"role\":\"ceo\",\"title\":\"CEO\",\"status\":\"idle\",\"reportsTo\":null,\"adapterType\":\"x\"}}")) + "]";

    // A company that answers every read; its agents are the ids given.
    private static void AddCompany(FakePaperclip f, string co, params string[] agents)
    {
        f.Gets[P(co, "agents")] = FakePaperclip.Ok(Agents(agents));
        f.Gets[P(co, "live-runs")] = FakePaperclip.Ok("[]");
        f.Gets[P(co, "approvals?status=pending")] = FakePaperclip.Ok("[]");
        f.Gets[P(co, "tools/action-requests")] = FakePaperclip.Ok("{\"actionRequests\":[]}");
        f.Gets[P(co, "issues?status=blocked")] = FakePaperclip.Ok("[]");
        f.Gets[P(co, "heartbeat-runs?limit=20")] = FakePaperclip.Ok("[]");
    }

    private static FakePaperclip TwoCompanies()
    {
        var f = new FakePaperclip();
        f.Gets["/api/companies"] = FakePaperclip.Ok(Both);
        AddCompany(f, "orb", "ceo-orb");
        AddCompany(f, "qaf", "ceo-qaf");
        return f;
    }

    private static Task<MultiResult> Step(FakePaperclip f, MultiState st, DateTime now, PaperclipConfig? cfg = null) =>
        StepAllAsync(f, cfg ?? Cfg(), st, now, default);

    private static int ListReads(FakePaperclip f) => f.Calls.Count(c => c == "GET /api/companies");

    [Fact]
    public async Task Disabled_MakesNoCall_AndSaysSwitchedOff()
    {
        var f = TwoCompanies();
        var r = await Step(f, MultiState.Initial, T0, Cfg(enabled: false));
        Assert.Empty(f.Calls);
        Assert.Equal((PaperclipLink.Off, "Paperclip is switched off."), (r.Next.Link, r.Next.Status));
    }

    [Fact]
    public async Task TwoCompanies_BothArePolled_AndEveryAgentComesBackStampedWithItsCompany()
    {
        var f = TwoCompanies();
        var r = await Step(f, MultiState.Initial, T0);

        Assert.Equal(1, ListReads(f));   // the prefixes come off this one read; no company reads it again
        Assert.Contains("GET " + P("orb", "agents"), f.Calls);
        Assert.Contains("GET " + P("qaf", "agents"), f.Calls);
        Assert.Equal(new[] { ("ceo-orb", "orb", "Orbweaver Bug Triage"), ("ceo-qaf", "qaf", "Orbweaver Bug Fix") },
            r.Next.Published!.Select(a => (a.Id, a.CompanyId!, a.CompanyName!)).ToArray());
        Assert.StartsWith("http://127.0.0.1:3100/QAF/agents/", r.Next.Published![1].Url);
        Assert.Equal(PaperclipLink.Connected, r.Next.Link);
        Assert.Equal("Connected to 127.0.0.1:3100. 2 companies, 2 agents.", r.Next.Status);
        Assert.Equal(FastEvery, r.Wait);
        Assert.Equal(new[] { "orb", "qaf" }, r.Next.PerCompany!.Keys.OrderBy(k => k).ToArray());
    }

    [Fact]
    public async Task ANeedIsStampedWithItsCompany_SoTheAnswerCanFindIt()
    {
        var f = TwoCompanies();
        f.Gets[P("qaf", "approvals?status=pending")] = FakePaperclip.Ok(
            "[{\"id\":\"p1\",\"type\":\"hire_agent\",\"status\":\"pending\",\"payload\":{\"title\":\"Hire QA\",\"agentId\":\"ceo-qaf\"}}]");
        var r = await Step(f, MultiState.Initial, T0);
        var need = Assert.Single(r.Next.Published!.Single(a => a.Id == "ceo-qaf").Needs);
        Assert.Equal(("p1", "qaf", "Orbweaver Bug Fix"), (need.Id, need.CompanyId!, need.CompanyName!));
        Assert.Empty(r.Next.Published!.Single(a => a.Id == "ceo-orb").Needs);
    }

    [Fact]
    public async Task OneCompany_KeepsTodaysWordingExactly()
    {
        var f = new FakePaperclip();
        f.Gets["/api/companies"] = FakePaperclip.Ok(Triage + "]");
        AddCompany(f, "orb", "a", "b");
        f.Gets[P("orb", "approvals?status=pending")] = FakePaperclip.Status(PaperclipHttpKind.ServerError, 500);
        var r = await Step(f, MultiState.Initial, T0);
        Assert.Equal("Connected to 127.0.0.1:3100. 2 agents. Couldn't read approvals.", r.Next.Status);
    }

    [Fact]
    public async Task SeveralCompanies_NameWhatCouldNotBeRead_Once()
    {
        var f = TwoCompanies();
        f.Gets[P("orb", "approvals?status=pending")] = FakePaperclip.Status(PaperclipHttpKind.ServerError, 500);
        f.Gets[P("qaf", "approvals?status=pending")] = FakePaperclip.Status(PaperclipHttpKind.ServerError, 500);
        f.Gets[P("qaf", "issues?status=blocked")] = FakePaperclip.Status(PaperclipHttpKind.ServerError, 500);
        var r = await Step(f, MultiState.Initial, T0);
        Assert.Equal("Connected to 127.0.0.1:3100. 2 companies, 2 agents. Couldn't read approvals, blocked tasks.", r.Next.Status);
    }

    [Fact]
    public async Task NoCompanies_IsConnected_WithAnEmptyPicture_NotTheRememberedOne()
    {
        var f = new FakePaperclip();
        f.Gets["/api/companies"] = FakePaperclip.Ok("[]");
        var r = await Step(f, MultiState.Initial, T0);
        Assert.Equal((PaperclipLink.Connected, "Connected to 127.0.0.1:3100. No companies."), (r.Next.Link, r.Next.Status));
        Assert.NotNull(r.Next.Published);
        Assert.Empty(r.Next.Published!);
        Assert.Equal(SlowEvery, r.Wait);
    }

    [Fact]
    public async Task TheListIsReadAgainEvery30s_ACompanyThatLeavesIsForgotten_AndANewOneIsPolled()
    {
        var f = TwoCompanies();
        var s = (await Step(f, MultiState.Initial, T0)).Next;

        f.Calls.Clear();
        s = (await Step(f, s, T0.AddSeconds(2))).Next;
        Assert.Equal(0, ListReads(f));

        // Thirty seconds on, "qaf" is gone and "new" has appeared.
        f.Gets["/api/companies"] = FakePaperclip.Ok(Triage + ",{\"id\":\"new\",\"name\":\"New Co\",\"issuePrefix\":\"NEW\"}]");
        AddCompany(f, "new", "ceo-new");
        f.Calls.Clear();
        s = (await Step(f, s, T0.AddSeconds(30))).Next;
        Assert.Equal(1, ListReads(f));
        Assert.DoesNotContain("GET " + P("qaf", "agents"), f.Calls);
        Assert.Equal(new[] { "new", "orb" }, s.PerCompany!.Keys.OrderBy(k => k).ToArray());
        Assert.Equal(new[] { "ceo-orb", "ceo-new" }, s.Published!.Select(a => a.Id).ToArray());
    }

    [Fact]
    public async Task ARefusedKeyOnTheList_ParksEverything_AndKeepsWhatWasDrawn()
    {
        var f = TwoCompanies();
        var s = (await Step(f, MultiState.Initial, T0)).Next;
        f.Gets["/api/companies"] = FakePaperclip.Status(PaperclipHttpKind.Unauthorized, 401);
        var r = await Step(f, s, T0.AddSeconds(30));
        Assert.Equal((PaperclipLink.NeedsReconnect, "Reconnect to Paperclip"), (r.Next.Link, r.Next.Status));
        Assert.Equal(2, r.Next.Published!.Count);
        Assert.Equal(SlowEvery, r.Wait);
    }

    [Fact]
    public async Task ARefusedKeyAtTheFirstRead_SaysReconnect_WithNothingLive()
    {
        var f = new FakePaperclip();
        f.Gets["/api/companies"] = FakePaperclip.Status(PaperclipHttpKind.Unauthorized, 401);
        var r = await Step(f, MultiState.Initial, T0);
        Assert.Equal((PaperclipLink.NeedsReconnect, "Reconnect to Paperclip"), (r.Next.Link, r.Next.Status));
        Assert.Null(r.Next.Published);
        Assert.Single(f.Calls);
    }

    [Fact]
    public async Task AnUnreachableHostBeforeAnyList_BacksOff_WaitsItOut_AndTriesAgain()
    {
        var f = new FakePaperclip();
        f.Gets["/api/companies"] = FakePaperclip.Status(PaperclipHttpKind.Unreachable, 0, "refused");
        var r = await Step(f, MultiState.Initial, T0);
        Assert.Equal((PaperclipLink.Connecting, "Can't reach 127.0.0.1:3100."), (r.Next.Link, r.Next.Status));
        Assert.Equal(PaperclipSessions.Backoff[0], r.Wait);

        // Inside the backoff: no call, and the rest of the wait.
        f.Calls.Clear();
        var inside = await Step(f, r.Next, T0.AddSeconds(1));
        Assert.Empty(f.Calls);
        Assert.Equal(TimeSpan.FromSeconds(1), inside.Wait);
        Assert.Same(r.Next, inside.Next);

        // Past it, the host is back: the list is read and the companies polled.
        f.Gets["/api/companies"] = FakePaperclip.Ok(Both);
        AddCompany(f, "orb", "ceo-orb");
        AddCompany(f, "qaf", "ceo-qaf");
        var back = await Step(f, r.Next, T0.AddSeconds(3));
        Assert.Equal(PaperclipLink.Connected, back.Next.Link);
        Assert.Equal(PaperclipLink.Connected, back.Next.List!.Link);
        Assert.Equal(2, back.Next.Published!.Count);
    }

    [Fact]
    public async Task AListReadThatFailsOnceTheListIsKnown_KeepsTheListAndPollsOn()
    {
        var f = TwoCompanies();
        var s = (await Step(f, MultiState.Initial, T0)).Next;
        f.Gets["/api/companies"] = FakePaperclip.Status(PaperclipHttpKind.ServerError, 500);
        f.Calls.Clear();
        var r = await Step(f, s, T0.AddSeconds(30));
        Assert.Equal(PaperclipLink.Connected, r.Next.Link);
        Assert.Equal(2, r.Next.Companies!.Count);
        Assert.Equal(T0.AddSeconds(30), r.Next.LastCompanies);   // asked again at the next cadence, not every tick
        Assert.Contains("GET " + P("qaf", "agents"), f.Calls);
    }

    [Fact]
    public async Task TheLinkIsTheWorstOfTheCompanies_WithThatCompanysOwnWords()
    {
        var f = TwoCompanies();
        f.Gets[P("qaf", "agents")] = FakePaperclip.Status(PaperclipHttpKind.Unauthorized, 401);
        var r = await Step(f, MultiState.Initial, T0);
        Assert.Equal((PaperclipLink.NeedsReconnect, "Reconnect to Paperclip"), (r.Next.Link, r.Next.Status));
        Assert.Equal(new[] { "ceo-orb" }, r.Next.Published!.Select(a => a.Id).ToArray());
    }

    [Fact]
    public async Task ACompanyBackingOff_KeepsItsAgents_IsNotCalled_AndTheShortestWaitWins()
    {
        var f = TwoCompanies();
        var s = (await Step(f, MultiState.Initial, T0)).Next;
        f.Gets[P("qaf", "agents")] = FakePaperclip.Status(PaperclipHttpKind.Unreachable, 0, "refused");
        s = (await Step(f, s, T0.AddSeconds(2))).Next;
        Assert.NotNull(s.PerCompany!["qaf"].NextAttempt);

        f.Calls.Clear();
        var r = await Step(f, s, T0.AddSeconds(3));
        Assert.DoesNotContain("GET " + P("qaf", "agents"), f.Calls);
        Assert.Equal(new[] { "ceo-orb", "ceo-qaf" }, r.Next.Published!.Select(a => a.Id).ToArray());
        Assert.Equal(TimeSpan.FromSeconds(1), r.Wait);   // qaf's backoff ends sooner than orb's next fast tick
    }

    [Fact]
    public async Task ANudge_BringsEveryCompanyDue_AndEndsTheListsBackoff()
    {
        var f = TwoCompanies();
        var s = (await Step(f, MultiState.Initial, T0)).Next;
        var nudged = Nudged(s with { List = s.List! with { NextAttempt = T0.AddSeconds(9) } });
        Assert.All(nudged.PerCompany!.Values, p => Assert.Equal((null, null, null), (p.LastFast, p.LastSlow, p.NextAttempt)));
        Assert.Null(nudged.List!.NextAttempt);
        Assert.Null(Nudged(MultiState.Initial).List);
        Assert.Null(Nudged(MultiState.Initial).PerCompany);
    }

    [Fact]
    public void Severity_OrdersTheLinks()
    {
        Assert.True(Severity(PaperclipLink.NeedsReconnect) > Severity(PaperclipLink.Unreachable));
        Assert.True(Severity(PaperclipLink.Unreachable) > Severity(PaperclipLink.Connecting));
        Assert.True(Severity(PaperclipLink.Connecting) > Severity(PaperclipLink.Connected));
        Assert.True(Severity(PaperclipLink.Connected) > Severity(PaperclipLink.Off));
    }

    [Fact]
    public void ConnectedText_NamesTheCount_OnlyForSeveral_AndAnExpiringKeyStillWins()
    {
        Assert.Equal("Connected to 127.0.0.1:3100. 1 agent.", ConnectedText(Cfg(), 1, T0));
        Assert.Equal("Connected to 127.0.0.1:3100. 3 companies, 9 agents.", ConnectedText(Cfg(), 9, T0, 3));
        Assert.Equal("Connected. The key expires in 2 days.", ConnectedText(Cfg(expires: T0.AddDays(2)), 9, T0, 3));
    }

    [Fact]
    public void ChatViewOf_IsEmptyWithNoCompanies()
    {
        var v = ChatViewOf(MultiState.Initial);
        Assert.Empty(v.Live); Assert.Empty(v.Runs); Assert.Empty(v.Blocked);
    }

    // ---- the router ----

    private static PaperclipAgent Agent(string id, string? company, params PaperclipNeed[] needs) =>
        new(id, id, "r", "t", "idle", null, "x", needs.Length > 0 ? "waiting" : "idle", PaperclipMark.None, null, needs,
            null, null, null, null, null, T0, "u", false, CompanyId: company);

    private static readonly PaperclipNeed Action = new("action", "act-1", "Run a tool", "u");

    private static (PaperclipCompanyRouter Router, FakePaperclip Api, List<string> Made) Router(params PaperclipAgent[] snapshot)
    {
        var f = new FakePaperclip();
        var made = new List<string>();
        var router = new PaperclipCompanyRouter(c => { made.Add(c); return new PaperclipActions(f, c, pollNow: () => { }); }, () => snapshot);
        return (router, f, made);
    }

    [Fact]
    public async Task ADecisionGoesToTheNeedsOwnCompany_TheBodyCarriesThatCompany()
    {
        var (router, f, made) = Router(Agent("a", "orb"), Agent("b", "qaf"));
        f.Posts["/api/tool-gateway/action-requests/act-1/approve"] = FakePaperclip.Ok("{\"status\":\"approved\"}");
        var outcome = await router.DecideAsync(Action with { CompanyId = "qaf" }, true, default);
        Assert.True(outcome.IsDone);
        Assert.Equal("{\"companyId\":\"qaf\"}", f.LastPostBody);
        Assert.Equal(new[] { "qaf" }, made);
    }

    [Fact]
    public async Task AnUnstampedNeed_IsFoundInTheSnapshot()
    {
        var (router, f, _) = Router(Agent("a", "orb"), Agent("b", "qaf", Action with { CompanyId = "qaf" }));
        f.Posts["/api/tool-gateway/action-requests/act-1/decline"] = FakePaperclip.Ok("{}");
        Assert.True((await router.DecideAsync(Action, false, default)).IsDone);
        Assert.Equal("{\"companyId\":\"qaf\"}", f.LastPostBody);
    }

    [Fact]
    public async Task ANeedWhoseCompanyCannotBeFound_IsRefused_AndNothingIsSent()
    {
        // In the snapshot but never stamped, and a different kind with the same id: neither says a company.
        var (router, f, _) = Router(Agent("a", null, Action), Agent("b", "qaf", new PaperclipNeed("approval", "act-1", "x", "u", CompanyId: "qaf")));
        var outcome = await router.DecideAsync(Action, true, default);
        Assert.Equal((PaperclipActionResult.Refused, PaperclipActions.AgentGoneWhy), (outcome.Result, outcome.Why));
        Assert.False(await router.DecidedTheWayAsync(Action, true, default));
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task DecidedTheWay_AsksTheNeedsOwnCompany()
    {
        var (router, f, _) = Router();
        f.Gets["/api/companies/qaf/tools/action-requests"] = FakePaperclip.Ok("{\"actionRequests\":[]}");
        Assert.False(await router.DecidedTheWayAsync(Action with { CompanyId = "qaf" }, true, default));   // gone, way unknown
        Assert.Equal(new[] { "GET /api/companies/qaf/tools/action-requests" }, f.Calls.ToArray());
    }

    [Fact]
    public async Task AgentVerbsAndComments_GoThroughWhateverTheCompany()
    {
        var (router, f, made) = Router(Agent("a", "orb"));
        foreach (var verb in new[] { "wakeup", "pause", "resume" })
        {
            f.Posts[$"/api/agents/a/{verb}"] = FakePaperclip.Ok("{}");
            f.Posts[$"/api/agents/gone/{verb}"] = FakePaperclip.Ok("{}");
        }
        f.Posts["/api/issues/i1/comments"] = FakePaperclip.Ok("{\"id\":\"c1\"}");
        Assert.True((await router.WakeAsync("a", default)).IsDone);
        Assert.True((await router.PauseAsync("a", default)).IsDone);
        Assert.True((await router.ResumeAsync("gone", default)).IsDone);
        Assert.Equal("c1", (await router.CommentAsync("i1", "hello", default)).CommentId);
        Assert.Equal(new[] { "orb", "" }, made);   // the agent's company, then one company-less instance, each made once
    }

    [Fact]
    public async Task ANewTaskIsOpenedInTheAgentsCompany_AndRefusedForAnAgentWithNone()
    {
        var (router, f, _) = Router(Agent("a", "qaf"));
        f.Posts["/api/companies/qaf/issues"] = FakePaperclip.Ok("{\"id\":\"new-issue\"}");
        Assert.Equal("new-issue", (await router.OpenTaskAsync("a", "fix it", default)).IssueId);

        f.Calls.Clear();
        var gone = await router.OpenTaskAsync("gone", "fix it", default);
        Assert.Equal((PaperclipActionResult.Refused, PaperclipActions.AgentGoneWhy), (gone.Outcome.Result, gone.Outcome.Why));
        Assert.Empty(f.Calls);
    }

    [Fact]
    public void TheRouterKeepsOneInstancePerCompany()
    {
        var (router, _, made) = Router();
        Assert.Same(router.For("orb"), router.For("orb"));
        Assert.NotSame(router.For("orb"), router.For("qaf"));
        Assert.Equal(new[] { "orb", "qaf" }, made);
    }

    [Fact]
    public void LiveActions_IsOneRouter_PerKeyAndAddress_AndNullWhileOff()
    {
        var before = ConfigSource;
        try
        {
            ConfigSource = () => PaperclipConfig.Off;
            Assert.Null(LiveActions());
            ConfigSource = () => new PaperclipConfig(true, "http://127.0.0.1:1", "", "k1", null, "fold");
            var first = LiveActions();
            Assert.IsType<PaperclipCompanyRouter>(first);
            Assert.Same(first, LiveActions());
            ConfigSource = () => new PaperclipConfig(true, "http://127.0.0.1:1", "", "k2", null, "fold");
            Assert.NotSame(first, LiveActions());
        }
        finally { ConfigSource = before; }
    }

    // ---- the hover ----

    private static PaperclipAgent Named(string id, string? company, string? companyName) =>
        Agent(id, company) with { Name = "CEO", Task = "Triage", Sleeping = false, CompanyName = companyName };

    [Fact]
    public void WithTwoCompaniesDrawn_EachHoverEndsWithItsCompanysName()
    {
        var rows = new PaperclipScan().Entries(
            [Named("a", "orb", "Orbweaver Bug Triage"), Named("b", "qaf", "Orbweaver Bug Fix")],
            PaperclipLink.Connected, "Connected", "show", T0);
        Assert.Equal(new[] { "Triage", "Orbweaver Bug Triage" }, rows[0].Status.HoverLines.ToArray());
        Assert.Equal(new[] { "Triage", "Orbweaver Bug Fix" }, rows[1].Status.HoverLines.ToArray());

        // Parked, the one line says why, and still whose.
        var parked = new PaperclipScan().Entries(
            [Named("a", "orb", "Orbweaver Bug Triage"), Named("b", "qaf", "Orbweaver Bug Fix")],
            PaperclipLink.NeedsReconnect, "Reconnect to Paperclip", "show", T0);
        Assert.Equal(new[] { "Reconnect to Paperclip", "Orbweaver Bug Fix" }, parked[1].Status.HoverLines.ToArray());
    }

    [Fact]
    public void WithOneCompany_OrAgentsNeverStamped_TheHoverIsAsBefore()
    {
        var one = new PaperclipScan().Entries(
            [Named("a", "orb", "Orbweaver Bug Triage"), Named("b", "orb", "Orbweaver Bug Triage")],
            PaperclipLink.Connected, "Connected", "show", T0);
        Assert.All(one, r => Assert.Equal(new[] { "Triage" }, r.Status.HoverLines.ToArray()));

        var unstamped = new PaperclipScan().Entries([Named("a", null, null), Named("b", null, null)],
            PaperclipLink.Connected, "Connected", "show", T0);
        Assert.All(unstamped, r => Assert.Equal(new[] { "Triage" }, r.Status.HoverLines.ToArray()));

        // Two companies but a row with no name to add: nothing is appended to that row.
        Assert.Equal(new[] { "x" }, PaperclipScan.WithCompany(["x"], null).ToArray());
        Assert.Equal(new[] { "x" }, PaperclipScan.WithCompany(["x"], "").ToArray());
    }

    // ---- QA batch 1: a company whose read fails is not remembered as empty ----

    private sealed class MemStore : IRosterStore
    {
        internal RosterFile? File;
        internal bool ThrowOnLoad;
        internal int Loads;
        public RosterFile? Load() { Loads++; if (ThrowOnLoad) throw new IOException(); return File; }
        public bool Save(RosterFile r) { File = r; return true; }
        public void Delete() => File = null;
    }

    private static int Remembered(MemStore store, string company) =>
        PaperclipRoster.CompaniesOf(store.File!).Single(c => c.CompanyId == company).Agents.Count;

    [Fact]
    public async Task ACompanyWhoseFirstReadFails_KeepsItsRememberedAgents_WhileTheOtherIsSavedLive()
    {
        var f = TwoCompanies();
        var store = new MemStore();
        var r = await Step(f, MultiState.Initial, T0);
        PublishStep(r.Next, Cfg(), [], store, T0);
        Assert.Equal((1, 1), (Remembered(store, "orb"), Remembered(store, "qaf")));

        // The next launch: qaf's agents read fails, orb's works and gains an agent.
        ForgetRoster();
        f.Gets[P("qaf", "agents")] = FakePaperclip.Status(PaperclipHttpKind.ServerError, 500);
        f.Gets[P("orb", "agents")] = FakePaperclip.Ok(Agents("ceo-orb", "eng-orb"));
        var rem = PaperclipRoster.Remembered(store, PaperclipFx.Base, out _);
        var r2 = await Step(f, MultiState.Initial, T0.AddMinutes(5));
        Assert.Null(r2.Next.PerCompany!["qaf"].Published);
        PublishStep(r2.Next, Cfg(), rem, store, T0.AddMinutes(5));

        Assert.Equal((2, 1), (Remembered(store, "orb"), Remembered(store, "qaf")));   // qaf kept, orb live
        Assert.Equal("ceo-qaf", PaperclipRoster.CompaniesOf(store.File!).Single(c => c.CompanyId == "qaf").Agents[0].Id);
    }

    [Fact]
    public async Task TheControl_ACompanyReadLiveWithNoAgents_IsSavedEmpty_AndTheFileIsNotReadForIt()
    {
        var f = TwoCompanies();
        var store = new MemStore();
        PublishStep((await Step(f, MultiState.Initial, T0)).Next, Cfg(), [], store, T0);
        ForgetRoster();

        f.Gets[P("qaf", "agents")] = FakePaperclip.Ok("[]");
        store.Loads = 0;
        PublishStep((await Step(f, MultiState.Initial, T0.AddMinutes(5))).Next, Cfg(), [], store, T0.AddMinutes(5));
        Assert.Equal(0, Remembered(store, "qaf"));
        Assert.Equal(0, store.Loads);   // every company was read: nothing to hold, so no read of the file
    }

    [Fact]
    public async Task AnUnreadCompany_WithNoHeldFile_OrAFileForAnotherAddress_OrAStoreThatThrows_IsSavedEmpty()
    {
        var f = TwoCompanies();
        f.Gets[P("qaf", "agents")] = FakePaperclip.Status(PaperclipHttpKind.ServerError, 500);

        foreach (var store in new[]
        {
            new MemStore(),
            new MemStore { File = new RosterFile("http://elsewhere:3100", T0, [new("qaf", "F", "QAF", [new("q", "Q", "r", "t", null)])]) },
            new MemStore { ThrowOnLoad = true },
        })
        {
            ForgetRoster();
            PublishStep((await Step(f, MultiState.Initial, T0)).Next, Cfg(), [], store, T0);
            Assert.Equal((1, 0), (Remembered(store, "orb"), Remembered(store, "qaf")));
        }
    }
}
