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
            return Build(probe, TerminalFocuser.CapturePane, TerminalFocuser.PressKey, HoldWait);
        }

        // The seams over fakes, so the zoom's own rules are testable without a tmux.
        internal static AskKeyAnswer.Seams Build(
            PaneProbe probe,
            Func<SessionStatus?, Task<string?>> capture,
            Func<SessionStatus?, string, Task<bool>> press,
            TimeSpan holdWait) =>
            new(s => capture(s), (s, k) => press(s, k),
                s => TypingGate.HoldForAnswerAsync(s, holdWait),
                s => ZoomAsync(probe, s));

        // null when it cannot be zoomed (no geometry, the toggle failed, or the pane did not end up
        // zoomed); a lease that flips it back, and checks it did, when it can. A pane already zoomed is left as
        // it is and has nothing to put back.
        internal static async Task<Func<Task>?> ZoomAsync(PaneProbe probe, SessionStatus status)
        {
            var before = await SafeGeometry(probe, status).ConfigureAwait(false);
            if (before is null) return null;
            if (before.Value.Zoomed) return () => Task.CompletedTask;

            if (!await SafeToggle(probe, status).ConfigureAwait(false)) return null;
            if (await SafeGeometry(probe, status).ConfigureAwait(false) is not { Zoomed: true })
            {
                await SafeToggle(probe, status).ConfigureAwait(false);   // undo whatever it did
                return null;
            }

            return async () =>
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await SafeToggle(probe, status).ConfigureAwait(false);
                    if (await SafeGeometry(probe, status).ConfigureAwait(false) is { Zoomed: false }) return;
                }
            };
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
