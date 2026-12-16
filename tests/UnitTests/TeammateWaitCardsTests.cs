using Xunit;
using Look = Orbweaver.TeammateWaitCards.Screen;

namespace Orbweaver.Tests;

// CB-568 rule 4: the card that stands in for a request nobody heard. Every test here starts
// from a card that is up, or would be, and takes one thing away: it must be the last thing
// shown, never the thing that hides something better.
public class TeammateWaitCardsTests
{
    private const string LeadId = "lead-1";
    private static readonly string Folder = Path.Combine("cfg", "teams", "session-1");
    private const string Open = """{"message":{"id":"m1","content":[{"type":"tool_use","id":"t1","name":"Bash"}]}}""";
    private const string Result = """{"message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"ok"}]}}""";

    private sealed class Desk
    {
        internal DateTimeOffset Now = new(2026, 12, 16, 6, 0, 0, TimeSpan.Zero);
        internal readonly List<(string, TeamConfig)> Teams = [];
        internal readonly Dictionary<string, List<string>> Tails = new() { ["tina"] = [Open], ["omar"] = ["{}"] };
        internal bool Waiting = true, OtherOpen;
        internal Look Screen = Look.MayShow;
        internal int Looks;
        internal readonly List<string> Log = [], Changes = [];
        internal readonly TeammateWaitCards Cards;

        internal Desk(params string[] mates)
        {
            Teams.Add((Folder, new TeamConfig(LeadId, 7, [new("team-lead", "in-process"), .. mates.DefaultIfEmpty("tina").Select(m => new TeamConfig.Member(m, "tmux"))])));
            Cards = new TeammateWaitCards(new TeammateWaitSeams(() => Now, () => Teams, _ => Waiting, _ => OtherOpen,
                (_, who) => Tails.GetValueOrDefault(who) ?? [], _ => { Looks++; return Screen; }, Log.Add));
            Cards.Changed += Changes.Add;
        }

        internal void Ticks(int n) { for (var i = 0; i < n; i++) { Cards.Pass(); Now += TimeSpan.FromSeconds(2); } }

        internal AskRequest? Card => Cards.OpenFor(LeadId);

        internal static Desk Shown() { var d = new Desk(); d.Ticks(2); Assert.NotNull(d.Card); return d; }
    }

    [Fact]
    public void AWaitingLeadWithATeammatesCallOpenGetsACardThatClaimsNoMoreThanThat()
    {
        var desk = new Desk("tina", "omar");
        desk.Ticks(1);
        Assert.Null(desk.Card);
        Assert.Equal(0, desk.Looks);
        desk.Ticks(1);

        var card = desk.Card!;
        Assert.Equal(("tm-wait-lead-1", LeadId, ""), (card.Id, card.SessionId, card.Tool));
        Assert.Equal("A teammate is waiting for approval at the terminal", card.Prompt.Title);
        Assert.Equal([TeammateWaitCards.Title, "May be: tina"], card.Preview);
        Assert.Empty(card.Prompt.Options);
        Assert.Null(card.Teammate);
        Assert.Null(card.ToolInput);
        Assert.True(card.KeyOnly && card.TerminalOnly);
        Assert.Equal([card], desk.Cards.AllOpenFor(LeadId));
        Assert.Equal([LeadId], desk.Changes);
        Assert.Equal(["team-wait-shown lead-1"], desk.Log);

        // What the panel shows does not say it twice, and no surface takes a name for a command.
        Assert.Equal("A teammate is waiting for approval at the terminal\nMay be: tina", AskPromptView.Display(card).Title);
        Assert.Equal("", PromptPipeline.AskCommand(card));
    }

    [Theory]
    [InlineData(3, "May be: a, b, c")]
    [InlineData(4, null)]
    public void MoreNamesThanHelpAreLeftOut(int mates, string? line)
    {
        var names = new[] { "a", "b", "c", "d" }[..mates];
        var desk = new Desk(names);
        foreach (var n in names) desk.Tails[n] = [Open];
        desk.Ticks(2);
        Assert.Equal(line is null ? [TeammateWaitCards.Title] : [TeammateWaitCards.Title, line], desk.Card!.Preview);
    }

    // A new card is a new push. Teammates' calls come and go all the time.
    [Fact]
    public void TheCardDoesNotChangeWhileItIsUp()
    {
        var desk = new Desk("tina", "omar");
        desk.Ticks(2);
        var first = desk.Card!;
        desk.Tails["omar"] = [Open];
        desk.Ticks(1);
        desk.Tails["tina"] = [Open, Result];
        desk.Ticks(50);
        Assert.Same(first, desk.Card);
        Assert.Single(desk.Changes);
    }

