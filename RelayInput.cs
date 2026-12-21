namespace Orbweaver
{
    // A phone's `input`, typed into a session (CB-316, frames-v4
    // sealed_plaintext.input), and the first message of a phone's launch.
    //
    // The one route every typed path takes: CB-307's TypingGate (the record
    // must not say waiting, and the screen must read as a prompt, not a dialog
    // or a navigated list), then PR #227's settle rule generalised to typing —
    // a second read 150 ms later must be identical and still a prompt — and
    // only on a route that writes without focus. Terminal.app is never typed
    // into from a phone, and neither is a session with no route or one Claude
    // Desktop hosts (both have no route at all).
    internal sealed class RelayInput
    {
        internal sealed record Seams(
            Func<SessionStatus, TerminalTyping.Route> Route,
            Func<SessionStatus, Task<string?>> Read,
            Func<SessionStatus, string, Task<bool>> Type,
            Func<TimeSpan, Task> Delay,
            // Whether the session's recorded tmux pane holds its pid; null when
            // it cannot be told. Null seam: always holds (tests that are not
            // about the pane).
            Func<SessionStatus, bool?>? PaneHolds = null,
            // CB-546: Claude Code's per-session messaging socket, the route the
            // desktop panel and the peer mirror already fall back to when there
            // is no pane to type into. Both null by default, so ServeDesk and
            // every older harness behave exactly as before.
            Func<SessionStatus, bool>? CanDeliver = null,
            Func<SessionStatus, string, Task<DeliveryReceipt>>? Deliver = null,
            // One line per route taken, for the mini's mirror log.
            Action<string>? Log = null,
            // CB-554: the pane's size and zoom, for a prompt box too short to draw.
            // Null reads a short pane as it always did.
            PaneProbe? Probe = null,
            // CB-554 reopened: Claude Code's own session record for (status, session id),
            // read at the moment of the send (SessionPark.RecordStatus). The phone used to
            // judge from the hook's state alone, which for a slash dialog stays idle and for
            // a permission prompt arrives seconds after the record. Null keeps that.
            Func<SessionStatus, string?, string?>? Record = null);

        // The target is really this session (CB-316). A Codex hook running under
        // Codex's shared app-server daemon once recorded the daemon's pid and
        // the daemon's own tmux pane, which belonged to nobody in this session —
        // so before a single key, the pane must hold the session's process, and
        // a Codex session that recorded no process at all has no target. Fails
        // closed: a pane that cannot be checked is not typed into.
        internal static bool TargetVerified(SessionStatus status, TerminalTyping.Route route, Func<SessionStatus, bool?> paneHolds)
        {
            if (status.Source == SessionSource.Codex && status.SessionPid <= 0) return false;
            return route != TerminalTyping.Route.Tmux || paneHolds(status) == true;
        }

        // Typed, or refused with a contract code and (for not_at_prompt and
        // typing_failed) the desktop's own sentence.
        internal readonly record struct Outcome(string? Code, string? Why)
        {
            internal bool Typed => Code is null;
            internal static readonly Outcome Done = new(null, null);
        }

        internal const string ChangingWhy = "its screen was still changing";
        internal const string WorkingWhy = TypingGate.WorkingWhy;
        internal const string RefusedWhy = "the terminal refused the text";
        internal const string MessageRefusedWhy = "the session's messaging socket refused the text";

        private readonly Seams _seams;

        // One typing at a time across every session: two phones (or a launch's
        // first message and an input) must not interleave keystrokes, and the
        // settle reads are only meaningful with nothing of ours typing between.
        private readonly SemaphoreSlim _one = new(1, 1);

        internal RelayInput(Seams seams) => _seams = seams;

        internal static Outcome Refuse(string code, string? why = null) => new(code, why);

        internal async Task<Outcome> TypeAsync(SessionStatus status, string text, bool allowEmpty = false, string? sessionId = null)
        {
            if (!RelayText.Typeable(text, allowEmpty)) return Refuse(RelayReplies.BadInput);
            if (text.Length == 0) return Outcome.Done;   // a launch with no first message types nothing
            var route = _seams.Route(status);
            if (!TerminalPress.Silent(route))
            {
                // CB-546: no silent terminal route is no longer the end of it. A
                // plain SSH login shell, or a terminal app that is never typed
                // into from a phone, still has a live Claude Code underneath with
                // its own messaging socket. Claude Desktop's sessions stay
                // untypeable: they have no socket of ours to talk to.
                if (!CanMessage(status)) return Refuse(RelayReplies.Untypeable);
                return await DeliverAsync(status, text, sessionId).ConfigureAwait(false);
            }
            if (!TargetVerified(status, route, _seams.PaneHolds ?? (_ => true))) return Refuse(RelayReplies.Untypeable);
            return await TypeLineAsync(status, text, sessionId).ConfigureAwait(false);
        }

        // Whether the session's own messaging socket can take a line: a session Claude Desktop hosts has
        // none of ours, and the seam may not be wired.
        private bool CanMessage(SessionStatus status) => !status.IsDesktopHosted && _seams.CanDeliver?.Invoke(status) == true;

        // CB-584: the two routes a line has, each answering with a code of its own and neither deciding anything
        // about the line, for the receiving side CB-583 wrote (PictureSendHandler): typed into the terminal behind the
        // gate above, then handed to the messaging socket. The checks TypeAsync makes on the text (8,000 bytes) are
        // the caller's, made on the caption; the line that comes here has the pictures' paths on it. A route this
        // session does not have is null.
        internal PictureSendHandler.Routes PictureRoutes(SessionStatus status, string? sessionId = null)
        {
            Func<string, Task<PictureSendHandler.RouteResult>>? type = null;
            var route = _seams.Route(status);
            if (TerminalPress.Silent(route) && TargetVerified(status, route, _seams.PaneHolds ?? (_ => true)))
                type = async line => RouteOf(await TypeLineAsync(status, line, sessionId).ConfigureAwait(false), MirrorProtocol.ViaTyped);

            Func<string, Task<PictureSendHandler.RouteResult>>? message = null;
            if (CanMessage(status))
                message = async line => RouteOf(await DeliverAsync(status, line, sessionId).ConfigureAwait(false), MirrorProtocol.ViaMessage);

            return new PictureSendHandler.Routes(type, message);
        }

        private static PictureSendHandler.RouteResult RouteOf(Outcome outcome, string via) =>
            outcome.Typed ? new(true, Via: via) : new(false, outcome.Code, outcome.Why);

        private async Task<Outcome> TypeLineAsync(SessionStatus status, string text, string? sessionId)
        {
            await _one.WaitAsync().ConfigureAwait(false);
            try
            {
                var (refused, release, receipt) = await JudgeAsync(status, sessionId).ConfigureAwait(false);
                try
                {
                    if (refused is { } r) return r;
                    if (!await _seams.Type(status, text).ConfigureAwait(false))
                        return Refuse(RelayReplies.TypingFailed, RefusedWhy);

                    // CB-554 reopened: a blind send is answered by whether it arrived.
                    if (receipt is not null && !await receipt(text).ConfigureAwait(false))
                    {
                        _seams.Log?.Invoke("blind-send unconfirmed");
                        return Refuse(RelayReplies.TypingFailed, TypingGate.UnconfirmedWhy);
                    }

                    return Outcome.Done;
                }
                finally
                {
                    // CB-554: a short pane zoomed to be read goes back, typed or not.
                    if (release is not null) await release().ConfigureAwait(false);
                }
            }
            finally
            {
                _one.Release();
            }
        }

        private async Task<Outcome> DeliverAsync(SessionStatus status, string text, string? sessionId)
        {
            await _one.WaitAsync().ConfigureAwait(false);
            try
            {
                // There is no pane to read, so the screen gate cannot run. The
                // record-state half of it still applies to Codex and Grok; for
                // Claude, the peer mirror's Messaging branch delivers with no
                // screen gate either, and Claude's prompt accepts text mid-turn.
                if (status.Source is SessionSource.Codex or SessionSource.Grok && status.State == RelayRoster.Generating)
                    return Refuse(RelayReplies.NotAtPrompt, WorkingWhy);

                DeliveryReceipt receipt;
                try { receipt = await _seams.Deliver!(status, text).ConfigureAwait(false); }
                catch { receipt = new DeliveryReceipt(DeliveryResult.SocketRefused, null); }

                // Same shape as the mirror's InputLog: n=<session>, outcome, via.
                // A real status never carries SessionId (the id is the status
                // file's name), so the caller passes the id it looked the session up by.
                var n = !string.IsNullOrEmpty(sessionId) ? sessionId
                    : string.IsNullOrEmpty(status.SessionId) ? status.Title : status.SessionId;
                if (receipt.Result == DeliveryResult.Accepted)
                {
                    _seams.Log?.Invoke($"input n={n} -> ok via=message");
                    return Outcome.Done;
                }
                _seams.Log?.Invoke($"input n={n} -> err code={RelayReplies.TypingFailed} result={receipt.Result} via=message");
                return Refuse(RelayReplies.TypingFailed, MessageRefusedWhy);
            }
            finally
            {
                _one.Release();
            }
        }

        // Null when the session is at its prompt and settled; else the
        // not_at_prompt refusal with the gate's own sentence.
        //
        // The second part is CB-554's: when a short pane was zoomed to read it, the call
        // that types awaits it afterwards, always. The third is the blind send's receipt
        // (TypingVerdict.Receipt), awaited with the text once it is typed.
        internal async Task<(Outcome? Refused, Func<Task>? Release, Func<string, Task<bool>>? Receipt)> JudgeAsync(
            SessionStatus status, string? sessionId = null)
        {
            // Codex and Grok keep their input box on screen while a turn runs,
            // and Codex can stream for seconds with nothing on screen that says
            // so (a real capture, tmux-codex-streaming-nomarker). Their hooks
            // record the turn, so the record decides first (CB-316). Claude's
            // prompt has always accepted typing mid-turn; it is unchanged.
            if (status.Source is SessionSource.Codex or SessionSource.Grok && status.State == RelayRoster.Generating)
                return (Refuse(RelayReplies.NotAtPrompt, WorkingWhy), null, null);

            // The record when it is wired, with the hook's `waiting` still counted, since for
            // Codex and Grok (no record) it is the only word there is. Unwired, the hook state
            // alone, as before.
            Func<SessionStatus, string?> record = _seams.Record is { } rec
                ? s => rec(s, sessionId) is var r && (r == RelayRoster.Waiting || s.State == RelayRoster.Waiting) ? RelayRoster.Waiting : r
                : s => s.State;

            string? first = null;
            Func<SessionStatus, Task<string?>> read = async s => first = await _seams.Read(s).ConfigureAwait(false);
            var verdict = await TypingGate.JudgeAsync(status, record, read, paneReadable: true, _seams.Probe).ConfigureAwait(false);
            if (verdict.Pane is { TooShort: true } && _seams.Probe is { } probe)
            {
                Action<string, string>? log = _seams.Log is { } rlog ? (what, detail) => rlog($"{what} {detail}") : null;
                log?.Invoke("blind-arm", verdict.Diagnostic ?? "");
                verdict = await TypingGate.ResolveShortAsync(verdict, status, record, read, true, probe, _seams.Delay, log).ConfigureAwait(false);
            }

            var release = verdict.Release;
            if (!verdict.Allowed) return (Refuse(RelayReplies.NotAtPrompt, verdict.Why), null, null);

            try
            {
                await _seams.Delay(PromptPipeline.SettleCheck).ConfigureAwait(false);
                var second = await _seams.Read(status).ConfigureAwait(false);
                if (second is null || second != first)
                {
                    if (release is not null) await release().ConfigureAwait(false);
                    return (Refuse(RelayReplies.NotAtPrompt, ChangingWhy), null, null);
                }
            }
            catch
            {
                if (release is not null) await release().ConfigureAwait(false);
                throw;
            }

            return (null, release, verdict.Receipt);
        }
    }
}
