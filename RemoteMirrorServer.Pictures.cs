using System.Text;

namespace Orbweaver
{
    // CB-583: serving a message with pictures pasted into it (PICS).
    //
    // This file only speaks the peer link's half: it gathers the pieces of one message, checks
    // their shape, finds the session and builds the two routes the far side already has for text.
    // Everything that decides anything about the pictures themselves, and about getting the line
    // to the session, is PictureSendHandler, which knows nothing of frames or windows.
    internal sealed partial class RemoteMirrorServer
    {
        // One message being gathered. A peer sends one at a time from each of its panels, and two
        // panels on one near machine can be sending at once, so up to PicsInboundPerPeer are held
        // per peer; one more evicts the oldest (its sender has long since timed out or failed), and
        // one past PicsArrivalLimit is dropped whenever its peer sends again. There is no "busy":
        // a message is never refused for another one's sake.
        private sealed class PicsInbound
        {
            public required string Peer;
            public required string Id;
            public required MirrorProtocol.MirrorAssembly Assembly;
            public DateTime Started;
            public DateTime LastPiece;
        }

        internal const int PicsInboundPerPeer = 2;

        private readonly List<PicsInbound> _picsInbound = new();

        // For tests: how many messages are being gathered now.
        internal int PicsInboundCount { get { lock (_gate) return _picsInbound.Count; } }

        // How long a message may take to arrive before its pieces are dropped.
        internal static readonly TimeSpan PicsArrivalLimit = TimeSpan.FromSeconds(MirrorProtocol.PicsTimeoutSeconds);

        // The most one message may buffer before it is refused: the limits' own 50 MB, the caption's
        // allowance and the container's bytes. A property so a test can lower it, instead of sending
        // two hundred pieces to reach it.
        internal long PicsBufferCap { get; set; } = PeerPictures.MaxBufferedBytes;

        // The last detached delivery, so a test can wait on it instead of sleeping. Nothing in
        // production reads it.
        internal Task PicsInFlight { get; private set; } = Task.CompletedTask;

        // The refusals answered on the frame loop. Pieces are only buffered here (a
        // memory-bounded copy per peer); the disk and the delivery run detached, because a
        // 50 MB message and a terminal that takes seconds to type must not hold up an INPUT or a
        // HELLO behind them on PeerLink's in-order loop.
        private async Task PicsAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            if (_seams.SavePicture is null)
            {
                await PicsErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrUnsupported, null, null).ConfigureAwait(false);
                return;
            }

            var seq = frame.Num("seq", -1);
            var of = frame.Num("of", -1);
            var name = frame.Text("n");

            if (name is null || seq < 0 || of <= 0 || seq >= of || of > PeerPictures.MaxPieces
                || (frame.PayloadVerified && frame.Payload is { Length: > MirrorProtocol.PictureChunkBytes }))
            {
                DropInbound(fromPeer, frame.Id);
                await PicsErrAsync(fromPeer, frame.Id,
                    name is null ? MirrorProtocol.ErrNoSession : MirrorProtocol.ErrBadFrame, null, null).ConfigureAwait(false);
                return;
            }

            // Every message dropped here is answered, so its sender types the text alone and keeps
            // its pictures instead of waiting out a timeout on a message nobody is gathering.
            var dropped = new List<string>();
            var lateOrphan = false;
            PicsInbound? inbound = null;
            lock (_gate)
            {
                var now = Now();
                foreach (var h in _picsInbound.Where(h => h.Peer == fromPeer && h.Id != frame.Id && now - h.LastPiece > PicsArrivalLimit).ToList())
                {
                    _picsInbound.Remove(h);
                    dropped.Add(h.Id);
                }

                var held = _picsInbound.FirstOrDefault(h => h.Peer == fromPeer && h.Id == frame.Id);
                if (held is not null && now - held.LastPiece > PicsArrivalLimit)
                {
                    _picsInbound.Remove(held);
                    held = null;
                }

                if (held is null && seq > 0)
                {
                    // The start of this message is gone (evicted or swept): it neither takes a
                    // slot nor evicts a live message.
                    lateOrphan = true;
                }
                else if (held is null)
                {
                    var mine = _picsInbound.Where(h => h.Peer == fromPeer).OrderBy(h => h.Started).ToList();
                    while (mine.Count >= PicsInboundPerPeer)
                    {
                        _picsInbound.Remove(mine[0]);
                        dropped.Add(mine[0].Id);
                        mine.RemoveAt(0);
                    }

                    held = new PicsInbound
                    {
                        Peer = fromPeer, Id = frame.Id, Started = now, LastPiece = now,
                        Assembly = new MirrorProtocol.MirrorAssembly()
                    };
                    _picsInbound.Add(held);
                }
                else
                {
                    held.LastPiece = now;
                }

                inbound = held;
            }

