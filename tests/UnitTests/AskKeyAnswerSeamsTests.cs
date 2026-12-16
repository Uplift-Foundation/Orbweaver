using Orbweaver;
using Xunit;

namespace Orbweaver.UnitTests;

public class AskKeyAnswerSeamsTests
{
    private static readonly SessionStatus Status = new() { SessionId = "s1", Title = "t", TmuxPane = "%seam1" };

    // A fake tmux pane: Toggle flips Zoomed unless it is told to fail or to do nothing.
    private sealed class FakePane
    {
        public bool Zoomed, ToggleFails, ToggleDoesNothing, GeometryNull, GeometryThrows, ToggleThrows;
        public int Toggles;
        public PaneProbe Probe => new(
            _ => GeometryThrows ? throw new InvalidOperationException("x") : Task.FromResult<PaneGeometry?>(GeometryNull ? null : new PaneGeometry(20, 8, 1, Zoomed)),
            _ =>
            {
                Toggles++;
                if (ToggleThrows) throw new InvalidOperationException("x");
                if (ToggleFails) return Task.FromResult(false);
                if (!ToggleDoesNothing) Zoomed = !Zoomed;
                return Task.FromResult(true);
            });
    }

    [Fact]
    public async Task AShortPaneIsZoomedAndTheLeaseFlipsItBack()
    {
        var pane = new FakePane();

        var lease = await AskKeyAnswerSeams.ZoomAsync(pane.Probe, Status);
        Assert.True(pane.Zoomed);
        await lease!();

        Assert.False(pane.Zoomed);
        Assert.Equal(2, pane.Toggles);
    }

    [Fact]
    public async Task AnAlreadyZoomedPaneIsLeftAloneAndHasNothingToPutBack()
    {
        var pane = new FakePane { Zoomed = true };

        var lease = await AskKeyAnswerSeams.ZoomAsync(pane.Probe, Status);
        await lease!();

        Assert.True(pane.Zoomed);
        Assert.Equal(0, pane.Toggles);
    }

    [Theory]
    [InlineData("geometry")]
    [InlineData("geometrythrows")]
    public async Task AZoomWhoseGeometryCannotBeReadAtAllIsNullAndNothingIsToggled(string how)
    {
        var pane = new FakePane { GeometryNull = how == "geometry", GeometryThrows = how == "geometrythrows" };

        Assert.Null(await AskKeyAnswerSeams.ZoomAsync(pane.Probe, Status));
        Assert.Equal(0, pane.Toggles);
    }

    [Theory]
    [InlineData("togglefails")]
    [InlineData("togglethrows")]
    [InlineData("nothing")]
    public async Task AToggleThatDidNothingIsNullAndNoUndoIsSent(string how)
    {
        var pane = new FakePane { ToggleFails = how == "togglefails", ToggleThrows = how == "togglethrows", ToggleDoesNothing = how == "nothing" };

        Assert.Null(await AskKeyAnswerSeams.ZoomAsync(pane.Probe, Status));
        Assert.False(pane.Zoomed);
        Assert.Equal(1, pane.Toggles);   // the zoom attempt only; an undo would have zoomed it
    }

    [Fact]
    public async Task AToggleThatReportedFailureButZoomedIsTrustedToTheReadAndRestoredByTheLease()
    {
        var pane = new FakePane();
        var probe = new PaneProbe(pane.Probe.Geometry, async s => { await pane.Probe.Toggle(s); return false; });

        var lease = await AskKeyAnswerSeams.ZoomAsync(probe, Status);
        Assert.NotNull(lease);
        Assert.True(pane.Zoomed);
        await lease!();

        Assert.False(pane.Zoomed);
    }

    [Fact]
    public async Task AFailedReadAfterAGoodRestoreTogglesNothingMore()
    {
        var pane = new FakePane();
        await AskKeyAnswerSeams.ZoomAsync(pane.Probe, Status);
        var reads = 0;
        var probe = new PaneProbe(s => ++reads == 1 ? Task.FromResult<PaneGeometry?>(new PaneGeometry(20, 8, 1, true)) : Task.FromResult<PaneGeometry?>(null), pane.Probe.Toggle);
        var toggles = pane.Toggles;

        await AskKeyAnswerSeams.UnzoomAsync(probe, Status);

        Assert.Equal(1, pane.Toggles - toggles);   // one toggle on the good read that said zoomed; the failed reads toggled nothing
        Assert.False(pane.Zoomed);
    }

    [Fact]
    public async Task ARestoreThatKeepsFailingToReadNeverToggles()
    {
        var pane = new FakePane();
        var lease = await AskKeyAnswerSeams.ZoomAsync(pane.Probe, Status);
        pane.GeometryNull = true;
        var toggles = pane.Toggles;

        await lease!();

        Assert.Equal(toggles, pane.Toggles);
    }

    [Fact]
    public async Task APaneStillZoomedAfterTheFirstRestoreIsToggledExactlyOnceMore()
    {
        var pane = new FakePane();
        var lease = await AskKeyAnswerSeams.ZoomAsync(pane.Probe, Status);
        var ignored = 1;
        var probe = new PaneProbe(pane.Probe.Geometry, s => { if (ignored-- > 0) { pane.Toggles++; return Task.FromResult(true); } return pane.Probe.Toggle(s); });
        var toggles = pane.Toggles;

        await AskKeyAnswerSeams.UnzoomAsync(probe, Status);

        Assert.Equal(2, pane.Toggles - toggles);   // the first did nothing, the second worked
        Assert.False(pane.Zoomed);
        _ = lease;
    }

    [Fact]
    public async Task ALeaseThatCannotRestoreTriesTwiceThenStops()
    {
        var pane = new FakePane();
        var lease = await AskKeyAnswerSeams.ZoomAsync(pane.Probe, Status);
        pane.ToggleDoesNothing = true;   // the pane will not come back
        var before = pane.Toggles;

        await lease!();

        Assert.Equal(2, pane.Toggles - before);
    }

    [Fact]
    public async Task TheBuiltSeamsCaptureThePaneKeyItAndHoldTheGatesLock()
    {
        var pane = new FakePane();
        var keys = new List<string>();
        var seams = AskKeyAnswerSeams.Build(pane.Probe, _ => Task.FromResult<string?>("screen"),
            (_, k) => { keys.Add(k); return Task.FromResult(true); }, TimeSpan.FromMilliseconds(50));

        Assert.Equal("screen", await seams.Capture(Status));
        Assert.True(await seams.Press(Status, "Enter"));
        var hold = await seams.Hold(Status);
        Assert.True(TypingGate.IsAnswering(Status));
        Assert.Null(await seams.Hold(Status));   // held: a second is refused
        await hold!();
        Assert.False(TypingGate.IsAnswering(Status));
        Assert.NotNull(await seams.Zoom!(Status));
        Assert.Equal(["Enter"], keys);
    }

    [Fact]
    public void TheRealSeamsAreBuiltFromTheTerminalsOwnFunctions() =>
        Assert.NotNull(AskKeyAnswerSeams.Real().Hold);

    // The waits between looks are real in the app. They were missing, so a six-second wait for the dialog to go
    // was thirteen looks in a row and over before the session had redrawn.
    [Fact]
    public async Task TheBuiltSeamsReallyWait()
    {
        var seams = AskKeyAnswerSeams.Build(new FakePane().Probe, _ => Task.FromResult<string?>("s"), (_, _) => Task.FromResult(true), TimeSpan.Zero);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await seams.Delay!(TimeSpan.FromMilliseconds(60));

        Assert.True(clock.ElapsedMilliseconds >= 40);
    }
}
