using System.Reflection;
using Orbweaver;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-554 reopened: a pane too short to draw Claude Code's prompt box is typed into without
// the box being seen (TypingGate.JudgeBlind), and the send is confirmed against the
// transcript (BlindSendReceipt). Nobody is ever told to resize, zoom or touch a terminal.
public class BlindTypingGateTests
{
    // ---- the dialog marks a short screen still shows ------------------------------------

    // Every capture, every height, against the table in PaneScreen.ShortDialogEvidence's
    // comment. The `none` cells for dialogs are pinned too, so a Claude Code that starts (or
    // stops) drawing a mark at that height shows up here.
    public static TheoryData<string, string?> MarkTable()
    {
        var data = new TheoryData<string, string?>();
        foreach (var h in Enumerable.Range(1, 7))
        {
            data.Add($"idle-h{h}", null);
            data.Add($"idle-list-h{h}", null);
            data.Add($"dlg-permission-h{h}", h == 2 ? "hint" : "option");
            data.Add($"dlg-model-h{h}", h == 1 ? "option" : h == 2 ? null : "rule");
            foreach (var d in new[] { "permissions", "config", "status", "mobile" })
                data.Add($"dlg-{d}-h{h}", h <= 2 ? null : "rule");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(MarkTable))]
    public void EveryRealShortScreenReadsAsMeasured(string capture, string? mark) =>
        Assert.Equal(mark, PaneScreen.ShortDialogEvidence(Lines(ShortScreenFixtures.Screens[capture])));

    [Fact]
    public void EveryFixtureIsInTheTable() =>
        Assert.Equal(ShortScreenFixtures.Screens.Keys.Order(), MarkTable().Select(r => (string)r[0]).Order());

    [Theory]
    [InlineData("↓ 1 more line", "more")]
    [InlineData("  ↑ 12 more lines", "more")]
    [InlineData("↑ more lines", null)]
    [InlineData("↑ 3 lines", null)]
    [InlineData("↑", null)]
    [InlineData("❯ 10. Something", "option")]
    [InlineData("❯ 1.", null)]
    [InlineData("❯ x. no", null)]
    [InlineData("❯ hello", null)]
    [InlineData("Enter to confirm · Esc to cancel", "hint")]
    [InlineData("Press enter to continue or esc to close.", null)]
    [InlineData("✻ Brewed for 2s · done 1:01 PM", null)]
    [InlineData("▔▔▔▔", null)]
    [InlineData("▔▔▔▔▔", "rule")]
    [InlineData("", null)]
    public void TheMarksAreNarrow(string line, string? mark) =>
        Assert.Equal(mark, PaneScreen.ShortDialogEvidence([line]));

    private static string[] Lines(string screen) => ChatTranscript.ScreenLines(screen).ToArray();

    // ---- JudgeBlind, one case per row ------------------------------------------------------

    private static readonly PaneGeometry Three = new(100, 3, 1, false, 1);

    [Theory]
    [InlineData(SessionSource.ClaudeCode, "waiting", "idle", null, 3, 1, false, "Refuse", TypingGate.WaitingWhy)]
    [InlineData(SessionSource.ClaudeCode, "idle", "idle", "rule", 3, 1, false, "Refuse", TypingGate.ShortDialogWhy)]
    [InlineData(SessionSource.ClaudeCode, null, "idle", "option", 1, 1, false, "Refuse", TypingGate.ShortDialogWhy)]
    [InlineData(SessionSource.ClaudeCode, "idle", "idle", null, 3, 1, true, "Refuse", TypingGate.LatchedWhy)]
    [InlineData(SessionSource.Codex, null, "generating", null, 3, 1, false, "Refuse", TypingGate.WorkingWhy)]
    [InlineData(SessionSource.Grok, null, "working", null, 3, 1, false, "Refuse", TypingGate.WorkingWhy)]
    [InlineData(SessionSource.ClaudeCode, "idle", "generating", null, 3, 1, false, "Allow", null)]
    [InlineData(SessionSource.ClaudeCode, "busy", "waiting", null, 1, 8, false, "Allow", null)]
    [InlineData(SessionSource.ClaudeCode, null, "waiting", null, 3, 1, false, "Refuse", TypingGate.HookWaitingWhy)]
    [InlineData(SessionSource.ClaudeCode, null, "idle", null, 2, 8, false, "Zoom", null)]
    [InlineData(SessionSource.ClaudeCode, null, "idle", null, 1, 2, false, "Zoom", null)]
    [InlineData(SessionSource.ClaudeCode, null, "idle", null, 2, 1, false, "Allow", null)]
    [InlineData(SessionSource.ClaudeCode, null, "idle", null, 3, 8, false, "Allow", null)]
    [InlineData(SessionSource.Codex, null, "idle", null, 5, 1, false, "Allow", null)]
    public void TheBlindTableDecides(
        SessionSource source, string? record, string hook, string? mark, int rows, int panes, bool latched,
        string call, string? why) =>
        Assert.Equal((Enum.Parse<BlindCall>(call), why), TypingGate.JudgeBlind(source, record, hook, mark, Three with { Height = rows, Panes = panes }, latched));

