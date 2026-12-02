using System;
using System.Threading.Tasks;

namespace Orbweaver
{
    // Whether text may be typed into this session's terminal right now
    // (CB-307's addendum).
    //
    // Typing is keystrokes into a pane, and keystrokes mean whatever the pane
    // is showing. At the prompt they are a message; on a dialog or a
    // navigated list like `/permissions` they move a cursor, toggle an item or
    // answer a question nobody meant to answer. That happened for real: a line
    // sent from the MacBook's panel landed in a mini session sitting on
    // `/permissions`. So every typed path — the mirror's INPUT, both slash
    // paths, and the local panel — asks this first.
    //
    // Two reads, in order:
    //
    //  1. **Claude Code's own session record says `waiting`.** It writes that
    //     when its TUI goes modal and clears it within seconds of the dialog
    //     closing (measured on the mini, 2026-11-06). Only `waiting` is
    //     trusted: the same record said `busy` for two days about a session
    //     sitting idle at its prompt, so `busy` and `idle` decide nothing here.
    //     Asked first because it is one cached stat, and because for the
    //     routes below with no screen to read it is the only guard there is.
    //  2. **The screen**, where it can be read (tmux only — CapturePane has no
    //     other route). A prompt allows; a dialog refuses, naming it; anything
    //     else refuses, including a capture that failed or threw. Unknown
    //     refuses on purpose: this is the arm that has to fail safe.
    //
    // **The known gap:** Kitty, WezTerm, iTerm2, Terminal.app and the Windows
    // console have no capture, so for them only the record protects. Refusing
    // them outright would switch remote typing off for every such session,
    // which is a bigger regression than the one fixed here. Closing the gap
    // needs a screen read per route and is its own change.
    internal readonly record struct TypingVerdict(bool Allowed, string? Why)
    {
        internal static readonly TypingVerdict Allow = new(true, null);

        // How the screen read, for a log line and nothing else: "capture=null",
        // "capture=threw:<exception type>", or "lines=<n> check=<PaneScreen.Read's word>". Never
        // any of the screen's text. Null when the screen was not read.
        internal string? Diagnostic { get; init; }

        // Refused because Claude Code's own record says `waiting` (a dialog or
        // CB-400's overlay). The wait never re-reads one of these: what the
        // session is waiting on needs a person, not two more seconds.
        internal bool FromWaitingRecord { get; init; }

        // CB-527: the refused screen's shape (PaneScreen.Shape: marks, rules and
        // team rows kept, every other word reduced to its length), set only for a
        // screen that was read and refused as a teammate's view or as unreadable,
        // and only ever written to the log. Null otherwise.
        internal string? ScreenShape { get; init; }
    }

    internal static class TypingGate
    {
        internal const string WaitingWhy = "Claude Code reports it is waiting on a dialog";
        internal const string UnreadableWhy = "its screen could not be read as a prompt";

        // CB-527: the terminal is showing a teammate's view (Enter on its footer
        // row), where a typed message would go to that teammate and not to the
        // lead. The way back is measured, not Esc: Esc only clears the footer's
        // selection, and what returns is selecting `main` and pressing Enter.
        internal const string TeammateViewOpen = "it is showing teammate ";
        internal const string TeammateViewClose = "'s view";

        internal static string TeammateViewWhy(string? teammate) =>
            TeammateViewOpen + (string.IsNullOrEmpty(teammate) ? "a teammate" : teammate) + TeammateViewClose;

        internal const string TeammateViewWayBack =
            "In the terminal, press ↑ or ↓ until main is selected in the footer, then Enter";

        internal static string DialogWhy(string title) => "it is showing a dialog: " + title;

        // CB-400: an overlay only Esc closes (`/mobile`'s QR screen). Text typed
        // into it is discarded, not queued (measured), so the refusal names the
        // screen and the caller keeps the text in the composer.
        internal static string OverlayWhy(string title) => $"it is showing \"{title}\", which has to be closed first";

        // The sentence a slash refusal carries back, wrapping the gate's own
        // reason; the near panel puts it after "can't run from here —".
        internal static string NotAtPromptReason(string why) =>
            "the terminal there isn't at its prompt (" + why + ")";

        // Type, but only past the gate. The one thing every typed path calls.
        //
        // **Ungated when neither read is wired**, the same contract CanDeliver
        // documents on the mirror's seams: a harness or build that predates
        // this behaves exactly as it always has. Wired, the screen is read only
        // when there is a capture and the route says the pane is readable
        // (canReadPane null means "yes, if there is a capture" — a test seam
        // that supplies a screen means it). Refusal returns the gate's reason
        // and types nothing.
        //
        // **Shadow mode** (CB-307): when shadow says on — the same marker file
        // and environment variable as the local panel's gate (ShadowSwitch),
        // read on the machine doing the typing — the verdict is still worked
        // out and logged as remote-typing-allowed or remote-typing-refused, in
        // the local gate's own format and never with any screen text, and then
        // the text is typed whatever it said. For reading why a real machine
        // refuses without blocking anyone while the cause is read. Off, nothing
        // changes and nothing extra is logged.
        internal static async Task<(bool Typed, string? Refusal, string? Diagnostic)> GuardedTypeAsync(
            SessionStatus status,
            string text,
            Func<SessionStatus, string, Task<bool>> typeInto,
            Func<SessionStatus, string?>? recordStatus,
            Func<SessionStatus, Task<string?>>? capturePane,
            Func<SessionStatus, bool>? canReadPane,
            Func<bool>? shadow = null,
            Action<string, string>? log = null,
            string? who = null,
            Func<TimeSpan, Task>? delay = null)
        {
            if (recordStatus is not null || capturePane is not null)
            {
                var readable = capturePane is not null && (canReadPane?.Invoke(status) ?? true);
                var verdict = await JudgeWithWaitAsync(
                    status,
                    recordStatus ?? (_ => null),
                    capturePane,
                    readable,
                    delay).ConfigureAwait(false);

                if (shadow?.Invoke() == true)
                {
                    log?.Invoke(verdict.Allowed ? "remote-typing-allowed" : "remote-typing-refused",
                        LocalCliChatSession.RefusalLogDetail(who ?? "?", verdict, status, readable, shadow: true));
                }
                else if (!verdict.Allowed) return (false, verdict.Why, verdict.Diagnostic);
            }

            return (await typeInto(status, text).ConfigureAwait(false), null, null);
        }

