using System;
using System.Globalization;
using System.Threading;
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

        // CB-554: the pane's size when the screen was read and refused. Set on the
        // unreadable arm only, from PaneProbe.Geometry; null when no probe was
        // wired or tmux would not say.
        internal PaneGeometry? Pane { get; init; }

        // CB-554: Allowed after the gate zoomed a short, detached pane to read it.
        // The caller types, then awaits this, always (a finally): it puts the pane
        // back. Null for every other verdict.
        internal Func<Task>? Release { get; init; }
    }

    internal static class TypingGate
    {
        internal const string WaitingWhy = "Claude Code reports it is waiting on a dialog";
        internal const string UnreadableWhy = "its screen could not be read as a prompt";

        // CB-554: the pane is too short for Claude Code to draw its prompt box, so
        // the screen holds nothing to read. Names the size; the way out is
        // TooShortWayOut, which each surface words in its own sentence.
        internal const string TooShortOpen = "its pane is ";
        internal const string TooShortClose = " rows tall, too small to draw its prompt";
        internal const string TooShortWayOut = "make its tmux window bigger";

        internal static string TooShortWhy(int rows) =>
            TooShortOpen + rows.ToString(CultureInfo.InvariantCulture) + TooShortClose;

        // The row count in a TooShortWhy sentence, or null for any other reason.
        internal static int? TooShortRows(string? why) =>
            why is not null && why.StartsWith(TooShortOpen, StringComparison.Ordinal)
                && why.EndsWith(TooShortClose, StringComparison.Ordinal)
                && int.TryParse(why[TooShortOpen.Length..^TooShortClose.Length],
                    NumberStyles.None, CultureInfo.InvariantCulture, out var rows)
                ? rows : null;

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
            Func<TimeSpan, Task>? delay = null,
            PaneProbe? probe = null)
        {
            // CB-554: a verdict that zoomed a short pane to read it holds the pane
            // zoomed until this returns, typing included, and puts it back on every
            // way out, a throwing typeInto too.
            Func<Task>? release = null;
            try
            {
                if (recordStatus is not null || capturePane is not null)
                {
                    var readable = capturePane is not null && (canReadPane?.Invoke(status) ?? true);
                    var verdict = await JudgeWithWaitAsync(
                        status,
                        recordStatus ?? (_ => null),
                        capturePane,
                        readable,
                        delay,
                        probe,
                        log).ConfigureAwait(false);
                    release = verdict.Release;

                    if (shadow?.Invoke() == true)
                    {
                        log?.Invoke(verdict.Allowed ? "remote-typing-allowed" : "remote-typing-refused",
                            LocalCliChatSession.RefusalLogDetail(who ?? "?", verdict, status, readable, shadow: true));
                    }
                    else if (!verdict.Allowed) return (false, verdict.Why, verdict.Diagnostic);
                }

                return (await typeInto(status, text).ConfigureAwait(false), null, null);
            }
            finally
            {
                if (release is not null) await release().ConfigureAwait(false);
            }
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
            Func<TimeSpan, Task>? delay = null,
            PaneProbe? probe = null,
            Action<string, string>? log = null)
        {
            var wait = delay ?? (t => Task.Delay(t));
            var verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable, probe).ConfigureAwait(false);

            // CB-554: a pane too short to draw its prompt is not mid-redraw, so the
            // wait below would only spend two seconds on a screen that cannot change.
            // A detached, unzoomed one is read zoomed instead; anything else is refused
            // with its size.
            if (verdict.Pane is { TooShort: true } pane && probe is not null)
            {
                if (pane is { Attached: 0, Zoomed: false }
                    && await JudgeZoomedAsync(status, recordStatus, capturePane, paneReadable, probe, wait, log).ConfigureAwait(false) is { } zoomed)
                    return zoomed;
                return verdict;
            }

            return await RetryAsync(verdict, status, recordStatus, capturePane, paneReadable, probe, wait).ConfigureAwait(false);
        }

        // Re-judge a verdict that is not final until RetryWindow is spent. Any
        // refusal that came from a `waiting` record — the plain dialog wording or
        // CB-400's named overlay — is final at once: the record is Claude Code's
        // own word, and what it is waiting on needs a person.
        private static async Task<TypingVerdict> RetryAsync(
            TypingVerdict verdict,
            SessionStatus status,
            Func<SessionStatus, string?> recordStatus,
            Func<SessionStatus, Task<string?>>? capturePane,
            bool paneReadable,
            PaneProbe? probe,
            Func<TimeSpan, Task> wait)
        {
            for (var spent = TimeSpan.Zero;
                 !verdict.Allowed && !verdict.FromWaitingRecord && spent < RetryWindow;
                 spent += RetryInterval)
            {
                await wait(RetryInterval).ConfigureAwait(false);
                verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable, probe).ConfigureAwait(false);
            }

            return verdict;
        }

        // CB-554: zoom a short pane nobody is attached to, read it through the normal
        // judgement once Claude Code has redrawn at the window's size, and put it back.
        // Returns the verdict to use, or null to keep the TooShort one (the zoom did not
        // happen, or changed nothing). An Allowed verdict comes back still zoomed, with
        // Release to undo it after the caller has typed; every other outcome has
        // already undone it. Callers only get here for Attached == 0 and Zoomed == false.
        // One zoom per pane at a time (CB-554): two sends to the same short pane must not both
        // see it unzoomed and both flip it. The lock is keyed on socket + pane id, so a send to
        // another pane never waits on it, and it is held from the zoom until the typing caller
        // has awaited Release.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> PaneLocks = new();

        internal static SemaphoreSlim PaneLock(SessionStatus status) =>
            PaneLocks.GetOrAdd((status.TmuxSocket ?? "") + "|" + status.TmuxPane, _ => new SemaphoreSlim(1, 1));

        internal static async Task<TypingVerdict?> JudgeZoomedAsync(
            SessionStatus status,
            Func<SessionStatus, string?> recordStatus,
            Func<SessionStatus, Task<string?>>? capturePane,
            bool paneReadable,
            PaneProbe probe,
            Func<TimeSpan, Task> wait,
            Action<string, string>? log = null)
        {
            var gate = PaneLock(status);
            var timing = probe.Timing ?? PaneLockTiming.Default;

            // Bounded: a lock that is never freed must cost one refusal, not every later send to
            // the pane. Cancelling the wait on timeout means it cannot acquire the lock afterwards
            // and leak it; if it won the race anyway, we hold the lock and carry on.
            using (var cancel = new CancellationTokenSource())
            {
                var acquire = gate.WaitAsync(cancel.Token);
                var timeout = timing.Delay(timing.WaitFor);
                if (await Task.WhenAny(acquire, timeout).ConfigureAwait(false) != acquire)
                {
                    cancel.Cancel();
                    try { await acquire.ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        var geometry = await ReadGeometryAsync(probe, status).ConfigureAwait(false);
                        log?.Invoke("short-pane-zoom-busy", geometry is { } g ? $"pane={g.Width}x{g.Height}" : "pane=?");
                        return null;
                    }
                }
            }

            var restored = 0;
            var zoomed = false;
            var size = "pane=?";

            async Task<bool> TryToggle()
            {
                try { return await probe.Toggle(status).ConfigureAwait(false); }
                catch (Exception) { return false; }
            }

            Task<PaneGeometry?> Look() => ReadGeometryAsync(probe, status);

            // Once only: a second toggle would zoom it again, and a second Release would free a
            // lock a later send now holds. A pane still zoomed afterwards is toggled once more, and
            // one that will not come back is logged, because nothing else would show it.
            async Task Restore(bool expired = false)
            {
                if (Interlocked.Exchange(ref restored, 1) == 1) return;
                try
                {
                    if (expired) log?.Invoke("short-pane-zoom-expired", size);
                    if (!zoomed) return;
                    for (var attempt = 0; attempt < 2; attempt++)
                    {
                        var ok = await TryToggle().ConfigureAwait(false);
                        if (ok && await Look().ConfigureAwait(false) is not { Zoomed: true }) return;
                    }

                    log?.Invoke("short-pane-unzoom-failed", size);
                }
                finally { gate.Release(); }
            }

            TypingVerdict verdict;
            try
            {
                // Whoever held the lock before us may have left the pane tall, zoomed or attached.
                // Judge again under the lock and zoom only if it is still short and detached.
                verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable, probe).ConfigureAwait(false);
                if (verdict.Pane is not { TooShort: true, Attached: 0 } before)
                {
                    await Restore().ConfigureAwait(false);
                    return verdict;
                }

                size = before.Describe();
                zoomed = await TryToggle().ConfigureAwait(false);

                // Toggle is only "tmux exited 0": a one-pane window accepts -Z and stays unzoomed.
                // Say so at once instead of waiting out the redraw window on a pane that cannot change.
                if (zoomed && await Look().ConfigureAwait(false) is { Zoomed: false })
                    zoomed = false;
                if (!zoomed)
                {
                    log?.Invoke("short-pane-zoom-failed", size);
                    await Restore().ConfigureAwait(false);
                    return null;
                }

                verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable, probe).ConfigureAwait(false);
                verdict = await RetryAsync(verdict, status, recordStatus, capturePane, paneReadable, probe, wait).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await Restore().ConfigureAwait(false);
                throw;
            }

            if (verdict.Allowed)
            {
                log?.Invoke("short-pane-zoom-read", size + " read=prompt");

                // The lease: if the caller never awaits Release, put the pane back anyway. Restore
                // runs once, so a Release that arrives after this is a no-op and cannot free a lock
                // a later send now holds.
                _ = ExpireAsync(timing, () => Restore(expired: true));
                return verdict with { Release = () => Restore() };
            }

            log?.Invoke("short-pane-zoom-undone", size);
            await Restore().ConfigureAwait(false);
            // Still unreadable after the zoom says nothing the short-pane sentence does not.
            return verdict.Why == UnreadableWhy ? null : verdict;
        }

        private static async Task<PaneGeometry?> ReadGeometryAsync(PaneProbe probe, SessionStatus status)
        {
            try { return await probe.Geometry(status).ConfigureAwait(false); }
            catch (Exception) { return null; }
        }

        private static async Task ExpireAsync(PaneLockTiming timing, Func<Task> restore)
        {
            try
            {
                await timing.Delay(timing.MaxHold).ConfigureAwait(false);
                await restore().ConfigureAwait(false);
            }
            catch (Exception) { /* nothing awaits the lease: a failure here has no caller to reach */ }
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
            bool paneReadable,
            PaneProbe? probe = null)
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
                _ => await UnreadableAsync(status, probe, diagnostic, shape).ConfigureAwait(false),
            };
        }

        // CB-554: the screen read as neither prompt nor dialog. Say how big the pane
        // is, and when that is under what Claude Code needs to draw a prompt, say
        // that instead of the generic sentence: there is no screen to answer.
        private static async Task<TypingVerdict> UnreadableAsync(
            SessionStatus status, PaneProbe? probe, string diagnostic, string? shape)
        {
            PaneGeometry? pane = null;
            if (probe is not null)
            {
                try { pane = await probe.Geometry(status).ConfigureAwait(false); }
                catch (Exception) { pane = null; }
            }

            if (pane is { } g) diagnostic += " " + g.Describe();
            return new TypingVerdict(false, pane is { TooShort: true } ? TooShortWhy(pane.Value.Height) : UnreadableWhy)
            {
                Diagnostic = diagnostic,
                ScreenShape = shape,
                Pane = pane,
            };
        }
    }
}
