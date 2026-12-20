using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-554: how big a session's tmux pane is, and the one corner where the typing
    // gate still zooms a pane to read it.
    //
    // Claude Code draws its input box from the bottom of the pane up, and below a
    // certain height it simply does not draw it: `capture-pane` then returns a
    // status line and nothing else, no `❯` and no rule, and PaneScreen.Read has
    // nothing to find. Measured 2026-12-12 against Claude Code 2.1.346 in a
    // detached tmux server, one pane at 80 columns, idle at its prompt:
    //
    //   rows  3-5   no prompt mark, no rule             -> Unknown (no-prompt-mark)
    //   rows  6-7   `❯ Try ...` drawn, bottom rule not  -> Unknown (no-box-bottom)
    //   rows  8-12  both rules and the `❯` line         -> Prompt
    //
    // On the mini (width 26, same version, measured by QA): 3 rows nothing drawn, 4-5 one rule and
    // no `❯`, 6-7 the `❯` with one rule, 8 and up the full box; width 55 agrees. So the smallest
    // pane that reads is 8 rows, and MinPromptRows is 8.
    //
    // CB-554 reopened: a short pane is no longer refused for its size. Claude Code takes a typed
    // message at any height (measured at 1, 2 and 3 rows, attached and not), so what a short pane
    // needs is a dialog check that does not read the prompt box: TypingGate.JudgeBlind. Panes is
    // the window's pane count, because zooming only changes anything in a window with more than one.
    internal readonly record struct PaneGeometry(int Width, int Height, int Attached, bool Zoomed, int Panes = 1)
    {
        internal const int MinPromptRows = 8;

        // A pane that is zoomed already is as tall as its window, so it is not "short" whatever
        // its height says: whatever it shows is read as it is and refused through the normal arms.
        internal bool TooShort => !Zoomed && Height < MinPromptRows;

        // What every refusal log line carries: `pane=55x3 attached=0`.
        internal string Describe() =>
            string.Create(CultureInfo.InvariantCulture, $"pane={Width}x{Height} attached={Attached}");

        // `display-message -p` output for Format: "<w> <h> <attached> <zoomed> <window panes>".
        // Null for anything else (a tmux that printed nothing, an error banner), so a
        // pane that cannot be measured is never called short.
        internal static PaneGeometry? Parse(string? output)
        {
            var parts = (output ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 5) return null;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var w)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var a)
                || parts[3] is not ("0" or "1")
                || !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var panes)) return null;
            return new PaneGeometry(w, h, a, parts[3] == "1", panes);
        }

        internal const string Format = "#{pane_width} #{pane_height} #{session_attached} #{window_zoomed_flag} #{window_panes}";
    }

    // The two things the gate asks of tmux beyond the capture. Both are seams, so
    // the gate's decisions are tests of pure code and the real tmux calls sit in
    // PaneProbe.Real. Null on a caller means "no geometry": the gate behaves as it
    // did before CB-554 (unreadable stays unreadable, nothing is zoomed).
    //
    // Toggle is `resize-pane -Z`, which flips: the gate calls it once to zoom and
    // once to restore, and only for a pane of 1-2 rows with no session record in a
    // window of more than one pane (TypingGate.JudgeBlind's Zoom), attached or not.
    internal sealed record PaneProbe(
        Func<SessionStatus, Task<PaneGeometry?>> Geometry,
        Func<SessionStatus, Task<bool>> Toggle)
    {
        // CB-554: how long a send waits for another send's zoom, and how long a zoom may be held.
        // Null is PaneLockTiming.Default; a test hands over a fake clock.
        internal PaneLockTiming? Timing { get; init; }

        // CB-554 reopened: the transcript a blind send is confirmed against, and the latch's
        // clock. Null means no receipt: a blind send counts as taken, and nothing latches.
        internal BlindSendReceipt.Seams? Receipt { get; init; }

        internal static string[] GeometryArgs(SessionStatus status) =>
            TerminalFocuser.TmuxArgs(status, "display-message", "-p", "-t", status.TmuxPane, PaneGeometry.Format);

        internal static string[] ToggleArgs(SessionStatus status) =>
            TerminalFocuser.TmuxArgs(status, "resize-pane", "-Z", "-t", status.TmuxPane);

        internal static readonly PaneProbe Real = new(RealGeometry, RealToggle) { Receipt = BlindSendReceipt.Seams.Real };

        [ExcludeFromCodeCoverage]
        private static Task<PaneGeometry?> RealGeometry(SessionStatus status) => Task.Run<PaneGeometry?>(() =>
        {
            try
            {
                if (string.IsNullOrEmpty(status.TmuxPane)) return null;
                var tmux = TerminalFocuser.ResolveTmuxBinary(status.TmuxBin);
                return tmux is not null && TerminalFocuser.TryRun(tmux, out var o, GeometryArgs(status))
                    ? PaneGeometry.Parse(o) : null;
            }
            catch { return null; }
        });

        [ExcludeFromCodeCoverage]
        private static Task<bool> RealToggle(SessionStatus status) => Task.Run(() =>
        {
            try
            {
                if (string.IsNullOrEmpty(status.TmuxPane)) return false;
                var tmux = TerminalFocuser.ResolveTmuxBinary(status.TmuxBin);
                return tmux is not null && TerminalFocuser.TryRun(tmux, out _, ToggleArgs(status));
            }
            catch { return false; }
        });
    }

    // CB-554: the per-pane zoom lock must not be able to wedge a pane. WaitFor bounds a queued send:
    // a normal cycle (zoom, up to RetryWindow of 2 s of redraw reads, one typed message) takes a few
    // seconds, so 10 s covers it with room and a send that waited that long is refusing, not stuck.
    // MaxHold is the lease on an Allowed zoomed verdict whose Release never comes: 20 s is twice the
    // wait, so a waiter behind a live holder gives up before the lease would steal the pane from a
    // send that is merely slow, and well past any real typing. Delay is the clock seam.
    internal sealed record PaneLockTiming(TimeSpan WaitFor, TimeSpan MaxHold, Func<TimeSpan, Task> Delay)
    {
        internal static readonly PaneLockTiming Default =
            new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), t => Task.Delay(t));
    }
}
