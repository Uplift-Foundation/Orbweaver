using Orbweaver;
using Xunit;
using static Orbweaver.UnitTests.TeammateDialogTests;

namespace Orbweaver.UnitTests;

// CB-568: Yes and No on a teammate's approval, pressed in the lead's pane. The screens are the real captures;
// the pane is a fake that does what the real one was seen to do: an answer puts the next dialog up in the same
// place at once. Every refusal has the press it stopped beside it, as its control.
public class AskKeyAnswerTeammateTests
{
    private static readonly SessionStatus Lead = new() { SessionId = "lead", Title = "t", TmuxPane = "%lead568", Cwd = Cwd };

    private sealed class Pane(params string[] screens)
    {
        private readonly Queue<string> _next = new(screens.Skip(1));
        public string Screen = screens[0];
        public readonly List<string> Keys = [];
        public readonly List<TimeSpan> Delays = [];
        public int Captures, Zooms, Restores;
        public bool KeyIgnored, PressFails, NoZoom, Busy;
        public string? Zoomed;                  // what the pane shows once zoomed, Lag captures later
        public int Lag;
        public Func<int, string?>? On;          // by capture number, 1-based
        private string? _small;

        private Task<string?> Capture(SessionStatus _)
        {
            Captures++;
            if (_small is not null && Lag-- <= 0) Screen = Zoomed!;
            return Task.FromResult(On?.Invoke(Captures) ?? Screen);
        }

        public void Take(string key)
        {
            Keys.Add(key);
            if (!KeyIgnored) Screen = _next.Count > 0 ? _next.Dequeue() : TeammateDialogTests.Screen("idle");
            if (!KeyIgnored && _small is not null) Zoomed = Screen;
        }

        public AskKeyAnswer.Seams Seams => new(
            Capture,
            (_, key) => { if (PressFails) return Task.FromResult(false); Take(key); return Task.FromResult(true); },
            _ => Task.FromResult<Func<Task>?>(Busy ? null : () => Task.CompletedTask),
            _ =>
            {
                if (NoZoom) return Task.FromResult<Func<Task>?>(null);
                Zooms++;
                _small = Screen;
                return Task.FromResult<Func<Task>?>(() => { Restores++; return Task.CompletedTask; });
            },
            t => { Delays.Add(t); return Task.CompletedTask; });
    }

    // The request as the store makes it from the mailbox, so what is tested is the shape the app has.
    internal static AskRequest Request(string name, string? agent = null, string? id = null)
    {
        var ask = Ask(name, agent);
        return AskPrompts.BuildTeammate("tm-" + (id ?? name), "lead",
            new TeamMailbox.Request(id ?? name, ask.Agent, ask.Tool, "toolu_" + (id ?? name), "", ask.Input, null, null), DateTimeOffset.UnixEpoch);
    }

    private static InMemoryAskRequests Store(params AskRequest[] open)
    {
        var store = new InMemoryAskRequests();
        foreach (var o in open) store.Open(o);
        return store;
    }

    private static Task<AskKeyAnswer.Result> Answer(Pane pane, AskRequest request, bool yes, InMemoryAskRequests store, AskKeyAnswer.Seams? seams = null) =>
        AskKeyAnswer.AnswerAndWithdrawAsync(Lead, request, yes ? OptionKinds.Approve : OptionKinds.Deny, store, seams ?? pane.Seams);

    private static Task<AskKeyAnswer.Result> Answer(Pane pane, AskRequest request, bool yes, params AskRequest[] alsoOpen) =>
        Answer(pane, request, yes, Store([request, .. alsoOpen]));

    private static async Task Refused(string why, Pane pane, AskRequest request, bool yes, InMemoryAskRequests store)
    {
        var result = await Answer(pane, request, yes, store);
        Assert.Equal((false, false, why), (result.Pressed, result.Taken, result.Why));
        Assert.Empty(pane.Keys);
        Assert.Empty(store.Withdrawn);
    }

    private static Task Refused(string why, Pane pane, AskRequest request, bool yes, params AskRequest[] alsoOpen) =>
        Refused(why, pane, request, yes, Store([request, .. alsoOpen]));

    [Theory]
    [InlineData(true, "Enter")]
    [InlineData(false, "3")]
    public async Task YesIsEnterAndNoIsThePlainNosOwnNumberEachPressedOnce(bool yes, string key)
    {
        var pane = new Pane(Screen("bash-short-110x50"));

        var store = Store(Request("bash-short"));
        Assert.Equal(AskKeyAnswer.Result.Done, await Answer(pane, Request("bash-short"), yes, store));
        Assert.Equal([key], pane.Keys);
        Assert.Equal(["tm-bash-short"], store.Withdrawn);
    }