    // ---- what stops it, before it is up and after

    public static TheoryData<string, string> Stops => new()
    {
        { "lead-not-waiting", "over" }, { "another-request", "over" }, { "no-open-call", "over" }, { "in-process", "over" },
        { "screen-shows-it", "on-screen" }, { "team-over", "team-gone" },
    };

    private static void Stop(Desk desk, string what)
    {
        if (what == "lead-not-waiting") desk.Waiting = false;
        if (what == "another-request") desk.OtherOpen = true;
        if (what == "no-open-call") desk.Tails["tina"] = [Open, Result];
        if (what == "in-process") desk.Teams[0] = (Folder, new TeamConfig(LeadId, 7, [new("tina", "in-process")]));
        if (what == "screen-shows-it") desk.Screen = Look.NoCard;
        if (what == "team-over") desk.Teams.Clear();
    }

    [Theory]
    [MemberData(nameof(Stops))]
    public void AnyOneOfTheseMeansNoCardAndTakesDownOneThatIsUp(string what, string why)
    {
        var never = new Desk();
        Stop(never, what);
        never.Ticks(5);
        Assert.Null(never.Card);
        Assert.Empty(never.Changes);

        var up = Desk.Shown();
        Stop(up, what);
        up.Ticks(1);
        Assert.Null(up.Card);
        Assert.Equal([LeadId, LeadId], up.Changes);
        Assert.Equal($"team-wait-closed lead-1 {why}", up.Log[^1]);
    }

    // Held for two looks in a row, not two looks altogether.
    [Fact]
    public void ACallThatIsOverByTheNextLookStartsTheWaitAgain()
    {
        var desk = new Desk();
        for (var i = 0; i < 10; i++)
        {
            desk.Tails["tina"] = i % 2 == 0 ? [Open] : [Open, Result];
            desk.Ticks(1);
        }
        desk.Tails["tina"] = [Open];
        desk.Cards.Pass();
        desk.Cards.Pass();   // twice in one moment is one look
        Assert.Empty(desk.Changes);
    }

    // The moment there is a real request, not two seconds later: two open requests would also
    // stop a key press, and the older one is the one that shows.
    [Fact]
    public void ARealRequestTakesItsPlaceAtOnce()
    {
        var desk = Desk.Shown();
        desk.OtherOpen = true;
        Assert.Null(desk.Card);
        Assert.Empty(desk.Cards.AllOpenFor(LeadId));
    }

    // While a key is being pressed the pane is zoomed and says nothing either way.
    [Fact]
    public void APaneBeingAnsweredInChangesNothing()
    {
        var up = Desk.Shown();
        up.Screen = Look.LeaveAsIs;
        up.Ticks(3);
        Assert.NotNull(up.Card);

        var down = new Desk { Screen = Look.LeaveAsIs };
        down.Ticks(5);
        Assert.Null(down.Card);
        down.Screen = Look.MayShow;
        down.Ticks(1);
        Assert.NotNull(down.Card);
    }

    [Fact]
    public async Task ThereIsNothingOnItToAnswer()
    {
        var desk = Desk.Shown();
        var card = desk.Card!;
        Assert.Equal(AskOutcome.Refused, await desk.Cards.AnswerAsync(card.Id, card.StepHash, new AskAnswer(Key: "1")));
        Assert.Equal(AskOutcome.Changed, await desk.Cards.AnswerAsync(card.Id, "old", new AskAnswer(Key: "1")));
        Assert.Equal(AskOutcome.Changed, await desk.Cards.AnswerAsync("tm-1", card.StepHash, new AskAnswer(Key: "1")));
        desk.Cards.Withdraw(card.Id);
        desk.Cards.Refresh();
        Assert.Same(card, desk.Card);
        Assert.False(desk.Cards.JustLetGo(LeadId));
        Assert.Null(desk.Cards.OpenFor("tina-session"));
    }

    [Fact]
    public void WithNobodyListeningItStillComesAndGoes()
    {
        var desk = new Desk();
        var quiet = new TeammateWaitCards(new TeammateWaitSeams(() => desk.Now, () => desk.Teams, _ => desk.Waiting, _ => false, (_, _) => [Open], _ => Look.MayShow, _ => { }));
        quiet.Pass(); desk.Now += TimeSpan.FromSeconds(2); quiet.Pass();
        Assert.NotNull(quiet.OpenFor(LeadId));
        desk.Waiting = false;
        quiet.Pass();
        Assert.Null(quiet.OpenFor(LeadId));
    }

