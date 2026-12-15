using System.Text.RegularExpressions;
using Orbweaver;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-560: the verified key press for an approval a hook allow cannot answer. The dialogs are QA's real
// captures of Claude Code 2.1.348 (80x23, 55x11, 24x23; see Fixtures/ask-dialog/README.md). The one
// layout with no capture, the unnumbered No-first one, appears here only as a refusal control, in text
// written for the test.
public class AskKeyAnswerTests
{
    private static readonly SessionStatus Status = new() { SessionId = "s1", Title = "t" };

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ask-dialog", name + ".txt"));

    private static string Full(string text = "abc") => Fixture("dialog-80x23-yes-preselected-mark-raw").Replace("\"abc\"", $"\"{text}\"");
    private static string Small55() => Fixture("dialog-55x11");
    private static string Narrow24() => Fixture("dialog-24x23");
    private const string Idle = "\n❯ \n";

    private static AskRequest Request(string id = "r1", string tool = "mcp__echo__shout", params string[] input) =>
        new(id, "s1", tool, AskRequest.PermissionKind, null, new ChatPrompt("t", []),
            [tool, .. (input.Length == 0 ? ["text: abc"] : input)], "h", null);

    // A pane that answers keys as the terminal does: Up/Down move the ❯ among the numbered rows, Enter
    // answers (the screen becomes AfterEnter), a digit would answer at once (and must never be sent).
    private sealed class Pane(string screen)
    {
        public string Screen = screen, AfterEnter = Idle;
        public readonly List<string> Keys = new();
        public int Captures;
        public bool PressFails, PressThrows, CaptureThrows, EnterIgnored;
        public Func<int, string?>? CaptureOverride;   // by capture number, 1-based; null = the live screen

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
            if (key is "Down" or "Up") Screen = Highlight(Screen, key == "Down" ? +1 : -1);
            if (key == "Enter" && !EnterIgnored) Screen = AfterEnter;
            return Task.FromResult(true);
        }

        public List<TimeSpan> Delays = new();
        public Task Delay(TimeSpan t) { Delays.Add(t); return Task.CompletedTask; }

