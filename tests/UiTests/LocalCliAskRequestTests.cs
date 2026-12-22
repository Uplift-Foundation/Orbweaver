using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UiTests;

// CB-560 slice C: this machine's own chat panel answering a question or approval the hook
// reported (IAskRequests), driven with real clicks through an in-memory store. The screen
// reader and the key sender are counted: with a request open neither is ever called, and the
// control beside it (no request open) is where they are.
[Collection("Settings")]
public class LocalCliAskRequestTests : IDisposable
{
    private readonly List<string> _toClean = new();
    private readonly bool _reply = OrbweaverSettings.ClaudeCodeReplyEnabled;

    public LocalCliAskRequestTests() => OrbweaverSettings.ClaudeCodeReplyEnabled = true;

    public void Dispose()
    {
        foreach (var id in _toClean) ChatPanel.HideFor(id);
        OrbweaverSettings.ClaudeCodeReplyEnabled = _reply;
    }

    private sealed class Pane
    {
        public int Captures, Presses, Typed;
        public string? Screen;

        public bool Throws;
        public Task<string?> Capture(SessionStatus _) { Captures++; return Throws ? throw new InvalidOperationException("capture") : Task.FromResult(Screen); }
        public readonly List<string> Keys = new();
        public Task<bool> Press(SessionStatus _, string key) { Presses++; Keys.Add(key); return Task.FromResult(true); }
        public Task<bool> Type(SessionStatus _, string text) { Typed++; return Task.FromResult(true); }
    }

    private static SessionStatus Status(string state) => new()
    {
        SessionId = "s1", Source = SessionSource.ClaudeCode, State = state, Title = "", TmuxPane = "%1",
    };

    private static void Flush()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PumpUntil(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
    }

    private static string[] Notes(LocalCliChatSession s) =>
        s.History.Where(t => t.Role == ChatRole.System).Select(t => t.Text).ToArray();

    private (LocalCliChatSession Session, InMemoryAskRequests Store, Pane Pane) Make(string state = "waiting", bool open = true,
        AskRequest? request = null, string? screen = null, AskKeyAnswer.Seams? keySeams = null, TeammateScreen.Seams? teammates = null)
    {
        var store = new InMemoryAskRequests();
        var pane = new Pane { Screen = screen };
        var session = new LocalCliChatSession("s1", Status("idle"))
        {
            Ask = store,
            KeySeams = keySeams,
            Capture = pane.Capture,
            PressKey = pane.Press,
            TypeLiteral = pane.Type,
            ReadAnyRoute = pane.Capture,
            Teammates = teammates,
        };
        _toClean.Add(session.SessionId);
        if (open) store.Open(request ?? AskSliceCFixtures.Question());
        session.UpdateStatus(Status(state));
        return (session, store, pane);
    }

    private static ChatPanel Panel(LocalCliChatSession session)
    {
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        Flush();
        return ChatPanelTestAccess.Instance!;
    }

    private static Border Button(ChatPanel panel, string label) =>
        panel.FindControl<ItemsControl>("PromptOptions")!.ItemsPanelRoot!.Children.Cast<Control>()
            .Single(c => c.GetVisualDescendants().OfType<TextBlock>().First().Text == label)
            .GetVisualDescendants().OfType<Border>().First();

