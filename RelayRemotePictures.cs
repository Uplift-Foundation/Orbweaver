namespace Orbweaver
{
    // CB-584 (frames-v31): the desk's side of a phone sending pictures to a local CLI session. The header is
    // answered at once with the pictures it will take (PicFrames.Screen), the parts are put back together by
    // PhonePictures, and a message that is whole, or has waited 30 s for the rest, goes to CB-583's receiving
    // side (PictureSendHandler) with the routes RelayInput already has. The caption always goes, whatever
    // happens to the pictures (CLAUDE.md, "A message always gets through").
    //
    // Requests arrive in order on the event pump, so the header and each part are applied in the synchronous
    // prefix of their handler; only the delivery, which waits on a terminal, is off the pump.
    //
    // The log carries the ref, counts, eight-character hash prefixes and codes, never a caption or a path.
    internal sealed partial class RelayRemote
    {
        private readonly PhonePictures _pics = new();

        private bool TakesPictures(SessionStatus status) => _seams.SavePicture is not null && PictureSendHandler.TakesPictures(status);

        private Task PicSendAsync(string phoneId, PicSendRequest r)
        {
            // As `input`: a session that is not a local CLI row of this desk is not found, and nothing was sent.
            if (Local(r.SessionId) is not { } status)
            {
                Err(phoneId, r.Ref, RelayReplies.UnknownSession, r.SessionId);
                return Task.CompletedTask;
            }

            var now = _seams.Now();
            var screened = PicFrames.Screen(r.Pics, TakesPictures(status));
            var want = r.Pics.Where((_, i) => screened[i] is null).Select(p => p.Hash).ToList();
            var (kind, given) = _pics.Begin(phoneId, r, screened, PicFrames.ReadyReply(r.Ref, r.SessionId, want), now);

            switch (kind)
            {
                case PhonePictures.Begun.Busy:
                    _seams.Log($"pic_send {RelayLink.Safe(r.Ref)} busy");
                    _send.Reply(phoneId, r.SessionId, PicFrames.ErrReply(r.Ref, PicFrames.Busy, r.SessionId, PicFrames.BusyWhy, []));
                    return Task.CompletedTask;
                case PhonePictures.Begun.Repeat:
                    _seams.Log($"pic_send {RelayLink.Safe(r.Ref)} repeat");
                    _send.Reply(phoneId, r.SessionId, given!);
                    return Task.CompletedTask;
            }

            _seams.Log($"pic_send {RelayLink.Safe(r.Ref)} pics={r.Pics.Count} want={want.Count}");
            _send.Reply(phoneId, r.SessionId, PicFrames.ReadyReply(r.Ref, r.SessionId, want));

            // Nothing wanted: the caption goes now.
            return FinishDueAsync(now);
        }

        private Task PicPart(string phoneId, PicPartRequest p)
        {
            var now = _seams.Now();
            _pics.Part(phoneId, p, now);
            return FinishDueAsync(now);
        }

        // Every message that is whole or has waited out its 30 s, delivered once. Tick calls this too.
        internal Task FinishDueAsync(DateTimeOffset now)
        {
            var done = _pics.TakeFinished(now);
            return done.Count == 0 ? Task.CompletedTask : Task.WhenAll(done.Select(f => Task.Run(() => FinishAsync(f))));
        }

        private async Task FinishAsync(FinishedPictures f)
        {
            string reply;
            try { reply = await DeliverPicturesAsync(f).ConfigureAwait(false); }
            catch (Exception e)
            {
                _seams.Log($"pic_done {RelayLink.Safe(f.Ref)} threw {e.GetType().Name}");
                reply = PicFrames.ErrReply(f.Ref, RelayReplies.TypingFailed, f.SessionId, null, []);
            }

            _pics.Remember(f.Phone, f.Ref, reply, _seams.Now());
            _send.Reply(f.Phone, Local(f.SessionId) is not null ? f.SessionId : null, reply);
        }

        private async Task<string> DeliverPicturesAsync(FinishedPictures f)
        {
            // The session may have ended while the pictures were coming: ground truth is now, not the header.
            if (Local(f.SessionId) is not { } status)
            {
                _seams.Log($"pic_done {RelayLink.Safe(f.Ref)} unknown_session");
                return PicFrames.ErrReply(f.Ref, RelayReplies.UnknownSession, f.SessionId, null, []);
            }

            var whole = Enumerable.Range(0, f.Header.Count).Where(i => f.Bytes[i] is not null).ToList();
            var result = await PictureSendHandler.HandleAsync(
                f.Text, whole.Select(i => f.Bytes[i]!).ToList(), TakesPictures(status),
                _seams.SavePicture ?? ((_, _) => null), _seams.Input.PictureRoutes(status, f.SessionId)).ConfigureAwait(false);

            // The handler counts its rejections among the whole pictures; the reply counts them in header order.
            var rejected = result.Rejected.ToDictionary(r => whole[r.Index], r => r.Code);
            var states = f.Header.Select((h, i) => (h.Hash, State: f.Screened[i] ?? f.Reassembly[i] ?? (rejected.TryGetValue(i, out var code) ? code : "saved"))).ToList();
            var routeErr = result.Delivered ? ((string, string?)?)null : (PicFrames.CodeOf(result.Error!), result.Why);

            var reply = PicFrames.Final(f.Ref, f.SessionId, f.Text, states, f.Strays, routeErr);
            var failed = states.Where(s => s.State != "saved").Select(s => $"{s.Hash[..8]}:{s.State}");
            _seams.Log($"pic_done {RelayLink.Safe(f.Ref)} {(result.Delivered ? "ok via=" + result.Via : "err code=" + routeErr!.Value.Item1)} saved={result.Paths.Count} failed=[{string.Join(",", failed)}]");
            return reply;
        }
    }
}
