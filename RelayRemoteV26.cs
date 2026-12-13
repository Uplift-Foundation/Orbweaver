namespace Orbweaver
{
    // CB-437 (frames-v26): the desk's handler for a phone's `end_session`. The decisions before a session is
    // looked at are pure (EndFrames.Decide); what is here is the order they are asked in, the one end per session
    // that a second request joins, and what is answered, through the End seam so every arm is a test.
    internal sealed partial class RelayRemote
    {
        // One end per session at a time. A second request for a session already being ended is answered with the
        // first end's outcome, which is what the contract says and what keeps two phones tapping together from
        // ending anything twice.
        private readonly Dictionary<string, Task<EndReport>> _ending = new(StringComparer.Ordinal);

        private async Task EndAsync(string phoneId, byte[] phoneIdPublic, EndSessionRequest r)
        {
            // The log carries the ref and the code, never the session, its folder, the nonce or the sentence.
            if (EndFrames.Decide(r, phoneId, phoneIdPublic, _seams.Now(), _nonces) is { } refused)
            {
                // A request that cannot be trusted names nothing, so these never carry a session id.
                Err(phoneId, r.Ref, refused);
                return;
            }

            // unknown_session: neither a session of this desk nor one of its other rows. Carries the id, and
            // travels under that id's ck like every reply naming a session (frames-v19's interrupt rule).
            var local = Local(r.SessionId) is not null;
            if (!local && !Listed(r.SessionId))
            {
                EndErr(phoneId, r, RelayReplies.UnknownSession, null);
                return;
            }

            // A Paperclip or Muse row is a conversation, not a process.
            if (!local || _seams.End is not { } end)
            {
                EndErr(phoneId, r, EndFrames.NotEndable, EndFrames.NotAProcessWhy);
                return;
            }

            // The first request for a session starts its end; any other that arrives while it runs awaits the same
            // task. The entry is removed only after it is stored (a core that answers at once would otherwise remove
            // it before it was there and leave a finished outcome standing in for every later end).
            Task<EndReport> running;
            TaskCompletionSource<EndReport>? owned = null;
            lock (_gate)
            {
                if (!_ending.TryGetValue(r.SessionId, out running!))
                {
                    owned = new TaskCompletionSource<EndReport>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _ending[r.SessionId] = running = owned.Task;
                }
            }

            if (owned is null) _seams.Log($"end {RelayLink.Safe(r.Ref)} joined");
            else
            {
                try { owned.SetResult(await RunEndAsync(end, r.SessionId).ConfigureAwait(false)); }
                finally { lock (_gate) _ending.Remove(r.SessionId); }
            }

            var report = await running.ConfigureAwait(false);
            if (report.Ended)
            {
                _seams.Log($"ok {RelayLink.Safe(r.Ref)} {EndFrames.Ok}");
                _send.Reply(phoneId, r.SessionId, RelayReplies.Ok(r.Ref, EndFrames.Ok, r.SessionId));
                return;
            }

            EndErr(phoneId, r, report.Code, report.Why);
        }

        // The End core's answer in the contract's words. Its codes are the contract's already (ended,
        // unknown_session, not_endable, hosting_daemon, end_failed); anything else is made end_failed by the handler.
        internal static EndReport ReportOf(SessionEnder.EndOutcome outcome) => new(outcome.Code, outcome.Why);

        private async Task<EndReport> RunEndAsync(Func<string, Task<EndReport>> end, string sessionId)
        {
            try
            {
                var report = await end(sessionId).ConfigureAwait(false);
                return report with { Code = EndFrames.CodeFor(report.Code) };
            }
            catch (Exception ex)
            {
                _seams.Log($"end-threw {ex.GetType().Name}");
                return new EndReport(EndFrames.EndFailed, EndFrames.EndFailedSentence);
            }
        }

        // The sentence travels only with the three codes that carry one, cut to the contract's limit with control
        // characters flattened. A refusal the core gave no sentence for still gets one, since the phone shows the
        // `why` verbatim and has no copy of its own for these three.
        private void EndErr(string phoneId, EndSessionRequest r, string code, string? why)
        {
            _seams.Log($"err {RelayLink.Safe(r.Ref)} {code}");
            var sentence = code switch
            {
                EndFrames.NotEndable => why ?? EndFrames.NotAProcessWhy,
                EndFrames.HostingDaemon => why ?? EndFrames.NotAProcessWhy,
                EndFrames.EndFailed => why ?? EndFrames.EndFailedSentence,
                _ => null,
            };
            _send.Reply(phoneId, r.SessionId, RelayReplies.Err(r.Ref, code, r.SessionId,
                sentence is null ? null : RunFrames.Clean(sentence, EndFrames.MaxReason)));
        }
    }
}
