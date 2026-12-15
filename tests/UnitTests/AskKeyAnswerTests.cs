using Orbweaver;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-560: the verified key press for an approval a hook allow cannot answer. The screens here are
// MADE UP in the two layouts the plan names (numbered `1. Yes / 2. No` with Yes highlighted, and
// unnumbered `No / Yes` with No highlighted); Ines's real captures replace them, and NamesTool and
// ShowsInput are the two functions that change with them.
public class AskKeyAnswerTests
{
    private static readonly SessionStatus Status = new() { SessionId = "s1", Title = "t" };

    private const string Numbered = """
        Tool use

          widget-shop - delete_order (MCP)(order_id: 4471, reason: duplicate)

        Do you want to proceed?
        ❯ 1. Yes
          2. No
        """;

    private const string Unnumbered = """
        Tool use

          widget-shop - delete_order (MCP)(order_id: 4471, reason: duplicate)

        Do you want to proceed?
        ❯ No
          Yes
        """;

    private static string Move(string screen, int to)
    {
        // Moves the ❯ to the option-th option row, as the terminal does.
        var lines = screen.Split('\n').Select(l => l.Replace("❯ ", "  ")).ToList();
        var rows = lines.Select((l, i) => (l, i)).Where(t => t.l.Trim().TrimStart('1', '2', '.', ' ') is "Yes" or "No").Select(t => t.i).ToList();
        lines[rows[to]] = "❯ " + lines[rows[to]].TrimStart();
        return string.Join('\n', lines);
    }

    private static AskRequest Request(string id = "r1", string tool = "mcp__widget-shop__delete_order", params string[] preview) =>
        new(id, "s1", tool, AskRequest.PermissionKind, null, new ChatPrompt("t", []),
            preview.Length == 0 ? ["order_id: 4471", "reason: duplicate"] : preview, "h", null);

    // A pane that answers keys as the terminal does: Down/Up move the highlight, Enter is recorded.
    private sealed class Pane(string screen)
    {
        public string Screen = screen;
        public readonly List<string> Keys = new();
        public int Captures;
        public bool PressFails, CaptureThrows, DropToolAfterMove;
        public Func<int, string?>? CaptureOverride;   // by capture number, 1-based
        public int HighlightedOption;

        public Task<string?> Capture(SessionStatus _)
        {
            Captures++;
            if (CaptureThrows) throw new InvalidOperationException("tmux went away");
            return Task.FromResult(CaptureOverride?.Invoke(Captures) ?? Screen);
        }

        public Task<bool> Press(SessionStatus _, string key)
        {
            Keys.Add(key);
            if (PressFails) return Task.FromResult(false);
            if (key == "Down") HighlightedOption = 1;
            if (key == "Up") HighlightedOption = 0;
            if (key is "Down" or "Up") Screen = Move(Screen, HighlightedOption);
            return Task.FromResult(true);
        }

        public AskKeyAnswer.Seams Seams(Func<SessionStatus, Task<Func<Task>?>>? zoom = null) => new(Capture, Press, zoom);
    }

    private static Pane NumberedPane() => new(Numbered) { HighlightedOption = 0 };
    private static Pane UnnumberedPane() => new(Unnumbered) { HighlightedOption = 0 };

    // ---- both layouts ----

    [Fact]
    public async Task TheNumberedLayoutIsAlreadyOnYesSoOnlyEnterIsPressed()
    {
        var pane = NumberedPane();

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams());