    // A record that says `waiting` wins over a clean screen; a mark wins over a record that
    // says `idle`; no record is not a record saying `idle`.
    [Fact]
    public void TheOrderOfTheRowsIsTheRule()
    {
        Assert.Equal(BlindCall.Refuse, TypingGate.JudgeBlind(SessionSource.ClaudeCode, "waiting", "idle", null, Three, false).Call);
        Assert.Equal(BlindCall.Refuse, TypingGate.JudgeBlind(SessionSource.ClaudeCode, "idle", "idle", "hint", Three, false).Call);
        Assert.Equal(BlindCall.Allow, TypingGate.JudgeBlind(SessionSource.ClaudeCode, "idle", "waiting", null, Three, false).Call);
        Assert.Equal(BlindCall.Refuse, TypingGate.JudgeBlind(SessionSource.ClaudeCode, null, "waiting", null, Three, false).Call);
    }

    // ---- the gate, end to end, with a fake tmux and a fake transcript -------------------------

    private sealed class Pane
    {
        public readonly SessionStatus Status = new()
        {
            Title = "blind", TmuxPane = "%" + Guid.NewGuid().ToString("N")[..8], TmuxSocket = "/tmp/s",
            Source = SessionSource.ClaudeCode,
        };
        public PaneGeometry Geometry = new(100, 3, 1, false, 1);
        public string Screen = ShortScreenFixtures.Screens["idle-h3"];
        public string? Record = "idle";
        public int Toggles;

        // The transcript: rows appended by "Claude Code"; its length is the row count.
        public readonly List<string> Rows = [];
        public bool TranscriptMissing;
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public readonly List<TimeSpan> Waits = [];
        public Func<string, string?>? OnTyped;

        public BlindSendReceipt.Seams Receipt => new(
            _ => TranscriptMissing ? null : Rows.Count,
            (_, from) => Rows.Skip((int)from).ToArray(),
            t => { Waits.Add(t); Now += t; return Task.CompletedTask; },
            () => Now);

        public PaneProbe Probe => new(
            _ => Task.FromResult<PaneGeometry?>(Geometry),
            _ => { Toggles++; return Task.FromResult(true); })
        { Receipt = Receipt };

        public Task<string?> Capture(SessionStatus _) => Task.FromResult<string?>(Screen);

        public Task<(bool Typed, string? Refusal, string? Diagnostic)> Send(string text = "hello there", List<(string, string)>? log = null) =>
            TypingGate.GuardedTypeAsync(Status, text,
                (_, typed) =>
                {
                    if (OnTyped?.Invoke(typed) is { } row) Rows.Add(row);
                    return Task.FromResult(true);
                },
                _ => Record, Capture, null, null,
                log is null ? null : (w, d) => log.Add((w, d)), "t", _ => Task.CompletedTask, Probe);
    }

    private static string HumanRow(string text) =>
        System.Text.Json.JsonSerializer.Serialize(new { type = "user", origin = new { kind = "human" }, message = new { role = "user", content = text } });

