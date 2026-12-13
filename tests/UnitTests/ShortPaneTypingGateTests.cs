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
    // The per-pane zoom lock is process-wide and keyed on socket + pane, so every fake gets a pane
    // of its own: a test that takes a zoom-read verdict and never releases it cannot block another.
    private static SessionStatus NewStatus() => new() { Title = "ssky-07-qa", TmuxPane = "%" + Guid.NewGuid().ToString("N")[..8], TmuxSocket = "/tmp/s" };

    private sealed class Tmux
    {
        public readonly SessionStatus Status = NewStatus();
        public PaneGeometry? Geometry = new(55, 3, 0, false);
        public bool ThrowGeometry;
        public bool ToggleOk = true;
        public bool ThrowToggle;
        public bool StillShortWhenZoomed;
        // CB-554 QA batch: a toggle tmux accepts but that changes nothing (a one-pane window),
        // toggles that stop working after N calls, one that says yes and does nothing.
        public bool NoEffect;
        public int ToggleOkCount = int.MaxValue;
        public bool ThrowOnRestore;
        public int SkipToggleNumber = -1;
        public int ToggleCalls;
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

        public bool IsZoomed => !NoEffect && Toggles % 2 == 1;

        public PaneLockTiming? Timing;

        public PaneProbe Probe => new(
            _ =>
            {
                GeometryReads++;
                if (ThrowGeometry) throw new InvalidOperationException("tmux went away");
                return Task.FromResult(Geometry is { } g && IsZoomed ? g with { Height = StillShortWhenZoomed ? g.Height : 12, Zoomed = true } : Geometry);
            },
            _ =>
            {
                ToggleCalls++;
                if (ThrowToggle) throw new InvalidOperationException("tmux went away");
                if (ToggleCalls > ToggleOkCount)
                    return ThrowOnRestore ? throw new InvalidOperationException("tmux went away") : Task.FromResult(false);
                if (ToggleCalls == SkipToggleNumber) return Task.FromResult(true);
                if (ToggleOk) Toggles++;
                return Task.FromResult(ToggleOk);
            })
        { Timing = Timing };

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
        Assert.Equal(8, PaneGeometry.MinPromptRows);
        Assert.Equal(tooShort, new PaneGeometry(80, rows, 0, false).TooShort);
    }

    [Fact]
    public void ADescriptionNamesTheSizeAndWhetherAnyoneIsAttached() =>
        Assert.Equal("pane=55x3 attached=0", new PaneGeometry(55, 3, 0, false).Describe());

    [Fact]
    public void TheTmuxArgumentsAreAimedAtTheSessionsOwnServerAndPane()
    {
        var Fixed = new SessionStatus { TmuxPane = "%3", TmuxSocket = "/tmp/s" };
        Assert.Equal(
            ["-S", "/tmp/s", "display-message", "-p", "-t", "%3", "#{pane_width} #{pane_height} #{session_attached} #{window_zoomed_flag}"],
            PaneProbe.GeometryArgs(Fixed));
        Assert.Equal(["-S", "/tmp/s", "resize-pane", "-Z", "-t", "%3"], PaneProbe.ToggleArgs(Fixed));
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

        var verdict = await TypingGate.JudgeAsync(tmux.Status, _ => "idle", tmux.Capture, true);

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
    public async Task AnAlreadyZoomedPaneIsReadAsItIsAndRefusedThroughTheNormalArmNotTooShort()
    {
        // Zoomed before the send (by a person, or an earlier one): it is as tall as its window, so
        // it is not "short", and what it shows is refused as unreadable. Nothing is toggled.
        var tmux = new Tmux { Geometry = new PaneGeometry(55, 3, 0, true), Zoomed = ShortPaneFixtures.Rows3, Short = ShortPaneFixtures.Rows3 };

        var verdict = await tmux.JudgeWait();

        Assert.Equal(TypingGate.UnreadableWhy, verdict.Why);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task AnAlreadyZoomedPaneShowingAPromptIsTypedIntoAndLeftZoomed()
    {
        var tmux = new Tmux { Geometry = new PaneGeometry(55, 12, 0, true), Short = ShortPaneFixtures.Rows9 };
        var typedCalls = 0;

        var (typed, refusal, _) = await Guarded(tmux, (_, _) => { typedCalls++; return Task.FromResult(true); });

        Assert.True(typed, refusal);
        Assert.Equal(1, typedCalls);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public void AZoomedPaneIsNeverShort() =>
        Assert.False(new PaneGeometry(80, 3, 0, true).TooShort);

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
        // This verdict held the pane's lock and nothing released it: the leak that hung CI.
        await verdict.Release!();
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
            tmux.Status, _ => ++calls > 2 ? throw new InvalidOperationException("record went away") : "idle",
            tmux.Capture, true, _ => Task.CompletedTask, tmux.Probe));

        Assert.Equal(2, tmux.Toggles);
        Assert.False(tmux.IsZoomed);
    }

    // ---- typing --------------------------------------------------------------

    private static Task<(bool Typed, string? Refusal, string? Diagnostic)> Guarded(
        Tmux tmux, Func<SessionStatus, string, Task<bool>> type, Func<bool>? shadow = null, Action<string, string>? log = null) =>
        TypingGate.GuardedTypeAsync(tmux.Status, "hello", type, _ => tmux.Record, tmux.Capture, null,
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
        Assert.Equal(["short-pane-zoom-read", "remote-typing-allowed"], logged);
        Assert.False(tmux.IsZoomed);
    }

    // ---- concurrency: one zoom per pane ------------------------------------------

    private static Task<(bool Typed, string? Refusal, string? Diagnostic)> GuardedFor(
        SessionStatus status, Tmux tmux, Func<SessionStatus, string, Task<bool>> type, Action<string, string>? log = null) =>
        TypingGate.GuardedTypeAsync(status, "hello", type, _ => tmux.Record, tmux.Capture, null,
            null, log, "x", _ => Task.CompletedTask, tmux.Probe);

    private static Task<TypingVerdict?> Zoom(SessionStatus status, Tmux tmux) =>
        TypingGate.JudgeZoomedAsync(status, _ => tmux.Record, tmux.Capture, true, tmux.Probe, _ => Task.CompletedTask);

    // Both sends read the pane before either zoomed it, so both reach the zoom: the lock is what
    // keeps the second from flipping it back while the first is still typing.
    [Fact]
    public async Task TwoSendsThatBothSawTheShortPaneUnzoomedZoomItOneAtATime()
    {
        var tmux = new Tmux();

        var first = await Zoom(tmux.Status, tmux);
        Assert.True(first!.Value.Allowed);
        var second = Zoom(tmux.Status, tmux);
        await Task.Delay(150);

        Assert.Equal(1, tmux.Toggles);
        Assert.False(second.IsCompleted);

        await first.Value.Release!();
        var secondVerdict = await second.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(secondVerdict!.Value.Allowed);
        Assert.True(tmux.IsZoomed);
        await secondVerdict.Value.Release!();
        Assert.Equal(4, tmux.Toggles);
        Assert.False(tmux.IsZoomed);
    }

    [Fact]
    public async Task ASendQueuedBehindAZoomIsRefusedWithoutZoomingIfAClientAttachedMeanwhile()
    {
        var tmux = new Tmux();
        var first = await Zoom(tmux.Status, tmux);
        var second = Zoom(tmux.Status, tmux);
        await Task.Delay(100);

        tmux.Geometry = new PaneGeometry(55, 3, 1, false);
        await first!.Value.Release!();
        var verdict = await second.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(verdict!.Value.Allowed);
        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Value.Why);
        Assert.Equal(2, tmux.Toggles);
    }

    [Fact]
    public async Task ASendThatArrivesWhileAnotherHoldsTheZoomReadsItAsItIsAndLeavesItZoomed()
    {
        var tmux = new Tmux();
        var firstTyping = new TaskCompletionSource();
        var firstInside = new TaskCompletionSource();
        var first = GuardedFor(tmux.Status, tmux, async (_, _) => { firstInside.SetResult(); await firstTyping.Task; return true; });
        await firstInside.Task;

        var (typed, _, _) = await GuardedFor(tmux.Status, tmux, (_, _) => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(typed);
        Assert.Equal(1, tmux.Toggles);
        firstTyping.SetResult();
        await first;
        Assert.Equal(2, tmux.Toggles);
    }

    [Fact]
    public async Task SendsToDifferentPanesNeverWaitOnEachOther()
    {
        var one = new Tmux();
        var two = new Tmux();
        var oneTyping = new TaskCompletionSource();
        var oneInside = new TaskCompletionSource();

        var first = GuardedFor(one.Status, one, async (_, _) => { oneInside.SetResult(); await oneTyping.Task; return true; });
        await oneInside.Task;

        var (typed, _, _) = await GuardedFor(two.Status, two, (_, _) => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(typed);
        Assert.Equal(2, two.Toggles);
        Assert.Equal(1, one.Toggles);
        oneTyping.SetResult();
        await first;
        Assert.Equal(2, one.Toggles);
    }

    [Fact]
    public async Task APaneRefusedOrThrownOnFreesItsLockForTheNextSend()
    {
        var tmux = new Tmux();
        await Assert.ThrowsAsync<IOException>(() => GuardedFor(tmux.Status, tmux, (_, _) => throw new IOException("x")));

        var (typed, _, _) = await GuardedFor(tmux.Status, tmux, (_, _) => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(typed);
        Assert.Equal(4, tmux.Toggles);
    }

    // ---- the QA batch: the toggle is checked, a failed unzoom is logged ------------

    [Fact]
    public async Task AZoomTmuxAcceptsButThatChangesNothingIsGivenUpAtOnceAndNotUndone()
    {
        // A one-pane window: `resize-pane -Z` exits 0 and the flag stays 0.
        var tmux = new Tmux { NoEffect = true };
        var waits = new List<TimeSpan>();
        var logged = new List<(string What, string Detail)>();

        var verdict = await TypingGate.JudgeWithWaitAsync(tmux.Status, _ => "idle", tmux.Capture, true,
            t => { waits.Add(t); return Task.CompletedTask; }, tmux.Probe, (w, d) => logged.Add((w, d)));

        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Why);
        Assert.Empty(waits);
        Assert.Equal(1, tmux.Toggles);
        Assert.Equal([("short-pane-zoom-failed", "pane=55x3 attached=0")], logged);
    }

    [Fact]
    public async Task AFailedZoomIsLoggedToo()
    {
        var logged = new List<(string What, string Detail)>();

        await GuardedFor(NewStatus(), new Tmux { ToggleOk = false }, (_, _) => Task.FromResult(true), (w, d) => logged.Add((w, d)));

        Assert.Contains(("short-pane-zoom-failed", "pane=55x3 attached=0"), logged);
    }

    [Fact]
    public async Task ASuccessfulZoomReadIsLoggedWithThePaneItReadFrom()
    {
        var logged = new List<(string What, string Detail)>();

        var (typed, _, _) = await GuardedFor(NewStatus(), new Tmux(), (_, _) => Task.FromResult(true), (w, d) => logged.Add((w, d)));

        Assert.True(typed);
        Assert.Equal([("short-pane-zoom-read", "pane=55x3 attached=0 read=prompt")], logged);
    }

    [Fact]
    public async Task AZoomThatReadsNothingIsLoggedAsUndone()
    {
        var logged = new List<(string What, string Detail)>();

        var (typed, refusal, _) = await GuardedFor(NewStatus(), new Tmux { Zoomed = ShortPaneFixtures.Rows3 },
            (_, _) => Task.FromResult(true), (w, d) => logged.Add((w, d)));

        Assert.False(typed);
        Assert.Equal(TypingGate.TooShortWhy(3), refusal);
        Assert.Equal([("short-pane-zoom-undone", "pane=55x3 attached=0")], logged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APaneThatWillNotUnzoomIsLoggedAndTheSendsResultIsUnaffected(bool throws)
    {
        var tmux = new Tmux { ToggleOkCount = 1, ThrowOnRestore = throws };
        var logged = new List<(string What, string Detail)>();

        var (typed, refusal, _) = await GuardedFor(tmux.Status, tmux, (_, _) => Task.FromResult(true), (w, d) => logged.Add((w, d)));

        Assert.True(typed);
        Assert.Null(refusal);
        Assert.Contains(("short-pane-unzoom-failed", "pane=55x3 attached=0"), logged);
        Assert.Equal(3, tmux.ToggleCalls);   // the zoom, then the restore and its one retry
        // The lock was still freed: the next send is not stuck behind it.
        tmux.ToggleOkCount = int.MaxValue;
        var (next, _, _) = await GuardedFor(tmux.Status, tmux, (_, _) => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(next);
    }

    [Fact]
    public async Task AnUnzoomThatTmuxAcceptsButDidNotTakeIsRetriedOnce()
    {
        // The restore's first toggle says yes and the pane is still zoomed; the second takes.
        var tmux = new Tmux { SkipToggleNumber = 2 };
        var logged = new List<(string What, string Detail)>();

        var (typed, _, _) = await GuardedFor(tmux.Status, tmux, (_, _) => Task.FromResult(true), (w, d) => logged.Add((w, d)));

        Assert.True(typed);
        Assert.False(tmux.IsZoomed);
        Assert.Equal(3, tmux.ToggleCalls);
        Assert.DoesNotContain(logged, l => l.What == "short-pane-unzoom-failed");
    }

    // ---- the lock cannot wedge a pane (CB-554 round 2) -----------------------------------

    // A clock the test drives: Delay hands back a task per call that completes only when Fire is
    // called for that duration, so nothing here sleeps.
    private sealed class FakeClock
    {
        private readonly List<(TimeSpan For, TaskCompletionSource Done)> _timers = new();
        public Task Delay(TimeSpan t)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_timers) _timers.Add((t, tcs));
            return tcs.Task;
        }
        public void Fire(TimeSpan t)
        {
            lock (_timers) foreach (var (f, d) in _timers) if (f == t) d.TrySetResult();
        }
    }

    private static PaneLockTiming Fake(FakeClock c) =>
        new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), c.Delay);

    [Fact]
    public void TheDefaultTimingBoundsTheWaitBelowTheLease()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), PaneLockTiming.Default.WaitFor);
        Assert.Equal(TimeSpan.FromSeconds(20), PaneLockTiming.Default.MaxHold);
        Assert.True(PaneLockTiming.Default.WaitFor < PaneLockTiming.Default.MaxHold);
    }

    [Fact]
    public async Task AHeldLockTimesOutIntoTheShortRefusalAndNeverZooms()
    {
        var clock = new FakeClock();
        var tmux = new Tmux { Timing = Fake(clock) };
        var logged = new List<(string What, string Detail)>();
        var held = PaneLockFor(tmux.Status);
        await held.WaitAsync();   // somebody else holds the pane, and never lets go

        var send = TypingGate.JudgeWithWaitAsync(tmux.Status, _ => "idle", tmux.Capture, true,
            _ => Task.CompletedTask, tmux.Probe, (w, d) => logged.Add((w, d)));
        await Task.Yield();
        Assert.False(send.IsCompleted);

        clock.Fire(TimeSpan.FromSeconds(10));
        var verdict = await send.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(verdict.Allowed);
        Assert.Equal(TypingGate.TooShortWhy(3), verdict.Why);
        Assert.Equal(0, tmux.Toggles);
        Assert.Contains(("short-pane-zoom-busy", "pane=55x3"), logged);
        Assert.Equal(0, held.CurrentCount);   // the timed-out wait did not take, or leak, the lock
        held.Release();
        Assert.Equal(1, held.CurrentCount);
    }

    private static SemaphoreSlim PaneLockFor(SessionStatus s) => TypingGate.PaneLock(s);

    [Fact]
    public async Task AnAbandonedLeaseExpiresPutsThePaneBackAndFreesTheLock()
    {
        var clock = new FakeClock();
        var tmux = new Tmux { Timing = Fake(clock) };
        var logged = new List<(string What, string Detail)>();

        var verdict = await TypingGate.JudgeZoomedAsync(tmux.Status, _ => tmux.Record, tmux.Capture, true, tmux.Probe,
            _ => Task.CompletedTask, (w, d) => logged.Add((w, d)));
        Assert.True(verdict!.Value.Allowed);
        Assert.True(tmux.IsZoomed);
        Assert.Equal(0, PaneLockFor(tmux.Status).CurrentCount);

        clock.Fire(TimeSpan.FromSeconds(20));   // Release is never called
        await WaitUntil(() => PaneLockFor(tmux.Status).CurrentCount == 1);

        Assert.False(tmux.IsZoomed);
        Assert.Equal(2, tmux.Toggles);
        Assert.Contains(("short-pane-zoom-expired", "pane=55x3 attached=0"), logged);
    }

    [Fact]
    public async Task AReleaseAfterExpiryDoesNotFreeALockALaterSendNowHolds()
    {
        var clock = new FakeClock();
        var tmux = new Tmux { Timing = Fake(clock) };
        var first = await TypingGate.JudgeWithWaitAsync(tmux.Status, _ => "idle", tmux.Capture, true, _ => Task.CompletedTask, tmux.Probe);
        clock.Fire(TimeSpan.FromSeconds(20));
        await WaitUntil(() => PaneLockFor(tmux.Status).CurrentCount == 1);

        var second = await TypingGate.JudgeWithWaitAsync(tmux.Status, _ => "idle", tmux.Capture, true, _ => Task.CompletedTask, tmux.Probe);
        Assert.True(second.Allowed);
        Assert.Equal(0, PaneLockFor(tmux.Status).CurrentCount);
        var toggles = tmux.Toggles;

        await first.Release!();   // late: the first send's lease already gave the pane back

        Assert.Equal(0, PaneLockFor(tmux.Status).CurrentCount);   // still held by the second send
        Assert.Equal(toggles, tmux.Toggles);
        Assert.True(tmux.IsZoomed);
        await second.Release!();
        Assert.Equal(1, PaneLockFor(tmux.Status).CurrentCount);
    }

    // A condition the fake clock's continuation will reach in microseconds; the bound only keeps a
    // regression from hanging the suite.
    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "condition never became true");
            await Task.Delay(5);
        }
    }

    // ---- the phone's path (RelayInput) --------------------------------------------

    private static SessionStatus Relayed(Tmux tmux) => new() { State = "idle", SessionId = "sess-1", Cwd = "/w", TmuxPane = tmux.Status.TmuxPane, TmuxSocket = tmux.Status.TmuxSocket };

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
        }).TypeAsync(Relayed(tmux), "hello");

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

        var outcome = await Relay(tmux, (_, _) => { typedCalls++; return Task.FromResult(true); }).TypeAsync(Relayed(tmux), "hello");

        Assert.Equal(RelayReplies.NotAtPrompt, outcome.Code);
        Assert.Equal(TypingGate.TooShortWhy(3), outcome.Why);
        Assert.Equal(0, typedCalls);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task APhoneSendKeepsTheOldRefusalWhenNoProbeIsWired()
    {
        var tmux = new Tmux();

        var outcome = await Relay(tmux, (_, _) => Task.FromResult(true), probe: false).TypeAsync(Relayed(tmux), "hello");

        Assert.Equal(TypingGate.UnreadableWhy, outcome.Why);
        Assert.Equal(0, tmux.Toggles);
    }

    [Fact]
    public async Task APhoneSendToAPaneThatStaysUnreadableAfterTheZoomIsRefusedAndPutBack()
    {
        var tmux = new Tmux { Zoomed = ShortPaneFixtures.Rows3 };

        var outcome = await Relay(tmux, (_, _) => Task.FromResult(true)).TypeAsync(Relayed(tmux), "hello");

        Assert.Equal(TypingGate.TooShortWhy(3), outcome.Why);
        Assert.Equal(2, tmux.Toggles);
        Assert.False(tmux.IsZoomed);
    }

    [Fact]
    public async Task APhoneSendWhoseTypingFailsPutsTheZoomedPaneBack()
    {
        var tmux = new Tmux();

        var outcome = await Relay(tmux, (_, _) => Task.FromResult(false)).TypeAsync(Relayed(tmux), "hello");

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

        // Three reads judge it (short, short again under the pane lock, then zoomed); the fourth is the settle check.
        var outcome = await Relay(tmux, (_, _) => { typedCalls++; return Task.FromResult(true); },
            s => ++reads > 3 ? Task.FromResult<string?>("something else") : tmux.Capture(s)).TypeAsync(Relayed(tmux), "hello");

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
            s => ++reads > 3 ? throw new IOException("capture died") : tmux.Capture(s)).TypeAsync(Relayed(tmux), "hello"));

        Assert.False(tmux.IsZoomed);
        Assert.Equal(2, tmux.Toggles);
    }
}