    // Typing into the lead is refused while it is up, as for any open request.
    [Fact]
    public async Task ItHoldsTypingIntoTheLeadOnly()
    {
        var desk = Desk.Shown();
        async Task<bool> Types(string id) => (await TypingGate.GuardedTypeAsync(new SessionStatus { SessionId = id, SessionPid = Environment.ProcessId }, "hi",
            (_, _) => Task.FromResult(true), null, null, null, ask: new AskRequestSources(new InMemoryAskRequests(), desk.Cards))).Typed;
        Assert.False(await Types(LeadId));
        Assert.True(await Types("tina-session"));
    }

    // ---- the teammate's transcript

    private static string Use(string message, string id) => $$$"""{"message":{"id":"{{{message}}}","content":[{"type":"text","text":"x"},{"type":"tool_use","id":"{{{id}}}"}]}}""";
    private static string Done(string id) => $$$"""{"message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}"}]}}""";

    [Fact]
    public void AnOpenCallIsOneOfTheLatestMessagesWithNoResult()
    {
        Assert.False(TeammateTranscript.HasOpenCall([]));
        Assert.False(TeammateTranscript.HasOpenCall(["{\"type\":\"mode\"}", "{\"message\":\"\\\"tool_\"}", "{\"message\":{\"content\":\"\\\"tool_use\\\"\"}}", "[\"tool_use\"]", "{\"x\":\"tool_use\"}", "{\"type\":\"tool_use"]));
        Assert.True(TeammateTranscript.HasOpenCall([Use("m1", "a")]));
        Assert.False(TeammateTranscript.HasOpenCall([Use("m1", "a"), Done("a")]));

        // Claude Code writes a message's calls as rows of their own. The second was let through
        // and is done, and it is the first that waits.
        Assert.True(TeammateTranscript.HasOpenCall([Use("m1", "a"), Use("m1", "b"), Done("b")]));

        // One an earlier message left without a result was cut short, not waiting.
        Assert.False(TeammateTranscript.HasOpenCall([Use("m1", "a"), Use("m2", "b"), Done("b")]));
    }

    // ---- the lead's screen

    private static Task<Look> At(string? screen, string transcript = "") =>
        TeammateSessions.LookAt(new SessionStatus { SessionId = LeadId, TranscriptPath = transcript }, _ => false, _ => Task.FromResult(screen));

    // Real captures. The question form is the one to watch: it is taller than its pane, so the
    // screen alone has no dialog on it, and the phone reads it with the transcript's help. A
    // check of the screen only would put a card with no buttons over a question that has them.
    [Fact]
    public async Task ADialogAnySurfaceCanOfferMeansNoCard()
    {
        var connector = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "McpApprovalFixtures", "pane.txt"));
        Assert.Equal(Look.NoCard, await At(connector));
        Assert.Equal(Look.NoCard, await At(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ask-dialog", "dialog-80x23-yes-preselected-mark-raw.txt"))));

        var tall = Cb407Captures.Screen("askform-12x23");
        Assert.Null(ChatTranscript.ParseDialog(tall));
        Assert.Equal(Look.MayShow, await At(tall));
        Assert.Equal(Look.NoCard, await At(tall, Cb407Captures.PathOf("askform-rollout.jsonl")));
    }

    [Fact]
    public async Task APromptAnEmptyPaneOrNoReadingAtAllMayShowOne()
    {
        foreach (var screen in new[] { null, "", "\n\n", PaneFixtures.MacPromptAfterEsc }) Assert.Equal(Look.MayShow, await At(screen));
        Assert.Equal(Look.MayShow, await TeammateSessions.LookAt(new SessionStatus(), _ => false, _ => throw new IOException()));
    }

    [Fact]
    public async Task ALeadBeingAnsweredIsLeftAloneAndOneThatIsGoneHasNoCard()
    {
        Assert.Equal(Look.LeaveAsIs, await TeammateSessions.LookAt(new SessionStatus(), _ => true, _ => throw new IOException()));
        Assert.Equal(Look.NoCard, await TeammateSessions.LookAt(null, _ => true, _ => throw new IOException()));
    }

    [Fact]
    public void AMembersTranscriptIsReadOnlyWhenItIsKnown()
    {
        const string head = "{\"teamName\":\"session-1\",\"agentName\":\"tina\",\"type\":\"user\"}\n";
        var sessions = new TeammateSessions(() => [new("other", "o.jsonl", default), new("s", "tina.jsonl", default)], p => p == "tina.jsonl" ? head : null);
        Assert.Equal(["rows of tina.jsonl"], sessions.TailOf(Folder, "tina", p => ["rows of " + p]));
        Assert.Empty(sessions.TailOf(Folder, "omar", _ => throw new InvalidOperationException()));
    }
}
