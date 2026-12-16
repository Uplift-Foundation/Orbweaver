using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-560: the production seams for AskKeyAnswer. Capture and key send are TerminalFocuser's own (tmux
    // only for the key: PressKey refuses a route that cannot press silently, which reads as "press failed").
    // Hold is the typing gate's own pane lock, plus the mark that stops a typed message meanwhile. Zoom
    // flips tmux's zoom through the probe while that lock is held and flips it back on release.
    internal static class AskKeyAnswerSeams
    {
        internal static readonly TimeSpan HoldWait = TimeSpan.FromSeconds(10);

        internal static AskKeyAnswer.Seams Real(PaneProbe? probe = null)
        {
            probe ??= PaneProbe.Real;
            return Build(probe, TerminalFocuser.CapturePane, TerminalFocuser.PressKey, HoldWait, TerminalFocuser.CaptureAndPress);
        }

        // The seams over fakes, so the zoom's own rules are testable without a tmux.
        internal static AskKeyAnswer.Seams Build(
            PaneProbe probe,
            Func<SessionStatus?, Task<string?>> capture,
            Func<SessionStatus?, string, Task<bool>> press,
            TimeSpan holdWait,
            Func<SessionStatus?, string, Func<string?, bool>, Task<(bool Pressed, string? Before)>>? pressOn = null) =>
            new(s => capture(s), (s, k) => press(s, k),
                s => TypingGate.HoldForAnswerAsync(s, holdWait),
                s => ZoomAsync(probe, s),
                t => Task.Delay(t))
            { PressOn = pressOn is null ? null : async (s, k, same) => await pressOn(s, k, same).ConfigureAwait(false) };

        // A failed read of the pane's geometry never says which way it is zoomed, so nothing here toggles on
        // one: it reads again, up to Reads times, and flips the pane only when a successful read says to.
        internal const int Reads = 3;

        // null when it cannot be zoomed (no geometry, or the pane did not end up zoomed); a lease that puts it
        // back when it can. A pane already zoomed is left as it is and has nothing to put back, and so is one that
        // is alone in its window: tmux has nothing to zoom there and says it is not zoomed. Whatever the
        // toggle reported, an undo is sent only when a successful read says the pane is zoomed.
        internal static async Task<Func<Task>?> ZoomAsync(PaneProbe probe, SessionStatus status)
        {
            var before = await ReadAsync(probe, status).ConfigureAwait(false);
            if (before is null) return null;
            if (before.Value.Zoomed || before.Value.Panes == 1) return () => Task.CompletedTask;

            await SafeToggle(probe, status).ConfigureAwait(false);   // its own report proves nothing either way
            if (await ReadAsync(probe, status).ConfigureAwait(false) is not { Zoomed: true })
            {
                await UnzoomAsync(probe, status).ConfigureAwait(false);   // flips only if a good read says zoomed
                return null;
            }

            return () => UnzoomAsync(probe, status);
        }

        // Toggles off only while a successful read says the pane is zoomed, at most twice; a failed read is read
        // again, never toggled on.
        internal static async Task UnzoomAsync(PaneProbe probe, SessionStatus status)
        {
            for (var toggles = 0; toggles < 2; toggles++)
            {
                if (await ReadAsync(probe, status).ConfigureAwait(false) is not { Zoomed: true }) return;
                await SafeToggle(probe, status).ConfigureAwait(false);
            }
        }

        private static async Task<PaneGeometry?> ReadAsync(PaneProbe probe, SessionStatus status)
        {
            for (var i = 0; i < Reads; i++)
                if (await SafeGeometry(probe, status).ConfigureAwait(false) is { } g) return g;
            return null;
        }

        private static async Task<PaneGeometry?> SafeGeometry(PaneProbe probe, SessionStatus status)
        {
            try { return await probe.Geometry(status).ConfigureAwait(false); }
            catch (Exception) { return null; }
        }

        private static async Task<bool> SafeToggle(PaneProbe probe, SessionStatus status)
        {
            try { return await probe.Toggle(status).ConfigureAwait(false); }
            catch (Exception) { return false; }
        }
    }
}
