using System.Text.Json;
using Orbweaver;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-560: the verified key press for an approval a hook allow cannot answer. The main dialogs are QA's real
// captures of Claude Code 2.1.348 (80x23, 55x11, 24x23; see Fixtures/ask-dialog/README.md), paired with the
// payload they were taken for. Variants that need a different heading or field set (a teammate's heading,
// `id: 12`, a title without the tool's name) are SYNTHETIC, built in Synth() on the real structure: nobody
// has captured them. The unnumbered No-first layout (Claude Code's defaultToNo) has no capture, is always
// refused, and appears only as a refusal control in text written for the test.
[Collection("AskShared")]
public class AskKeyAnswerTests
{
    private static readonly SessionStatus Status = new() { SessionId = "s1", Title = "t", TmuxPane = "%ask1" };

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ask-dialog", name + ".txt"));

    private static string Full(string text = "abc") => Fixture("dialog-80x23-yes-preselected-mark-raw").Replace("\"abc\"", $"\"{text}\"");
    private static string Small55() => Fixture("dialog-55x11");
    private static string Narrow24() => Fixture("dialog-24x23");
    private const string Idle = "\n❯ \n";

    private static string OnNo(string screen) => screen.Replace(" ❯ 1. Yes", "   1. Yes").Replace("   2. No", " ❯ 2. No");

    private static string Synth(string header, string[] fields, string earlier = "", bool yes = true)
    {
        var solid = new string('─', 40);
        var dashed = new string('╌', 40);
        return earlier + "\n" + solid + "\n Tool use\n " + header + "\n" + dashed + "\n " + string.Join("\n ", fields) + "\n" + dashed
            + "\n About the tool:\n │ does a thing\n\n Do you want to proceed?\n "
            + (yes ? "❯ 1. Yes\n   2. No" : "   1. Yes\n ❯ 2. No") + "\n\n tab to amend · esc to cancel\n";
    }

    private static AskRequest Request(string id = "r1", string tool = "mcp__echo__shout", string server = "echo", string input = "{\"text\":\"abc\"}") =>
        new(id, "s1", tool, AskRequest.PermissionKind, null, new ChatPrompt("t", []), [tool], "h", null)
        { TerminalOnly = true, McpServer = server, ToolInput = JsonDocument.Parse(input).RootElement.Clone() };

    private static InMemoryAskRequests StoreWith(params AskRequest[] requests)
    {
        var store = new InMemoryAskRequests();
        foreach (var r in requests) store.Open(r);
        return store;
    }

    // A pane that answers Enter (the screen becomes AfterEnter) and records every key it is sent.
    private sealed class Pane(string screen)
    {
        public string Screen = screen, AfterEnter = Idle;
        public readonly List<string> Keys = new();
        public int Captures;
        public bool PressFails, PressThrows, CaptureThrows, EnterIgnored;
        public Func<int, string?>? CaptureOverride;   // by capture number, 1-based; null = the live screen
        public List<TimeSpan> Delays = new();

        public Task<string?> Capture(SessionStatus _)
        {
            Captures++;
            if (CaptureThrows) throw new InvalidOperationException("tmux went away");
            return Task.FromResult(CaptureOverride?.Invoke(Captures) ?? Screen);
        }

        public Task<bool> Press(SessionStatus _, string key)
        {
            Keys.Add(key);
            if (PressThrows) throw new InvalidOperationException("tmux went away");
            if (PressFails) return Task.FromResult(false);
            if ((key == "Enter" && !EnterIgnored) || key == "2") Screen = AfterEnter;
            return Task.FromResult(true);
        }

        public Task Delay(TimeSpan t) { Delays.Add(t); return Task.CompletedTask; }

        public static Task<Func<Task>?> Free(SessionStatus _) => Task.FromResult<Func<Task>?>(() => Task.CompletedTask);

        public AskKeyAnswer.Seams Seams(Func<SessionStatus, Task<Func<Task>?>>? zoom = null, Func<SessionStatus, Task<Func<Task>?>>? hold = null) =>
            new(Capture, Press, hold ?? Free, zoom, Delay);
    }

    private static Task<AskKeyAnswer.Result> Allow(Pane pane, AskRequest request, IAskRequests? store = null,
        Func<SessionStatus, Task<Func<Task>?>>? zoom = null) =>
        AskKeyAnswer.AllowAsync(Status, request, store ?? StoreWith(request), pane.Seams(zoom));

    private static async Task<AskKeyAnswer.Result> Refused(Pane pane, AskRequest request, IAskRequests? store = null)
    {
        var result = await Allow(pane, request, store);
        Assert.False(result.Pressed);
        Assert.Empty(pane.Keys);
        return result;
    }

    // ---- CB-566: a background subagent's card is answered by the same checked key press, Yes or No ----

    private static AskRequest Detached(string input = "{\"text\":\"abc\"}") =>
        new("r1", "s1", "mcp__echo__shout", AskRequest.PermissionKind, null,
            new ChatPrompt("t", [new ChatPromptOption("1", "Yes"), new ChatPromptOption("2", "No")]), ["mcp__echo__shout"], "h", null)
        { Detached = true, McpServer = "echo", ToolInput = JsonDocument.Parse(input).RootElement.Clone() };

