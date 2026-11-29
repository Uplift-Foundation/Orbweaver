using System.Text;

namespace Orbweaver
{
    // CB-521 round 2: serving a Muse chat to a paired peer. The far desktop is the one signed in to
    // Muse, so it reads the chat (through MuseRemoteThread, the same headless thread the relay serves
    // a phone from) and hands the peer what its own panel would show. The cookie never leaves this
    // machine; a peer sees rows, never a credential.
    //
    // The verbs are the transcript ones, branched on a `muse:` route. Muse pages newest-first and only
    // says has_more, so a row's index is not a byte offset: wfrom/wto/flen are row indexes numbered by
    // the thread (base 100000 while there is more to load), and `gen` is the thread's epoch, which
    // moves when the rows are renumbered or an already-sent row changes. The near side already treats
    // a changed gen as "throw away and refetch the tail", so that one mechanism covers both.
    internal sealed partial class RemoteMirrorServer
    {
        // How long a repeat INPUT frame id is answered from memory instead of being sent again.
        internal static readonly TimeSpan MuseInputMemory = TimeSpan.FromMinutes(10);

        // How long a FETCH alone keeps the chat held, so the WATCH that follows it does not re-read.
        private static readonly TimeSpan MuseFetchHold = TimeSpan.FromSeconds(MirrorProtocol.WatchTtlSeconds);

        private sealed class MuseHold
        {
            public required string Peer;
            public required string Route;
            public required MuseRemoteThread Thread;
            public DateTime Expires;
            public string? SubId;

            // What this peer has been sent: how many rows from the thread's base, and which.
            public List<TranscriptWatch.WireLine> Sent = new();
            public int SentBase;
            public long Gen;
            public int Epoch;
            public long Version;
        }

        private readonly Dictionary<string, MuseHold> _museHolds = new(StringComparer.Ordinal);

        private sealed record MuseInputReply(DateTime At, Task<(string? Code, string? Detail)> Result);
        private readonly Dictionary<string, MuseInputReply> _museInputs = new(StringComparer.Ordinal);

        internal static bool IsMuseRoute(string? name) =>
            name is not null && name.StartsWith("muse:", StringComparison.Ordinal);

        private static string HoldKey(string peer, string route) => peer + "\0" + route;

        // The held thread for this peer and chat, taken once and renewed after.
        private MuseHold? HoldFor(string peer, string route, TimeSpan ttl)
        {
            lock (_gate)
            {
                if (_museHolds.TryGetValue(HoldKey(peer, route), out var held))
                {
                    held.Expires = Now() + ttl;
                    return held;
                }
            }

            if (_seams.MuseHost is not { Available: true } host || host.Acquire(route) is not { } thread) return null;

            var hold = new MuseHold { Peer = peer, Route = route, Thread = thread, Expires = Now() + ttl };
            lock (_gate)
            {
                if (_museHolds.TryGetValue(HoldKey(peer, route), out var raced))
                {
                    thread.Release();
                    raced.Expires = hold.Expires;
                    return raced;
                }

                _museHolds[HoldKey(peer, route)] = hold;
            }

            return hold;
        }

        private void DropHold(MuseHold hold)
        {
            lock (_gate)
            {
                if (!_museHolds.TryGetValue(HoldKey(hold.Peer, hold.Route), out var held) || held != hold) return;
                _museHolds.Remove(HoldKey(hold.Peer, hold.Route));
            }

            hold.Thread.Release();
        }

        private void MuseUnwatch(string subId)
        {
            MuseHold? gone;
            lock (_gate) gone = _museHolds.Values.FirstOrDefault(h => h.SubId == subId);
            if (gone is not null) DropHold(gone);
        }

        // A first read is in flight when a thread is first held; wait for it rather than answering an
        // empty chat. Bounded, because a gateway that never answers must not hold a frame forever.
        internal static TimeSpan MuseFirstReadWait { get; set; } = TimeSpan.FromSeconds(10);

        private async Task WaitForFirstReadAsync(MuseRemoteThread thread)
        {
            var until = Now() + MuseFirstReadWait;
            while (thread.Current().Version == 0 && Now() < until)
                await Task.Delay(20).ConfigureAwait(false);
        }

