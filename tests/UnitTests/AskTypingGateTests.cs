using Orbweaver;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-560 slice C: the typing check for a session whose questions and approvals reach the app
// through the hook. An open request is a dialog without reading the pane; a hook session with
// none open is never refused for how its pane looks, and everything the hook does not cover is
// still refused the way it was. A session without the hook is today's code (every control).
public class AskTypingGateTests
{
    private static SessionStatus Status(string state = "idle") =>
        new() { SessionId = "s1", Title = "t", State = state, SessionPid = Environment.ProcessId };

    private sealed class Pane
    {
        public string? Screen = ShortPaneFixtures.Rows3;   // reads as neither prompt nor dialog
        public bool Throw;
        public int Captures;
        public string? Record = "idle";
        public PaneGeometry? Geometry;
        public int Toggles;
        public int RecordReads;

        public Task<string?> Capture(SessionStatus _)
        {
            Captures++;
            return Throw ? throw new InvalidOperationException("tmux went away") : Task.FromResult(Screen);
        }

        public string? RecordOf(SessionStatus _) { RecordReads++; return Record; }

        // A hook session's allow needs a receipt: by default a transcript whose length can be read.
        public bool NoReceipt, ReceiptThrows;

        public PaneProbe Probe => new(
            _ => Task.FromResult(Geometry),
            _ => { Toggles++; return Task.FromResult(true); })
        {
            Receipt = NoReceipt ? null : new BlindSendReceipt.Seams(
                _ => ReceiptThrows ? throw new IOException("unreadable") : 0,
                (_, _) => [], _ => Task.CompletedTask, () => DateTimeOffset.UnixEpoch),
        };

        public Task<TypingVerdict> Judge(IAskRequests? ask, SessionStatus? status = null, bool probe = false) =>
            TypingGate.JudgeAsync(status ?? Status(), RecordOf, Capture, true, probe ? Probe : null, ask);
    }

    private static InMemoryAskRequests Hooked()
    {
        var store = new InMemoryAskRequests();
        store.MarkHooked("s1");
        return store;
    }

    // ---- an open request ----

