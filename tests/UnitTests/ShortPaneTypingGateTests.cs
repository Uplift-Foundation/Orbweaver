using Orbweaver;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-554: a send to an idle session whose tmux pane is too short for Claude Code to draw
// its prompt box. The screens are real captures (ShortPaneFixtures); tmux is a fake
// probe that counts how often the pane was zoomed and put back, because "always put back"
// is half of the rule.
public class ShortPaneTypingGateTests
{
    private static readonly SessionStatus Status = new() { Title = "ssky-07-qa", TmuxPane = "%3", TmuxSocket = "/tmp/s" };

    private sealed class Tmux
    {
        public PaneGeometry? Geometry = new(55, 3, 0, false);
        public bool ThrowGeometry;
        public bool ToggleOk = true;
        public bool ThrowToggle;
        public bool StillShortWhenZoomed;
        public int Toggles;
        public int GeometryReads;

        // What the capture shows: the short pane's one status line until the pane has
        // been zoomed (an odd number of toggles), then `Zoomed`. RedrawAfter is how many
        // reads of the zoomed pane still show the old screen, Claude Code's redraw lag.
        public string Short = ShortPaneFixtures.Rows3;
        public string Zoomed = ShortPaneFixtures.Rows9;
        public int RedrawAfter;
        public int Captures;
        public int ZoomedReads;
        public string? Record = "idle";

        public bool IsZoomed => Toggles % 2 == 1;

        public PaneProbe Probe => new(
            _ =>
            {
                GeometryReads++;
                if (ThrowGeometry) throw new InvalidOperationException("tmux went away");
                return Task.FromResult(Geometry is { } g && IsZoomed ? g with { Height = StillShortWhenZoomed ? g.Height : 12, Zoomed = true } : Geometry);
            },
            _ =>
            {
                if (ThrowToggle) throw new InvalidOperationException("tmux went away");
                if (ToggleOk) Toggles++;
                return Task.FromResult(ToggleOk);
            });

        public Task<string?> Capture(SessionStatus _)
        {
            Captures++;
            if (!IsZoomed) return Task.FromResult<string?>(Short);
            return Task.FromResult<string?>(ZoomedReads++ < RedrawAfter ? Short : Zoomed);
        }

        public Task<TypingVerdict> Judge() => TypingGate.JudgeAsync(Status, _ => Record, Capture, true, Probe);

        public Task<TypingVerdict> JudgeWait(List<TimeSpan>? waits = null) => TypingGate.JudgeWithWaitAsync(
            Status, _ => Record, Capture, true,
            t => { waits?.Add(t); return Task.CompletedTask; }, Probe);
    }

    // ---- geometry ---------------------------------------------------------