        // Two rows are the same row when a reader would see the same thing. Not the time: a row Muse gave
        // no time for is stamped when it is read, so comparing it would see every read as a change.
        internal static bool SameRow(TranscriptWatch.WireLine a, TranscriptWatch.WireLine b) =>
            SameWords(a, b) && a.Img == b.Img;

        // The same row but for its picture: what a row that only gained (or lost) its picture looks like.
        internal static bool SameWords(TranscriptWatch.WireLine a, TranscriptWatch.WireLine b) =>
            a.Role == b.Role && a.Text == b.Text && a.Error == b.Error && a.Cut == b.Cut;

        // A turn with a picture carries its id (hash:length). The bytes are the host's one served form of the
        // picture, offered here so MEDIA answers for the id and for nothing else; a picture the host no
        // longer holds goes without, and its text still shows.
        private List<MirrorProtocol.MirrorTurn> TurnsOf(IEnumerable<TranscriptWatch.WireLine> lines) =>
            lines.Select(l => new MirrorProtocol.MirrorTurn(l.Role, l.Text, null, l.At, null, null, PictureIdOf(l))).ToList();

        private string? PictureIdOf(TranscriptWatch.WireLine line) =>
            line.Img is { Length: > 0 } hash && _seams.MuseHost?.Picture(hash) is { Length: > 0 } bytes
                ? PeerMuseMedia.Pictures.Offer(bytes)
                : null;