    [Fact]
    public async Task AnOpenRequestRefusesAsADialogWithoutReadingAnything()
    {
        var store = Hooked();
        store.Open(AskSliceCFixtures.Question(title: "Which colour?"));
        var pane = new Pane { Screen = PaneFixtures.MacPromptAfterEsc };   // would read as a prompt

        var verdict = await pane.Judge(store);

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.DialogWhy("Which colour?"), verdict.Why);
        Assert.True(verdict.FromWaitingRecord);
        Assert.Equal(0, pane.Captures);
        Assert.Equal(0, pane.RecordReads);
    }

    [Fact]
    public async Task ControlTheSameSessionWithNoStoreIsReadOffItsScreen()
    {
        var pane = new Pane { Screen = PaneFixtures.MacPromptAfterEsc };

        Assert.True((await pane.Judge(null)).Allowed);
        Assert.Equal(1, pane.Captures);
    }

    [Fact]
    public async Task AnOpenRequestOnAnotherSessionDoesNotRefuse()
    {
        var store = Hooked();
        store.Open(AskSliceCFixtures.Question(session: "other"));

        Assert.True((await new Pane { Screen = PaneFixtures.MacPromptAfterEsc }.Judge(store)).Allowed);
    }

    [Fact]
    public void ALongTitleIsClippedInTheRefusal()
    {
        var why = TypingGate.AskOpenWhy(AskSliceCFixtures.Question(title: new string('x', 400)));

        Assert.StartsWith(TypingGate.DialogWhy(new string('x', 120)), why);
        Assert.EndsWith("…", why);
        Assert.True(why.Length < 200);
    }

    [Fact]
    public async Task AnOpenRequestRefusesTheGuardedSendWithNoReadWiredAtAll()
    {
        var store = Hooked();
        store.Open(AskSliceCFixtures.Approval());
        var typed = new List<string>();

        var (ok, refusal, _) = await TypingGate.GuardedTypeAsync(Status(), "hi",
            (_, t) => { typed.Add(t); return Task.FromResult(true); }, null, null, null, ask: store);

        Assert.False(ok);
        Assert.StartsWith(TypingGate.DialogWhy("Bash"), refusal);
        Assert.Empty(typed);
    }

    [Fact]
    public async Task ControlGuardedSendWithNoRequestTypes()
    {
        var typed = new List<string>();

        var (ok, refusal, _) = await TypingGate.GuardedTypeAsync(Status(), "hi",
            (_, t) => { typed.Add(t); return Task.FromResult(true); }, null, null, null, ask: Hooked());

        Assert.True(ok);
        Assert.Null(refusal);
        Assert.Equal(new[] { "hi" }, typed);
    }

    // ---- a hook session with none open: the pane's looks are never the reason ----

    [Fact]
    public async Task AHookSessionIsTypedIntoOnAScreenThatReadsAsNothing()
    {
        var pane = new Pane { Geometry = new PaneGeometry(40, 20, 1, false) };

        var verdict = await pane.Judge(Hooked(), probe: true);

        Assert.True(verdict.Allowed);
        Assert.Contains("hook=answers", verdict.Diagnostic);
        Assert.True(verdict.Blind);
    }

    [Fact]
    public async Task ControlTheSameScreenWithoutTheHookIsRefusedAsUnreadable()
    {
        var verdict = await new Pane().Judge(new InMemoryAskRequests());

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
    }

    [Fact]
    public async Task AHookSessionOnATallPaneIsAllowedWithItsSizeLogged()
    {
        var pane = new Pane { Geometry = new PaneGeometry(79, 38, 1, false) };

        var verdict = await pane.Judge(Hooked(), probe: true);

        Assert.True(verdict.Allowed);
        Assert.Contains("pane=79x38", verdict.Diagnostic);
        Assert.Equal(0, pane.Toggles);
    }

    [Fact]
    public async Task AHookSessionOnATwoRowPaneInACrowdedWindowIsAllowedAndNeverZoomed()
    {
        var pane = new Pane { Record = null, Geometry = new PaneGeometry(55, 2, 0, false, 4) };

        var verdict = await TypingGate.JudgeWithWaitAsync(Status(), pane.RecordOf, pane.Capture, true,
            _ => Task.CompletedTask, pane.Probe, null, Hooked());

        Assert.True(verdict.Allowed);
        Assert.Equal(0, pane.Toggles);
    }

    [Fact]
    public async Task ControlTheSameTwoRowPaneWithoutTheHookIsZoomed()
    {
        var pane = new Pane { Record = null, Geometry = new PaneGeometry(55, 2, 0, false, 4) };

        await TypingGate.JudgeWithWaitAsync(Status(), pane.RecordOf, pane.Capture, true,
            _ => Task.CompletedTask, pane.Probe, null, new InMemoryAskRequests());

        Assert.True(pane.Toggles > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedCaptureIsRefusedForAHookSessionToo(bool throws)
    {
        var pane = new Pane { Throw = throws, Screen = null, Geometry = new PaneGeometry(79, 3, 1, false) };

        var verdict = await pane.Judge(Hooked(), probe: true);

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.DoesNotContain("hook=answers", verdict.Diagnostic);
    }

    // Side by side: a capture that works on a small pane and shows no prompt box is allowed, and
    // one that fails on the same pane is not.
    [Fact]
    public async Task ASmallPaneThatCapturesIsAllowedWhereOneThatFailsToCaptureIsNot()
    {
        var geometry = new PaneGeometry(40, 3, 1, false);

        Assert.True((await new Pane { Geometry = geometry, Record = "idle" }.Judge(Hooked(), probe: true)).Allowed);
        Assert.False((await new Pane { Geometry = geometry, Record = "idle", Screen = null }.Judge(Hooked(), probe: true)).Allowed);
    }

    [Fact]
    public async Task AFailedCaptureIsRetriedWithinTheWindowBeforeItRefuses()
    {
        var pane = new Pane { Screen = null };
        var waits = new List<TimeSpan>();

        var verdict = await TypingGate.JudgeWithWaitAsync(Status(), pane.RecordOf, pane.Capture, true,
            t => { waits.Add(t); return Task.CompletedTask; }, null, null, Hooked());

        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.Equal(TypingGate.RetryWindow, TimeSpan.FromTicks(waits.Sum(w => w.Ticks)));
        Assert.True(pane.Captures > 1);
    }

    // Measured by QA: a teammate's question or approval fires no hook (so no request opens), but Claude Code's
    // own record for the lead reads "waiting" while it is up. A background subagent's approval does fire the
    // hook, and the record stays "busy": there the open request is what refuses typing.
    [Fact]
    public async Task ATeammatesFormIsRefusedByTheWaitingRecordWithNoRequestOpenAndASubagentsByTheRequestWithABusyRecord()
    {
        var teammate = await new Pane { Record = "waiting", Screen = "x" }.Judge(Hooked(), probe: true);
        Assert.Equal(TypingGate.WaitingWhy, teammate.Why);

        var store = Hooked();
        store.Open(AskSliceCFixtures.Approval());
        var subagent = new Pane { Record = "busy", Screen = PaneFixtures.MacPromptAfterEsc };
        var verdict = await subagent.Judge(store, probe: true);

        Assert.False(verdict.Allowed);
        Assert.StartsWith(TypingGate.DialogWhy("").TrimEnd('…', ' ', '"', '\''), verdict.Why.Substring(0, Math.Min(verdict.Why.Length, TypingGate.DialogWhy("").Length)));
        Assert.Equal(0, subagent.Captures);
    }

    [Fact]
    public async Task AHookSessionWithNoProbeCannotBeAllowedBlindBecauseNothingWouldConfirmTheSend()
    {
        var verdict = await new Pane().Judge(Hooked());

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.Contains("probe=none", verdict.Diagnostic);
    }

    // An answer written but not yet taken: OpenFor leaves it out, the dialog is still up, and a background
    // subagent's record says "busy". AllOpenFor still has it, so typing is refused.
    private sealed class WrittenNotTakenStore : IAskRequests
    {
        public AskRequest? OpenFor(string sessionId) => null;
        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => new[] { AskSliceCFixtures.Approval() };
        public bool Answers(string sessionId, DateTimeOffset processStart) => true;
        public void Withdraw(string requestId) { }
        public void Refresh() { }
        public bool JustLetGo(string sessionId) => false;
        public event Action<string>? Changed { add { } remove { } }
        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer) => Task.FromResult(AskOutcome.Refused);
    }

    [Fact]
    public async Task ARequestWhoseAnswerIsWrittenButNotTakenStillRefusesTypingWhereOpenForAloneWouldNot()
    {
        var store = new WrittenNotTakenStore();
        Assert.Null(store.OpenFor("s1"));
        var pane = new Pane { Record = "busy", Screen = PaneFixtures.MacPromptAfterEsc };

        var verdict = await pane.Judge(store, probe: true);
        var guarded = await TypingGate.GuardedTypeAsync(Status(), "hi", (_, _) => Task.FromResult(true), pane.RecordOf, pane.Capture, _ => true, ask: store);

        Assert.False(verdict.Allowed);
        Assert.False(guarded.Typed);
        Assert.Equal(0, pane.Captures);
    }

    [Fact]
    public async Task AHookSessionWhoseProbeCarriesNoReceiptIsRefusedAndTheTextKept()
    {
        var geometry = new PaneGeometry(40, 3, 1, false);

        var verdict = await new Pane { Geometry = geometry, NoReceipt = true }.Judge(Hooked(), probe: true);

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.Contains("receipt=none", verdict.Diagnostic);
    }

    [Fact]
    public async Task AHookSessionOnATallPaneWhoseProbeCarriesNoReceiptIsRefusedOnTheBlindPath()
    {
        var verdict = await new Pane { Geometry = new PaneGeometry(80, 24, 1, false), NoReceipt = true }.Judge(Hooked(), probe: true);

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.Contains("hook=answers receipt=none", verdict.Diagnostic);
    }

    [Fact]
    public async Task AHookSessionWhoseTranscriptCannotBeReadIsRefusedWhereOneWithAMissingFileIsAllowed()
    {
        var geometry = new PaneGeometry(40, 3, 1, false);

        var unreadable = await new Pane { Geometry = geometry, ReceiptThrows = true }.Judge(Hooked(), probe: true);
        var fresh = await new Pane { Geometry = geometry }.Judge(Hooked(), probe: true);   // length 0: a file not there yet

        Assert.False(unreadable.Allowed);
        Assert.Contains("receipt=none", unreadable.Diagnostic);
        Assert.True(fresh.Allowed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ControlAFailedCaptureWithoutTheHookStillRefuses(bool throws)
    {
        var verdict = await new Pane { Throw = throws, Screen = null }.Judge(new InMemoryAskRequests());

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
    }

    // ---- what the hook does not cover is still refused ----

    [Fact]
    public async Task AWaitingRecordStillRefusesAHookSession()
    {
        var verdict = await new Pane { Record = "waiting" }.Judge(Hooked());

        Assert.Equal(TypingGate.WaitingWhy, verdict.Why);
    }

    [Fact]
    public async Task ADialogOnTheScreenStillRefusesAHookSession()
    {
        var verdict = await new Pane { Screen = PaneFixtures.MiniExitDialog }.Judge(Hooked());

        Assert.False(verdict.Allowed);
        Assert.StartsWith("it is showing a dialog", verdict.Why);
    }

    [Fact]
    public async Task AHookStateOfWaitingWithNoRecordStillRefusesAnUnreadablePane()
    {
        var verdict = await new Pane { Record = null, Geometry = new PaneGeometry(40, 20, 1, false) }.Judge(Hooked(), Status("waiting"), probe: true);

        Assert.Equal(TypingGate.HookWaitingWhy, verdict.Why);
    }

    [Fact]
    public async Task AVisibleDialogMarkOnAShortPaneStillRefusesAHookSession()
    {
        var pane = new Pane { Screen = ShortScreenFixtures.Screens["dlg-permission-h1"], Geometry = new PaneGeometry(100, 1, 1, false, 1) };

        var verdict = await pane.Judge(Hooked(), probe: true);

        Assert.Equal(TypingGate.ShortDialogWhy, verdict.Why);
    }

    // ---- JudgeBlind, the new rule on its own ----

    [Theory]
    [InlineData(2, 4, null, "Allow")]
    [InlineData(2, 4, "waiting", "Refuse")]
    [InlineData(40, 1, null, "Allow")]
    public void JudgeBlindAllowsAHookSessionAndNeverZooms(int height, int panes, string? hook, string call)
    {
        var (got, _) = TypingGate.JudgeBlind(SessionSource.ClaudeCode, null, hook, null,
            new PaneGeometry(55, height, 0, false, panes), latched: false, answersThroughHook: true);

        Assert.Equal(call, got.ToString());
    }

    [Fact]
    public void JudgeBlindWithoutTheHookStillZoomsTheSameCorner()
    {
        var (got, _) = TypingGate.JudgeBlind(SessionSource.ClaudeCode, null, null, null,
            new PaneGeometry(55, 2, 0, false, 4), latched: false);

        Assert.Equal(BlindCall.Zoom, got);
    }

    [Fact]
    public void JudgeBlindStillRefusesALatchedHookSession()
    {
        var (got, why) = TypingGate.JudgeBlind(SessionSource.ClaudeCode, "idle", null, null,
            new PaneGeometry(55, 2, 0, false, 4), latched: true, answersThroughHook: true);

        Assert.Equal((BlindCall.Refuse, TypingGate.LatchedWhy), (got, why));
    }

    // ---- the marks read at every pane size, and the new ones (CB-560, from the code, not captures) ----

    [Theory]
    [InlineData("❯ No", "yesno")]
    [InlineData("  ❯ Yes  ", "yesno")]
    [InlineData("esc to cancel", "hint")]
    [InlineData("Esc to cancel", "hint")]
    [InlineData("Enter to confirm", "hint")]
    [InlineData("Press enter to continue or esc to close.", null)]
    [InlineData("❯ Not yet, thanks", null)]
    [InlineData("❯ Yesterday", null)]
    [InlineData("No", null)]
    public void TheUnnumberedDialogAndAWrappedHintAreMarksAndTheirControlsAreNot(string line, string? mark) =>
        Assert.Equal(mark, PaneScreen.ShortDialogEvidence([line]));

    [Theory]
    [InlineData("❯ No")]
    [InlineData("esc to cancel")]
    public async Task AHookSessionOnATallPaneShowingAWrappedDialogIsStillRefused(string row)
    {
        var pane = new Pane { Screen = "some text the reader cannot place\n" + row, Geometry = new PaneGeometry(30, 30, 1, false) };

        var verdict = await pane.Judge(Hooked(), probe: true);

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.ShortDialogWhy, verdict.Why);
        Assert.Equal(0, pane.Toggles);
    }

    [Fact]
    public async Task AHookSessionReadsTheMarksOnATallPaneToo()
    {
        var verdict = await new Pane { Screen = "x\n❯ No", Geometry = new PaneGeometry(40, 20, 1, false) }.Judge(Hooked(), probe: true);

        Assert.Equal(TypingGate.ShortDialogWhy, verdict.Why);
    }

    [Fact]
    public async Task AHookSessionWithALatchedBlindSendIsRefusedAtAnySize()
    {
        var status = new SessionStatus
        {
            SessionId = "s1", Title = "t", State = "idle", Source = SessionSource.ClaudeCode, SessionPid = Environment.ProcessId,
            TmuxPane = "%" + Guid.NewGuid().ToString("N")[..8], TmuxSocket = "/tmp/s",
        };
        var seams = new BlindSendReceipt.Seams(_ => 0, (_, _) => [], _ => Task.CompletedTask, () => DateTimeOffset.UnixEpoch);
        Assert.False(await BlindSendReceipt.AwaitAsync(status, "never arrives", 0, seams));   // sets the latch
        var probe = new PaneProbe(_ => Task.FromResult<PaneGeometry?>(new PaneGeometry(80, 30, 1, false)), _ => Task.FromResult(true)) { Receipt = seams };

        var verdict = await TypingGate.JudgeAsync(status, _ => "idle", _ => Task.FromResult<string?>(ShortPaneFixtures.Rows3), true, probe, Hooked());

        Assert.Equal(TypingGate.LatchedWhy, verdict.Why);
        BlindSendReceipt.Clear(status);
    }

    // ---- a teammate's question: a form on the lead's pane the hook never reported ----
    // Made-up text in the shape QA measured: a numbered form in a narrow pane with its footer cut.

    private const string NarrowForm = "Which fruit should I pick today for the jam?\n❯ 1. Apple\n↑ 12 more lines\nesc to cancel";

    [Fact]
    public async Task ANarrowCutFormIsRefusedForAHookSessionWithNoOpenRequestWhenTheRecordSaysWaiting()
    {
        var pane = new Pane { Record = "waiting", Screen = NarrowForm, Geometry = new PaneGeometry(24, 23, 1, false) };

        Assert.Equal(TypingGate.WaitingWhy, (await pane.Judge(Hooked(), probe: true)).Why);
    }

    [Fact]
    public async Task TheSameFormIsStillRefusedWithNoWaitingRecord()
    {
        var pane = new Pane { Record = "idle", Screen = NarrowForm, Geometry = new PaneGeometry(24, 23, 1, false) };

        var verdict = await pane.Judge(Hooked(), probe: true);

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.ShortDialogWhy, verdict.Why);
        Assert.Contains("marks=option", verdict.Diagnostic);
    }

    [Fact]
    public async Task AnIdleSmallPaneIsAllowedForTheSameSession()
    {
        var pane = new Pane { Record = "idle", Screen = ShortPaneFixtures.Rows3, Geometry = new PaneGeometry(24, 23, 1, false) };

        var verdict = await pane.Judge(Hooked(), probe: true);

        Assert.True(verdict.Allowed);
        Assert.Contains("marks=none", verdict.Diagnostic);
    }

    // ---- the marker must be newer than the session's own process ----

    [Fact]
    public async Task AStaleMarkerGetsTodaysTypingRules()
    {
        var store = new InMemoryAskRequests();
        store.MarkHooked("s1", DateTimeOffset.UtcNow.AddDays(-30));   // an earlier run of this session id
        var geometry = new PaneGeometry(40, 20, 1, false);

        var stale = await new Pane { Geometry = geometry }.Judge(store, probe: true);
        var fresh = await new Pane { Geometry = geometry }.Judge(Hooked(), probe: true);

        Assert.False(stale.Allowed);
        Assert.Equal(TypingGate.UnreadableWhy, stale.Why);   // exactly what a session without the hook gets
        Assert.True(fresh.Allowed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]   // a pid that is not running
    public void NoReadableProcessStartMeansNotAnswering(int pid)
    {
        var status = Status();
        status.SessionPid = pid;

        Assert.False(TypingGate.HookAnswers(Hooked(), status));
    }

    [Fact]
    public void NoSessionIdNoStoreOrAProcessThatIsRunningDecideAsExpected()
    {
        var unnamed = Status();
        unnamed.SessionId = "";

        Assert.False(TypingGate.HookAnswers(Hooked(), unnamed));
        Assert.False(TypingGate.HookAnswers(null, Status()));
        Assert.True(TypingGate.HookAnswers(Hooked(), Status()));
    }

    [Fact]
    public async Task AfterASubagentsRequestIsLetGoTheGateStillRefusesWhileTheRecordSaysWaitingEvenOnASmallPane()
    {
        // The store holds nothing for it (OpenFor and AllOpenFor are empty), so the refusal can only
        // come from the session record: the subagent's dialog is on the terminal's screen.
        var store = Hooked();
        Assert.Empty(store.AllOpenFor("s1"));
        var pane = new Pane { Record = "waiting", Geometry = new PaneGeometry(40, 8, 1, false), Screen = PaneFixtures.MacPromptAfterEsc };
        var verdict = await pane.Judge(store, probe: true);
        Assert.False(verdict.Allowed);
    }

    // ---- a request the store just let go: its dialog may be up before anything says so

    public static IEnumerable<object[]> PaneSizes() => new[]
    {
        new object[] { 79, 38 },   // wide and tall
        new object[] { 12, 23 },   // narrow, as in the measured capture
        new object[] { 80, 2 },    // short
    };

    [Theory]
    [MemberData(nameof(PaneSizes))]
    public async Task JustAfterARequestIsLetGoTypingIsRefusedAtAnyPaneSizeWithTheRecordStillBusy(int cols, int rows)
    {
        var store = Hooked();
        store.LetGo.Add("s1");
        var pane = new Pane { Record = "busy", Geometry = new PaneGeometry(cols, rows, 1, false), Screen = PaneFixtures.MacPromptAfterEsc };

        var verdict = await pane.Judge(store, probe: true);

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.LetGoWhy, verdict.Why);
        Assert.False(verdict.FromWaitingRecord);     // not final: it clears by itself
        Assert.Equal(0, pane.Captures);              // refused before the screen is read
        Assert.Equal(0, pane.RecordReads);
        Assert.Equal(0, pane.Toggles);
    }

    [Theory]
    [MemberData(nameof(PaneSizes))]
    public async Task TheGuardedPathAndTheWaitingPathRefuseToo(int cols, int rows)
    {
        var store = Hooked();
        store.LetGo.Add("s1");
        var pane = new Pane { Record = "busy", Geometry = new PaneGeometry(cols, rows, 1, false), Screen = PaneFixtures.MacPromptAfterEsc };
        var typed = new List<string>();

        var waited = await TypingGate.JudgeWithWaitAsync(Status(), pane.RecordOf, pane.Capture, true, _ => Task.CompletedTask, pane.Probe, ask: store);
        var (ok, refusal, _) = await TypingGate.GuardedTypeAsync(Status(), "hi", (_, t) => { typed.Add(t); return Task.FromResult(true); },
            null, null, null, ask: store);
        var (ok2, refusal2, _) = await TypingGate.GuardedTypeAsync(Status(), "hi", (_, t) => { typed.Add(t); return Task.FromResult(true); },
            pane.RecordOf, pane.Capture, _ => true, delay: _ => Task.CompletedTask, ask: store);

        Assert.False(waited.Allowed);
        Assert.False(ok); Assert.Equal(TypingGate.LetGoWhy, refusal);     // neither read wired
        Assert.False(ok2); Assert.Equal(TypingGate.LetGoWhy, refusal2);
        Assert.Empty(typed);
    }

    [Fact]
    public async Task OnceTheWindowHasPassedTypingIsAllowedAgainOnANormalPrompt()
    {
        var store = Hooked();
        store.LetGo.Add("s1");
        var pane = new Pane { Record = "busy", Geometry = new PaneGeometry(79, 38, 1, false), Screen = PaneFixtures.MacPromptAfterEsc };
        Assert.False((await pane.Judge(store, probe: true)).Allowed);
        store.LetGo.Clear();
        Assert.True((await pane.Judge(store, probe: true)).Allowed);
    }

    [Fact]
    public async Task AnotherSessionIsNotAffectedAndTheSameNarrowPaneWithNoLetGoIsAllowedAsBefore()
    {
        var store = Hooked();
        store.LetGo.Add("some-other-session");
        var pane = new Pane { Geometry = new PaneGeometry(12, 23, 1, false) };
        Assert.True((await pane.Judge(store, probe: true)).Allowed);     // the control
    }
}