        public AskKeyAnswer.Seams Seams(Func<SessionStatus, Task<Func<Task>?>>? zoom = null, Func<SessionStatus, Task<Func<Task>?>>? hold = null) =>
            new(Capture, Press, zoom, hold, Delay);
    }

    private static readonly Regex NumberedRow = new(@"^(\s*)(❯ )?(\d\. (Yes|No))$");

    private static string Highlight(string screen, int by)
    {
        var lines = screen.Split('\n');
        var rows = Enumerable.Range(0, lines.Length).Where(i => NumberedRow.IsMatch(lines[i])).ToList();
        var now = rows.FindIndex(i => lines[i].Contains('❯'));
        var to = Math.Clamp(now + by, 0, rows.Count - 1);
        foreach (var i in rows) lines[i] = NumberedRow.Replace(lines[i], m => m.Groups[1].Value.TrimEnd() + " " + m.Groups[3].Value);
        lines[rows[to]] = NumberedRow.Replace(lines[rows[to]], m => " ❯ " + m.Groups[3].Value);
        return string.Join('\n', lines);
    }

    private static string OnNo(string screen) => Highlight(screen, +1);

    // ---- the real dialog, answered ----

    [Fact]
    public async Task TheRealDialogIsAnsweredByEnterAloneWhenYesIsAlreadyHighlightedThenSeenGone()
    {
        var pane = new Pane(Full());

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams());

        Assert.Equal((true, true, ""), (result.Pressed, result.Taken, result.Why));
        Assert.Equal(["Enter"], pane.Keys);
    }

    [Fact]
    public async Task AHighlightOnNoIsMovedUpToYesAndReadBackBeforeEnter()
    {
        var pane = new Pane(OnNo(Full()));

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams());

        Assert.True(result.Taken);
        Assert.Equal(["Up", "Enter"], pane.Keys);
    }

    [Fact]
    public async Task NoDigitIsEverSentBecauseADigitAnswersBeforeTheSecondRead()
    {
        var pane = new Pane(OnNo(Full()));

        await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams());

        Assert.DoesNotContain(pane.Keys, k => k.Length == 1 && char.IsDigit(k[0]));
    }

    // ---- a pane too small to show the tool whole ----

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
    public async Task ASmallPaneIsZoomedReadAgainAnsweredAndPutBack(string size)
    {
        var pane = new Pane(size == "55" ? Small55() : Narrow24());
        var zoom = new Zoomer(pane, Full());
        var request = Request(input: "text: abc");

        var result = await AskKeyAnswer.AllowAsync(Status, request, [], pane.Seams(zoom.Zoom));

        Assert.True(result.Taken);
        Assert.Equal((1, 1), (zoom.Zooms, zoom.Releases));
    }

    [Theory]
    [InlineData("55")]
    [InlineData("24")]
    public async Task ASmallPaneWithNoZoomOrWhoseZoomedReadStillCutsTheToolIsRefusedAndKept(string size)
    {
        var small = size == "55" ? Small55() : Narrow24();

        var noZoom = new Pane(small);
        var a = await AskKeyAnswer.AllowAsync(Status, Request(input: "text: sz"), [], noZoom.Seams());

        var stillCut = new Pane(small);
        var zoom = new Zoomer(stillCut, small);
        var b = await AskKeyAnswer.AllowAsync(Status, Request(input: "text: sz"), [], stillCut.Seams(zoom.Zoom));

        Assert.Equal((false, AskKeyAnswer.ToolNotShown), (a.Pressed, a.Why));
        Assert.Equal((false, AskKeyAnswer.ToolNotShown), (b.Pressed, b.Why));
        Assert.Empty(noZoom.Keys);
        Assert.Empty(stillCut.Keys);
        Assert.Equal((1, 1), (zoom.Zooms, zoom.Releases));   // zoomed once and put back
    }

    [Fact]
    public async Task ASmallPaneThatCannotBeZoomedIsRefused()
    {
        var pane = new Pane(Small55());

        var result = await AskKeyAnswer.AllowAsync(Status, Request(input: "text: sz"), [], pane.Seams(new Zoomer(pane, Full()) { Unavailable = true }.Zoom));

        Assert.Equal(AskKeyAnswer.ZoomUnavailable, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task AReleaseThatThrowsDoesNotUndoAnAnswerThatWentThrough()
    {
        var pane = new Pane(Small55());

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams(_ =>
        {
            pane.Screen = Full();
            return Task.FromResult<Func<Task>?>(() => throw new InvalidOperationException("tmux went away"));
        }));

        Assert.True(result.Taken);
    }

    // ---- the pane's lock ----

    [Fact]
    public async Task ABusyPaneIsRefusedAndAFreePaneIsLockedUntilAfterTheZoomIsPutBack()
    {
        var order = new List<string>();
        var pane = new Pane(Small55());
        var zoom = new Zoomer(pane, Full());

        var busy = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams(hold: _ => Task.FromResult<Func<Task>?>(null)));
        Assert.Equal(AskKeyAnswer.PaneBusy, busy.Why);
        Assert.Equal(0, pane.Captures);

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams(
            async s => { order.Add("zoom"); return await zoom.Zoom(s) is { } undo ? async () => { order.Add("unzoom"); await undo(); } : null; },
            _ => { order.Add("lock"); return Task.FromResult<Func<Task>?>(() => { order.Add("unlock"); return Task.CompletedTask; }); }));

        Assert.True(result.Taken);
        Assert.Equal(["lock", "zoom", "unzoom", "unlock"], order);
    }

    // ---- refusals press nothing they should not ----

    private static async Task<(AskKeyAnswer.Result Result, Pane Pane)> Refused(Pane pane, AskRequest? request = null,
        IReadOnlyList<AskRequest>? others = null)
    {
        var result = await AskKeyAnswer.AllowAsync(Status, request ?? Request(), others ?? [], pane.Seams());
        Assert.False(result.Pressed);
        Assert.DoesNotContain("Enter", pane.Keys);
        return (result, pane);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ANullOrBlankCaptureRefusesWithNothingPressed(string? screen)
    {
        var (result, pane) = await Refused(new Pane("x") { CaptureOverride = _ => screen ?? "" });
        Assert.Equal(AskKeyAnswer.NoCapture, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task AThrowingCaptureRefuses()
    {
        var (result, _) = await Refused(new Pane(Full()) { CaptureThrows = true });
        Assert.Equal(AskKeyAnswer.NoCapture, result.Why);
    }

    [Fact]
    public async Task AScreenThatIsNotADialogIsUnreadable()
    {
        var (result, pane) = await Refused(new Pane("❯ \nsome unrelated text"));
        Assert.Equal(AskKeyAnswer.Unreadable, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task ADialogWithTwoYesRowsOrNoNoIsRefused()
    {
        var twoYes = Full().Replace("2. No", "2. Yes");
        var noNo = Full().Replace("   2. No\n", "");

        Assert.Equal(AskKeyAnswer.Unreadable, (await Refused(new Pane(twoYes))).Result.Why);
        Assert.Equal(AskKeyAnswer.Unreadable, (await Refused(new Pane(noNo))).Result.Why);
    }

    // The unnumbered No-first layout appeared once, on a permanent delete, and nobody captured it or
    // measured its keys. These lines are written for the test, not copied from a terminal.
    [Fact]
    public async Task TheUnnumberedNoFirstLayoutIsRecognisedAndRefusedWithNoKeyPressed()
    {
        var screen = Full().Replace("❯ 1. Yes", "❯ No").Replace("   2. No", "  Yes");

        var (result, pane) = await Refused(new Pane(screen));

        Assert.Equal(AskKeyAnswer.UnmeasuredLayout, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Theory]
    [InlineData("echo — Shout Tool: (MCP)", "other — Shout Tool: (MCP)")]     // another server
    [InlineData("echo — Shout Tool: (MCP)", "echo — Whisper Tool: (MCP)")]    // another tool
    [InlineData("echo — Shout Tool: (MCP)", "echo — Shout To… (MCP)")]        // a cut title
    [InlineData("echo — Shout Tool: (MCP)", "Shout Tool: (MCP)")]            // no header shape
    public async Task ADialogWhoseHeaderIsNotThisToolWholeIsRefused(string was, string now)
    {
        var (result, pane) = await Refused(new Pane(Full().Replace(was, now)));

        Assert.Equal(AskKeyAnswer.ToolNotShown, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Theory]
    [InlineData("mcp__echo")]       // too few parts
    [InlineData("bash__echo__shout")]   // not an MCP tool
    [InlineData("mcp____shout")]    // no server
    public async Task AToolThatIsNotAnMcpNameCannotBeMatchedToADialogSoItIsRefused(string tool)
    {
        var (result, _) = await Refused(new Pane(Full()), Request(tool: tool));
        Assert.Equal(AskKeyAnswer.ToolNotShown, result.Why);
    }

    [Fact]
    public async Task ADialogWhoseInputValueDiffersIsRefused()
    {
        var (result, _) = await Refused(new Pane(Full("xyz")));
        Assert.Equal(AskKeyAnswer.InputNotShown, result.Why);
    }

    [Fact]
    public async Task AValueTheTerminalWrappedAcrossRowsStillMatches()
    {
        var wrapped = Full().Replace("text: \"abc\"", "text: \"a\n b\n c\"");
        Assert.True((await AskKeyAnswer.AllowAsync(Status, Request(), [], new Pane(wrapped).Seams())).Taken);
    }

    [Theory]
    [InlineData("text: abc…")]                                  // the screen's value is cut
    [InlineData("text: abc… (cut, 4000 characters in all)")]    // the payload's own cut
    public async Task ACutValueIsNeverAcceptedWhateverTheDialogShows(string previewLine)
    {
        var (result, pane) = await Refused(new Pane(Full()), Request(input: previewLine));

        Assert.Equal(AskKeyAnswer.InputNotShown, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task ACutValueOnTheScreenIsRefusedEvenWhenItsVisiblePartMatches()
    {
        var onScreenCut = Full().Replace("text: \"abc\"", "text: \"the customer asked tw…");

        var (result, _) = await Refused(new Pane(onScreenCut), Request(input: "text: the customer asked twice and so on"));

        Assert.Equal(AskKeyAnswer.InputNotShown, result.Why);
    }

    // ---- two requests that could be this dialog ----

    [Fact]
    public async Task TwoOpenRequestsForTheSameToolWithTheSameInputAreBothRefused()
    {
        var a = Request("r1");
        var b = Request("r2");

        foreach (var request in new[] { a, b })
        {
            var (result, pane) = await Refused(new Pane(Full()), request, [a, b]);
            Assert.Equal(AskKeyAnswer.Ambiguous, result.Why);
            Assert.Empty(pane.Keys);
        }
    }

    [Fact]
    public async Task TwoOpenRequestsForTheSameToolWithDifferentInputAreToldApart()
    {
        var mine = Request("r1");
        var theirs = Request("r2", input: "text: zzz");
        var otherTool = Request("r3", "mcp__echo__whisper");

        Assert.True((await AskKeyAnswer.AllowAsync(Status, mine, [mine, theirs, otherTool], new Pane(Full()).Seams())).Taken);
        Assert.Equal(AskKeyAnswer.InputNotShown, (await AskKeyAnswer.AllowAsync(Status, theirs, [mine, theirs], new Pane(Full()).Seams())).Why);
    }

    // ---- the dialog moves between the two captures ----

    [Fact]
    public async Task ADialogThatChangesBetweenTheTwoCapturesIsRefusedAndEnterIsNeverPressed()
    {
        var pane = new Pane(OnNo(Full()));
        pane.CaptureOverride = n => n == 1 ? null : Full().Replace("Do you want to proceed?", "Do you want to go ahead?");

        var (result, _) = await Refused(pane);

        Assert.Equal(AskKeyAnswer.DialogChanged, result.Why);
        Assert.Equal(["Up"], pane.Keys);
    }

    [Fact]
    public async Task ADialogReplacedByAnotherToolBetweenTheCapturesIsRefused()
    {
        var pane = new Pane(OnNo(Full()));
        pane.CaptureOverride = n => n == 1 ? null : Full().Replace("echo — Shout Tool:", "echo — Drop Table:");

        var (result, _) = await Refused(pane);

        Assert.Equal(AskKeyAnswer.ToolNotShown, result.Why);
    }

    [Fact]
    public async Task AHighlightThatDidNotMoveOntoYesIsRefused()
    {
        var pane = new Pane(OnNo(Full()));
        pane.CaptureOverride = n => n == 1 ? null : OnNo(Full());   // the keys had no effect

        var (result, _) = await Refused(pane);

        Assert.Equal(AskKeyAnswer.NotOnYes, result.Why);
        Assert.Equal(["Up"], pane.Keys);
    }

    [Fact]
    public async Task AFailedCaptureAfterTheMoveRefuses()
    {
        var pane = new Pane(OnNo(Full()));
        pane.CaptureOverride = n => n == 1 ? null : "";

        var (result, _) = await Refused(pane);

        Assert.Equal(AskKeyAnswer.NoCapture, result.Why);
    }

    [Fact]
    public async Task AFailedMoveKeyRefusesAndAFailedOrThrowingEnterIsReportedAsPressFailed()
    {
        Assert.Equal(AskKeyAnswer.PressFailed, (await Refused(new Pane(OnNo(Full())) { PressFails = true })).Result.Why);

        foreach (var pane in new[] { new Pane(Full()) { PressFails = true }, new Pane(Full()) { PressThrows = true } })
        {
            var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams());
            Assert.Equal((false, AskKeyAnswer.PressFailed), (result.Pressed, result.Why));
            Assert.Equal(["Enter"], pane.Keys);
        }
    }

    // ---- after Enter ----

    [Fact]
    public async Task AFailedCaptureAfterEnterIsNotGoneAndAnotherDialogOrThePromptIs()
    {
        var failed = new Pane(Full()) { AfterEnter = Full() };
        failed.CaptureOverride = n => n >= 3 && n < 6 ? "" : null;   // the dialog stays, and three reads fail in a row
        failed.Press(Status, "noop");
        var next = new Pane(Full());
        next.AfterEnter = Full().Replace("echo — Shout Tool:", "echo — Drop Table:");   // the next call's dialog

        var stillUp = await AskKeyAnswer.AllowAsync(Status, Request(), [], failed.Seams());
        var gone = await AskKeyAnswer.AllowAsync(Status, Request(), [], next.Seams());

        Assert.Equal((true, false, AskKeyAnswer.DidNotTake), (stillUp.Pressed, stillUp.Taken, stillUp.Why));
        Assert.Equal(AskKeyAnswer.Window, TimeSpan.FromTicks(failed.Delays.Sum(d => d.Ticks)));
        Assert.True(gone.Taken);
    }

    [Fact]
    public async Task AnEnterThatNeverReachedTheDialogLeavesTheCardAndSaysItDidNotTake()
    {
        var pane = new Pane(Full()) { EnterIgnored = true };

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams());

        Assert.Equal((true, false, AskKeyAnswer.DidNotTake), (result.Pressed, result.Taken, result.Why));
    }

    [Fact]
    public async Task AnAnswerTheDialogTakesAfterAFewPollsIsStillReportedTaken()
    {
        var pane = new Pane(Full());
        pane.AfterEnter = Full();
        var polls = 0;
        pane.CaptureOverride = n => n > 2 && ++polls == 3 ? Idle : null;

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams());

        Assert.True(result.Taken);
        Assert.Equal(2, pane.Delays.Count);
    }

    [Fact]
    public async Task WithNoDelaySeamThePollsRunBackToBackAndStillEnd()
    {
        var pane = new Pane(Full()) { EnterIgnored = true };

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], new AskKeyAnswer.Seams(pane.Capture, pane.Press));

        Assert.Equal(AskKeyAnswer.DidNotTake, result.Why);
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

    [Fact]
    public void AnIdlePromptCarriesNone() =>
        Assert.Null(PaneScreen.ShortDialogEvidence(ChatTranscript.ScreenLines("\n❯ \n").ToArray()));
}