    // Two teammates ask at once. Only the one in front can be answered, and its going counts although the other
    // dialog takes its place at once.
    [Fact]
    public async Task WithTwoOpenEachAnswerReachesItsOwnTeammateInTheOrderTheTerminalShowsThem()
    {
        var pane = new Pane(Screen("queue-1of2-45x23"), Screen("queue-2of3-110x50"));
        var (tina, omar) = (Request("queue-1of2"), Request("queue-2of3"));

        await Refused(AskKeyAnswer.NotFirst, pane, omar, yes: true, tina);
        Assert.Equal(0, pane.Zooms);

        Assert.True((await Answer(pane, tina, true, omar)).Taken);
        Assert.Equal(["Enter"], pane.Keys);
        Assert.True((await Answer(pane, omar, false)).Taken);
        Assert.Equal(["Enter", "3"], pane.Keys);
    }

    [Fact]
    public async Task AMovedHighlightStopsYesButNoNeedsNone()
    {
        await Refused(AskKeyAnswer.NotOnYes, new Pane(Screen("down1-110x50")), Request("bash-short"), yes: true);

        var pane = new Pane(Screen("down1-110x50"));
        Assert.True((await Answer(pane, Request("bash-short"), false)).Taken);
        Assert.Equal(["3"], pane.Keys);
    }

    [Fact]
    public async Task AHighlightThatMovesBetweenTheTwoLooksStopsYes()
    {
        var pane = new Pane(Screen("bash-short-110x50")) { On = n => n == 2 ? Screen("down1-110x50") : null };

        await Refused(AskKeyAnswer.NotOnYes, pane, Request("bash-short"), yes: true);
    }

    // ---- a small pane ----

    [Theory]
    [InlineData("bash-short-24x23")]
    [InlineData("bash-short-12x23")]
    public async Task ASmallPaneIsZoomedReadOnceItHasRedrawnAnsweredAndPutBack(string small)
    {
        var pane = new Pane(Screen(small)) { Zoomed = Screen("bash-short-zoom60x23"), Lag = 2 };

        Assert.True((await Answer(pane, Request("bash-short"), false)).Taken);
        Assert.Equal(["3"], pane.Keys);
        Assert.Equal((1, 1), (pane.Zooms, pane.Restores));
    }

    [Fact]
    public async Task APaneThatStillCannotShowEnoughIsRefusedAndPutBack()
    {
        var stillCut = new Pane(Screen("edit-24x23")) { Zoomed = Screen("edit-24x23") };
        await Refused(AskKeyAnswer.TooTall, stillCut, Request("edit"), yes: true);
        Assert.Equal((1, 1), (stillCut.Zooms, stillCut.Restores));
        Assert.Equal(AskKeyAnswer.Redraw, stillCut.Delays.Aggregate(TimeSpan.Zero, (a, b) => a + b));   // given time to redraw, then given up on

        await Refused(AskKeyAnswer.ZoomUnavailable, new Pane(Screen("edit-24x23")) { NoZoom = true }, Request("edit"), yes: true);
        Assert.True((await Answer(new Pane(Screen("edit-24x23")) { Zoomed = Screen("edit-zoom60x23") }, Request("edit"), true)).Taken);
    }

    // ---- a dialog taller than the pane, even zoomed ----

    private static Pane Tall(string small = "write-90-44x40", string large = "write-90-zoom120x40", int lag = 0) => new(Screen(small)) { Zoomed = Screen(large), Lag = lag };

    [Theory]
    [InlineData(true, "Enter")]
    [InlineData(false, "3")]
    public async Task ATallNewFileIsAnsweredOnItsEndAfterTheZoomHasBeenDrawn(bool yes, string key)
    {
        var pane = Tall(lag: 2);

        Assert.True((await Answer(pane, Request("write-90"), yes)).Taken);
        Assert.Equal([key], pane.Keys);
        Assert.Equal((1, 1), (pane.Zooms, pane.Restores));
    }

