namespace Orbweaver
{
    // CB-363 (frames-v24): a phone's file_request, steps 1 to 4 and the windows. Steps 5 to 10 are RelayFileServe's.
    internal sealed partial class RelayRemote
    {
        // The phone's own file bucket, a separate BrowseRateLimiter from list_dir's so opening a file does not eat the
        // folder picker's budget (burst 8, one per 250 ms); a refused request costs nothing. And one batch in flight
        // per phone, the peer link's gate keyed by phone id.
        private readonly BrowseRateLimiter _fileRate = new();
        private readonly PeerFileGate _fileGate = new();

        // The log names the ref, the code or the byte range, never a path or a file name: the path is somebody's file
        // name, and the contract's blindness check holds it out of everything the relay reads.
        private async Task FileAsync(string phoneId, FileRequest r)
        {
            // 1 to 3: rate, shape, a local CLI session of this desk (Paperclip and Muse rows have no files).
            if (!_fileRate.TryAccept(phoneId, _seams.Now().ToUnixTimeMilliseconds()))
            {
                Err(phoneId, r.Ref, RelayReplies.RateLimited, r.SessionId);
                return;
            }
            if (!r.ShapeOk)
            {
                Err(phoneId, r.Ref, RelayReplies.BadFrame, r.SessionId);
                return;
            }
            if (Local(r.SessionId!) is not { } status)
            {
                Err(phoneId, r.Ref, RelayReplies.UnknownSession, r.SessionId);
                return;
            }

            // 4: one batch per phone.
            if (_fileGate.TryBegin(phoneId) is not { } lease)
            {
                Err(phoneId, r.Ref, FileFrames.Busy, r.SessionId);
                return;
            }

            try
            {
                await ServeFileAsync(phoneId, r, status, lease).ConfigureAwait(false);
            }
            finally
            {
                // A backstop: every path below lets go before its last frame. A lease releases once and only its own
                // hold, so this cannot free a newer request's slot.
                lease.Release();
            }
        }

        private async Task ServeFileAsync(string phoneId, FileRequest r, SessionStatus status, PeerFileGate.PeerFileLease lease)
        {
            // A desk with nothing to share shares no file either, as list_dir answers it.
            if (_seams.Browse is not { } browse)
            {
                lease.Release();
                Err(phoneId, r.Ref, RelayReplies.ForbiddenPath, r.SessionId);
                return;
            }

            int generation;
            lock (_gate) generation = _imageGeneration.GetValueOrDefault(phoneId);

            RelayFileOutcome outcome;
            try
            {
                var env = new PeerFileEnv(browse.Settings(), browse.Fs, browse.Files);
                outcome = await Task.Run(() => RelayFileServe.Serve(r.Ref, r.Path!, r.FromByte, r.Stamp, status.Cwd, env))
                    .WaitAsync(browse.ReadTimeout).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // A read that did not finish in time (a privacy grant never given, an iCloud placeholder), or one the
                // seam did not name. The thread it is blocked on cannot be taken back; the rate limit bounds how many.
                _seams.Log($"file {RelayLink.Safe(r.Ref)} {e.GetType().Name}");
                lease.Release();
                Err(phoneId, r.Ref, RelayReplies.Unreadable, r.SessionId);
                return;
            }

            if (outcome.Err is { } code)
            {
                lease.Release();
                Err(phoneId, r.Ref, code, r.SessionId, outcome.Why);
                return;
            }
            if (outcome.Same)
            {
                lease.Release();
                Ok(phoneId, r.Ref, FileFrames.Same, r.SessionId!);
                return;
            }

            // Back to back: the desk's outbox paces every frame it sends, and eight is the bound on how long a batch
            // can hold anything else up. The slot is let go before the last window goes, so a phone that asks for the
            // next batch the instant it lands does not meet `busy`.
            var plan = FileFrames.Plan(r.Ref, outcome.Stamp, outcome.Total, outcome.From);
            var offset = 0;
            for (var i = 0; i < plan.Count; i++)
            {
                var (from, count) = plan[i];
                lock (_gate)
                    if (_imageGeneration.GetValueOrDefault(phoneId) != generation)
                    {
                        _seams.Log($"file {RelayLink.Safe(r.Ref)} abandoned at byte {from}: phone offline");
                        return;
                    }
                var json = FileFrames.Window(r.Ref, outcome.Stamp, outcome.Total, from, outcome.Bytes.AsSpan(offset, count));
                offset += count;
                if (i == plan.Count - 1) lease.Release();
                if (!_send.FileWindow(phoneId, r.Ref, json))
                {
                    _seams.Log($"file {RelayLink.Safe(r.Ref)} abandoned at byte {from}: not sent");
                    return;
                }
            }
            _seams.Log($"file {RelayLink.Safe(r.Ref)} bytes {outcome.From}..{outcome.From + offset}/{outcome.Total} in {plan.Count}");
        }
    }
}