        private async Task MuseFetchAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var route = frame.Text("n")!;
            var hold = HoldFor(fromPeer, route, MuseFetchHold);
            if (hold is null)
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoSession, route).ConfigureAwait(false);
                return;
            }

            await WaitForFirstReadAsync(hold.Thread).ConfigureAwait(false);
            var tail = string.Equals(frame.Get("w"), "tail", StringComparison.Ordinal);
            var snap = hold.Thread.Current();

            var renumbered = false;
            var asked = frame.Num("from", 0);
            var askedTo = frame.Num("to", 0);
            // The thread holds rows below what the asker has when its base is under the asker's `to`: those are served as they
            // are, and Muse is asked for another page only when there is none, as the relay does. Loading on every ask
            // would also make another holder's earlier load cost this peer a read for nothing.
            if (!tail && (askedTo <= 0 || askedTo <= snap.Base))
            {
                // Below the held range: load one more page of older rows, then answer what is in range. The
                // thread itself looks past pages of history that hold no message, so an empty answer here means
                // the chat has no more.
                await hold.Thread.LoadOlderAsync(CancellationToken.None).ConfigureAwait(false);
                snap = hold.Thread.Current();
                renumbered = snap.Epoch != hold.Epoch;
            }

            long from = snap.Base, to = snap.Base + snap.Lines.Count;
            IEnumerable<TranscriptWatch.WireLine> lines = snap.Lines;
            if (tail || renumbered)
            {
                // A tail restates everything this peer holds from here. So does a load that reached the
                // start: the numbering changed under the asker's range, so it gets the whole chat in the
                // new numbering with a new generation, and the next tick has nothing to restate.
                lock (_gate)
                {
                    if (renumbered) hold.Gen++;
                    hold.Sent = snap.Lines.ToList();
                    hold.SentBase = snap.Base;
                    hold.Epoch = snap.Epoch;
                    hold.Version = snap.Version;
                }
            }
            else
            {
                var upTo = askedTo;
                to = Math.Min(snap.Base + snap.Lines.Count, upTo <= 0 ? to : upTo);
                // One page ending at `to`, not everything the thread holds below it.
                from = Math.Max(Math.Max(snap.Base, asked), to - MuseRemoteThread.PageSize);
                if (to < from) to = from;
                var held = to > from ? snap.Lines.Skip((int)(from - snap.Base)).Take((int)(to - from)).ToList() : new List<TranscriptWatch.WireLine>();

                // A page directly below what this peer holds joins it, so a later tick does not mistake
                // the page for a change.
                lock (_gate)
                {
                    if (held.Count > 0 && to == hold.SentBase)
                    {
                        hold.Sent = held.Concat(hold.Sent).ToList();
                        hold.SentBase = (int)from;
                    }
                }

                lines = to > from ? snap.Lines.Skip((int)(from - snap.Base)).Take((int)(to - from)) : Array.Empty<TranscriptWatch.WireLine>();
            }

            var fields = new Dictionary<string, string>
            {
                ["wfrom"] = from.ToString(),
                ["wto"] = to.ToString(),
                ["flen"] = (snap.Base + snap.Lines.Count).ToString(),
                ["gen"] = hold.Gen.ToString()
            };
            // A page that came back with no rows is not the start of the chat: the load may have failed, or read only events that
            // are not messages. The far thread knows whether there is more below; the near side must not conclude "start" from an
            // empty answer, which is all its own arithmetic can see.
            if (!tail && to <= from && snap.HasMore) fields["more"] = "1";

            await SendTransferAsync(fromPeer, frame.Id, MirrorProtocol.EncodeTurns(TurnsOf(lines)), fields, sub: null)
                .ConfigureAwait(false);
        }

        private async Task MuseWatchAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var route = frame.Text("n")!;
            var ttl = frame.Num("ttl", MirrorProtocol.WatchTtlSeconds);
            if (ttl <= 0 || ttl > MirrorProtocol.WatchTtlSeconds) ttl = MirrorProtocol.WatchTtlSeconds;

            var hold = HoldFor(fromPeer, route, TimeSpan.FromSeconds(ttl));
            if (hold is null)
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoSession, route).ConfigureAwait(false);
                return;
            }

            lock (_gate) hold.SubId = frame.Id;
            await SendAsync(fromPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id)).ConfigureAwait(false);
        }

        // Expires lapsed holds, then pushes what moved on each live watch. A row that changed after it
        // was sent, or a renumbering, bumps gen and sends the newest row so the near side refetches; new
        // rows at the end go as an ordinary delta.
        private async Task MuseTickAsync()
        {
            List<MuseHold> all;
            lock (_gate) all = _museHolds.Values.ToList();
            if (all.Count == 0) return;

            var now = Now();
            foreach (var hold in all)
            {
                if (hold.Expires <= now) { DropHold(hold); continue; }
                if (hold.SubId is null) continue;

                var snap = hold.Thread.Current();
                if (snap.Version == hold.Version) continue;

                bool restate;
                List<TranscriptWatch.WireLine> fresh;
                List<TranscriptWatch.WireLine>? replaced = null;
                long from, to, gen, replacedFrom = 0;
                lock (_gate)
                {
                    // What this peer holds is compared with what the thread holds at the same rows.
                    // Rows another holder loaded below do not matter (the offset skips them), and the
                    // clock does not either (SameRow ignores the time a row says it was made).
                    var offset = (int)(hold.SentBase - snap.Base);
                    var lost = snap.Epoch != hold.Epoch || offset < 0 || snap.Lines.Count < offset + hold.Sent.Count;
                    var changed = lost ? new List<int>()
                        : Enumerable.Range(0, hold.Sent.Count).Where(i => !SameRow(hold.Sent[i], snap.Lines[offset + i])).ToList();

                    // A row whose only change is its picture (it resolved after the row was sent) is a
                    // replacement in place under the same generation: the near side keeps everything it
                    // holds, including an older page it just loaded. Any other change restates.
                    restate = lost || changed.Any(i => !SameWords(hold.Sent[i], snap.Lines[offset + i]));

                    if (restate)
                    {
                        hold.Gen++;
                        fresh = snap.Lines.Count == 0 ? new() : new() { snap.Lines[^1] };
                        from = snap.Base + snap.Lines.Count - fresh.Count;
                        hold.Sent = snap.Lines.ToList();
                        hold.SentBase = snap.Base;
                    }
                    else
                    {
                        if (changed.Count > 0)
                        {
                            var first = changed[0];
                            var last = changed[^1];
                            replacedFrom = hold.SentBase + first;
                            replaced = snap.Lines.Skip(offset + first).Take(last - first + 1).ToList();
                            foreach (var i in changed) hold.Sent[i] = snap.Lines[offset + i];
                        }

                        fresh = snap.Lines.Skip(offset + hold.Sent.Count).ToList();
                        from = hold.SentBase + hold.Sent.Count;
                        hold.Sent = hold.Sent.Concat(fresh).ToList();
                    }

                    to = from + fresh.Count;
                    gen = hold.Gen;
                    hold.Epoch = snap.Epoch;
                    hold.Version = snap.Version;
                }

                if (replaced is not null)
                {
                    var repFields = new Dictionary<string, string>
                    {
                        ["wfrom"] = replacedFrom.ToString(),
                        ["wto"] = (replacedFrom + replaced.Count).ToString(),
                        ["flen"] = (snap.Base + snap.Lines.Count).ToString(),
                        ["gen"] = gen.ToString(),
                        ["rep"] = "1"
                    };

                    await SendTransferAsync(hold.Peer, MirrorProtocol.NewId(), MirrorProtocol.EncodeTurns(TurnsOf(replaced)), repFields, sub: hold.SubId)
                        .ConfigureAwait(false);
                }

                if (fresh.Count == 0) continue;

                var fields = new Dictionary<string, string>
                {
                    ["wfrom"] = from.ToString(),
                    ["wto"] = to.ToString(),
                    ["flen"] = (snap.Base + snap.Lines.Count).ToString(),
                    ["gen"] = gen.ToString()
                };

                await SendTransferAsync(hold.Peer, MirrorProtocol.NewId(), MirrorProtocol.EncodeTurns(TurnsOf(fresh)), fields, sub: hold.SubId)
                    .ConfigureAwait(false);
            }
        }

        // A send to a Muse chat, under this machine's one send gate. Never twice: a repeat of the same
        // frame id inside ten minutes gets the first answer again without a second send, and one send
        // runs at a time per chat (the thread refuses an overlap itself).
        private async Task MuseInputAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var route = frame.Text("n")!;
            if (!frame.PayloadVerified || frame.Payload is null)
            {
                await InputErrAsync(fromPeer, frame, route, MirrorProtocol.ErrBadHash, "input failed its hash").ConfigureAwait(false);
                return;
            }

            MuseInputReply reply;
            lock (_gate)
            {
                var now = Now();
                foreach (var old in _museInputs.Where(i => now - i.Value.At > MuseInputMemory).Select(i => i.Key).ToList())
                    _museInputs.Remove(old);

                var key = fromPeer + "\0" + frame.Id;
                if (!_museInputs.TryGetValue(key, out reply!))
                {
                    var text = Encoding.UTF8.GetString(frame.Payload);
                    _museInputs[key] = reply = new MuseInputReply(now, SendMuseAsync(route, text));
                }
            }

            var (code, detail) = await reply.Result.ConfigureAwait(false);
            if (code is null)
            {
                await SendAsync(fromPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id)).ConfigureAwait(false);
                return;
            }

            await InputErrAsync(fromPeer, frame, route, code, detail ?? route).ConfigureAwait(false);
        }

        internal const string MuseTaskNote = "A scheduled task takes no messages.";

        private async Task<(string? Code, string? Detail)> SendMuseAsync(string route, string text)
        {
            if (route.StartsWith(MuseScan.TaskKeyPrefix, StringComparison.Ordinal)) return (MirrorProtocol.ErrMuseRefused, MuseTaskNote);
            if (_seams.MuseHost is not { Available: true } host) return (MirrorProtocol.ErrNoSession, route);
            if (!host.SendEnabled) return (MirrorProtocol.ErrMuseSendOff, MuseSend.OffNote);

            var thread = host.Acquire(route);
            if (thread is null) return (MirrorProtocol.ErrNoSession, route);

            try
            {
                var result = await thread.SendAsync(text).ConfigureAwait(false);
                return result.Outcome switch
                {
                    MuseSend.Kind.Sent => (null, null),
                    MuseSend.Kind.Unconfirmed => (MirrorProtocol.ErrMuseUnconfirmed, MuseSend.UnconfirmedNote),
                    _ => (MirrorProtocol.ErrMuseRefused, result.Note ?? MuseSend.RefusedNote),
                };
            }
            finally { thread.Release(); }
        }
    }
}
