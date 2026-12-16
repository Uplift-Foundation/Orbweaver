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

        // CB-554: the pane's size when the screen was read and not a prompt. Set on
        // the unreadable arm only, from PaneProbe.Geometry; null when no probe was
        // wired or tmux would not say.
        internal PaneGeometry? Pane { get; init; }

        // CB-554: Allowed after the gate zoomed a short pane to read it. The caller
        // types, then awaits this, always (a finally): it puts the pane back. Null
        // for every other verdict.
        internal Func<Task>? Release { get; init; }

        // CB-554 reopened: decided by TypingGate.JudgeBlind, for a pane too short to
        // draw its prompt box, without the box being seen.
        internal bool Blind { get; init; }

        // CB-554 reopened: JudgeBlind's Zoom, never handed to a caller. ResolveShortAsync
        // turns it into the zoomed read's verdict, or a blind one when the zoom cannot run.
        internal bool NeedsZoom { get; init; }

        // CB-554 reopened: on a blind Allow, awaited with the typed text after typing.
        // False means the message never reached the session's transcript; the caller
        // says so (UnconfirmedWhy). Null when there is no transcript to watch.
        internal Func<string, Task<bool>>? Receipt { get; init; }
    }

    // CB-554 reopened: what JudgeBlind decides for a short pane.
    internal enum BlindCall { Allow, Refuse, Zoom }

    internal static class TypingGate
    {
        internal const string WaitingWhy = "Claude Code reports it is waiting on a dialog";
        internal const string UnreadableWhy = "its screen could not be read as a prompt";

        // CB-554 reopened: the refusals a short pane can get. None names a size, and none
        // asks anyone to resize, zoom or touch a terminal: a pane's size is never a reason.
        //
        // ShortDialogWhy starts like DialogWhy so every surface that recognises a dialog
        // refusal recognises this one too; there is no title to name, since the box that
        // holds it is what a short pane does not draw.
        internal const string ShortDialogWhy = "it is showing a dialog";
        internal const string HookWaitingWhy = "it reports it is waiting on an answer";
        internal const string WorkingWhy = "it is still working on a turn";

        // A blind send typed, and the message never reached the session's transcript.
        internal const string UnconfirmedWhy = "sent, but the terminal did not take it as a message";

        // The latch after UnconfirmedWhy (BlindSendReceipt): the next Enter could submit
        // whatever the terminal is holding, so nothing more is typed until it changes.
        internal const string LatchedWhy =
            "the last message sent there did not arrive, so nothing more is typed until that terminal changes";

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
            PaneProbe? probe = null,
            IAskRequests? ask = null)
        {
            // CB-554: a verdict that zoomed a short pane to read it holds the pane
            // zoomed until this returns, typing included, and puts it back on every
            // way out, a throwing typeInto too.
            Func<Task>? release = null;

            // CB-560: the app's one store, when the caller named none. Every typed path
            // reaches this method, so a path added later cannot forget to ask it.
            ask ??= AskRequests.Shared;
            // CB-566: what the store knows is read at the moment it is asked, as the key press does.
            ask?.Refresh();
            if (IsAnswering(status)) return (false, AnsweringWhy, null);
            try
            {
                // CB-560: an open request refuses even a route with neither read wired.
                if (OpenRequest(ask, status.SessionId) is { } open) return (false, AskOpenWhy(open), null);
                if (ask?.JustLetGo(status.SessionId) == true) return (false, LetGoWhy, null);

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
                        log,
                        ask).ConfigureAwait(false);
                    release = verdict.Release;

                    if (shadow?.Invoke() == true)
                    {
                        log?.Invoke(verdict.Allowed ? "remote-typing-allowed" : "remote-typing-refused",
                            LocalCliChatSession.RefusalLogDetail(who ?? "?", verdict, status, readable, shadow: true));
                    }
                    else if (!verdict.Allowed) return (false, verdict.Why, verdict.Diagnostic);

                    // CB-554 reopened: a blind send is checked against the transcript. One
                    // that never arrived is answered as such, never as an ordinary success.
                    if (verdict.Receipt is { } receipt)
                    {
                        if (!await typeInto(status, text).ConfigureAwait(false)) return (false, null, null);
                        var arrived = await receipt(text).ConfigureAwait(false);
                        log?.Invoke("blind-send", (arrived ? "confirmed " : "unconfirmed ") + verdict.Diagnostic);
                        return arrived ? (true, null, null) : (false, UnconfirmedWhy, verdict.Diagnostic);
                    }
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
            Action<string, string>? log = null,
            IAskRequests? ask = null)
        {
            var wait = delay ?? (t => Task.Delay(t));
            var verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable, probe, ask).ConfigureAwait(false);

            // CB-554: a pane too short to draw its prompt is not mid-redraw, so the
            // wait below would only spend two seconds on a screen that cannot change.
            // JudgeBlind has decided it already; only its Zoom needs more work.
            if (verdict.Pane is { TooShort: true } && probe is not null)
            {
                log?.Invoke("blind-arm", verdict.Diagnostic ?? "");
                return await ResolveShortAsync(verdict, status, recordStatus, capturePane, paneReadable, probe, wait, log, ask).ConfigureAwait(false);
            }

            return await RetryAsync(verdict, status, recordStatus, capturePane, paneReadable, probe, wait, ask).ConfigureAwait(false);
        }

        // CB-554 reopened: JudgeBlind's Zoom, carried out. The one corner where nothing but
        // the screen can see a slash dialog: no session record, a pane of 1-2 rows (where
        // dialogs draw no mark, PaneScreen.ShortDialogEvidence), in a window with other panes
        // to zoom over. Attached or not, and nobody is asked to do anything. When the zoom
        // cannot run (another send holds it, or tmux would not zoom), the send goes ahead
        // blind, as it would in a one-pane window: the permission prompt has already been
        // ruled out by its marks, which show at every height.
        internal static async Task<TypingVerdict> ResolveShortAsync(
            TypingVerdict verdict,
            SessionStatus status,
            Func<SessionStatus, string?> recordStatus,
            Func<SessionStatus, Task<string?>>? capturePane,
            bool paneReadable,
            PaneProbe probe,
            Func<TimeSpan, Task> wait,
            Action<string, string>? log = null,
            IAskRequests? ask = null)
        {
            if (!verdict.NeedsZoom) return verdict;
            return await JudgeZoomedAsync(status, recordStatus, capturePane, paneReadable, probe, wait, log, ask).ConfigureAwait(false)
                ?? BlindAllow(status, probe, verdict.Diagnostic + " zoom=unavailable");
        }

        // A blind Allow, with its receipt when there is a transcript to watch.
        internal static TypingVerdict BlindAllow(SessionStatus status, PaneProbe? probe, string? diagnostic)
        {
            Func<string, Task<bool>>? receipt = null;
            if (probe?.Receipt is { } seams && BlindSendReceipt.Mark(status, seams) is { } start)
                receipt = text => BlindSendReceipt.AwaitAsync(status, text, start, seams);
            return TypingVerdict.Allow with { Diagnostic = diagnostic, Blind = true, Receipt = receipt };
        }

        // CB-554 reopened: the gate for a pane too short to draw Claude Code's prompt box,
        // decided without the box. Pure. Claude Code takes a typed message at any height,
        // attached or not (measured at 1-3 rows); what the box was there to prove is that no
        // dialog is up, and this proves it another way:
        //
        //  1. Claude Code's own record says `waiting`: refused (CB-307, unchanged).
        //  2. The rows that are visible show a dialog mark: refused.
        //  3. A blind send to this pane was not taken and nothing has changed since: refused.
        //  4. Codex or Grok in a turn: refused, as the phone always has.
        //  5. A record that is there and not `waiting`: allowed. The record named every modal
        //     dialog the architect opened, at 30 rows and at 3, within 0.06 s.
        //  6. No record (an agent-team teammate, Codex, Grok) and the hook says waiting: refused.
        //  6b. CB-560: the session answers through the hook: allowed, never zoomed.
        //  7. No record, 1-2 rows, other panes in the window: Zoom (ResolveShortAsync).
        //  8. Otherwise: allowed.
        //
        // A record that exists but names no status reads as no record here: the safer side.
        internal static (BlindCall Call, string? Why) JudgeBlind(
            SessionSource source, string? record, string? hook, string? mark, PaneGeometry pane, bool latched,
            bool answersThroughHook = false)
        {
            if (record == "waiting") return (BlindCall.Refuse, WaitingWhy);
            if (mark is not null) return (BlindCall.Refuse, ShortDialogWhy);
            if (latched) return (BlindCall.Refuse, LatchedWhy);
            if (source is SessionSource.Codex or SessionSource.Grok && hook is RelayRoster.Generating or "working")
                return (BlindCall.Refuse, WorkingWhy);
            if (record is not null) return (BlindCall.Allow, null);
            if (hook == RelayRoster.Waiting) return (BlindCall.Refuse, HookWaitingWhy);
            // CB-560: this session's question and approval dialogs reach the app as requests,
            // and none is open (JudgeAsync refused one), so nothing the screen could hide
            // from here is a dialog this check is for. Never zoomed: its only purpose was
            // to see a dialog the hook now reports.
            if (answersThroughHook) return (BlindCall.Allow, null);
            if (pane.Height <= 2 && pane.Panes > 1) return (BlindCall.Zoom, null);
            return (BlindCall.Allow, null);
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
            Func<TimeSpan, Task> wait,
            IAskRequests? ask = null)
        {
            for (var spent = TimeSpan.Zero;
                 !verdict.Allowed && !verdict.FromWaitingRecord && spent < RetryWindow;
                 spent += RetryInterval)
            {
                await wait(RetryInterval).ConfigureAwait(false);
                verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable, probe, ask).ConfigureAwait(false);
            }

            return verdict;
        }

        // CB-554: zoom a short pane, read it through the normal judgement once Claude Code
        // has redrawn at the window's size, and put it back. Returns the verdict to use, or
        // null when the zoom did not happen (ResolveShortAsync then goes ahead blind). An
        // Allowed verdict comes back still zoomed, with Release to undo it after the caller
        // has typed; every other outcome has already undone it. Callers only get here for
        // JudgeBlind's Zoom (CB-554 reopened lifted #564's detached-only rule).
        // One zoom per pane at a time (CB-554): two sends to the same short pane must not both
        // see it unzoomed and both flip it. The lock is keyed on socket + pane id, so a send to
        // another pane never waits on it, and it is held from the zoom until the typing caller
        // has awaited Release.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> PaneLocks = new();

        // CB-560: a key press answering an always-ask dialog (AskKeyAnswer) holds this pane from its first
        // capture to the restore. The pane's lock above is not taken by an ordinary typed message, so the
        // hold is also recorded here, and a message to a held pane is refused and kept.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Answering = new();
        private static string PaneKey(SessionStatus status) => (status.TmuxSocket ?? "") + "|" + status.TmuxPane;
        internal static bool IsAnswering(SessionStatus status) => Answering.ContainsKey(PaneKey(status));
        internal static string AnsweringWhy => DialogWhy("an answer is being sent to this pane");

        // Takes the pane's lock (the one the zoom takes) and marks the pane. Null when it is busy past `wait`.
        internal static async Task<Func<Task>?> HoldForAnswerAsync(SessionStatus status, TimeSpan wait)
        {
            var gate = PaneLock(status);
            if (!await gate.WaitAsync(wait).ConfigureAwait(false)) return null;
            if (!Answering.TryAdd(PaneKey(status), true)) { gate.Release(); return null; }
            var released = 0;
            return () =>
            {
                if (Interlocked.Exchange(ref released, 1) == 0) { Answering.TryRemove(PaneKey(status), out _); gate.Release(); }
                return Task.CompletedTask;
            };
        }

        internal static SemaphoreSlim PaneLock(SessionStatus status) =>
            PaneLocks.GetOrAdd((status.TmuxSocket ?? "") + "|" + status.TmuxPane, _ => new SemaphoreSlim(1, 1));

        internal static async Task<TypingVerdict?> JudgeZoomedAsync(
            SessionStatus status,
            Func<SessionStatus, string?> recordStatus,
            Func<SessionStatus, Task<string?>>? capturePane,
            bool paneReadable,
            PaneProbe probe,
            Func<TimeSpan, Task> wait,
            Action<string, string>? log = null,
            IAskRequests? ask = null)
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
                // Whoever held the lock before us may have left the pane tall or zoomed. Judge
                // again under the lock and zoom only if it still needs it.
                verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable, probe, ask).ConfigureAwait(false);
                if (!verdict.NeedsZoom || verdict.Pane is not { } before)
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

                verdict = await JudgeAsync(status, recordStatus, capturePane, paneReadable, probe, ask).ConfigureAwait(false);
                verdict = await RetryAsync(verdict, status, recordStatus, capturePane, paneReadable, probe, wait, ask).ConfigureAwait(false);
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
            // Read at the window's full height and still not a prompt: that is the screen's
            // answer (a transcript view, a dialog), not the pane's size, so it stands.
            return verdict;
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
            PaneProbe? probe = null,
            IAskRequests? ask = null)
        {
            ask ??= AskRequests.Shared;
            ask?.Refresh();

            // CB-560: a key press answering a dialog holds this pane; nothing is typed into it meanwhile.
            if (IsAnswering(status)) return new TypingVerdict(false, AnsweringWhy) { FromWaitingRecord = true };

            // CB-560: a question or approval the hook reported is a dialog, and it is
            // known without reading the pane at any size. It needs a person, so the wait
            // never re-reads it (the same finality as a `waiting` record).
            if (OpenRequest(ask, status.SessionId) is { } open)
                return new TypingVerdict(false, AskOpenWhy(open)) { FromWaitingRecord = true };

            // CB-560: a request the store just let go (a subagent's, a plan) may have its dialog up on
            // the terminal before the record says so, and in a small pane the screen reads as nothing.
            // Refused before anything is read, at any size. Not final like a `waiting` record: the wait
            // may judge it again, and it clears by itself.
            if (ask?.JustLetGo(status.SessionId) == true) return new TypingVerdict(false, LetGoWhy);

            var answers = HookAnswers(ask, status);
            var record = recordStatus(status);
            var waiting = string.Equals(record, "waiting", StringComparison.Ordinal);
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

            // CB-560: a capture that fails outright is refused for a hook session too (after
            // the retry window): with no screen the dialog marks have nothing to read, and a
            // small pane still captures, so a pane's size is never what lands here.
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

            // A pane read as its prompt has nothing hidden: a blind send's latch is over.
            if (reading == PaneReading.Prompt) BlindSendReceipt.Clear(status);

            return reading switch
            {
                PaneReading.Prompt => TypingVerdict.Allow with { Diagnostic = diagnostic },
                PaneReading.Dialog => ChatTranscript.ParseDialog(screen)! is { Body: not null } overlay
                    ? new TypingVerdict(false, OverlayWhy(overlay.Title)) { Diagnostic = diagnostic }
                    : new TypingVerdict(false, DialogWhy(ChatTranscript.ParseDialog(screen)!.Title)) { Diagnostic = diagnostic },
                _ => await UnreadableAsync(status, probe, diagnostic, shape, record, screen, answers).ConfigureAwait(false),
            };
        }

        // CB-560: whether this session's own process loaded the hook: the store's marker for the
        // session, newer than when that process started, so a session resumed without the hook
        // (same session id, new process) is never typed into blind. A process whose start cannot be
        // read counts as not answering: today's rules, which only ever refuse more.
        internal static bool HookAnswers(IAskRequests? ask, SessionStatus status)
        {
            if (ask is null || status.SessionPid <= 0 || string.IsNullOrEmpty(status.SessionId)) return false;

            DateTimeOffset start;
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(status.SessionPid);
                start = new DateTimeOffset(process.StartTime);
            }
            catch (Exception) { return false; }

            return ask.Answers(status.SessionId, start);
        }

        // CB-560: why a typed message waits while a hook-reported request is open. Starts
        // like DialogWhy so every surface that recognises a dialog refusal recognises this.
        // Any open request counts, including one whose answer is written but not yet taken: the dialog is
        // still up then, and OpenFor leaves such a request out.
        private static AskRequest? OpenRequest(IAskRequests? ask, string sessionId) =>
            ask?.AllOpenFor(sessionId) is { Count: > 0 } all ? all[0] : null;

        internal const string LetGoWhy = "it is about to ask for approval";

        internal static string AskOpenWhy(AskRequest request) =>
            DialogWhy(request.Prompt.Title.Length <= 120 ? request.Prompt.Title : request.Prompt.Title[..120] + "…");

        // CB-560: whether an allow on the hook path can be confirmed afterwards: a probe with a
        // receipt seam whose transcript length reads (a file not there yet reads as 0).
        private static bool HasReceipt(SessionStatus status, PaneProbe probe) =>
            probe.Receipt is { } seams && BlindSendReceipt.Mark(status, seams) is not null;

        // CB-560: a session that answers through the hook, with no request open, on a
        // screen that is not a readable prompt (or none at all): JudgeBlind at whatever
        // size, so the pane's size or a failed read is never the reason.
        private static TypingVerdict HookBlind(
            SessionStatus status, PaneProbe? probe, string diagnostic, string? record, string screen, PaneGeometry? pane)
        {
            // An allow must carry the blind-send receipt (a message that never arrived latches
            // the pane), and only a probe carries one: without it there is nothing to confirm with.
            if (probe is null) return new TypingVerdict(false, UnreadableWhy) { Diagnostic = diagnostic + " hook=answers probe=none", Pane = pane };

            // A hook session always has a transcript to watch (the hook payload carries its path; a
            // fresh session's file not existing yet reads as length 0, which still counts). A probe with
            // no receipt seam, or a transcript that could not be read, leaves nothing to confirm the
            // message arrived with, so the text is kept rather than typed unconfirmed.
            if (!HasReceipt(status, probe))
                return new TypingVerdict(false, UnreadableWhy) { Diagnostic = diagnostic + " hook=answers receipt=none", Pane = pane };

            var mark = PaneScreen.ShortDialogEvidence(ChatTranscript.ScreenLines(screen).ToArray());
            var latched = probe.Receipt is { } seams && BlindSendReceipt.IsLatched(status, seams);
            var (call, why) = JudgeBlind(status.Source, record, status.State, mark,
                pane ?? new PaneGeometry(0, 0, 0, false), latched, answersThroughHook: true);
            diagnostic += string.Create(CultureInfo.InvariantCulture,
                $" hook=answers record={record ?? "absent"} hook-state={status.State} marks={mark ?? "none"}"
                + $"{(latched ? " latched" : "")} -> {(call == BlindCall.Allow ? "allowed" : "refused")}");

            if (call == BlindCall.Allow) return BlindAllow(status, probe, diagnostic) with { Pane = pane };
            return new TypingVerdict(false, why ?? UnreadableWhy) { Diagnostic = diagnostic, Pane = pane, Blind = true };
        }

        // CB-554: the screen read as neither prompt nor dialog. Say how big the pane
        // is, and when that is under what Claude Code needs to draw a prompt, let
        // JudgeBlind decide (CB-554 reopened) instead of refusing: the pane's size is
        // never the answer.
        private static async Task<TypingVerdict> UnreadableAsync(
            SessionStatus status, PaneProbe? probe, string diagnostic, string? shape, string? record, string screen,
            bool answers = false)
        {
            PaneGeometry? pane = null;
            if (probe is not null)
            {
                try { pane = await probe.Geometry(status).ConfigureAwait(false); }
                catch (Exception) { pane = null; }
            }

            if (pane is { } g) diagnostic += " " + g.Describe();

            // CB-560: the hook covers this session's dialogs, so at any size this is
            // JudgeBlind's call and the pane's size is no reason to refuse.
            if (answers && pane is not { TooShort: true }) return HookBlind(status, probe, diagnostic, record, screen, pane);

            if (pane is { TooShort: true } shortPane)
            {
                var mark = PaneScreen.ShortDialogEvidence(ChatTranscript.ScreenLines(screen).ToArray());
                var latched = probe!.Receipt is { } seams && BlindSendReceipt.IsLatched(status, seams);
                var (call, why) = JudgeBlind(status.Source, record, status.State, mark, shortPane, latched, answers);
                diagnostic += string.Create(CultureInfo.InvariantCulture,
                    $" panes={shortPane.Panes} record={record ?? "absent"} hook={status.State} marks={mark ?? "none"}"
                    + $"{(latched ? " latched" : "")} -> {call switch { BlindCall.Allow => "allowed", BlindCall.Zoom => "zoom", _ => "refused" }}");

                // The hook path's allow always needs a receipt, whatever the pane's size; the older
                // blind path (no hook) is left exactly as it was.
                if (call == BlindCall.Allow && answers && !HasReceipt(status, probe!))
                    return new TypingVerdict(false, UnreadableWhy) { Diagnostic = diagnostic + " receipt=none", Pane = pane };
                if (call == BlindCall.Allow) return BlindAllow(status, probe, diagnostic) with { Pane = pane };
                return new TypingVerdict(false, why ?? UnreadableWhy)
                {
                    Diagnostic = diagnostic,
                    ScreenShape = shape,
                    Pane = pane,
                    Blind = true,
                    NeedsZoom = call == BlindCall.Zoom,
                };
            }

            return new TypingVerdict(false, UnreadableWhy)
            {
                Diagnostic = diagnostic,
                ScreenShape = shape,
                Pane = pane,
            };
        }
    }
}