            foreach (var id in dropped)
                await PicsErrAsync(fromPeer, id, MirrorProtocol.ErrBadFrame, null, null).ConfigureAwait(false);

            if (lateOrphan || inbound is null)
            {
                await PicsErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrBadFrame, null, null).ConfigureAwait(false);
                return;
            }

            var result = inbound.Assembly.Offer(frame);

            // A piece over the message's own ceiling, whatever it claimed up front.
            if (inbound.Assembly.Received > PicsBufferCap)
            {
                DropInbound(fromPeer, frame.Id);
                await PicsErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrTooLarge, null, null).ConfigureAwait(false);
                return;
            }

            switch (result.State)
            {
                case MirrorProtocol.AssemblyState.Incomplete:
                    return;

                case MirrorProtocol.AssemblyState.BadChunk:
                    // Not re-requested: TLS carries this, so a piece that fails its hash is a
                    // peer at fault and the person is told to send again.
                    DropInbound(fromPeer, frame.Id);
                    await PicsErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrBadHash, null, null).ConfigureAwait(false);
                    return;

                case MirrorProtocol.AssemblyState.Failed:
                    DropInbound(fromPeer, frame.Id);
                    await PicsErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrBadFrame, null, null).ConfigureAwait(false);
                    return;
            }

            DropInbound(fromPeer, frame.Id);
            var payload = result.Payload!;
            PicsInFlight = Task.Run(() => ServePicsAsync(fromPeer, frame.Id, name, payload));
        }

        private void DropInbound(string fromPeer, string id)
        {
            lock (_gate) _picsInbound.RemoveAll(h => h.Peer == fromPeer && h.Id == id);
        }

        private async Task ServePicsAsync(string fromPeer, string id, string name, byte[] payload)
        {
            try
            {
                if (PeerPictures.Decode(payload) is not var (caption, pictures))
                {
                    await PicsErrAsync(fromPeer, id, MirrorProtocol.ErrBadFrame, null, null).ConfigureAwait(false);
                    return;
                }

                var resolved = Resolve(name, _seams.Agents(), _seams.LocalSessions());
                if (resolved is null)
                {
                    InputLog("pics", $"n={name} -> err code={MirrorProtocol.ErrNoSession}");
                    await PicsErrAsync(fromPeer, id, MirrorProtocol.ErrNoSession, name, null).ConfigureAwait(false);
                    return;
                }

                var status = resolved.Value.Status;

                // This machine's own setting, not the asker's, exactly as an INPUT is held to.
                if (!_seams.ReplyEnabled(status.Source))
                {
                    InputLog("pics", $"n={name} -> err code={MirrorProtocol.ErrReplyOff}");
                    await PicsErrAsync(fromPeer, id, MirrorProtocol.ErrReplyOff, name, null).ConfigureAwait(false);
                    return;
                }

                var outcome = await PictureSendHandler.HandleAsync(
                    caption, pictures, takesPictures: PictureSendHandler.TakesPictures(status),
                    _seams.SavePicture!, PicsRoutes(status, name)).ConfigureAwait(false);

                // Counts and a route, never a caption or a path: those are somebody's content.
                InputLog("pics", outcome.Delivered
                    ? $"n={name} -> ok via={outcome.Via} kept={outcome.Paths.Count} rejected={outcome.Rejected.Count}"
                    : $"n={name} -> err code={outcome.Error} kept={outcome.Paths.Count} rejected={outcome.Rejected.Count}");

                if (!outcome.Delivered)
                {
                    await PicsErrAsync(fromPeer, id, outcome.Error!, outcome.Why ?? name, outcome.Rejected).ConfigureAwait(false);
                    return;
                }

                var fields = new Dictionary<string, string> { ["via"] = outcome.Via ?? MirrorProtocol.ViaTyped };
                if (!string.IsNullOrEmpty(outcome.AgentStatus)) fields["agent"] = outcome.AgentStatus;
                if (outcome.Rejected.Count > 0) fields[MirrorProtocol.RejectedField] = PeerPictures.EncodeRejected(outcome.Rejected);
                if (outcome.Paths.Count > 0) fields[MirrorProtocol.PathsField] = PeerPictures.EncodePaths(outcome.Paths);

                await SendAsync(fromPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Ok, id, fields)).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Anything this did not foresee still answers, so the near side is never left to
                // time out on a request the far side already gave up on.
                InputLog("pics", $"n={name} -> err code={MirrorProtocol.ErrTypeFailed} ({e.GetType().Name})");
                await PicsErrAsync(fromPeer, id, MirrorProtocol.ErrTypeFailed, name, null).ConfigureAwait(false);
            }
        }

        // The two routes an INPUT already has, each reporting a code of its own and neither
        // deciding anything about the line: typed into the terminal behind the typing gate, then
        // handed to the session's messaging socket. A route this session does not have is null.
        private PictureSendHandler.Routes PicsRoutes(SessionStatus status, string name)
        {
            Func<string, Task<PictureSendHandler.RouteResult>>? type = null;
            if (_seams.CanType(status))
            {
                type = async line =>
                {
                    (bool Typed, string? Refusal, string? Diagnostic) attempt;
                    try { attempt = await GuardedTypeAsync(status, line, name).ConfigureAwait(false); }
                    catch { attempt = (false, null, null); }

                    if (attempt.Refusal is { } why)
                        return new PictureSendHandler.RouteResult(false, MirrorProtocol.ErrNotAtPrompt, why);

                    return attempt.Typed
                        ? new PictureSendHandler.RouteResult(true, Via: MirrorProtocol.ViaTyped)
                        : new PictureSendHandler.RouteResult(false, MirrorProtocol.ErrTypeFailed);
                };
            }

            Func<string, Task<PictureSendHandler.RouteResult>>? message = null;
            if (_seams.CanDeliver?.Invoke(status) == true && _seams.Deliver is { } deliver)
            {
                message = async line =>
                {
                    DeliveryReceipt receipt;
                    try { receipt = await deliver(status, line).ConfigureAwait(false); }
                    catch { receipt = new DeliveryReceipt(DeliveryResult.SocketRefused, null); }

                    if (receipt.Result == DeliveryResult.Accepted)
                        return new PictureSendHandler.RouteResult(true, AgentStatus: receipt.AgentStatus, Via: MirrorProtocol.ViaMessage);

                    return new PictureSendHandler.RouteResult(false, receipt.Result == DeliveryResult.NoRegistryEntry
                        ? MirrorProtocol.ErrNotRegistered
                        : MirrorProtocol.ErrDeliverFailed);
                };
            }

            return new PictureSendHandler.Routes(type, message);
        }

        private Task PicsErrAsync(
            string toPeer, string id, string code, string? detail,
            IReadOnlyList<(int Index, string Code)>? rejected)
        {
            var fields = new Dictionary<string, string>
            {
                ["code"] = code,
                ["msg"] = MirrorProtocol.Encode(detail ?? code)
            };
            if (rejected is { Count: > 0 }) fields[MirrorProtocol.RejectedField] = PeerPictures.EncodeRejected(rejected);

            return SendAsync(toPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Err, id, fields));
        }
    }
}