    [Fact]
    public async Task AnAttachedThreeRowPaneAtItsPromptIsTypedIntoAndConfirmed()
    {
        var pane = new Pane { OnTyped = HumanRow };
        var log = new List<(string, string)>();

        var (typed, refusal, _) = await pane.Send(log: log);

        Assert.True(typed);
        Assert.Null(refusal);
        Assert.Equal(0, pane.Toggles);
        Assert.Empty(pane.Waits);   // the row was there on the first look
        Assert.Contains(log, l => l.Item1 == "blind-send" && l.Item2.StartsWith("confirmed ", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Item1 == "blind-arm" && l.Item2.EndsWith("panes=1 record=idle hook=idle marks=none -> allowed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASendThatNeverArrivesSaysSoAfterTheWindowAndLatchesThePane()
    {
        var pane = new Pane();   // nothing is ever written: history search ate it

        var (typed, refusal, _) = await pane.Send();

        Assert.False(typed);
        Assert.Equal(TypingGate.UnconfirmedWhy, refusal);
        Assert.Equal(BlindSendReceipt.Window, TimeSpan.FromTicks(pane.Waits.Sum(w => w.Ticks)));
        Assert.All(pane.Waits, w => Assert.Equal(BlindSendReceipt.Poll, w));

        // The next send is refused before a key, because Enter would submit the recalled prompt.
        var typedAgain = 0;
        var (second, why, _) = await TypingGate.GuardedTypeAsync(pane.Status, "again",
            (_, _) => { typedAgain++; return Task.FromResult(true); },
            _ => pane.Record, pane.Capture, null, null, null, "t", _ => Task.CompletedTask, pane.Probe);
        Assert.False(second);
        Assert.Equal(TypingGate.LatchedWhy, why);
        Assert.Equal(0, typedAgain);
    }

    [Fact]
    public async Task TheLatchLetsGoWhenTheTranscriptMoves()
    {
        var pane = new Pane();
        await pane.Send();
        Assert.True(BlindSendReceipt.IsLatched(pane.Status, pane.Receipt));

        pane.Rows.Add("""{"type":"assistant"}""");

        Assert.False(BlindSendReceipt.IsLatched(pane.Status, pane.Receipt));
        Assert.False(BlindSendReceipt.IsLatched(pane.Status, pane.Receipt));   // and stays gone
    }

    [Fact]
    public async Task TheLatchLetsGoAfterAMinute()
    {
        var pane = new Pane();
        await pane.Send();

        pane.Now += BlindSendReceipt.LatchFor - TimeSpan.FromSeconds(1);
        Assert.True(BlindSendReceipt.IsLatched(pane.Status, pane.Receipt));
        pane.Now += TimeSpan.FromSeconds(1);
        Assert.False(BlindSendReceipt.IsLatched(pane.Status, pane.Receipt));
    }

    [Fact]
    public async Task TheLatchLetsGoWhenThePaneIsNextReadAsAPrompt()
    {
        var pane = new Pane();
        await pane.Send();

        pane.Geometry = new PaneGeometry(100, 12, 1, false, 1);
        pane.Screen = ShortPaneFixtures.Rows9;
        pane.OnTyped = HumanRow;
        Assert.True((await pane.Send()).Typed);

        Assert.False(BlindSendReceipt.IsLatched(pane.Status, pane.Receipt));
    }

    [Fact]
    public async Task AConfirmedSendClearsTheLatchItself()
    {
        var pane = new Pane();
        await pane.Send();
        pane.Now += BlindSendReceipt.LatchFor;   // let the first latch go, so the next send is typed
        pane.OnTyped = HumanRow;

        Assert.True((await pane.Send()).Typed);
        Assert.False(BlindSendReceipt.IsLatched(pane.Status, pane.Receipt));
    }

    [Fact]
    public async Task ASendToABusySessionIsConfirmedByItsEnqueue()
    {
        var pane = new Pane { OnTyped = t => System.Text.Json.JsonSerializer.Serialize(new { type = "queue-operation", operation = "enqueue", content = t }) };

        Assert.True((await pane.Send()).Typed);
    }

    [Fact]
    public async Task WithNoTranscriptToWatchABlindSendCountsAsTaken()
    {
        var pane = new Pane { TranscriptMissing = true };

        var (typed, refusal, _) = await pane.Send();

        Assert.True(typed);
        Assert.Null(refusal);
        Assert.Empty(pane.Waits);
    }

    [Fact]
    public async Task ATypeThatFailsIsTheOrdinaryFailureAndWaitsForNoReceipt()
    {
        var pane = new Pane();

        var result = await TypingGate.GuardedTypeAsync(pane.Status, "x", (_, _) => Task.FromResult(false),
            _ => pane.Record, pane.Capture, null, null, null, "t", _ => Task.CompletedTask, pane.Probe);

        Assert.Equal((false, (string?)null, (string?)null), result);
        Assert.Empty(pane.Waits);
    }

    [Theory]
    [InlineData("waiting", "idle-h3", TypingGate.WaitingWhy)]
    [InlineData("idle", "dlg-permission-h2", TypingGate.ShortDialogWhy)]
    [InlineData("idle", "dlg-permissions-h3", TypingGate.ShortDialogWhy)]
    public async Task ADialogInAShortPaneIsStillRefusedAndNothingIsTyped(string record, string screen, string why)
    {
        var pane = new Pane { Record = record, Screen = ShortScreenFixtures.Screens[screen], Geometry = new PaneGeometry(100, int.Parse(screen[^1..]), 1, false, 1) };
        var typedCalls = 0;
        pane.OnTyped = _ => { typedCalls++; return null; };

        var (typed, refusal, _) = await pane.Send();

        Assert.False(typed);
        Assert.Equal(why, refusal);
        Assert.Equal(0, typedCalls);
        Assert.Equal(0, pane.Toggles);
    }

    [Fact]
    public async Task ABlindVerdictWithNoReceiptSeamHasNoReceipt()
    {
        var pane = new Pane();
        var probe = pane.Probe with { Receipt = null };

        var verdict = await TypingGate.JudgeAsync(pane.Status, _ => "idle", pane.Capture, true, probe);

        Assert.True(verdict.Allowed);
        Assert.True(verdict.Blind);
        Assert.Null(verdict.Receipt);
    }

    // ---- the receipt's matcher --------------------------------------------------------------

    [Theory]
    [InlineData("""{"type":"user","origin":{"kind":"human"},"message":{"content":"hello there"}}""", true)]
    [InlineData("""{"type":"user","message":{"content":"hello there"}}""", true)]
    [InlineData("""{"type":"user","message":{"content":[{"type":"text","text":"hello there\nmore"}]}}""", true)]
    [InlineData("""{"type":"user","message":{"content":[{"type":"image"},{"type":"text","text":"nope"}]}}""", false)]
    [InlineData("""{"type":"user","message":{"content":[1]}}""", false)]
    [InlineData("""{"type":"user","message":{"content":7}}""", false)]
    [InlineData("""{"type":"user","message":"hello there"}""", false)]
    [InlineData("""{"type":"user","message":{}}""", false)]
    [InlineData("""{"type":"user"}""", false)]
    [InlineData("""{"type":"user","origin":{"kind":"peer"},"message":{"content":"hello there"}}""", false)]
    [InlineData("""{"type":"user","isMeta":true,"message":{"content":"hello there"}}""", false)]
    [InlineData("""{"type":"user","isSidechain":true,"message":{"content":"hello there"}}""", false)]
    [InlineData("""{"type":"user","message":{"content":"something else"}}""", false)]
    [InlineData("""{"type":"queue-operation","operation":"enqueue","content":"hello there"}""", true)]
    [InlineData("""{"type":"queue-operation","operation":"dequeue","content":"hello there"}""", false)]
    [InlineData("""{"type":"assistant","message":{"content":"hello there"}}""", false)]
    [InlineData("""["hello there"]""", false)]
    [InlineData("""{"type":"user", broken""", false)]
    public void OnlyTheMessageArrivingAsTheUsersOwnConfirms(string row, bool confirms) =>
        Assert.Equal(confirms, BlindSendReceipt.Confirms(row, "hello there"));

    [Theory]
    [InlineData("  hello there \r\nsecond", "hello there")]
    [InlineData("\n\n  first  \n", "first")]
    [InlineData(" \n ", "")]
    public void TheNeedleIsTheFirstNonBlankLine(string typed, string needle) =>
        Assert.Equal(needle, BlindSendReceipt.Needle(typed));

    [Fact]
    public void ABlankMessageConfirmsNothing() =>
        Assert.False(BlindSendReceipt.Confirms("""{"type":"user","message":{"content":"x"}}""", "  "));

    [Theory]
    [InlineData("", new string[0])]
    [InlineData("half a row", new string[0])]
    [InlineData("a\nb\nhalf", new[] { "a", "b" })]
    [InlineData("a\n\nb\n", new[] { "a", "b" })]
    public void OnlyCompleteRowsAreRead(string chunk, string[] rows) =>
        Assert.Equal(rows, BlindSendReceipt.CompleteLines(chunk));

    [Fact]
    public async Task ATranscriptThatThrowsIsNoReceiptAndNoCrash()
    {
        var status = new SessionStatus { TmuxPane = "%" + Guid.NewGuid().ToString("N")[..8] };
        var seams = new BlindSendReceipt.Seams(_ => throw new IOException("gone"), (_, _) => throw new IOException("gone"),
            _ => Task.CompletedTask, () => DateTimeOffset.UnixEpoch);

        Assert.Null(BlindSendReceipt.Mark(status, seams));
        Assert.False(await BlindSendReceipt.AwaitAsync(status, "x", 0, seams));
    }

    // CB-554 QA batch: a fresh session has no .jsonl until its first message, so a known path
    // with no file is offset 0 (the row appearing confirms it), never "nothing to watch".
    [Fact]
    public void AKnownTranscriptPathWithNoFileYetIsWatchedFromTheStart()
    {
        var claude = new SessionStatus { Source = SessionSource.ClaudeCode, TranscriptPath = "/x/t.jsonl" };

        Assert.Equal(0, BlindSendReceipt.LengthOf(claude, _ => null));
        Assert.Equal(42, BlindSendReceipt.LengthOf(claude, _ => 42));
        Assert.Null(BlindSendReceipt.LengthOf(claude, _ => throw new UnauthorizedAccessException()));
        Assert.Null(BlindSendReceipt.LengthOf(new SessionStatus { Source = SessionSource.ClaudeCode, TranscriptPath = "" }, _ => 42));
        Assert.Null(BlindSendReceipt.LengthOf(new SessionStatus { Source = SessionSource.Codex, TranscriptPath = "/x/t.jsonl" }, _ => 42));
    }

    [Fact]
    public void TheReceiptWindowIsThreeTimesTheMeasuredArrival()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), BlindSendReceipt.Window);
        Assert.Equal(TimeSpan.FromSeconds(60), BlindSendReceipt.LatchFor);
    }

    // ---- what the person is told -----------------------------------------------------------

    // No refusal the gate can give says anything about size, and none asks anyone to resize,
    // zoom or touch a terminal: the class Warren asked to end.
    [Fact]
    public void NoSentenceTheGateCanGiveMentionsSizeOrAsksAnyoneToResize()
    {
        var sentences = typeof(TypingGate).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!)
            .Concat([
                LocalCliChatSession.NotAtPromptNote(TypingGate.LatchedWhy),
                LocalCliChatSession.NotAtPromptNote(TypingGate.ShortDialogWhy),
                LocalCliChatSession.BlindUnconfirmedNote,
                RemoteControlChatSession.TypingRefusal(MirrorProtocol.ErrNotAtPrompt, "far", TypingGate.UnconfirmedWhy),
                RemoteControlChatSession.TypingRefusal(MirrorProtocol.ErrNotAtPrompt, "far", TypingGate.LatchedWhy),
                RemoteControlChatSession.TypingRefusal(MirrorProtocol.ErrNotAtPrompt, "far", TypingGate.ShortDialogWhy),
            ]).ToList();

        Assert.True(sentences.Count > 10);
        foreach (var s in sentences)
            foreach (var word in new[] { "rows", "bigger", "zoom", "resize", "maximi", "window" })
                Assert.DoesNotContain(word, s, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheLocalNotesSayWhatHappened()
    {
        Assert.Equal(
            "Not sent: the last message sent to this session did not arrive, so nothing more is typed there until its terminal changes. Your message is still in the box.",
            LocalCliChatSession.NotAtPromptNote(TypingGate.LatchedWhy));
        Assert.StartsWith("This terminal isn't at its prompt — it is showing a dialog.", LocalCliChatSession.NotAtPromptNote(TypingGate.ShortDialogWhy));
    }

    [Fact]
    public void TheRemoteNotesSayWhatHappened()
    {
        Assert.Equal(
            "Sent, but far's terminal did not take it as a message. It may be showing something other than its prompt, "
            + "such as history search or the transcript view. Nothing more is typed there until it changes.",
            RemoteControlChatSession.TypingRefusal(MirrorProtocol.ErrNotAtPrompt, "far", TypingGate.UnconfirmedWhy));
        Assert.Equal(
            "Not sent: the last message sent to far did not arrive, so nothing more is typed there until its terminal changes.",
            RemoteControlChatSession.TypingRefusal(MirrorProtocol.ErrNotAtPrompt, "far", TypingGate.LatchedWhy));
    }

    [Theory]
    [InlineData(TypingGate.LatchedWhy, "latched")]
    [InlineData(TypingGate.HookWaitingWhy, "hook-waiting")]
    [InlineData(TypingGate.WorkingWhy, "working")]
    [InlineData(TypingGate.ShortDialogWhy, "dialog")]
    public void TheLogNamesEachBlindRefusal(string why, string kind)
    {
        var line = LocalCliChatSession.RefusalLogDetail("s", new TypingVerdict(false, why) { Blind = true });

        Assert.StartsWith($"session=s kind={kind} ", line);
        Assert.Contains(" blind=1", line);
    }

    // ---- the phone's path reads the record, not only the hook --------------------------------

    private static RelayInput Phone(Pane pane, Func<SessionStatus, string?, string?>? record, List<string>? log = null) =>
        new(new RelayInput.Seams(
            _ => TerminalTyping.Route.Tmux,
            pane.Capture,
            (_, typed) =>
            {
                if (pane.OnTyped?.Invoke(typed) is { } row) pane.Rows.Add(row);
                return Task.FromResult(true);
            },
            _ => Task.CompletedTask,
            PaneHolds: _ => true,
            Log: log is null ? null : log.Add,
            Probe: pane.Probe,
            Record: record));

    [Fact]
    public async Task ThePhoneAsksTheRecordForTheSessionItNamed()
    {
        var pane = new Pane { OnTyped = HumanRow };
        string? askedFor = null;

        var outcome = await Phone(pane, (_, id) => { askedFor = id; return "idle"; }).TypeAsync(pane.Status, "hello there", sessionId: "sess-9");

        Assert.True(outcome.Typed);
        Assert.Equal("sess-9", askedFor);
    }

    // The phone used to judge from the hook alone, which stays idle on a slash dialog.
    [Fact]
    public async Task AWaitingRecordRefusesThePhoneEvenWhenTheHookSaysIdle()
    {
        var pane = new Pane();
        pane.Status.State = "idle";

        var outcome = await Phone(pane, (_, _) => "waiting").TypeAsync(pane.Status, "x", sessionId: "s");

        Assert.Equal(RelayReplies.NotAtPrompt, outcome.Code);
        Assert.Equal(TypingGate.WaitingWhy, outcome.Why);
    }

    [Fact]
    public async Task AWaitingHookStillRefusesThePhoneWhenThereIsNoRecord()
    {
        var pane = new Pane();
        pane.Status.State = "waiting";

        var outcome = await Phone(pane, (_, _) => null).TypeAsync(pane.Status, "x", sessionId: "s");

        Assert.Equal(TypingGate.WaitingWhy, outcome.Why);
    }

    [Fact]
    public async Task APhoneSendThatNeverArrivesIsAnsweredAsNotTaken()
    {
        var pane = new Pane();
        var log = new List<string>();

        var outcome = await Phone(pane, (_, _) => "idle", log).TypeAsync(pane.Status, "hello there", sessionId: "s");

        Assert.Equal(RelayReplies.TypingFailed, outcome.Code);
        Assert.Equal(TypingGate.UnconfirmedWhy, outcome.Why);
        Assert.Contains("blind-send unconfirmed", log);
        Assert.Contains(log, l => l.StartsWith("blind-arm ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APhoneSendToALatchedPaneIsRefusedBeforeAKey()
    {
        var pane = new Pane();
        await Phone(pane, (_, _) => "idle").TypeAsync(pane.Status, "hello there", sessionId: "s");

        var outcome = await Phone(pane, (_, _) => "idle").TypeAsync(pane.Status, "again", sessionId: "s");

        Assert.Equal(RelayReplies.NotAtPrompt, outcome.Code);
        Assert.Equal(TypingGate.LatchedWhy, outcome.Why);
    }

    [Fact]
    public async Task WithNoRecordSeamThePhoneJudgesFromTheHookAsBefore()
    {
        var pane = new Pane { OnTyped = HumanRow };
        pane.Status.State = "idle";

        var outcome = await Phone(pane, null).TypeAsync(pane.Status, "hello there");

        Assert.True(outcome.Typed);
    }

    [Fact]
    public void ThePhoneSaysWorkingInTheGatesOwnWords() =>
        Assert.Equal(TypingGate.WorkingWhy, RelayInput.WorkingWhy);
}