        Assert.True(result.Pressed);
        Assert.Equal(["Enter"], pane.Keys);
        Assert.Equal(2, pane.Captures);   // before the move and after it
    }

    [Fact]
    public async Task TheUnnumberedLayoutHasNoHighlightedYesSoItIsMovedThereAndReadBackBeforeEnter()
    {
        var pane = UnnumberedPane();

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams());

        Assert.True(result.Pressed);
        Assert.Equal(["Down", "Enter"], pane.Keys);
        Assert.Contains("❯ Yes", pane.Screen);
    }

    [Fact]
    public async Task YesIsFoundWhereverItIsAndTheHighlightMovesUpToIt()
    {
        // Numbered, but with Yes second and the highlight on the first option.
        var pane = new Pane("""
            widget-shop - delete_order (MCP)(order_id: 4471, reason: duplicate)
            ❯ 1. No
              2. Yes
            """);

        Assert.True((await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams())).Pressed);
        Assert.Equal(["Down", "Enter"], pane.Keys);
    }

    // ---- every refusal presses nothing it should not ----

    private static async Task<(AskKeyAnswer.Result Result, Pane Pane)> Refused(Pane pane, AskRequest? request = null,
        IReadOnlyList<AskRequest>? others = null, Func<SessionStatus, Task<Func<Task>?>>? zoom = null)
    {
        var result = await AskKeyAnswer.AllowAsync(Status, request ?? Request(), others ?? [], pane.Seams(zoom));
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
        var (result, pane) = await Refused(new Pane(Numbered) { CaptureThrows = true });
        Assert.Equal(AskKeyAnswer.NoCapture, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task AScreenThatIsNotThisDialogIsUnreadable()
    {
        var (result, _) = await Refused(new Pane("❯ \nsome unrelated text"));
        Assert.Equal(AskKeyAnswer.Unreadable, result.Why);
    }

    [Theory]
    [InlineData("""
        widget-shop - delete_order (MCP)(order_id: 4471, reason: duplicate)
        ❯ 1. Yes
          2. Yes
          3. No
        """)]   // two Yes rows
    [InlineData("""
        widget-shop - delete_order (MCP)(order_id: 4471, reason: duplicate)
        ❯ 1. Yes
        """)]   // no No
    public async Task ADialogWithoutExactlyOneYesAndANoIsRefused(string screen)
    {
        var (result, pane) = await Refused(new Pane(screen));
        Assert.Equal(AskKeyAnswer.Unreadable, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task ADialogForAnotherToolIsRefused()
    {
        var (result, pane) = await Refused(new Pane(Numbered.Replace("delete_order", "list_orders")));
        Assert.Equal(AskKeyAnswer.ToolNotShown, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task ADialogWhoseInputValuesDifferIsRefused()
    {
        var (result, pane) = await Refused(new Pane(Numbered.Replace("4471", "9999")));
        Assert.Equal(AskKeyAnswer.InputNotShown, result.Why);
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task AValueTheTerminalWrappedAcrossRowsStillMatches()
    {
        var pane = new Pane("""
            widget-shop - delete_order (MCP)(order_id:
            4471, reason: dup
            licate)
            ❯ 1. Yes
              2. No
            """);

        Assert.True((await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams())).Pressed);
    }

    // ---- a cut value ----

    private const string Cut = """
        widget-shop - delete_order (MCP)(order_id: 4471, note: the customer asked twice and so…
        ❯ 1. Yes
          2. No
        """;

    private static AskRequest LongRequest(string id = "r1") =>
        Request(id, preview: ["order_id: 4471", "note: the customer asked twice and so we are removing the duplicate"]);

    [Fact]
    public async Task ACutValueIsAcceptedWhenItIsTheOnlyRequestAndTheDialogMarksTheCut()
    {
        var pane = new Pane(Cut);

        Assert.True((await AskKeyAnswer.AllowAsync(Status, LongRequest(), [LongRequest()], pane.Seams())).Pressed);
    }

    [Fact]
    public async Task ACutValueIsRefusedWhenAnotherRequestIsOpenForTheSession()
    {
        var other = Request("r2", "mcp__widget-shop__list_orders");

        var (result, _) = await Refused(new Pane(Cut), LongRequest(), [LongRequest(), other]);

        Assert.Equal(AskKeyAnswer.InputNotShown, result.Why);
    }

    [Fact]
    public async Task ACutValueIsRefusedWhenTheDialogDoesNotMarkTheCut()
    {
        var (result, _) = await Refused(new Pane(Cut.Replace("…", "")), LongRequest(), [LongRequest()]);
        Assert.Equal(AskKeyAnswer.InputNotShown, result.Why);
    }

    [Fact]
    public async Task ACutValueIsRefusedWhenWhatIsShownIsNotTheStartOfTheValue()
    {
        var (result, _) = await Refused(new Pane(Cut.Replace("the customer asked twice and so", "something entirely different")), LongRequest(), [LongRequest()]);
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
            var (result, pane) = await Refused(NumberedPane(), request, [a, b]);
            Assert.Equal(AskKeyAnswer.Ambiguous, result.Why);
            Assert.Empty(pane.Keys);
        }
    }

    [Fact]
    public async Task TwoOpenRequestsForTheSameToolWithDifferentInputAreToldApart()
    {
        var mine = Request("r1");
        var theirs = Request("r2", preview: ["order_id: 8888", "reason: fraud"]);
        var pane = NumberedPane();

        Assert.True((await AskKeyAnswer.AllowAsync(Status, mine, [mine, theirs], pane.Seams())).Pressed);
        Assert.Equal(["Enter"], pane.Keys);
    }

    // ---- the dialog moves between the two captures ----

    [Fact]
    public async Task ADialogThatChangesBetweenTheTwoCapturesIsRefusedAndEnterIsNeverPressed()
    {
        var pane = UnnumberedPane();
        pane.CaptureOverride = n => n == 1 ? null : Move(Unnumbered.Replace("duplicate", "duplicate").Replace("Do you want to proceed?", "Do you want to proceed with this other call?"), 1);

        var (result, _) = await Refused(pane);

        Assert.Equal(AskKeyAnswer.DialogChanged, result.Why);
        Assert.Equal(["Down"], pane.Keys);
    }

    [Fact]
    public async Task ADialogThatIsReplacedByAnotherToolBetweenTheCapturesIsRefused()
    {
        var pane = UnnumberedPane();
        pane.CaptureOverride = n => n == 1 ? null : "other-tool - drop_table (MCP)(name: users)\n  No\n❯ Yes";

        var (result, _) = await Refused(pane);

        Assert.Equal(AskKeyAnswer.ToolNotShown, result.Why);
    }

    [Fact]
    public async Task AHighlightThatDidNotMoveOntoYesIsRefused()
    {
        var pane = UnnumberedPane();
        pane.CaptureOverride = n => n == 1 ? null : Unnumbered;   // the keys had no effect: still on No

        var (result, pane2) = await Refused(pane);

        Assert.Equal(AskKeyAnswer.NotOnYes, result.Why);
        Assert.Equal(["Down"], pane2.Keys);
    }

    [Fact]
    public async Task AFailedCaptureAfterTheMoveRefuses()
    {
        var pane = UnnumberedPane();
        pane.CaptureOverride = n => n == 1 ? null : "";

        var (result, _) = await Refused(pane);

        Assert.Equal(AskKeyAnswer.NoCapture, result.Why);
    }

    [Fact]
    public async Task AFailedMoveKeyRefusesAndAFailedEnterIsReported()
    {
        var (result, _) = await Refused(new Pane(Unnumbered) { PressFails = true });
        Assert.Equal(AskKeyAnswer.PressFailed, result.Why);

        var enter = new Pane(Numbered) { PressFails = true };   // already on Yes, so Enter is the first key
        var enterResult = await AskKeyAnswer.AllowAsync(Status, Request(), [], enter.Seams());
        Assert.Equal((false, AskKeyAnswer.PressFailed), (enterResult.Pressed, enterResult.Why));
        Assert.Equal(["Enter"], enter.Keys);
    }

    [Fact]
    public async Task AThrowingKeySenderIsARefusalNotACrash()
    {
        var seams = new AskKeyAnswer.Seams(new Pane(Numbered).Capture, (_, _) => throw new InvalidOperationException("tmux went away"));

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], seams);

        Assert.Equal((false, AskKeyAnswer.PressFailed), (result.Pressed, result.Why));
    }

    // ---- a pane too small to show the tool whole ----

    private const string CutTitle = """
        widget-shop - dele…
        ❯ 1. Yes
          2. No
        """;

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

    [Fact]
    public async Task ASmallPaneIsZoomedReadAgainAndPutBackAfterTheEnter()
    {
        var pane = new Pane(CutTitle);
        var zoom = new Zoomer(pane, Numbered);

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams(zoom.Zoom));

        Assert.True(result.Pressed);
        Assert.Equal(["Enter"], pane.Keys);
        Assert.Equal((1, 1), (zoom.Zooms, zoom.Releases));
    }

    [Fact]
    public async Task ASmallPaneThatStillDoesNotShowTheToolWhenZoomedIsRefusedAndPutBack()
    {
        var pane = new Pane(CutTitle);
        var zoom = new Zoomer(pane, CutTitle);

        var (result, _) = await Refused(pane, zoom: zoom.Zoom);

        Assert.Equal(AskKeyAnswer.ToolNotShown, result.Why);
        Assert.Equal((1, 1), (zoom.Zooms, zoom.Releases));
        Assert.Empty(pane.Keys);
    }

    [Fact]
    public async Task ASmallPaneThatCannotBeZoomedIsRefused()
    {
        var pane = new Pane(CutTitle);

        var (result, _) = await Refused(pane, zoom: new Zoomer(pane, Numbered) { Unavailable = true }.Zoom);

        Assert.Equal(AskKeyAnswer.ZoomUnavailable, result.Why);
    }

    [Fact]
    public async Task ASmallPaneWithNoZoomSeamIsRefusedAsItWas()
    {
        var (result, _) = await Refused(new Pane(CutTitle));
        Assert.Equal(AskKeyAnswer.ToolNotShown, result.Why);
    }

    [Fact]
    public async Task AReleaseThatThrowsDoesNotUndoAPressThatWentThrough()
    {
        var pane = new Pane(CutTitle);

        var result = await AskKeyAnswer.AllowAsync(Status, Request(), [], pane.Seams(_ =>
        {
            pane.Screen = Numbered;
            return Task.FromResult<Func<Task>?>(() => throw new InvalidOperationException("tmux went away"));
        }));

        Assert.True(result.Pressed);
    }

    // ---- the input comparison on its own ----

    [Theory]
    [InlineData("x(a: 1)", "a: 1", 1)]
    [InlineData("x(a: 1)", "a: 2", 0)]
    [InlineData("x", "", 1)]
    public void InputIsComparedIgnoringCaseAndWhitespace(string screen, string line, int expected)
    {
        var request = Request(preview: line.Length == 0 ? [" "] : [line]);
        Assert.Equal((AskKeyAnswer.InputShown)expected, AskKeyAnswer.ShowsInput(new string(screen.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant(), request, soleRequest: true));
    }
}
