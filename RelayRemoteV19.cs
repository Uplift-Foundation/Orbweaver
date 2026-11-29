namespace Orbweaver
{
    // CB-505 (frames-v19): the desk's two new handlers, `interrupt` and `refresh_usage`. The decisions are pure
    // (InterruptFrames.Decide, RefreshRateLimiter); what is here is the order they are asked in and what is done
    // about the answer, through seams, so each arm is a test rather than a hope.
    internal sealed partial class RelayRemote
    {
        // What a press needs: the route a session is on, the press with the screen it landed on
        // (TerminalFocuser.CaptureAndPress: on tmux the capture and the key are one invocation after a look
        // that `approved` is asked of), and the pane check input has always made.
        // Why is the typer's own sentence for a press that failed, null when it has none (the desk then says
        // PressRefusedWhy); Before is the screen the key landed on, null when there is none.
        internal sealed record InterruptPress(bool Pressed, string? Before, string? Why = null);

        internal sealed record InterruptSeams(
            Func<SessionStatus, TerminalTyping.Route> Route,
            Func<SessionStatus, string, Func<string?, bool>, Task<InterruptPress>> CaptureAndPress,
            Func<SessionStatus, bool?>? PaneHolds = null,
            // CB-512: whether the session's transcript says its turn already ended (an interrupt the hook never reported).
            // Asked at the moment of the press, with a bounded tail read of that one transcript, because the scan's own
            // derived state is only as fresh as the last scan and a loaded headless desk's scans take tens of seconds.
            Func<SessionStatus, bool>? TurnEnded = null);

        // Whether usage is switched on at all, and "make the next read due now": through whichever side owns the
        // pump (headless before the unlock, the orbs after). A read already in flight serves the request.
        internal sealed record UsageRefreshSeams(Func<bool> Enabled, Action MakeDue);

        // One press at a time PER SESSION: two phones tapping Stop together must not both pass the repeat rule
        // before either has been recorded, and a press that hangs on one terminal must not hold Stop up for the
        // others past the phone's 10 s.
        private readonly Dictionary<string, SemaphoreSlim> _interruptLocks = new(StringComparer.Ordinal);

        private SemaphoreSlim InterruptLock(string sessionId)
        {
            lock (_gate) return _interruptLocks.TryGetValue(sessionId, out var l) ? l : _interruptLocks[sessionId] = new SemaphoreSlim(1, 1);
        }

        // Per session: when Escape last went in, over which record state, and whether the record has moved
        // since (sticky: a new turn that came and went between two scans still counts).
        private readonly Dictionary<string, (DateTimeOffset At, string State, bool Changed)> _pressed = new(StringComparer.Ordinal);

        private readonly RefreshRateLimiter _refreshRate = new();

        // The phones whose accepted refresh_usage the next finished read serves, and when each was accepted.
        private readonly Dictionary<string, DateTimeOffset> _refreshServed = new(StringComparer.Ordinal);

        // Under _gate, with each scan: a session whose record now differs from the one an Escape went into (or
        // that is gone) has changed, which lifts the repeat rule; entries long past it are forgotten.
        private void NoteRecords(IReadOnlyList<(string SessionId, SessionStatus Status)> snapshot)
        {
            if (_pressed.Count == 0) return;
            var now = _seams.Now();
            foreach (var sid in _pressed.Keys.ToList())
            {
                var (at, state, changed) = _pressed[sid];
                if (now - at > TimeSpan.FromMinutes(1)) { _pressed.Remove(sid); continue; }
                var current = snapshot.Where(s => s.SessionId == sid).Select(s => s.Status).FirstOrDefault();
                if (!changed && (current is null || current.State != state)) _pressed[sid] = (at, state, true);
            }
        }

        private async Task InterruptAsync(string phoneId, InterruptRequest r)
        {
            // An id this desk does not have shares one lock, so a phone sending ids at random cannot grow the table.
            var one = InterruptLock(Local(r.SessionId) is null ? "" : r.SessionId);
            await one.WaitAsync().ConfigureAwait(false);
            try { await InterruptLockedAsync(phoneId, r).ConfigureAwait(false); }
            finally { one.Release(); }
        }

        private async Task InterruptLockedAsync(string phoneId, InterruptRequest r)
        {
            var status = Local(r.SessionId);
            var seams = _seams.Interrupt;
            var route = status is null || seams is null ? TerminalTyping.Route.None : seams.Route(status);
            // As for input: a tmux pane that does not hold the session's process is not pressed into.
            if (status is not null && seams is not null && !RelayInput.TargetVerified(status, route, seams.PaneHolds ?? (_ => true)))
                route = TerminalTyping.Route.None;

            var facts = new InterruptFacts(
                Known: status is not null || Listed(r.SessionId),
                PaperclipRow: status is null && Listed(r.SessionId),
                DeskHosted: status?.IsDesktopHosted == true,
                Route: route,
                // A turn the transcript says ended counts as idle HERE, in the state check that follows `untypeable`, so an
                // Escape is never pressed into an idle prompt (Claude Code opens its rewind list). It is the contract's idle
                // case ("It isn't running a turn."), not the 5 s repeat case.
                State: status is not null && status.State == RelayRoster.Generating && seams?.TurnEnded?.Invoke(status) == true
                    ? RelayRoster.Idle
                    : status?.State ?? "",
                Screen: InterruptScreen.Unreadable,
                DialogTitle: null,
                SincePress: null,
                RecordChanged: false);

            // Everything the screen and the clock cannot change: no pane is read for a session that will not be
            // pressed into.
            if (InterruptFrames.Decide(facts) is { Press: false } early)
            {
                InterruptErr(phoneId, r, early);
                return;
            }

            // The shape of the check is decided; the press is not yet. The repeat rule is asked inside the
            // press, after the screen, because a dialog wins over it (contract: the order is the answer).
            (DateTimeOffset At, string State, bool Changed) last;
            bool had;
            lock (_gate) had = _pressed.TryGetValue(r.SessionId, out last);
            if (had)
                facts = facts with
                {
                    SincePress = _seams.Now() - last.At,
                    RecordChanged = last.Changed || last.State != status!.State,
                };

            InterruptVerdict? refused = null;
            bool Approved(string? look)
            {
                var (screen, title) = InterruptFrames.Read(look);
                var verdict = InterruptFrames.Decide(facts with { Screen = screen, DialogTitle = title });
                if (!verdict.Press) refused = verdict;
                return verdict.Press;
            }

            var press = await seams!.CaptureAndPress(status!, "Escape", Approved).ConfigureAwait(false);
            if (refused is { } why)
            {
                InterruptErr(phoneId, r, why);
                return;
            }
            if (!press.Pressed)
            {
                InterruptErr(phoneId, r, new InterruptVerdict(RelayReplies.TypingFailed, press.Why ?? InterruptFrames.PressRefusedWhy));
                return;
            }

            lock (_gate) _pressed[r.SessionId] = (_seams.Now(), status!.State, false);
            // The check read the screen before the key; this is the screen the key landed on. A dialog here
            // cannot be undone, but it is the evidence of a race, so it is logged (the ref, never the screen).
            if (InterruptFrames.Read(press.Before).Screen == InterruptScreen.Dialog)
                _seams.Log($"interrupt {RelayLink.Safe(r.Ref)} landed-on-dialog");
            Ok(phoneId, r.Ref, InterruptFrames.Ok, r.SessionId);
        }

        // Every interrupt reply that names a session travels under that session's ck, unknown_session included
        // (frames-v19 interrupt.err), unlike Err, which keys only a session this desk knows.
        private void InterruptErr(string phoneId, InterruptRequest r, InterruptVerdict v)
        {
            _seams.Log($"err {RelayLink.Safe(r.Ref)} {v.Code}");
            _send.Reply(phoneId, r.SessionId, RelayReplies.Err(r.Ref, v.Code!, r.SessionId, v.Why is null ? null : RunFrames.Clean(v.Why, InterruptFrames.MaxReason)));
        }

        // frames-v19 refresh_usage.check_order: rate_limited, then unavailable, then ok refreshing. The ok goes
        // out BEFORE the read is made due, so a read that finishes at once cannot put its frame ahead of it: the
        // phone does not count a frame that arrives before its ok.
        private void RefreshUsage(string phoneId, RefreshUsageRequest r)
        {
            var now = _seams.Now();
            string? refusal = null;
            bool rateOk;
            lock (_gate) rateOk = _refreshRate.Allows(phoneId, now);
            // Asked outside our lock: it reaches into RelayService's own lock to find the pump.
            var on = rateOk && _seams.Refresh is { } refresh && refresh.Enabled();
            lock (_gate)
            {
                // Re-checked together with the accept, so two requests from one phone cannot both pass.
                if (!_refreshRate.Allows(phoneId, now)) refusal = RelayReplies.RateLimited;
                else if (!on) refusal = RunFrames.Unavailable;
                else
                {
                    _refreshRate.Accepted(phoneId, now);
                    _refreshServed[phoneId] = now;
                }
            }

            if (refusal is not null)
            {
                Err(phoneId, r.Ref, refusal, why: refusal == RunFrames.Unavailable ? RefreshFrames.OffWhy : null);
                return;
            }

            _seams.Log($"ok {RelayLink.Safe(r.Ref)} {RefreshFrames.Ok}");
            _send.Reply(phoneId, null, RelayReplies.OkWithoutSession(r.Ref, RefreshFrames.Ok));
            _seams.Refresh!.MakeDue();
        }

        // The phones the read that just finished serves, each once: whoever was accepted since the last finished
        // read. One that has waited past refresh_wait_seconds has already been told the desk did not answer, so a
        // frame for it would be ignored and is not sent.
        internal IReadOnlyList<string> TakeRefreshServed()
        {
            var now = _seams.Now();
            lock (_gate)
            {
                var phones = _refreshServed.Where(p => now - p.Value <= RefreshFrames.Wait).Select(p => p.Key)
                    .Order(StringComparer.Ordinal).ToList();
                _refreshServed.Clear();
                return phones;
            }
        }
    }
}