        // How long a screen that is not yet a prompt is given to become one
        // (CB-403). A pane mid-redraw, or one that has just closed a dialog,
        // reads as unreadable for a moment; refusing on the first look turned
        // a message typed a beat too early into a refusal. Re-judged every
        // RetryInterval until RetryWindow has been spent, typing the moment it
        // reads as a prompt.
        internal static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);
        internal static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(2);

        // JudgeAsync with the wait above. A `waiting` record refuses at once —
        // Claude Code itself said it is on a dialog, and a dialog a person has
        // to answer does not clear in two seconds. `delay` is the seam: null
        // is Task.Delay, a test hands over a fake clock.
        internal static async Task<TypingVerdict> JudgeWithWaitAsync(
            SessionStatus status,
            Func<SessionStatus, string?> recordStatus,
            Func<SessionStatus, Task<string?>>? capturePane,
            bool paneReadable,
            Func<TimeSpan, Task>? delay = null)
        {
            var wait = delay ?? (t => Task.Delay(t));
            var verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable).ConfigureAwait(false);
            // Any refusal that came from a `waiting` record — the plain dialog
            // wording or CB-400's named overlay — is final at once: the record
            // is Claude Code's own word, and what it is waiting on needs a person.
            for (var spent = TimeSpan.Zero;
                 !verdict.Allowed && !verdict.FromWaitingRecord && spent < RetryWindow;
                 spent += RetryInterval)
            {
                await wait(RetryInterval).ConfigureAwait(false);
                verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable).ConfigureAwait(false);
            }

            return verdict;
        }

        private static async Task<string?> OverlayTitleAsync(SessionStatus status, Func<SessionStatus, Task<string?>> capturePane)
        {
            try
            {
                var screen = await capturePane(status).ConfigureAwait(false);
                return screen is null ? null : OverlayScreen.Read(screen)?.Title;
            }
            catch (Exception) { return null; }
        }

        internal static async Task<TypingVerdict> JudgeAsync(
            SessionStatus status,
            Func<SessionStatus, string?> recordStatus,
            Func<SessionStatus, Task<string?>>? capturePane,
            bool paneReadable)
        {
            var waiting = string.Equals(recordStatus(status), "waiting", StringComparison.Ordinal);
            if (waiting)
            {
                // The record says waiting for an overlay as for a dialog; the
                // screen says which. Read only to give the refusal a name: this
                // branch never allows, and a screen that cannot be read, or is
                // anything but an overlay, keeps today's wording.
                if (paneReadable && capturePane is not null && await OverlayTitleAsync(status, capturePane).ConfigureAwait(false) is { } title)
                    return new TypingVerdict(false, OverlayWhy(title)) { FromWaitingRecord = true };
                return new TypingVerdict(false, WaitingWhy) { FromWaitingRecord = true };
            }

            // No screen to read: the record is the only guard (see the header).
            if (!paneReadable || capturePane is null) return TypingVerdict.Allow;

            string? screen;
            try { screen = await capturePane(status).ConfigureAwait(false); }
            catch (Exception e)
            {
                // The type only: a message can carry a path or a pane's text.
                return new TypingVerdict(false, UnreadableWhy) { Diagnostic = "capture=threw:" + e.GetType().Name };
            }

            if (screen is null) return new TypingVerdict(false, UnreadableWhy) { Diagnostic = "capture=null" };

            var (reading, check) = PaneScreen.Read(screen);
            var diagnostic = $"lines={ChatTranscript.ScreenLines(screen).Length} check={check}";

            // Only a refusal that is not a dialog carries the screen's shape: the
            // reading said "not a prompt" without saying why, and this is how the
            // next report can be explained. A prompt or a dialog needs none.
            var shape = reading == PaneReading.Unknown
                ? PaneScreen.Shape(ChatTranscript.ScreenLines(screen).Select(l => l.Trim()).ToArray())
                : null;

            if (check == "teammate-view")
            {
                var who = PaneScreen.ViewedTeammate(ChatTranscript.ScreenLines(screen).Select(l => l.Trim()).ToArray());
                return new TypingVerdict(false, TeammateViewWhy(who)) { Diagnostic = diagnostic, ScreenShape = shape };
            }

            return reading switch
            {
                PaneReading.Prompt => TypingVerdict.Allow with { Diagnostic = diagnostic },
                PaneReading.Dialog => ChatTranscript.ParseDialog(screen)! is { Body: not null } overlay
                    ? new TypingVerdict(false, OverlayWhy(overlay.Title)) { Diagnostic = diagnostic }
                    : new TypingVerdict(false, DialogWhy(ChatTranscript.ParseDialog(screen)!.Title)) { Diagnostic = diagnostic },
                _ => new TypingVerdict(false, UnreadableWhy) { Diagnostic = diagnostic, ScreenShape = shape },
            };
        }
    }
}