    [Theory]
    [InlineData("55 3 0 0", 55, 3, 0, false)]
    [InlineData("80 24 1 0\n", 80, 24, 1, false)]
    [InlineData("  80 12 0 1  ", 80, 12, 0, true)]
    public void GeometryParsesTmuxsAnswer(string output, int w, int h, int attached, bool zoomed) =>
        Assert.Equal(new PaneGeometry(w, h, attached, zoomed), PaneGeometry.Parse(output));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("55 3 0")]
    [InlineData("55 3 0 0 9")]
    [InlineData("55 x 0 0")]
    [InlineData("-5 3 0 0")]
    [InlineData("55 3 0 2")]
    [InlineData("can't find pane: %3")]
    public void GeometryIsNullForAnythingElseSoAPaneThatCannotBeMeasuredIsNeverCalledShort(string? output) =>
        Assert.Null(PaneGeometry.Parse(output));

    [Theory]
    [InlineData(7, true)]
    [InlineData(8, false)]
    [InlineData(3, true)]
    [InlineData(24, false)]
    public void TheMeasuredMinimumIsEightRows(int rows, bool tooShort)
    {
        Assert.Equal(8, PaneGeometry.MinReadableRows);
        Assert.Equal(tooShort, new PaneGeometry(80, rows, 0, false).TooShort);
    }

    [Fact]
    public void ADescriptionNamesTheSizeAndWhetherAnyoneIsAttached() =>
        Assert.Equal("pane=55x3 attached=0", new PaneGeometry(55, 3, 0, false).Describe());

    [Fact]
    public void TheTmuxArgumentsAreAimedAtTheSessionsOwnServerAndPane()
    {
        Assert.Equal(
            ["-S", "/tmp/s", "display-message", "-p", "-t", "%3", "#{pane_width} #{pane_height} #{session_attached} #{window_zoomed_flag}"],
            PaneProbe.GeometryArgs(Status));
        Assert.Equal(["-S", "/tmp/s", "resize-pane", "-Z", "-t", "%3"], PaneProbe.ToggleArgs(Status));
    }

    // ---- the refusal's sentence ---------------------------------------------

    [Fact]
    public void TheReasonRoundTripsItsRowCount()
    {
        Assert.Equal("its pane is 3 rows tall, too small to draw its prompt", TypingGate.TooShortWhy(3));
        Assert.Equal(3, TypingGate.TooShortRows(TypingGate.TooShortWhy(3)));
        Assert.Equal(7, TypingGate.TooShortRows(TypingGate.TooShortWhy(7)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("its screen could not be read as a prompt")]
    [InlineData("its pane is x rows tall, too small to draw its prompt")]
    [InlineData("its pane is -3 rows tall, too small to draw its prompt")]
    [InlineData("its pane is 3 rows tall")]
    public void AnyOtherReasonHasNoRowCount(string? why) => Assert.Null(TypingGate.TooShortRows(why));

    [Fact]
    public void TheLocalNoteNamesTheSizeAndTheWayOut() =>
        Assert.Equal(
            "Not sent: this session's pane is 3 rows tall, too small to draw its prompt. "
            + "Make its tmux window bigger and send again. Your message is still in the box.",
            LocalCliChatSession.NotAtPromptNote(TypingGate.TooShortWhy(3)));

    [Fact]
    public void TheRemoteNoteNamesTheSizeAndTheWayOutAndDoesNotSendYouToAScreenThatIsNotThere() =>
        Assert.Equal(
            "ssky-07-qa's pane is 3 rows tall, too small to draw its prompt. Make its tmux window bigger and send again. Nothing was typed.",
            RemoteControlChatSession.TypingRefusal(MirrorProtocol.ErrNotAtPrompt, "ssky-07-qa", TypingGate.TooShortWhy(3)));

    [Fact]
    public void TheLogLineSaysTooShortAndCarriesThePaneSize()
    {
        var verdict = new TypingVerdict(false, TypingGate.TooShortWhy(3)) { Diagnostic = "lines=2 check=no-prompt-mark pane=55x3 attached=0" };

        var line = LocalCliChatSession.RefusalLogDetail("ssky-07-qa", verdict);

        Assert.StartsWith("session=ssky-07-qa kind=too-short ", line);
        Assert.Contains("pane=55x3 attached=0", line);
    }

    // ---- the verdict ----------------------------------------------------------

    [Fact]
    public async Task AShortPaneThatReadsAsNothingIsRefusedWithItsSizeAndNeverTouched()
    {
        var tmux = new Tmux();

        var verdict = await tmux.Judge();

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Why);
        Assert.Equal(new PaneGeometry(55, 3, 0, false), verdict.Pane);
        Assert.Equal("lines=2 check=no-prompt-mark pane=55x3 attached=0", verdict.Diagnostic);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task ATallPaneThatReadsAsNothingKeepsTheGenericSentenceAndStillLogsItsSize()
    {
        var tmux = new Tmux { Geometry = new PaneGeometry(79, 38, 1, false) };

        var verdict = await tmux.Judge();

        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.EndsWith("pane=79x38 attached=1", verdict.Diagnostic);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGeometryThatCannotBeReadLeavesTheGenericRefusal(bool throws)
    {
        var tmux = new Tmux { Geometry = null, ThrowGeometry = throws };

        var verdict = await tmux.Judge();

        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.Null(verdict.Pane);
        Assert.DoesNotContain("pane=", verdict.Diagnostic);
    }

    [Fact]
    public async Task WithNoProbeAShortPaneIsRefusedAsItAlwaysWas()
    {
        var tmux = new Tmux();

        var verdict = await TypingGate.JudgeAsync(Status, _ => "idle", tmux.Capture, true);

        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.Equal(0, tmux.GeometryReads);
    }

    [Fact]
    public async Task ARecordSayingWaitingRefusesAtOnceAndNeverZoomsOrMeasures()
    {
        var tmux = new Tmux { Record = "waiting" };

        var verdict = await tmux.JudgeWait();

        Assert.Equal(TypingGate.WaitingWhy, verdict.Why);
        Assert.Equal(0, tmux.Toggles);
        Assert.Equal(0, tmux.GeometryReads);
    }

    // ---- the wait --------------------------------------------------------------

    [Fact]
    public async Task AnAttachedShortPaneIsRefusedWithItsSizeNotZoomedAndNotWaitedOn()
    {
        var tmux = new Tmux { Geometry = new PaneGeometry(55, 3, 1, false) };
        var waits = new List<TimeSpan>();

        var verdict = await tmux.JudgeWait(waits);

        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Why);
        Assert.Equal(0, tmux.Toggles);
        Assert.Empty(waits);
        Assert.Equal(1, tmux.Captures);
    }

    [Fact]
    public async Task AnAlreadyZoomedShortPaneIsRefusedAndLeftAlone()
    {
        var tmux = new Tmux { Geometry = new PaneGeometry(55, 3, 0, true) };

        var verdict = await tmux.JudgeWait();

        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Why);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task ADetachedShortPaneIsReadZoomedAndAllowedAndComesBackWithItsRelease()
    {
        var tmux = new Tmux();

        var verdict = await tmux.JudgeWait();

        Assert.True(verdict.Allowed);
        Assert.NotNull(verdict.Release);
        Assert.Equal(1, tmux.Toggles);
        Assert.True(tmux.IsZoomed);

        await verdict.Release!();

        Assert.Equal(2, tmux.Toggles);
        Assert.False(tmux.IsZoomed);
    }

    [Fact]
    public async Task ReleasingTwiceCallsTmuxOnce()
    {
        var tmux = new Tmux();
        var verdict = await tmux.JudgeWait();

        await verdict.Release!();
        await verdict.Release!();

        Assert.Equal(2, tmux.Toggles);
    }

    [Fact]
    public async Task TheZoomedReadWaitsOutClaudeCodesRedrawAndTypesTheMomentItIsAPrompt()
    {
        var tmux = new Tmux { RedrawAfter = 2 };
        var waits = new List<TimeSpan>();

        var verdict = await tmux.JudgeWait(waits);

        Assert.True(verdict.Allowed);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, w => Assert.Equal(TypingGate.RetryInterval, w));
    }

    [Fact]
    public async Task APaneThatStaysUnreadableAfterTheZoomIsPutBackAndRefusedWithItsSize()
    {
        var tmux = new Tmux { Zoomed = ShortPaneFixtures.Rows3 };
        var waits = new List<TimeSpan>();

        var verdict = await tmux.JudgeWait(waits);

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Why);
        Assert.Null(verdict.Release);
        Assert.Equal(2, tmux.Toggles);
        Assert.False(tmux.IsZoomed);
        Assert.Equal((int)(TypingGate.RetryWindow / TypingGate.RetryInterval), waits.Count);
    }

    [Fact]
    public async Task AZoomedWindowThatIsStillShortIsPutBackAndRefusedWithItsSize()
    {
        // One pane in a three-row window: zooming changes nothing.
        var tmux = new Tmux { StillShortWhenZoomed = true, Zoomed = ShortPaneFixtures.Rows3 };

        var verdict = await tmux.JudgeWait();

        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Why);
        Assert.Equal(2, tmux.Toggles);
    }

    [Fact]
    public async Task ADialogOnTheZoomedPaneIsNamedAndThePaneIsPutBack()
    {
        var tmux = new Tmux { Zoomed = PaneFixtures.MiniExitDialog };

        var verdict = await tmux.JudgeWait();

        Assert.False(verdict.Allowed);
        Assert.StartsWith("it is showing a dialog: ", verdict.Why);
        Assert.Equal(2, tmux.Toggles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AZoomThatFailsLeavesTheShortPaneRefusal(bool throws)
    {
        var tmux = new Tmux { ToggleOk = false, ThrowToggle = throws };

        var verdict = await tmux.JudgeWait();

        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Why);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task AReadThatThrowsAfterTheZoomStillPutsThePaneBack()
    {
        var tmux = new Tmux();
        var calls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => TypingGate.JudgeWithWaitAsync(
            Status, _ => ++calls > 1 ? throw new InvalidOperationException("record went away") : "idle",
            tmux.Capture, true, _ => Task.CompletedTask, tmux.Probe));

        Assert.Equal(2, tmux.Toggles);
        Assert.False(tmux.IsZoomed);
    }

    // ---- typing --------------------------------------------------------------

    private static Task<(bool Typed, string? Refusal, string? Diagnostic)> Guarded(
        Tmux tmux, Func<SessionStatus, string, Task<bool>> type, Func<bool>? shadow = null, Action<string, string>? log = null) =>
        TypingGate.GuardedTypeAsync(Status, "hello", type, _ => tmux.Record, tmux.Capture, null,
            shadow, log, "ssky-07-qa", _ => Task.CompletedTask, tmux.Probe);

    [Fact]
    public async Task ADetachedShortPaneIsTypedIntoWhileZoomedAndPutBackAfterwards()
    {
        var tmux = new Tmux();
        var zoomedWhileTyping = false;

        var (typed, refusal, _) = await Guarded(tmux, (_, _) =>
        {
            zoomedWhileTyping = tmux.IsZoomed;
            return Task.FromResult(true);
        });

        Assert.True(typed);
        Assert.Null(refusal);
        Assert.True(zoomedWhileTyping);
        Assert.False(tmux.IsZoomed);
        Assert.Equal(2, tmux.Toggles);
    }

    [Fact]
    public async Task APaneIsPutBackWhenTypingThrows()
    {
        var tmux = new Tmux();

        await Assert.ThrowsAsync<IOException>(() => Guarded(tmux, (_, _) => throw new IOException("send-keys died")));

        Assert.False(tmux.IsZoomed);
        Assert.Equal(2, tmux.Toggles);
    }

    [Fact]
    public async Task AnAttachedShortPaneTypesNothingAndSaysWhy()
    {
        var tmux = new Tmux { Geometry = new PaneGeometry(55, 3, 2, false) };
        var typedCalls = 0;

        var (typed, refusal, diagnostic) = await Guarded(tmux, (_, _) => { typedCalls++; return Task.FromResult(true); });

        Assert.False(typed);
        Assert.Equal(TypingGate.TooShortWhy(3), refusal);
        Assert.Contains("pane=55x3 attached=2", diagnostic);
        Assert.Equal(0, typedCalls);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task ShadowModeLogsTheShortRefusalAndTypesAnywayWithoutZoomingAnAttachedPane()
    {
        var tmux = new Tmux { Geometry = new PaneGeometry(55, 3, 1, false) };
        var logged = new List<(string What, string Detail)>();

        var (typed, refusal, _) = await Guarded(tmux, (_, _) => Task.FromResult(true), () => true,
            (what, detail) => logged.Add((what, detail)));

        Assert.True(typed);
        Assert.Null(refusal);
        var (what1, detail1) = Assert.Single(logged);
        Assert.Equal("remote-typing-refused", what1);
        Assert.Contains("kind=too-short", detail1);
        Assert.Contains("pane=55x3 attached=1", detail1);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task ShadowModeStillPutsAZoomedPaneBack()
    {
        var tmux = new Tmux();
        var logged = new List<string>();

        var (typed, _, _) = await Guarded(tmux, (_, _) => Task.FromResult(true), () => true,
            (what, _) => logged.Add(what));

        Assert.True(typed);
        Assert.Equal(["remote-typing-allowed"], logged);
        Assert.False(tmux.IsZoomed);
    }

    // ---- the phone's path (RelayInput) --------------------------------------------

    private static SessionStatus Relayed => new() { State = "idle", SessionId = "sess-1", Cwd = "/w", TmuxPane = "%3", TmuxSocket = "/tmp/s" };

    private static RelayInput Relay(
        Tmux tmux, Func<SessionStatus, string, Task<bool>> type, Func<SessionStatus, Task<string?>>? read = null, bool probe = true) =>
        new(new RelayInput.Seams(
            _ => TerminalTyping.Route.Tmux,
            read ?? tmux.Capture,
            type,
            _ => Task.CompletedTask,
            PaneHolds: _ => true,
            Probe: probe ? tmux.Probe : null));

    [Fact]
    public async Task APhoneSendToADetachedShortPaneIsTypedWhileZoomedAndThePaneComesBack()
    {
        var tmux = new Tmux();
        var zoomedWhileTyping = false;

        var outcome = await Relay(tmux, (_, _) =>
        {
            zoomedWhileTyping = tmux.IsZoomed;
            return Task.FromResult(true);
        }).TypeAsync(Relayed, "hello");

        Assert.True(outcome.Typed);
        Assert.True(zoomedWhileTyping);
        Assert.Equal(2, tmux.Toggles);
        Assert.False(tmux.IsZoomed);
    }

    [Fact]
    public async Task APhoneSendToAnAttachedShortPaneIsRefusedWithTheSizeAndNotZoomed()
    {
        var tmux = new Tmux { Geometry = new PaneGeometry(55, 3, 1, false) };
        var typedCalls = 0;

        var outcome = await Relay(tmux, (_, _) => { typedCalls++; return Task.FromResult(true); }).TypeAsync(Relayed, "hello");

        Assert.Equal(RelayReplies.NotAtPrompt, outcome.Code);
        Assert.Equal(TypingGate.TooShortWhy(3), outcome.Why);
        Assert.Equal(0, typedCalls);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task APhoneSendKeepsTheOldRefusalWhenNoProbeIsWired()
    {
        var tmux = new Tmux();

        var outcome = await Relay(tmux, (_, _) => Task.FromResult(true), probe: false).TypeAsync(Relayed, "hello");

        Assert.Equal(TypingGate.UnreadableWhy, outcome.Why);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task APhoneSendToAPaneThatStaysUnreadableAfterTheZoomIsRefusedAndPutBack()
    {
        var tmux = new Tmux { Zoomed = ShortPaneFixtures.Rows3 };

        var outcome = await Relay(tmux, (_, _) => Task.FromResult(true)).TypeAsync(Relayed, "hello");

        Assert.Equal(TypingGate.TooShortWhy(3), outcome.Why);
        Assert.Equal(2, tmux.Toggles);
        Assert.False(tmux.IsZoomed);
    }

    [Fact]
    public async Task APhoneSendWhoseTypingFailsPutsTheZoomedPaneBack()
    {
        var tmux = new Tmux();

        var outcome = await Relay(tmux, (_, _) => Task.FromResult(false)).TypeAsync(Relayed, "hello");

        Assert.Equal(RelayReplies.TypingFailed, outcome.Code);
        Assert.False(tmux.IsZoomed);
        Assert.Equal(2, tmux.Toggles);
    }

    [Fact]
    public async Task APhoneSendWhoseScreenMovesAfterTheZoomPutsThePaneBackAndSaysSo()
    {
        var tmux = new Tmux();
        var reads = 0;
        var typedCalls = 0;

        // Two reads judge it (short, then zoomed); the third is the settle check.
        var outcome = await Relay(tmux, (_, _) => { typedCalls++; return Task.FromResult(true); },
            s => ++reads > 2 ? Task.FromResult<string?>("something else") : tmux.Capture(s)).TypeAsync(Relayed, "hello");

        Assert.Equal(RelayInput.ChangingWhy, outcome.Why);
        Assert.Equal(0, typedCalls);
        Assert.False(tmux.IsZoomed);
        Assert.Equal(2, tmux.Toggles);
    }

    [Fact]
    public async Task APhoneSendWhoseSettleReadThrowsPutsThePaneBackAndThrows()
    {
        var tmux = new Tmux();
        var reads = 0;

        await Assert.ThrowsAsync<IOException>(() => Relay(tmux, (_, _) => Task.FromResult(true),
            s => ++reads > 2 ? throw new IOException("capture died") : tmux.Capture(s)).TypeAsync(Relayed, "hello"));

        Assert.False(tmux.IsZoomed);
        Assert.Equal(2, tmux.Toggles);
    }
}