    private static void Click(ChatPanel panel, Border button)
    {
        var at = button.TranslatePoint(new Point(2, 2), panel) ?? new Point(2, 2);
        button.RaiseEvent(new PointerPressedEventArgs(
            button, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true), panel, at, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None, 1));
    }

    [AvaloniaFact]
    public async Task AQuestionIsShownAndAClickAnswersTheStoreWithNoScreenAndNoKey()
    {
        var (session, store, pane) = Make();
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Assert.Equal("Which colour?", session.Prompt!.Title);
        Click(panel, Button(panel, "Blue"));
        await PumpUntil(() => store.Answered.Count > 0);

        var (id, step, answer) = store.Answered.Single();
        Assert.Equal(("r1", "h1", new AskAnswer(Key: "2")), (id, step, answer));
        Assert.Equal((0, 0, 0), (pane.Captures, pane.Presses, pane.Typed));
    }

    [AvaloniaFact]
    public async Task ControlWithNoRequestOpenTheScreenIsReadAndTheKeyIsPressed()
    {
        var (session, store, pane) = Make(open: false, screen: AskFormFixtures.SingleSelectQ1);
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Click(panel, Button(panel, "Blue"));
        await PumpUntil(() => pane.Presses > 0);

        Assert.True(pane.Captures > 0);
        Assert.Equal(1, pane.Presses);
        Assert.Empty(store.Answered);
    }

    [AvaloniaFact]
    public async Task AnApprovalShowsWhatItWillRunAndYesAnswersWithItsKey()
    {
        var (session, store, pane) = Make(request: AskSliceCFixtures.Approval(preview: new[] { "rm -rf build" }));
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Assert.Equal("Bash\nrm -rf build", session.Prompt!.Title);
        Assert.Equal(new[] { "Yes", "No", "No, and tell Claude what to do differently", "Dismiss" },
            session.Prompt.Options.Select(o => o.Label));
        Click(panel, Button(panel, "Yes"));
        await PumpUntil(() => store.Answered.Count > 0);

        Assert.Equal(new AskAnswer(Key: "1"), store.Answered.Single().Answer);
        Assert.Equal((0, 0), (pane.Captures, pane.Presses));
    }

    // CB-585: Dismiss on the panel removes the card and answers nothing.
    [AvaloniaFact]
    public async Task DismissOnThePanelWithdrawsTheRequestAndAnswersNothing()
    {
        var (session, store, pane) = Make(request: AskSliceCFixtures.Approval(preview: new[] { "rm -rf build" }));
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Click(panel, Button(panel, "Dismiss"));
        await PumpUntil(() => store.Withdrawn.Count > 0);

        Assert.Empty(store.Answered);
        Assert.Equal((0, 0), (pane.Captures, pane.Presses));
    }

    // CB-568: the card for a teammate's request nobody heard. It says who it may be and leaves
    // the way to the terminal; there is no button, so there is nothing to press by mistake.
    [AvaloniaFact]
    public async Task ARequestWithNoOptionsShowsItsWordsAndNoButtons()
    {
        var (session, store, pane) = Make(request: new AskRequest("tm-wait-s1", "s1", "", AskRequest.PermissionKind, null,
            new ChatPrompt("A teammate is waiting for approval at the terminal", []),
            ["A teammate is waiting for approval at the terminal", "May be: tina, omar"], "h1", null) { KeyOnly = true, TerminalOnly = true });
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Assert.True(panel.FindControl<Border>("PromptBox")!.IsVisible);
        Assert.Equal("A teammate is waiting for approval at the terminal\nMay be: tina, omar", panel.FindControl<TextBlock>("PromptTitle")!.Text);
        Assert.False(panel.FindControl<ItemsControl>("PromptOptions")!.IsVisible);
        Assert.Null(panel.FindControl<ItemsControl>("PromptOptions")!.ItemsSource);
        var elsewhere = panel.FindControl<TextBlock>("PromptElsewhere")!;
        Assert.True(elsewhere.IsVisible);
        Assert.Equal("Answer in the terminal", elsewhere.Text);
        Assert.Equal((0, 0), (pane.Captures, pane.Presses));
        Assert.Empty(store.Answered);
    }

    [AvaloniaFact]
    public async Task ADenialWithAReasonCarriesItAsANote()
    {
        var (session, store, _) = Make(request: AskSliceCFixtures.Approval());
        await PumpUntil(() => session.Prompt is not null);
        var tell = session.Prompt!.Options.Single(o => o.FreeText);

        await session.AnswerFreeTextAsync(tell, "use rm -i");

        Assert.Equal(new AskAnswer(Key: "3", Note: "use rm -i"), store.Answered.Single().Answer);
    }

    [AvaloniaFact]
    public async Task TypedTextAnswersAQuestionsFreeTextRowAndItsDigitIsRefusedWithANote()
    {
        var (session, store, _) = Make();
        await PumpUntil(() => session.Prompt is not null);
        var typeRow = session.Prompt!.Options.Single(o => o.FreeText);

        await session.AnswerAsync(typeRow);
        Assert.Empty(store.Answered);
        Assert.Contains("Type your answer in the box, then send it.", Notes(session));

        await session.AnswerFreeTextAsync(typeRow, "green");
        Assert.Equal(new AskAnswer(Text: "green"), store.Answered.Single().Answer);
    }

    [AvaloniaFact]
    public async Task TextOnANonFreeTextOptionIsIgnoredAndBlankTextIsRefused()
    {
        var (session, store, _) = Make();
        await PumpUntil(() => session.Prompt is not null);

        await session.AnswerFreeTextAsync(session.Prompt!.Options[0], "green");
        await session.AnswerFreeTextAsync(session.Prompt.Options.Single(o => o.FreeText), "   ");

        Assert.Empty(store.Answered);
        Assert.Contains("That can't be answered that way. Nothing was pressed.", Notes(session));
    }

    [AvaloniaFact]
    public async Task ACommitAnswersAMultiSelectsCommit()
    {
        var (session, store, _) = Make(request: AskSliceCFixtures.Question(multi: true));
        await PumpUntil(() => session.Prompt is not null);

        await session.AnswerAsync(new ChatPromptOption(AskFormView.CommitKey, "Next"));

        Assert.Equal(new AskAnswer(Commit: true), store.Answered.Single().Answer);
    }

    [AvaloniaFact]
    public async Task TheNextStepReplacesThePromptAndClosingTakesItDownAllWithoutReadingTheScreen()
    {
        var (session, store, pane) = Make();
        await PumpUntil(() => session.Prompt is not null);
        var prompts = 0;
        session.PromptChanged += () => prompts++;

        store.Step(AskSliceCFixtures.Question(step: "h2", title: "Which size?"));
        await PumpUntil(() => session.Prompt?.Title == "Which size?");
        var afterStep = prompts;
        store.Step(AskSliceCFixtures.Question(step: "h2", title: "Which size?"));   // the same step again: nothing redrawn
        Assert.Equal(afterStep, prompts);

        store.Close("r1");
        await PumpUntil(() => session.Prompt is null);

        Assert.Null(session.Prompt);
        Assert.Equal(0, pane.Captures);
    }

    [AvaloniaFact]
    public async Task AnOtherSessionsRequestChangesNothingHere()
    {
        var (session, store, _) = Make(open: false, state: "idle");

        store.Open(AskSliceCFixtures.Question(id: "x", session: "someone-else"));
        Dispatcher.UIThread.RunJobs();

        Assert.Null(session.Prompt);
    }

    [AvaloniaTheory]
    [InlineData((int)AskOutcome.Changed, "That question had changed, so nothing was answered. Here is the current one.")]
    [InlineData((int)AskOutcome.NoEffect, "Couldn't answer that in the terminal.")]
    [InlineData((int)AskOutcome.Refused, "That can't be answered that way. Nothing was pressed.")]
    public async Task AnAnswerTheStoreDidNotTakeSaysSoAndKeepsTheQuestionOnShow(int outcome, string note)
    {
        var (session, store, _) = Make();
        store.NextOutcome = (AskOutcome)outcome;
        await PumpUntil(() => session.Prompt is not null);

        await session.AnswerAsync(session.Prompt!.Options[0]);

        Assert.Contains(note, Notes(session));
        Assert.Equal("Which colour?", session.Prompt!.Title);
    }

    [AvaloniaFact]
    public async Task ARequestThatClosesWhileTheSessionIsStillWaitingHandsBackToTheScreen()
    {
        var (session, store, pane) = Make(screen: AskFormFixtures.SingleSelectQ1);
        await PumpUntil(() => session.Prompt is not null);

        store.Close("r1");
        session.UpdateStatus(Status("waiting"));
        await PumpUntil(() => pane.Captures > 0);

        Assert.True(pane.Captures > 0);
    }

    [AvaloniaFact]
    public async Task WithRepliesOffTheAnswerIsNotSent()
    {
        OrbweaverSettings.ClaudeCodeReplyEnabled = false;
        var (session, store, _) = Make();
        await PumpUntil(() => session.Prompt is not null);

        await session.AnswerAsync(session.Prompt!.Options[0]);
        await session.AnswerFreeTextAsync(session.Prompt.Options.Single(o => o.FreeText), "x");

        Assert.Empty(store.Answered);
        Assert.Contains("Replying is off, so this can only be answered in the terminal.", Notes(session));
    }

    [AvaloniaFact]
    public async Task ADisposedSessionNoLongerListens()
    {
        var (session, store, _) = Make(open: false, state: "idle");
        session.Start();
        session.Dispose();

        store.Open(AskSliceCFixtures.Question());
        Dispatcher.UIThread.RunJobs();

        Assert.Null(session.Prompt);
        await Task.CompletedTask;
    }

    // A panel opened onto a session that is already waiting reads its prompt from the load, not
    // from a scan: that read goes to the store too.
    [AvaloniaFact]
    public async Task APanelOpenedOnAWaitingSessionShowsTheOpenRequestFromItsFirstLoad()
    {
        var store = new InMemoryAskRequests();
        var pane = new Pane();
        var transcript = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        System.IO.File.WriteAllText(transcript, "");
        try
        {
            var session = new LocalCliChatSession("s1", new SessionStatus
            {
                SessionId = "s1", Source = SessionSource.ClaudeCode, State = "waiting", Title = "", TmuxPane = "%1",
                TranscriptPath = transcript,
            })
            { Ask = store, Capture = pane.Capture, PressKey = pane.Press, ReadAnyRoute = pane.Capture };
            _toClean.Add("s1");
            store.Open(AskSliceCFixtures.Question());

            session.Start();
            await PumpUntil(() => session.Prompt is not null);

            Assert.Equal("Which colour?", session.Prompt!.Title);
            Assert.Equal(0, pane.Captures);
        }
        finally { System.IO.File.Delete(transcript); }
    }

    // ---- an approval a hook allow cannot answer (always-ask MCP tool) ----

    // A dialog in the structure of QA's real 2.1.348 capture (see tests/UnitTests/Fixtures/ask-dialog); the
    // value is a parameter so a test can show a dialog that is not this request's.
    private static string AlwaysAskDialog(string value) =>
        new string('─', 40) + "\n Tool use\n echo — Shout Tool: (MCP)\n" + new string('╌', 40) + $"\n text: \"{value}\"\n" + new string('╌', 40)
        + "\n About the echo — Shout Tool:\n │ Upper-cases text\n\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n\n tab to amend · esc to cancel\n";

    private static AskRequest AlwaysAsk() => AskSliceCFixtures.Approval(preview: new[] { "mcp__echo__shout", "text: abc" }) with
    {
        Tool = "mcp__echo__shout", TerminalOnly = true, McpServer = "echo",
        ToolInput = System.Text.Json.JsonDocument.Parse("{\"text\":\"abc\"}").RootElement.Clone(),
    };

    private sealed class KeyPane(string dialog)
    {
        public string Screen = dialog;
        public readonly List<string> Keys = new();
        public AskKeyAnswer.Seams Seams => new(
            _ => Task.FromResult<string?>(Screen),
            (_, k) => { Keys.Add(k); if (k == "Enter") Screen = "\n❯ \n"; return Task.FromResult(true); },
            _ => Task.FromResult<Func<Task>?>(() => Task.CompletedTask),
            Delay: _ => Task.CompletedTask);
    }

    [AvaloniaFact]
    public async Task YesOnAnAlwaysAskApprovalPressesEnterAtTheDialogAndWithdrawsTheRequest()
    {
        var keys = new KeyPane(AlwaysAskDialog("abc"));
        var (session, store, pane) = Make(request: AlwaysAsk(), keySeams: keys.Seams);
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Click(panel, Button(panel, "Yes"));
        await PumpUntil(() => store.Withdrawn.Count > 0);

        Assert.Equal(["Enter"], keys.Keys);
        Assert.Equal(["r1"], store.Withdrawn);
        Assert.Empty(store.Answered);                       // never written as an allow verdict
        Assert.Equal((0, 0, 0), (pane.Captures, pane.Presses, pane.Typed));   // not the screen path
    }

    [AvaloniaFact]
    public async Task YesOnADialogThatIsNotThisRequestsKeepsTheCardAndSaysToAnswerAtTheTerminal()
    {
        var keys = new KeyPane(AlwaysAskDialog("something else"));
        var (session, store, _) = Make(request: AlwaysAsk(), keySeams: keys.Seams);
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Click(panel, Button(panel, "Yes"));
        await PumpUntil(() => Notes(session).Any(n => n.Contains("terminal")));

        Assert.Empty(keys.Keys);
        Assert.Empty(store.Withdrawn);
        Assert.NotNull(store.OpenFor("s1"));
        Assert.Contains(Notes(session), n => n.Contains("Answer it at the terminal"));
    }

    [AvaloniaFact]
    public async Task NoOnAnAlwaysAskApprovalIsTheOrdinaryDenyThroughTheStoreWithNoKeyPressed()
    {
        var keys = new KeyPane(AlwaysAskDialog("abc"));
        var (session, store, _) = Make(request: AlwaysAsk(), keySeams: keys.Seams);
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Click(panel, Button(panel, "No"));
        await PumpUntil(() => store.Answered.Count > 0);

        Assert.Equal(new AskAnswer(Key: "2"), store.Answered.Single().Item3);
        Assert.Empty(keys.Keys);
        Assert.Empty(store.Withdrawn);
    }

    [AvaloniaFact]
    public async Task ControlYesOnAnOrdinaryApprovalStillAnswersTheStoreAndPressesNothing()
    {
        var keys = new KeyPane(AlwaysAskDialog("abc"));
        var (session, store, _) = Make(request: AskSliceCFixtures.Approval(), keySeams: keys.Seams);
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Click(panel, Button(panel, "Yes"));
        await PumpUntil(() => store.Answered.Count > 0);

        Assert.Equal(new AskAnswer(Key: "1"), store.Answered.Single().Item3);
        Assert.Empty(keys.Keys);
    }

    // ---- CB-568 rule 2d: a teammate that has stopped ----

    private static AskRequest StoppedTeammates() => AskPrompts.BuildTeammate("tm-1", "s1",
        new TeamMailbox.Request("1", "tina", "Bash", "toolu_1", "",
            System.Text.Json.JsonDocument.Parse("{\"command\":\"touch short.txt\"}").RootElement.Clone(), null, null),
        DateTimeOffset.UnixEpoch);

    // Its Yes presses nothing, reads nothing, and says so by name; the card stays for No. The control is the
    // same card for a teammate still running, whose Yes goes on to read the pane.
    [AvaloniaFact]
    public async Task YesForAStoppedTeammateSaysItHasStoppedByNameAndTheCardStays()
    {
        var captures = 0;
        var keys = new KeyPane("");
        var seams = keys.Seams with { Capture = st => { captures++; return keys.Seams.Capture(st); } };
        var (session, store, pane) = Make(request: StoppedTeammates(), keySeams: seams);
        store.Stopped = true;
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Click(panel, Button(panel, "Yes"));
        await PumpUntil(() => Notes(session).Any(n => n.Contains("stopped")));

        Assert.Contains("tina has stopped, so this can't run. Choose No to clear it.", Notes(session));
        Assert.Equal(0, captures);
        Assert.Empty(keys.Keys);
        Assert.Empty(store.Withdrawn);
        Assert.NotNull(store.OpenFor("s1"));
        Assert.Equal((0, 0), (pane.Captures, pane.Presses));

        store.Stopped = false;
        await PumpUntil(() => session.Prompt is not null);
        Click(panel, Button(panel, "Yes"));
        await PumpUntil(() => captures > 0);
        Assert.Empty(keys.Keys);   // nothing on that screen is tina's dialog
    }

    // CB-568, Rafaela's kill sequence at the desk panel with no store card: tina's dialog stands on the lead's screen
    // and the store has nothing open, so the panel shows the screen's buttons. Yes must name the stopped teammate and
    // press nothing; a live teammate's Yes still presses, and a No always does.
    private static readonly string TinasDialog = string.Join("\n",
        "  as instructed. Both agents have finished,", "  and nothing is pending.", "",
        new string('─', 45),
        " Bash command · from the tina agent",
        " Create empty short.txt in project directory", "",
        new string('╌', 45),
        " touch /private/tmp/cb568/dlg/proj/short.txt",
        new string('╌', 45), "",
        " Do you want to proceed?",
        " ❯ 1. Yes",
        "   2. Yes, and switch to auto mode · auto",
        "      mode handles these prompts for you",
        "   3. No", "",
        " tab to amend · esc to cancel") + "\n";

    [AvaloniaTheory]
    [InlineData(true, "Yes", null)]
    [InlineData(true, "No", "3")]
    [InlineData(false, "Yes", "1")]
    public async Task AYesOnAStoppedTeammatesDialogWithNoCardSaysSoAndPressesNothing(bool stopped, string label, string? key)
    {
        var (session, _, pane) = Make(open: false, screen: TinasDialog,
            teammates: new TeammateScreen.Seams(_ => false, lead => lead == "s1" ? ["tina", "omar"] : null,
                (lead, name) => stopped && lead == "s1" && name == "tina"));
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);

        Click(panel, Button(panel, label));
        await PumpUntil(() => pane.Presses > 0 || Notes(session).Any(n => n.Contains("stopped")));

        if (key is not null)
        {
            Assert.Equal([key], pane.Keys);
            return;
        }
        Assert.Contains("tina has stopped, so this can't run. Choose No to clear it.", Notes(session));
        Assert.Empty(pane.Keys);
        Assert.NotNull(session.Prompt);   // the buttons stay
    }

    // A screen that cannot be read for the check says nothing about whose the dialog is, so the key goes as it did
    // before the check: tmux's press, unverified, as always.
    [AvaloniaFact]
    public async Task AYesWhoseScreenCannotBeReadForTheCheckPressesAsBefore()
    {
        var (session, _, pane) = Make(open: false, screen: TinasDialog,
            teammates: new TeammateScreen.Seams(_ => false, _ => ["tina"], (_, _) => true));
        await PumpUntil(() => session.Prompt is not null);
        var panel = Panel(session);
        pane.Throws = true;

        Click(panel, Button(panel, "Yes"));
        await PumpUntil(() => pane.Presses > 0);

        Assert.Equal(["1"], pane.Keys);
    }
}