    private static async Task<(string? Code, List<string> Keys)> AnswerCard(Pane pane, AskRequest request, string key)
    {
        var code = await FormAnswer.AnswerAskAsync(StoreWith(request), request, request.StepHash, key, null, null, Status, pane.Seams());
        return (code, pane.Keys);
    }

    [Fact]
    public async Task Yes_on_a_detached_card_presses_Enter_when_the_dialog_on_screen_is_the_cards()
    {
        var (code, keys) = await AnswerCard(new Pane(Full()), Detached(), "1");
        Assert.Null(code);
        Assert.Equal(["Enter"], keys);
    }

    [Fact]
    public async Task No_on_a_detached_card_presses_the_dialogs_own_No_digit_when_the_dialog_on_screen_is_the_cards()
    {
        var (code, keys) = await AnswerCard(new Pane(Full()), Detached(), "2");
        Assert.Null(code);
        Assert.Equal(["2"], keys);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task A_detached_card_for_a_different_dialog_never_gets_a_key(string key)
    {
        var (code, keys) = await AnswerCard(new Pane(Full("xyz")), Detached(), key);   // the screen shows "xyz", the card says "abc"
        Assert.NotNull(code);
        Assert.Empty(keys);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task A_detached_card_with_no_dialog_on_screen_never_gets_a_key(string key)
    {
        var (code, keys) = await AnswerCard(new Pane(Idle), Detached(), key);
        Assert.NotNull(code);
        Assert.Empty(keys);
    }

    // Merged with CB-568: an answer chosen from a step that has moved on, or one carrying a reason, never gets a key.
    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task A_detached_card_answered_from_a_stale_step_or_with_a_reason_never_gets_a_key(string key)
    {
        var pane = new Pane(Full());
        Assert.Equal(MirrorProtocol.ErrPromptChanged,
            await FormAnswer.AnswerAskAsync(StoreWith(Detached()), Detached(), "an-old-step", key, null, null, Status, pane.Seams()));
        Assert.Equal(MirrorProtocol.ErrBadKey,
            await FormAnswer.AnswerAskAsync(StoreWith(Detached()), Detached(), "h", key, null, "because", Status, pane.Seams()));
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task Negative_control_a_plain_card_still_answers_No_by_the_hook_and_presses_nothing()
    {
        var plain = Request() with { Prompt = new ChatPrompt("t", [new ChatPromptOption("1", "Yes"), new ChatPromptOption("2", "No")]) };
        var pane = new Pane(Full());
        var store = StoreWith(plain);
        var code = await FormAnswer.AnswerAskAsync(store, plain, plain.StepHash, "2", null, null, Status, pane.Seams());
        Assert.Null(code);
        Assert.Empty(pane.Keys);
        Assert.Equal("2", Assert.Single(store.Answered).Answer.Key);   // a verdict through the store, as before
    }

    // ---- the real dialog, paired with its payload ----

    [Fact]
    public async Task TheRealDialogIsAnsweredByEnterAloneThenSeenGone()
    {
        var pane = new Pane(Full());

        var result = await Allow(pane, Request());

        Assert.Equal((true, true, ""), (result.Pressed, result.Taken, result.Why));
        Assert.Equal(["Enter"], pane.Keys);
    }

    [Fact]
    public async Task AHighlightNotOnYesIsRefusedAndNothingIsPressedNotEvenAnArrow()
    {
        Assert.Equal(AskKeyAnswer.NotOnYes, (await Refused(new Pane(OnNo(Full())), Request())).Why);
    }

    [Fact]
    public async Task TheStoreIsReReadBeforeEnter()
    {
        var request = Request();
        var store = StoreWith(request);

        await Allow(new Pane(Full()), request, store);

        Assert.True(store.Refreshes >= 2);   // at the first look and again just before Enter
    }

    // ---- only this dialog's own rows count ----

    [Fact]
    public async Task AnEarlierCallsValuesStillAboveANewDialogAreNotThisRequestsValues()
    {
        var earlier = Full("abc");    // a finished call for "abc", still in the scrollback
        var now = Synth("echo — Shout Tool: (MCP)", ["text: \"xyz\""], earlier);

        Assert.Equal(AskKeyAnswer.InputNotShown, (await Refused(new Pane(now), Request())).Why);
    }

    [Fact]
    public async Task AnEarlierDialogForThisRequestsValuesAboveALaterOneForOthersIsStillRefused()
    {
        var screen = Synth("echo — Shout Tool: (MCP)", ["text: \"abc\""], Synth("echo — Shout Tool: (MCP)", ["text: \"abc\""]))
            .Replace("text: \"abc\"\n╌", "text: \"other\"\n╌");   // the last dialog's own value changed

        Assert.Equal(AskKeyAnswer.InputNotShown, (await Refused(new Pane(screen), Request())).Why);
    }

    [Fact]
    public async Task TheModelsOwnTextNamingTheToolAboveAnUnrelatedDialogIsNotTheHeading()
    {
        var screen = "I will call echo — Shout Tool: (MCP) now\n" + Synth("other — Do Stuff: (MCP)", ["text: \"abc\""]);

        Assert.Equal(AskKeyAnswer.ServerMismatch, (await Refused(new Pane(screen), Request())).Why);
    }

    [Fact]
    public async Task AClockOrSpinnerElsewhereOnTheScreenIsNotTheDialogChanging()
    {
        var pane = new Pane(Full()) { CaptureOverride = n => n == 2 ? Full().Replace("✻ Cooked for 2s", "✻ Cooked for 3s") : null };

        Assert.True((await Allow(pane, Request())).Taken);
    }

    // ---- fields are compared exactly ----

    [Theory]
    [InlineData("{\"id\":1}", "id: 12")]                                   // 1 is not 12
    [InlineData("{\"id\":12}", "id: 1")]
    [InlineData("{\"id\":\"AbC\"}", "id: \"abc\"")]                       // case counts
    [InlineData("{\"id\":1}", "id: 1\n extra: 2")]                         // an extra field on screen
    [InlineData("{\"id\":1,\"also\":2}", "id: 1")]                        // a field the payload has and the screen lacks
    [InlineData("{\"path\":\"/a/b\"}", "path: \"/a/b/c\"")]               // a longer path that starts the same
    [InlineData("{\"path\":\"/a/b\"}", "path: \"/a/…")]                   // a cut value
    public async Task AFieldSetThatIsNotExactlyThePayloadsIsRefused(string payload, string screenFields)
    {
        var screen = Synth("echo — Shout Tool: (MCP)", screenFields.Split('\n'));

        Assert.Equal(AskKeyAnswer.InputNotShown, (await Refused(new Pane(screen), Request(input: payload))).Why);
    }

    [Fact]
    public async Task NumbersStringsAndAWrappedValueAreMatchedWhole()
    {
        var ok = Synth("echo — Shout Tool: (MCP)", ["id: 12", "name: \"two", "words\""]);

        Assert.True((await Allow(new Pane(ok), Request(input: "{\"id\":12,\"name\":\"twowords\"}"))).Taken);
    }

    // ---- whitespace counts, except where one row joins the next ----

    [Theory]
    [InlineData("{\"p\":\"/tmp/a b\"}", "p: \"/tmp/ab\"", false)]            // a space the screen lacks
    [InlineData("{\"p\":\"/tmp/ab\"}", "p: \"/tmp/a b\"", false)]            // a space the payload lacks
    [InlineData("{\"p\":\"/tmp/a  b\"}", "p: \"/tmp/a b\"", false)]          // one space for two
    [InlineData("{\"p\":\"/tmp/a b\"}", "p: \"/tmp/a b\"", true)]
    [InlineData("{\"p\":\"alpha beta gamma\"}", "p: \"alpha beta\n gamma\"", true)]   // wraps at a space
    [InlineData("{\"p\":\"alphabetagamma\"}", "p: \"alphabe\n tagamma\"", true)]      // wraps in the middle of a word
    [InlineData("{\"p\":\"alpha beta\"}", "p: \"alpha\n  beta\"", true)]              // the next row is indented
    [InlineData("{\"p\":\"alphabeta\"}", "p: \"alpha\n beta\"", true)]               // a join with no space in the payload
    [InlineData("{\"p\":\"alpha beta\"}", "p: \"alpha b\n eta\"", true)]              // a join mid word with a space earlier
    [InlineData("{\"p\":\"alpha beta\"}", "p: \"alpha\n \"", false)]                  // rows that stop short
    [InlineData("{\"p\":\"alpha\"}", "p: \"alpha\n beta\"", false)]                   // rows that run long
    public async Task WhitespaceMustMatchExactlyExceptWhereOneRowJoinsTheNext(string payload, string screenFields, bool matches)
    {
        var screen = Synth("echo — Shout Tool: (MCP)", screenFields.Split('\n'));
        var pane = new Pane(screen);

        var result = await Allow(pane, Request(input: payload));

        Assert.Equal(matches, result.Taken);
        if (!matches) Assert.Empty(pane.Keys);
    }

    [Theory]
    [InlineData("{\"p\":\"say \\\"hi\\\"\"}")]       // a quote
    [InlineData("{\"p\":\"C:\\\\dir\"}")]             // a backslash
    [InlineData("{\"p\":\"two\\nlines\"}")]             // a line break
    [InlineData("{\"p\":{\"a\":1}}")]                   // an object (carries quotes)
    public async Task AValueWithAQuoteBackslashOrLineBreakIsNeverMatched(string payload)
    {
        var (_, why) = (0, (await Refused(new Pane(Synth("echo — Shout Tool: (MCP)", ["p: \"anything\""])), Request(input: payload))).Why);

        Assert.Equal(AskKeyAnswer.InputNotShown, why);
    }

    // ---- the display title ----

    [Fact]
    public async Task ATitleWithoutTheToolsNameIsAcceptedWhenTheServerMatchesAndEveryFieldDoes()
    {
        var screen = Synth("echo — Delete this artifact Tool: (MCP)", ["id: 7"]);

        Assert.True((await Allow(new Pane(screen), Request(tool: "mcp__echo__delete_artifact", input: "{\"id\":7}"))).Taken);
    }

    [Fact]
    public async Task AToolWithNoInputIsTiedToItsDialogByItsNameInTheTitle()
    {
        var named = Synth("echo — Delete artifact Tool: (MCP)", []);
        var unnamed = Synth("echo — Something else: (MCP)", []);
        var request = Request(tool: "mcp__echo__delete_artifact", input: "{}");

        Assert.True((await Allow(new Pane(named), request)).Taken);
        Assert.Equal(AskKeyAnswer.ToolNotShown, (await Refused(new Pane(unnamed), request)).Why);
    }

    [Fact]
    public async Task AnotherServerIsRefused()
    {
        Assert.Equal(AskKeyAnswer.ServerMismatch, (await Refused(new Pane(Full()), Request(server: "other"))).Why);
    }

    // ---- another agent's dialog ----

    [Fact]
    public async Task ATeammatesDialogIsRefusedWhereTheLeadsIdenticalOneIsAnswered()
    {
        var lead = Synth("echo — Shout Tool: (MCP)", ["text: \"abc\""]);
        var teammate = Synth("echo — Shout Tool: (MCP) · from the runner2 agent", ["text: \"abc\""]);

        Assert.True((await Allow(new Pane(lead), Request())).Taken);
        Assert.Equal(AskKeyAnswer.OtherAgent, (await Refused(new Pane(teammate), Request())).Why);
    }

    [Theory]
    [InlineData(0)]   // on a field row
    [InlineData(1)]   // on a description row
    [InlineData(2)]   // on the footer
    public async Task AFromTheAgentNoteOnAnyRowOfTheDialogIsRefused(int where)
    {
        var screen = Synth("echo — Shout Tool: (MCP)", ["text: \"abc\""]);
        screen = where switch
        {
            0 => screen.Replace("text: \"abc\"", "text: \"abc\"\n from the runner2 agent"),
            1 => screen.Replace("does a thing", "does a thing, from the runner2 agent"),
            _ => screen.Replace("esc to cancel", "esc to cancel · from the runner2 agent"),
        };

        Assert.Equal(AskKeyAnswer.OtherAgent, (await Refused(new Pane(screen), Request())).Why);
    }

    [Theory]
    [InlineData("echo — Shout Tool: (MCP) trailing")]   // something after (MCP)
    [InlineData("echo — Shout To… (MCP)")]              // cut
    [InlineData("Shout Tool: (MCP)")]                   // no server
    public async Task AHeadingThatIsNotWholeAndRecognisedIsRefused(string header)
    {
        Assert.Equal(AskKeyAnswer.ToolNotShown, (await Refused(new Pane(Synth(header, ["text: \"abc\""])), Request())).Why);
    }

    // ---- only one request ----

    [Fact]
    public async Task AnotherOpenRequestForTheSessionRefusesEvenWithDifferentToolAndInput()
    {
        var mine = Request("r1");
        var other = Request("r2", "mcp__echo__whisper", input: "{\"text\":\"zzz\"}");

        Assert.Equal(AskKeyAnswer.NotOnlyRequest, (await Refused(new Pane(Full()), mine, StoreWith(mine, other))).Why);
    }

    [Fact]
    public async Task ARequestThatHasClosedIsRefused()
    {
        Assert.Equal(AskKeyAnswer.Closed, (await Refused(new Pane(Full()), Request(), new InMemoryAskRequests())).Why);
    }

    [Fact]
    public async Task ARequestThatOpensBetweenTheSecondReadAndEnterStopsTheEnter()
    {
        var mine = Request("r1");
        var store = StoreWith(mine);
        var pane = new Pane(Full()) { CaptureOverride = n => { if (n == 2) store.Open(Request("r2", input: "{\"text\":\"zzz\"}")); return null; } };

        var result = await Allow(pane, mine, store);

        Assert.Equal(AskKeyAnswer.NotOnlyRequest, result.Why);
        Assert.Empty(pane.Keys);
    }

    // ---- a pane too small to show the dialog ----

    private sealed class Zoomer(Pane pane, string zoomedScreen)
    {
        public int Zooms, Releases;
        public bool Unavailable;

        public Task<Func<Task>?> Zoom(SessionStatus _)
        {
            if (Unavailable) return Task.FromResult<Func<Task>?>(null);
            Zooms++;
            pane.Screen = zoomedScreen;
            return Task.FromResult<Func<Task>?>(() => { Releases++; return Task.CompletedTask; });
        }
    }

    [Theory]
    [InlineData("55")]   // the header has scrolled off
    [InlineData("24")]   // the header is cut: "echo — Shout To… (MCP)"
    [InlineData("cutvalue")]   // the header fits, a value is cut
    public async Task ASmallPaneIsZoomedReadAgainAnsweredAndPutBack(string size)
    {
        var pane = new Pane(size switch { "55" => Small55(), "24" => Narrow24(), _ => Full("sz").Replace("\"sz\"", "\"s…") });
        var zoom = new Zoomer(pane, Full("sz"));

        var result = await Allow(pane, Request(input: "{\"text\":\"sz\"}"), zoom: zoom.Zoom);

        Assert.True(result.Taken);
        Assert.Equal((1, 1), (zoom.Zooms, zoom.Releases));
    }

    [Theory]
    [InlineData("55")]
    [InlineData("24")]
    public async Task ASmallPaneWithNoZoomOrWhoseZoomedReadStillCutsTheDialogIsRefusedAndKept(string size)
    {
        var small = size == "55" ? Small55() : Narrow24();
        var request = Request(input: "{\"text\":\"sz\"}");

        var noZoom = new Pane(small);
        var a = await Allow(noZoom, request);

        var stillCut = new Pane(small);
        var zoom = new Zoomer(stillCut, small);
        var b = await Allow(stillCut, request, zoom: zoom.Zoom);

        Assert.Equal((false, AskKeyAnswer.ToolNotShown), (a.Pressed, a.Why));
        Assert.Equal((false, AskKeyAnswer.ToolNotShown), (b.Pressed, b.Why));
        Assert.Empty(noZoom.Keys);
        Assert.Empty(stillCut.Keys);
        Assert.Equal((1, 1), (zoom.Zooms, zoom.Releases));
    }

    // The session redraws a moment after the zoom. A look taken before that still shows the small pane.
    [Fact]
    public async Task APaneThatHasNotRedrawnYetAfterTheZoomIsReadAgain()
    {
        var small = Small55();
        var pane = new Pane(small);
        pane.CaptureOverride = n => n is 2 or 3 ? small : null;   // 1 is the look before the zoom
        var zoom = new Zoomer(pane, Full("sz"));

        var result = await Allow(pane, Request(input: "{\"text\":\"sz\"}"), zoom: zoom.Zoom);

        Assert.True(result.Taken);
        Assert.Equal(["Enter"], pane.Keys);
        Assert.Equal((1, 1), (zoom.Zooms, zoom.Releases));
    }

    [Fact]
    public async Task ASmallPaneThatCannotBeZoomedIsRefused()
    {
        var pane = new Pane(Small55());

        var result = await Allow(pane, Request(input: "{\"text\":\"sz\"}"), zoom: new Zoomer(pane, Full()) { Unavailable = true }.Zoom);

        Assert.Equal(AskKeyAnswer.ZoomUnavailable, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task AReleaseThatThrowsDoesNotUndoAnAnswerThatWentThrough()
    {
        var pane = new Pane(Small55());

        var result = await Allow(pane, Request(), zoom: _ =>
        {
            pane.Screen = Full();
            return Task.FromResult<Func<Task>?>(() => throw new InvalidOperationException("tmux went away"));
        });

        Assert.True(result.Taken);
    }

    // ---- the pane's lock ----

    [Fact]
    public async Task ABusyPaneIsRefusedAndAFreePaneIsLockedUntilAfterTheZoomIsPutBack()
    {
        var order = new List<string>();
        var pane = new Pane(Small55());
        var zoom = new Zoomer(pane, Full());
        var request = Request();

        var busy = await AskKeyAnswer.AllowAsync(Status, request, StoreWith(request), pane.Seams(hold: _ => Task.FromResult<Func<Task>?>(null)));
        Assert.Equal(AskKeyAnswer.PaneBusy, busy.Why);
        Assert.Equal(0, pane.Captures);

        var result = await AskKeyAnswer.AllowAsync(Status, request, StoreWith(request), pane.Seams(
            async s => { order.Add("zoom"); return await zoom.Zoom(s) is { } undo ? async () => { order.Add("unzoom"); await undo(); } : null; },
            _ => { order.Add("lock"); return Task.FromResult<Func<Task>?>(() => { order.Add("unlock"); return Task.CompletedTask; }); }));

        Assert.True(result.Taken);
        Assert.Equal(["lock", "zoom", "unzoom", "unlock"], order);
    }

    // The real hold is the typing gate's own: a message to the held pane is refused and kept, and typed
    // again once it is released. A second hold on the same pane is refused while the first is up.
    [Fact]
    public async Task ATypedMessageIsRefusedWhileTheGatesOwnLockIsHeldForAKeyPress()
    {
        var status = new SessionStatus { SessionId = "s-hold", Title = "t", TmuxPane = "%hold-test" };
        var prompt = PaneFixtures.MacPromptAfterEsc;

        var release = await TypingGate.HoldForAnswerAsync(status, TimeSpan.FromSeconds(1));
        Assert.NotNull(release);
        var second = await TypingGate.HoldForAnswerAsync(status, TimeSpan.FromMilliseconds(20));
        var during = await TypingGate.JudgeAsync(status, _ => "idle", _ => Task.FromResult<string?>(prompt), true);
        var guarded = await TypingGate.GuardedTypeAsync(status, "hi", (_, _) => Task.FromResult(true), _ => "idle", _ => Task.FromResult<string?>(prompt), _ => true);

        await release!();
        await release();   // a second release is a no-op, not a second unlock
        var after = await TypingGate.JudgeAsync(status, _ => "idle", _ => Task.FromResult<string?>(prompt), true);

        Assert.Null(second);
        Assert.False(during.Allowed);
        Assert.Equal(TypingGate.AnsweringWhy, during.Why);
        Assert.False(guarded.Typed);
        Assert.Equal(TypingGate.AnsweringWhy, guarded.Refusal);
        Assert.True(after.Allowed);
    }

    [Fact]
    public async Task APaneHeldByAnotherLockHolderMakesTheHoldWaitThenGiveUp()
    {
        var status = new SessionStatus { SessionId = "s-hold2", Title = "t", TmuxPane = "%hold-test2" };
        var gate = TypingGate.PaneLock(status);
        await gate.WaitAsync();
        try { Assert.Null(await TypingGate.HoldForAnswerAsync(status, TimeSpan.FromMilliseconds(20))); }
        finally { gate.Release(); }
        Assert.False(TypingGate.IsAnswering(status));
    }

    // ---- refusals press nothing ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ANullOrBlankCaptureRefuses(string? screen)
    {
        Assert.Equal(AskKeyAnswer.NoCapture, (await Refused(new Pane("x") { CaptureOverride = _ => screen ?? "" }, Request())).Why);
    }

    [Fact]
    public async Task AThrowingCaptureRefuses()
    {
        Assert.Equal(AskKeyAnswer.NoCapture, (await Refused(new Pane(Full()) { CaptureThrows = true }, Request())).Why);
    }

    [Fact]
    public async Task AScreenWithNoDialogOrABrokenOneIsRefused()
    {
        Assert.Equal(AskKeyAnswer.ToolNotShown, (await Refused(new Pane("❯ \nsome unrelated text"), Request())).Why);

        var noDashed = Full().Replace("text: \"abc\"\n", "text: \"abc\"\n").Replace("╌", "-");
        Assert.Equal(AskKeyAnswer.Unreadable, (await Refused(new Pane(noDashed), Request())).Why);

        var twoYes = Full().Replace("2. No", "2. Yes");
        Assert.Equal(AskKeyAnswer.Unreadable, (await Refused(new Pane(twoYes), Request())).Why);

        var noOptions = Full().Replace("1. Yes", "Yes ").Replace("2. No", "No ");
        Assert.Equal(AskKeyAnswer.Unreadable, (await Refused(new Pane(noOptions), Request())).Why);

        var noSecondRule = string.Join('\n', Full().Split('\n').Reverse().SkipWhile(l => !l.Contains('╌')).Skip(1).Reverse().Concat(["text: \"abc\""]));
        Assert.Equal(AskKeyAnswer.Unreadable, (await Refused(new Pane(noSecondRule), Request())).Why);
    }

    // defaultToNo: opens on No and takes no digit; always refused. Text written for the test, not captured.
    [Fact]
    public async Task TheUnnumberedNoFirstLayoutIsRecognisedAndRefusedWithNoKeyPressed()
    {
        var screen = Full().Replace(" ❯ 1. Yes", " ❯ No").Replace("   2. No", "   Yes");

        Assert.Equal(AskKeyAnswer.UnmeasuredLayout, (await Refused(new Pane(screen), Request())).Why);
    }

    [Fact]
    public void EveryRefusalTellsThePersonToAnswerAtTheTerminal()
    {
        Assert.Contains("opens on No on purpose", AskKeyAnswer.Explain(AskKeyAnswer.UnmeasuredLayout));
        Assert.Contains("did not take", AskKeyAnswer.Explain(AskKeyAnswer.DidNotTake));
        Assert.Contains("Answer it at the terminal", AskKeyAnswer.Explain(AskKeyAnswer.InputNotShown));
    }

    [Fact]
    public async Task ARequestWithNoToolInputOrNoServerCannotBeMatched()
    {
        var noInput = Request() with { };
        var bare = new AskRequest("r1", "s1", "mcp__echo__shout", AskRequest.PermissionKind, null, new ChatPrompt("t", []), [], "h", null);

        Assert.Equal(AskKeyAnswer.InputNotShown, (await Refused(new Pane(Full()), bare with { }, StoreWith(bare))).Why);   // server comes from the tool name
        var noServer = new AskRequest("r1", "s1", "shout", AskRequest.PermissionKind, null, new ChatPrompt("t", []), [], "h", null);
        Assert.Equal(AskKeyAnswer.ServerMismatch, (await Refused(new Pane(Full()), noServer, StoreWith(noServer))).Why);
        _ = noInput;
    }

    [Fact]
    public async Task ADialogThatChangesBetweenTheTwoCapturesIsRefusedAndEnterIsNeverPressed()
    {
        var pane = new Pane(Full()) { CaptureOverride = n => n == 2 ? Full().Replace("Do you want to proceed?", "Do you want to go ahead?") : null };

        Assert.Equal(AskKeyAnswer.DialogChanged, (await Refused(pane, Request())).Why);
    }

    [Fact]
    public async Task ADialogThatLosesItsHighlightOrIsReplacedBetweenTheCapturesIsRefused()
    {
        var lost = new Pane(Full()) { CaptureOverride = n => n == 2 ? OnNo(Full()) : null };
        var replaced = new Pane(Full()) { CaptureOverride = n => n == 2 ? Synth("echo — Drop Table: (MCP)", ["text: \"abc\""]) : null };

        Assert.Equal(AskKeyAnswer.NotOnYes, (await Refused(lost, Request())).Why);
        Assert.Contains((await Refused(replaced, Request())).Why, new[] { AskKeyAnswer.ToolNotShown, AskKeyAnswer.DialogChanged });
    }

    [Fact]
    public async Task AFailedSecondCaptureRefuses()
    {
        Assert.Equal(AskKeyAnswer.NoCapture, (await Refused(new Pane(Full()) { CaptureOverride = n => n == 2 ? "" : null }, Request())).Why);
    }

    [Fact]
    public async Task AFailedOrThrowingEnterIsReportedAsPressFailed()
    {
        foreach (var pane in new[] { new Pane(Full()) { PressFails = true }, new Pane(Full()) { PressThrows = true } })
        {
            var result = await Allow(pane, Request());
            Assert.Equal((false, AskKeyAnswer.PressFailed), (result.Pressed, result.Why));
            Assert.Equal(["Enter"], pane.Keys);
        }
    }

    // ---- after Enter ----

    [Fact]
    public async Task AFailedCaptureAfterEnterIsNotGoneAndAnotherDialogOrThePromptIs()
    {
        var failed = new Pane(Full()) { AfterEnter = Full(), CaptureOverride = n => n >= 3 ? "" : null };
        var next = new Pane(Full()) { AfterEnter = Synth("echo — Shout Tool: (MCP)", ["text: \"next\""]) };   // the next call's dialog

        var stillUp = await Allow(failed, Request());
        var gone = await Allow(next, Request());

        Assert.Equal((true, false, AskKeyAnswer.DidNotTake), (stillUp.Pressed, stillUp.Taken, stillUp.Why));
        Assert.Equal(AskKeyAnswer.Window, TimeSpan.FromTicks(failed.Delays.Sum(d => d.Ticks)));
        Assert.True(gone.Taken);
    }

    [Fact]
    public async Task AnEnterThatNeverReachedTheDialogLeavesTheCardAndSaysItDidNotTake()
    {
        var result = await Allow(new Pane(Full()) { EnterIgnored = true }, Request());

        Assert.Equal((true, false, AskKeyAnswer.DidNotTake), (result.Pressed, result.Taken, result.Why));
    }

    [Fact]
    public async Task AnAnswerTheDialogTakesAfterAFewPollsIsStillReportedTaken()
    {
        var pane = new Pane(Full()) { AfterEnter = Full() };
        var polls = 0;
        pane.CaptureOverride = n => n > 2 && ++polls >= 3 ? Idle : null;

        var result = await Allow(pane, Request());

        Assert.True(result.Taken);
        Assert.Equal(3, pane.Delays.Count);   // two reads still showing it, then the first without it, then the second
    }

    [Fact]
    public async Task OneHalfDrawnFrameRightAfterEnterIsNotGone()
    {
        var pane = new Pane(Full()) { AfterEnter = Full() };
        pane.CaptureOverride = n => n == 3 ? "garbled" : null;   // one frame that parses as nothing, then the dialog again

        var result = await Allow(pane, Request());

        Assert.Equal((true, false, AskKeyAnswer.DidNotTake), (result.Pressed, result.Taken, result.Why));
    }

    [Fact]
    public async Task AFieldRowThatNamesNoFieldBeforeTheFirstOneIsUnreadable()
    {
        // The row between the dashed rules has no "name:" shape and nothing came before it to continue.
        var screen = Synth("echo — Shout Tool: (MCP)", ["just some words"]);

        Assert.Equal(AskKeyAnswer.Unreadable, (await Refused(new Pane(screen), Request())).Why);
    }

    [Fact]
    public async Task ADialogQuotedInEarlierOutputWithADifferentLiveDialogUnderItNeverMatches()
    {
        var quoted = Full();   // matches the request; a rule and a ❯ row (live input) sit below its options
        var screen = quoted + "\n" + new string('─', 40) + "\n❯ something the user typed\n";

        Assert.Equal(AskKeyAnswer.Unreadable, (await Refused(new Pane(screen), Request())).Why);
    }

    [Fact]
    public async Task WithNoDelaySeamThePollsRunBackToBackAndStillEnd()
    {
        var pane = new Pane(Full()) { EnterIgnored = true };
        var request = Request();

        var result = await AskKeyAnswer.AllowAsync(Status, request, StoreWith(request), new AskKeyAnswer.Seams(pane.Capture, pane.Press, Pane.Free));

        Assert.Equal(AskKeyAnswer.DidNotTake, result.Why);
    }

    [Fact]
    public async Task AStoreThatThrowsOnRefreshRefusesAsClosed()
    {
        var request = Request();

        var result = await AskKeyAnswer.AllowAsync(Status, request, new ThrowingStore(), new Pane(Full()).Seams());

        Assert.Equal(AskKeyAnswer.Closed, result.Why);
    }

    private sealed class ThrowingStore : IAskRequests
    {
        public AskRequest? OpenFor(string sessionId) => null;
        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => Array.Empty<AskRequest>();
        public void Withdraw(string requestId) { }
        public bool JustLetGo(string sessionId) => false;
        public event Action<string>? Changed { add { } remove { } }
        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer) => Task.FromResult(AskOutcome.Refused);
        public void Refresh() => throw new IOException("folder unreadable");
    }
}

// What the short-pane dialog marks make of QA's real small captures, with the app's own idle reply as
// the clean control (the marks are the typing gate's, so a numbered Yes/No dialog must be seen as one).
public class AskDialogMarksOnRealCapturesTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ask-dialog", name + ".txt"));

    [Theory]
    [InlineData("dialog-55x11")]
    [InlineData("dialog-24x23")]
    [InlineData("dialog-80x23-yes-preselected-mark-raw")]
    public void ARealSmallOrFullDialogCaptureCarriesADialogMark(string name) =>
        Assert.NotNull(PaneScreen.ShortDialogEvidence(ChatTranscript.ScreenLines(Fixture(name)).ToArray()));

    private static string[] Narrow12(string name) =>
        ChatTranscript.ScreenLines(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ask-dialog", "narrow12", name + ".txt"))).ToArray();

    // Claude Code 2.1.348, a background subagent's Bash dialog in a 12x23 pane: the cursor row has scrolled
    // off and the two marks left are cut short. Without reading them the pane looked like nothing.
    [Fact]
    public void ADialogInA12ColumnPaneIsRecognisedFromItsTwoCutMarks() =>
        Assert.Equal("more", PaneScreen.ShortDialogEvidence(Narrow12("waiting-subagent-bash")));

    [Fact]
    public void TheCutScrollHintAndTheCutKeyHintEachCountOnTheirOwn()
    {
        Assert.Equal("more", PaneScreen.ShortDialogEvidence([" ↑ 55 more …"]));
        Assert.Equal("more", PaneScreen.ShortDialogEvidence([" ↓ 3 more…"]));
        Assert.Equal("more", PaneScreen.ShortDialogEvidence([" ↑ 9 more li…"]));
        Assert.Equal("hint", PaneScreen.ShortDialogEvidence(["  · esc to…"]));
        Assert.Equal("hint", PaneScreen.ShortDialogEvidence(["  · enter to…"]));
        Assert.Equal("hint", PaneScreen.ShortDialogEvidence(["· esc to cancel"]));
    }

    [Theory]
    [InlineData(" ↑ 55 more things…")]       // not a prefix of "lines"
    [InlineData(" ↑ more …")]                // no number
    [InlineData(" ↑ 55 moreover…")]          // not the word
    [InlineData("  · escape to…")]           // not the key
    [InlineData("  · esc tomorrow")]         // not the hint
    [InlineData("  · enter")]                // cut before "to"
    [InlineData("Press enter to continue or esc to close.")]
    public void NearMissesOfTheCutMarksCarryNone(string line) =>
        Assert.Null(PaneScreen.ShortDialogEvidence([line]));

    [Fact]
    public void TheIdleAndEveryBusyFrameOfThatSameRunCarryNone()
    {
        Assert.Null(PaneScreen.ShortDialogEvidence(Narrow12("idle")));
        var busy = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ask-dialog", "narrow12"), "busy-*.txt");
        Assert.Equal(15, busy.Length);
        foreach (var f in busy)
            Assert.Null(PaneScreen.ShortDialogEvidence(ChatTranscript.ScreenLines(File.ReadAllText(f)).ToArray()));
    }

    [Fact]
    public void AnIdlePromptCarriesNone() =>
        Assert.Null(PaneScreen.ShortDialogEvidence(ChatTranscript.ScreenLines("\n❯ \n").ToArray()));

    [Fact]
    public async Task AHoldRefusesAndReleasesTheLockWhenAnotherAnswerIsAlreadyMarkedOnThePane()
    {
        var status = new SessionStatus { SessionId = "s-hold3", Title = "t", TmuxPane = "%hold-test3" };
        // Another answer's mark with the pane's lock free: the only way to reach the second check without racing a thread.
        var answering = (System.Collections.Concurrent.ConcurrentDictionary<string, bool>)typeof(TypingGate)
            .GetField("Answering", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var key = (string)typeof(TypingGate).GetMethod("PaneKey", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [status])!;
        Assert.True(answering.TryAdd(key, true));
        try
        {
            Assert.Null(await TypingGate.HoldForAnswerAsync(status, TimeSpan.FromMilliseconds(50)));
            // The lock was given back: it can be taken straight away.
            var gate = TypingGate.PaneLock(status);
            Assert.True(await gate.WaitAsync(TimeSpan.FromMilliseconds(50)));
            gate.Release();
        }
        finally { answering.TryRemove(key, out _); }
    }
}