    // A pane that cannot get any larger is drawn no differently after the zoom. It is given the time and then read.
    [Fact]
    public async Task ATallDialogThatLooksTheSameAfterTheZoomIsStillAnswered()
    {
        var pane = Tall(large: "write-90-44x40");

        Assert.True((await Answer(pane, Request("write-90"), false)).Taken);
        Assert.True(pane.Delays.Aggregate(TimeSpan.Zero, (a, b) => a + b) >= AskKeyAnswer.Redraw);
        await Refused(AskKeyAnswer.ZoomUnavailable, new Pane(Screen("write-90-44x40")) { NoZoom = true }, Request("write-90"), false);

        var noSeam = Tall();
        Assert.Equal(AskKeyAnswer.ZoomUnavailable, (await Answer(noSeam, Request("write-90"), true, Store(Request("write-90")), noSeam.Seams with { Zoom = null })).Why);
        Assert.Empty(noSeam.Keys);
    }

    // Nothing on a cut dialog says whose it is. So any other request at all stops it, and so does a call of the
    // lead's own that is still open.
    [Fact]
    public async Task ATallDialogIsAnsweredOnlyWhenNothingElseCouldBeAsking()
    {
        await Refused(AskKeyAnswer.NotOnlyRequest, Tall(), Request("write-90"), true, Request("bash-short"));
        await Refused(AskKeyAnswer.NotOnlyRequest, Tall(), Request("write-90"), true, AskSliceCFixtures.Approval() with { Id = "held", SessionId = "lead" });

        var busy = Store(Request("write-90"));
        busy.LeadClear = false;
        await Refused(AskKeyAnswer.LeadBusy, Tall(), Request("write-90"), true, busy);

        // The same three beside a dialog that says whose it is.
        var named = Store(Request("bash-short"), Request("write-90"), AskSliceCFixtures.Approval() with { Id = "held", SessionId = "lead" });
        named.LeadClear = false;
        Assert.True((await Answer(new Pane(Screen("bash-short-110x50")), Request("bash-short"), true, named)).Taken);
    }

    // A heading in two columns is zoomed for, and if it stays that way the command decides, when only one has it.
    [Fact]
    public async Task AHeadingThatStaysInTwoColumnsIsAnsweredByACommandOnlyOneRequestHas()
    {
        Pane Narrow() => new(Screen("longname-45x59")) { Zoomed = Screen("longname-45x59") };

        Assert.True((await Answer(Narrow(), Request("longname"), true, Request("bash-short"))).Taken);
        await Refused(AskKeyAnswer.NotOnlyRequest, Narrow(), Request("longname"), true, Request("longname", id: "twin"));
        // Wider, the name is there, and the same command from somebody else is no longer in the way.
        var wide = new Pane(Screen("longname-45x59")) { Zoomed = Screen("longname-150x59") };
        Assert.True((await Answer(wide, Request("longname"), true, Request("longname", agent: "omar", id: "twin"))).Taken);
    }

    [Fact]
    public async Task AZoomThatShowsAnotherTeammatesDialogIsRefusedWithoutWaiting()
    {
        var pane = new Pane(Screen("queue-1of2-24x23")) { Zoomed = Screen("queue-1of2-45x23") };

        await Refused(AskKeyAnswer.NotFirst, pane, Request("queue-2of3"), yes: true);
        Assert.Empty(pane.Delays);
        Assert.Equal(1, pane.Restores);
    }

    // ---- what is open now ----

    [Fact]
    public async Task ARequestThatHasClosedIsRefusedAtEitherLook()
    {
        for (var closesAt = 1; closesAt <= 2; closesAt++)
        {
            var (pane, store) = (new Pane(Screen("bash-short-110x50")), Store(Request("bash-short"), Request("queue-2of3")));
            store.OnRefresh = n => { if (n == closesAt) store.Close("tm-bash-short"); };
            await Refused(AskKeyAnswer.Closed, pane, Request("bash-short"), true, store);
            Assert.Equal(closesAt, store.Refreshes);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoKeyGoesInUnlessThisCallIsSeenToBeUnanswered(bool yes)
    {
        var store = Store(Request("bash-short"));
        store.Unanswered = false;
        await Refused(AskKeyAnswer.NotConfirmed, new Pane(Screen("bash-short-110x50")), Request("bash-short"), yes, store);

        store.Unanswered = true;
        store.OnRefresh = n => store.Unanswered = n < 2;       // answered between the two looks
        await Refused(AskKeyAnswer.NotConfirmed, new Pane(Screen("bash-short-110x50")), Request("bash-short"), yes, store);

        (store.OnRefresh, store.Unanswered) = (null, true);
        Assert.True((await Answer(new Pane(Screen("bash-short-110x50")), Request("bash-short"), yes, store)).Taken);
    }

    // Stores that cannot look at a transcript say so by saying no.
    private sealed class Blind(AskRequest open) : IAskRequests
    {
        public event Action<string>? Changed { add { } remove { } }
        public AskRequest? OpenFor(string sessionId) => open;
        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => [open];
        public void Withdraw(string requestId) { }
        public void Refresh() { }
        public bool JustLetGo(string sessionId) => false;
        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer) => Task.FromResult(AskOutcome.Refused);
    }

    [Fact]
    public async Task AStoreThatCannotLookNeverLetsAKeyThroughAndSeveralAskTheOneThatCan()
    {
        var pane = new Pane(Screen("bash-short-110x50"));
        var blind = new Blind(Request("bash-short"));
        Assert.Equal(AskKeyAnswer.NotConfirmed, (await AskKeyAnswer.AnswerAndWithdrawAsync(Lead, Request("bash-short"), OptionKinds.Approve, blind, pane.Seams)).Why);
        Assert.False(((IAskRequests)blind).LeadHasNoOpenCall("tm-bash-short"));
        Assert.Empty(pane.Keys);

        var both = new AskRequestSources(blind, Store());
        Assert.True(both.StillAsked("tm-bash-short") && both.LeadHasNoOpenCall("tm-bash-short"));
        Assert.False(new AskRequestSources(blind).StillAsked("tm-bash-short") || new AskRequestSources(blind).LeadHasNoOpenCall("tm-bash-short"));
    }

    // Two of one teammate's own requests, open at once: each screen is answered for its own request only.
    [Theory]
    [InlineData("fetch-alpha", "fetch-bravo", "fetch-alpha-60x60")]
    [InlineData("read-a", "read-b", "read-a-60x60")]
    public async Task OneTeammatesTwoRequestsAreToldApartByWhatTheyAsk(string first, string second, string screen)
    {
        await Refused(AskKeyAnswer.InputNotShown, new Pane(Screen(screen)) { Zoomed = Screen(screen) }, Request(second), false, Request(first));

        var pane = new Pane(Screen(screen));
        Assert.True((await Answer(pane, Request(first), false, Request(second))).Taken);
        Assert.Equal(["3"], pane.Keys);
    }

    [Fact]
    public async Task AnotherOpenRequestThatWouldPassForTheSameDialogStopsItAndOneThatWouldNotDoesNot()
    {
        var request = Request("bash-tab");
        var command = request.ToolInput!.Value.GetProperty("command").GetString()!;
        var spaces = Request("bash-tab", id: "spaces") with { ToolInput = System.Text.Json.JsonSerializer.SerializeToElement(new { command = command.Replace("\t", "        ") }) };
        var other = Request("bash-tab", id: "other") with { ToolInput = System.Text.Json.JsonSerializer.SerializeToElement(new { command = command + " -x" }) };
        Pane Up() => new(Screen("bash-tab-110x139"));

        await Refused(AskKeyAnswer.NotOnlyRequest, Up(), request, true, Request("bash-tab", id: "twin"));
        await Refused(AskKeyAnswer.NotOnlyRequest, Up(), request, true, spaces);           // the same but for a tab, which the screen does not show
        await Refused(AskKeyAnswer.NotOnlyRequest, Up(), request, true, other with { ToolInput = null });   // one nothing can be said about
        Assert.True((await Answer(Up(), request, true, other, Request("bash-long"), Request("queue-2of3"))).Taken);
    }

    // Two more kinds of dialog may be in the pane in an order nobody knows: one the store let go a moment ago, and an
    // always-ask one of the lead's own. One the hook holds has no dialog, so it does not count.
    [Fact]
    public async Task ADialogOfTheLeadsOwnThatMayBeUpStopsTheKey()
    {
        var held = AskSliceCFixtures.Approval() with { Id = "held", SessionId = "lead" };
        Pane Up() => new(Screen("bash-short-110x50"));

        await Refused(AskKeyAnswer.OtherDialog, Up(), Request("bash-short"), true, held with { TerminalOnly = true });
        await Refused(AskKeyAnswer.OtherDialog, Up(), Request("bash-short"), true, held with { Detached = true });   // CB-566: its helper has gone
        var store = Store(Request("bash-short"));
        store.LetGo.Add("lead");
        await Refused(AskKeyAnswer.OtherDialog, Up(), Request("bash-short"), true, store);

        Assert.True((await Answer(Up(), Request("bash-short"), true, held)).Taken);
    }

    // The store the app has, hearing the request from the mailbox and reading both transcripts, in place of the
    // one in memory. Only the transcripts differ between the key going in and not.
    [Theory]
    [InlineData("bash-short", "bash-short-110x50", "open", false, "")]
    [InlineData("bash-short", "bash-short-110x50", "unseen", false, AskKeyAnswer.NotConfirmed)]
    [InlineData("bash-short", "bash-short-110x50", "answered", false, AskKeyAnswer.Closed)]
    [InlineData("bash-short", "bash-short-110x50", "open", true, "")]             // it says whose it is
    [InlineData("write-90", "write-90-44x40", "open", false, "")]
    [InlineData("write-90", "write-90-44x40", "unseen", false, AskKeyAnswer.NotConfirmed)]
    [InlineData("write-90", "write-90-44x40", "open", true, AskKeyAnswer.LeadBusy)]    // and this one does not
    public async Task TheRealStoresTwoLooksDecideWhetherTheKeyGoesIn(string name, string screen, string call, bool leadCalls, string why)
    {
        static string Call(string id) => $$$"""{"message":{"id":"m","content":[{"type":"tool_use","id":"{{{id}}}"}]}}""";
        static string Outcome(string id) => $$$"""{"message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}"}]}}""";
        var ask = Ask(name);
        var team = new Orbweaver.Tests.TeammateAskRequestsTests.Team();
        team.Hear(new TeamMailbox.Request("perm-1", ask.Agent, ask.Tool, "toolu_1", "", ask.Input, null, team.Now));
        var lead = Assert.Single(team.Changes);
        team.Sessions["session-1/" + ask.Agent] = "mate";
        team.Facts["mate"] = new AskOverRule.Facts(false, false, false, "mate.jsonl");
        team.Facts[lead] = new AskOverRule.Facts(false, false, false, "lead.jsonl");
        team.Transcripts["mate.jsonl"] = call switch { "open" => [Call("toolu_1")], "unseen" => [Call("toolu_0")], _ => [Call("toolu_1"), Outcome("toolu_1")] };
        team.Transcripts["lead.jsonl"] = leadCalls ? [Call("toolu_lead")] : [Call("toolu_lead"), Outcome("toolu_lead")];
        var pane = new Pane(Screen(screen)) { Zoomed = Screen(screen) };

        var result = await AskKeyAnswer.AnswerAndWithdrawAsync(Lead, team.Store.OpenFor(lead)!, OptionKinds.Deny, new AskRequestSources(team.Store), pane.Seams);

        Assert.Equal((why.Length == 0, why), (result.Taken, result.Why));
        Assert.Equal(why.Length == 0 ? ["3"] : [], pane.Keys);
        // A taken answer ends the card, and so does one the teammate already has. Any other refusal keeps it.
        Assert.Equal(why is "" or AskKeyAnswer.Closed ? 0 : 1, team.Store.AllOpenFor(lead).Count);
    }

    // ---- what the store hears after the key ----

    [Fact]
    public async Task ARequestTheStoreHearsIsOverIsTakenWhateverTheScreenShows()
    {
        var (pane, store) = (new Pane(Screen("bash-short-110x50")) { KeyIgnored = true }, Store(Request("bash-short")));
        store.OnRefresh = n => { if (n == 4) store.Close("tm-bash-short"); };

        Assert.True((await Answer(pane, Request("bash-short"), true, store)).Taken);
        Assert.Equal(["Enter"], pane.Keys);
    }

    // The verdict that came was for the other teammate. That is what the person is told, not "did not take".
    [Fact]
    public async Task AnotherRequestEndingInThisOnesPlaceIsReportedAsThat()
    {
        var (pane, store) = (new Pane(Screen("queue-1of2-45x23")) { KeyIgnored = true }, Store(Request("queue-1of2"), Request("queue-2of3")));
        store.OnRefresh = n => { if (n == 3) store.Close("tm-queue-2of3"); };

        var result = await Answer(pane, Request("queue-1of2"), true, store);

        Assert.Equal((true, false, AskKeyAnswer.LandedElsewhere), (result.Pressed, result.Taken, result.Why));
        Assert.Empty(store.Withdrawn);
    }

    // The lead's own request, held by the hook, has no dialog. That it ends just then says nothing about the key.
    [Fact]
    public async Task ARequestTheHookHoldsEndingAfterTheKeyIsNotWhereTheKeyWent()
    {
        var held = AskSliceCFixtures.Approval() with { Id = "held", SessionId = "lead" };
        var (pane, store) = (new Pane(Screen("bash-short-110x50")), Store(Request("bash-short"), held));
        store.OnRefresh = n => { if (n == 3) store.Close("held"); };

        Assert.Equal(AskKeyAnswer.Result.Done, await Answer(pane, Request("bash-short"), true, store));
    }

    [Fact]
    public async Task AStoreThatCannotBeReadAfterTheKeyLeavesTheScreenToSay()
    {
        var (pane, store) = (new Pane(Screen("bash-short-110x50")), Store(Request("bash-short")));
        store.OnRefresh = n => { if (n > 2) throw new IOException("folder gone"); };

        Assert.True((await Answer(pane, Request("bash-short"), true, store)).Taken);
    }

    // ---- the screen moves ----

    [Fact]
    public async Task ADialogThatIsNotTheSameAtTheSecondLookIsRefusedButAGrowingCounterIsTheSame()
    {
        var request = Request("queue-1of2");
        string one = Screen("queue-1of2-45x23");

        await Refused(AskKeyAnswer.NotFirst, new Pane(one) { On = n => n == 2 ? Screen("queue-2of3-110x50") : null }, request, true);
        await Refused(AskKeyAnswer.DialogChanged, new Pane(one) { On = n => n == 2 ? one.Replace("auto mode", "other mode") : null }, request, true);
        Assert.True((await Answer(new Pane(one) { On = n => n == 2 ? one.Replace("1 of 2", "1 of 3") : null }, request, true)).Taken);
    }

    [Fact]
    public async Task TheSameDialogStillUpIsDidNotTakeAndIsNeverPressedAgain()
    {
        var pane = new Pane(Screen("bash-short-110x50")) { KeyIgnored = true };

        var result = await Answer(pane, Request("bash-short"), true);

        Assert.Equal((true, false, AskKeyAnswer.DidNotTake), (result.Pressed, result.Taken, result.Why));
        Assert.Equal(["Enter"], pane.Keys);
    }

    // After the key, a screen too small to read is no proof the dialog went.
    [Fact]
    public async Task ADialogThatCannotBeReadAfterTheKeyIsNotCalledGone()
    {
        var pane = new Pane(Screen("bash-short-110x50"), Screen("bash-short-24x23"));

        Assert.Equal(AskKeyAnswer.DidNotTake, (await Answer(pane, Request("bash-short"), true)).Why);
        Assert.Equal(["Enter"], pane.Keys);
    }

    // ---- the key and the screen it landed on ----

    private static async Task<(AskKeyAnswer.Result Result, Pane Pane)> On(Func<Pane, Func<string?, bool>, (bool, string?)> press)
    {
        var pane = new Pane(Screen("queue-1of2-45x23"), Screen("queue-2of3-110x50"));
        var seams = pane.Seams with { PressOn = (_, key, same) => { var r = press(pane, same); if (r.Item1) pane.Take(key); return Task.FromResult(r); } };
        return (await Answer(pane, Request("queue-1of2"), true, Store(Request("queue-1of2")), seams), pane);
    }

    [Fact]
    public async Task AKeyThatLandedOnTheNextDialogIsReportedAndNotCalledTaken()
    {
        var (elsewhere, pane) = await On((_, _) => (true, Screen("queue-2of3-110x50")));
        Assert.Equal((true, false, AskKeyAnswer.LandedElsewhere), (elsewhere.Pressed, elsewhere.Taken, elsewhere.Why));
        Assert.Single(pane.Keys);

        Assert.True((await On((p, _) => (true, p.Screen))).Result.Taken);
        Assert.True((await On((_, _) => (true, null))).Result.Taken);   // the terminal could not say; the screen after it does
    }

    [Fact]
    public async Task TheLastLookStopsTheKeyWhenTheDialogHasChanged()
    {
        (bool, string?) Gate(string look, Func<string?, bool> same) => (same(look), look);

        var (changed, pane) = await On((_, same) => Gate(Screen("queue-2of3-110x50"), same));
        Assert.Equal((false, AskKeyAnswer.DialogChanged), (changed.Pressed, changed.Why));
        Assert.Empty(pane.Keys);
        Assert.Equal(AskKeyAnswer.DialogChanged, (await On((p, same) => Gate(p.Screen.Replace("❯ 1", "  1"), same))).Result.Why);

        Assert.True((await On((p, same) => Gate(p.Screen, same))).Result.Taken);
        Assert.Equal(AskKeyAnswer.PressFailed, (await On((_, _) => (false, null))).Result.Why);
        Assert.Equal(AskKeyAnswer.PressFailed, (await On((p, _) => (false, p.Screen))).Result.Why);
        Assert.Equal(AskKeyAnswer.PressFailed, (await On((_, _) => throw new InvalidOperationException("tmux went away"))).Result.Why);
    }

    // ---- nothing to work with ----

    [Fact]
    public async Task WithoutAPaneAKeyOrAReadingNothingIsPressed()
    {
        var request = Request("bash-short");
        var pane = new Pane(Screen("bash-short-110x50"));
        Task<AskKeyAnswer.Result> With(SessionStatus? lead, string? kind, AskKeyAnswer.Seams? seams, IAskRequests? store = null, AskRequest? r = null) =>
            AskKeyAnswer.AnswerAndWithdrawAsync(lead, r ?? request, kind, store ?? Store(request), seams);

        Assert.Equal(AskKeyAnswer.NoCapture, (await With(null, OptionKinds.Approve, pane.Seams)).Why);
        Assert.Equal(AskKeyAnswer.KeyUnwired, (await With(Lead, OptionKinds.Approve, null)).Why);
        Assert.Equal(AskKeyAnswer.NoKeyForIt, (await With(Lead, OptionKinds.Always, pane.Seams)).Why);
        Assert.Equal(AskKeyAnswer.NoKeyForIt, (await With(Lead, null, pane.Seams)).Why);
        Assert.Equal(AskKeyAnswer.NoKeyForIt, (await With(Lead, OptionKinds.Deny, pane.Seams, r: request with { KeyOnly = false })).Why);   // a hook takes that No
        Assert.Equal(AskKeyAnswer.NotMeasured, (await With(Lead, OptionKinds.Deny, pane.Seams, r: request with { Teammate = null })).Why);
        var broken = Store(request);
        broken.OnRefresh = _ => throw new IOException("x");
        Assert.Equal(AskKeyAnswer.PressFailed, (await With(Lead, OptionKinds.Approve, pane.Seams, broken)).Why);
        Assert.Empty(pane.Keys);

        await Refused(AskKeyAnswer.PaneBusy, new Pane(Screen("bash-short-110x50")) { Busy = true }, request, true);
        await Refused(AskKeyAnswer.PressFailed, new Pane(Screen("bash-short-110x50")) { PressFails = true }, request, true);
        await Refused(AskKeyAnswer.NoCapture, new Pane(" "), request, true);
    }

    // ---- the callers ----

    // The panel, a linked machine and the phone's pipeline (AskPipelineTests) all end in the same procedure.
    [Theory]
    [InlineData("1", "Enter")]
    [InlineData("2", "3")]
    public async Task ThePanelsYesAndNoAreTheDialogsKeysAndTheStoreIsNeverAskedForAVerdict(string option, string key)
    {
        var (request, pane) = (Request("bash-short"), new Pane(Screen("bash-short-110x50")));
        var store = Store(request);

        Assert.Null(await FormAnswer.AnswerAskAsync(store, request, request.StepHash, option, null, null, Lead, pane.Seams));
        Assert.Equal([key], pane.Keys);
        Assert.Empty(store.Answered);
        Assert.Equal([request.Id], store.Withdrawn);
    }

    [Fact]
    public async Task ANoteAnotherKeyOrAnOlderStepIsRefusedWithNothingPressed()
    {
        var (request, pane, whys) = (Request("bash-short"), new Pane(Screen("bash-long-110x50")), new List<string>());
        var store = Store(request);
        Task<string?> From(string hash, string? key, string? action = null, string? text = null) =>
            FormAnswer.AnswerAskAsync(store, request, hash, key, action, text, Lead, pane.Seams, whys.Add);

        Assert.Equal(MirrorProtocol.ErrBadKey, await From(request.StepHash, "2", text: "use another folder"));
        Assert.Equal(MirrorProtocol.ErrBadKey, await From(request.StepHash, "3"));
        Assert.Equal(MirrorProtocol.ErrBadKey, await From(request.StepHash, null, MirrorProtocol.ActionCommit));
        Assert.Equal(MirrorProtocol.ErrPromptChanged, await From("the-one-before", "2"));
        Assert.Empty(whys);

        Assert.Equal(MirrorProtocol.ErrTypeFailed, await From(request.StepHash, "2"));        // its dialog is not the one on screen
        Assert.Single(whys);
        Assert.Empty(pane.Keys);
        Assert.Empty(store.Answered);
    }

    [Fact]
    public void WhatThePersonIsToldNamesTheReason()
    {
        Assert.Contains("in front of this one", AskKeyAnswer.Explain(AskKeyAnswer.NotFirst));
        Assert.Contains("too tall", AskKeyAnswer.Explain(AskKeyAnswer.TooTall));
        Assert.Contains("answered already", AskKeyAnswer.Explain(AskKeyAnswer.NotConfirmed));
        Assert.Contains("may have answered something else", AskKeyAnswer.Explain(AskKeyAnswer.LandedElsewhere));
        Assert.Contains(AskKeyAnswer.OptionsDiffer, AskKeyAnswer.Explain(AskKeyAnswer.OptionsDiffer));
        Assert.Contains("opens on No", AskKeyAnswer.Explain(AskKeyAnswer.UnmeasuredLayout));
        Assert.DoesNotContain("opens on No", AskKeyAnswer.Explain(AskKeyAnswer.NotMeasured));   // a tool nobody measured is not that
    }

    // ---- a teammate that has stopped (rule 2d) ----

    // Its dialog still holds the lead, so the card stays and No clears it. Yes could start nothing, so it is
    // refused before the pane is so much as read.
    [Fact]
    public async Task YesForAStoppedTeammatePressesNothingAndReadsNothingWhileNoStillClearsIt()
    {
        var pane = new Pane(Screen("bash-short-110x50"));
        var store = Store(Request("bash-short"));
        store.Stopped = true;

        await Refused(AskKeyAnswer.HasStopped, pane, Request("bash-short"), yes: true, store);
        Assert.Equal(0, pane.Captures);

        Assert.Equal(AskKeyAnswer.Result.Done, await Answer(pane, Request("bash-short"), false, store));
        Assert.Equal(["3"], pane.Keys);
    }

    // Stopped between the two looks: asked again before the key, and nothing goes.
    [Fact]
    public async Task ATeammateThatStopsBetweenTheTwoLooksIsRefusedBeforeTheKey()
    {
        var store = Store(Request("bash-short"));
        var pane = new Pane(Screen("bash-short-110x50")) { On = n => { if (n == 2) store.Stopped = true; return null; } };

        await Refused(AskKeyAnswer.HasStopped, pane, Request("bash-short"), yes: true, store);
        Assert.Equal(2, pane.Captures);
    }

    [Fact]
    public void WhatThePersonIsToldAboutAStoppedTeammateNamesIt()
    {
        Assert.Equal("tina has stopped, so this can't run. Choose No to clear it.", AskKeyAnswer.Explain(AskKeyAnswer.HasStopped, "tina"));
        Assert.Equal("The teammate has stopped, so this can't run. Choose No to clear it.", AskKeyAnswer.Explain(AskKeyAnswer.HasStopped));
    }

    // A linked machine shows the far side's sentence only when it is one: an older far build sends the session's name.
    [Theory]
    [InlineData(null, "tina has stopped", null)]
    [InlineData("type-failed", null, null)]
    [InlineData("type-failed", "", null)]
    [InlineData("type-failed", "type-failed", null)]
    [InlineData("type-failed", "evidence", null)]
    [InlineData("type-failed", "tina has stopped", "tina has stopped")]
    [InlineData("no-session", "no name", null)]          // another code's msg is a detail, never shown
    public void ALinkedMachineTakesTheFarSidesWordsOnlyWhenTheyAreASentence(string? error, string? reason, string? why) =>
        Assert.Equal(why, RemoteMirrorClient.AnswerWhyOf(error, reason, "evidence"));

    // ---- an Edit with replace_all (plan section 3) ----

    internal static AskRequest ReplaceAllRequest(bool all = true) => ReplaceAll(all);

    private static AskRequest ReplaceAll(bool all) => AskPrompts.BuildTeammate("tm-ra", "lead",
        new TeamMailbox.Request("ra", "tina", "Edit", "toolu_ra", "", System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            file_path = Cwd + "/a.txt", old_string = "x", new_string = "y", replace_all = all,
        }), null, null), DateTimeOffset.UnixEpoch);

    // No key is ever matched to it, so its card offers none: no Yes or No that could never work.
    [Fact]
    public void AnEditWithReplaceAllGetsACardWithNoYesOrNo()
    {
        Assert.Empty(ReplaceAll(true).Prompt.Options);
        Assert.Equal("", PromptPipeline.AskCommand(ReplaceAll(true)));
        Assert.Equal(["Yes", "No"], ReplaceAll(false).Prompt.Options.Select(o => o.Label));   // the control
        Assert.Equal(["Yes", "No"], AskPrompts.BuildTeammate("tm-x", "lead", new TeamMailbox.Request("x", "tina", "Bash", "toolu_x", "",
            System.Text.Json.JsonSerializer.SerializeToElement(new { replace_all = true }), null, null), DateTimeOffset.UnixEpoch).Prompt.Options.Select(o => o.Label));
    }
}
