namespace Orbweaver
{
    // CB-552 (frames-v25): the pictures a Claude Code, Codex or Grok chat carries, offered to a phone under frames-v21's
    // `img` and served by `chat_image` from the same store Muse's pictures are (MusePictureOffer). No new frame and no
    // new key cross the relay.
    //
    // A picture turn (a path the agent wrote, a Read result's bytes) becomes a wire line only when its picture is
    // offered, and then carries the hash of the served rendition. One the desk cannot offer is dropped before the
    // lines are numbered, so a phone is never sent an empty line with nothing to draw (frames-v25 desk.offered).
    //
    // A path is judged as a phone's file_request for it would be (frames-v24 step 5): PeerFileRules.Decide over the
    // phone's browse roots plus the session's working folder, run through the peer path's own PeerChatPictures.Servable
    // so the three surfaces cannot disagree. A desk with nothing to share (no browse seam) offers no path picture,
    // which is how it answers a file_request too. Inline bytes are transcript content and need no gate.
    //
    // The watcher re-parses the whole transcript on every change, so the hash is remembered per source: a path by
    // (canonical path, mtime, size), inline bytes by their content id. Without that a session with more pictures than
    // ChatPictureSource's 48 would be re-encoded on every poll. Whether a line is sent therefore never depends on where
    // it sits in the transcript, which is what keeps line numbering stable as the transcript grows.
    //
    // Pinning: a watch pins the pictures of the rows a phone was sent (the last 200, as the backfill), so a chat is
    // never answered unknown_image for its own recent lines, and unpins them when the watch ends. An older page's
    // picture is held but not pinned; if it has been let go when the phone asks, a path picture is made again from its
    // path (Rematerialize), and an inline one answers unknown_image, which the phone shows as frames-v21 words it.
    internal sealed class RelayCliPictures
    {
        internal const int MemoCapacity = 4096;

        internal sealed record Seams(
            MusePictureOffer Store,
            Func<string, MusePictureOffer.Offered?> RenditionOfPath,
            Func<byte[], MusePictureOffer.Offered?> RenditionOfBytes);

        internal static RelayCliPictures Shared { get; } = new(new Seams(
            MusePictureOffer.Shared,
            path => ChatPictureSource.Shared.Resolve(path),
            bytes => ChatPictureSource.FromBytes(bytes)));

        private readonly Seams _seams;
        private readonly int _memoCapacity;
        private readonly object _gate = new();
        // Source -> the served hash, or null for a source that does not decode. Bounded, oldest first.
        private readonly Dictionary<string, string?> _memo = new(StringComparer.Ordinal);
        private readonly Queue<string> _memoOrder = new();
        // A path picture's hash -> its canonical path, so an evicted picture can be made again on request.
        private readonly Dictionary<string, string> _pathOf = new(StringComparer.Ordinal);
        private readonly Queue<string> _pathOrder = new();

        internal RelayCliPictures(Seams seams, int memoCapacity = MemoCapacity) { _seams = seams; _memoCapacity = memoCapacity; }

        // Encodings actually run: what the memo tests count.
        internal int Encodes { get; private set; }

        // What chat_image answers from: the store, else a path picture made again from its path.
        internal MusePictureOffer.Offered? ByHash(string hash) => _seams.Store.ByHash(hash) ?? Rematerialize(hash);

        private MusePictureOffer.Offered? Rematerialize(string hash)
        {
            string? path;
            lock (_gate) _pathOf.TryGetValue(hash, out path);
            if (path is null || _seams.RenditionOfPath(path) is not { } offered || offered.Hash != hash) return null;
            _seams.Store.Hold(offered);
            return offered;
        }

        // One watch's view: begun per parse, released when the watch ends.
        internal Lease Watch(Func<PeerFileEnv?> env, Func<string?> sessionCwd) => new(this, env, sessionCwd);

        internal sealed class Lease
        {
            private readonly RelayCliPictures _owner;
            private readonly Func<PeerFileEnv?> _env;
            private readonly Func<string?> _cwd;
            private readonly object _gate = new();
            private HashSet<string> _pinned = new(StringComparer.Ordinal);
            private bool _released;

            internal Lease(RelayCliPictures owner, Func<PeerFileEnv?> env, Func<string?> cwd)
            {
                _owner = owner;
                _env = env;
                _cwd = cwd;
            }

            internal IReadOnlyCollection<string> Pinned { get { lock (_gate) return _pinned.ToList(); } }

            // The parser's turns as wire lines: a picture turn the desk offers carries its hash, one it does not is
            // left out. The pictures of the last `pinRows` turns are held and pinned for as long as this watch is.
            internal IReadOnlyList<TranscriptWatch.WireLine> Lines(IReadOnlyList<ChatTurn> turns, int pinRows = TranscriptWatch.BackfillLines)
            {
                // Read once per parse, as a file_request reads it once per request.
                var env = _env();
                var cwd = _cwd();
                var lines = new List<TranscriptWatch.WireLine>(turns.Count);
                var pins = new HashSet<string>(StringComparer.Ordinal);
                var tailFrom = turns.Count - pinRows;
                for (var i = 0; i < turns.Count; i++)
                {
                    var turn = turns[i];
                    if (!ChatTailWindow.IsPictureTurn(turn))
                    {
                        lines.Add(TranscriptWatch.From(turn));
                        continue;
                    }
                    if (_owner.HashFor(turn, env, cwd, ensureHeld: i >= tailFrom) is not { } hash) continue;
                    lines.Add(TranscriptWatch.From(turn) with { Img = hash });
                    if (i >= tailFrom) pins.Add(hash);
                }
                Repin(pins);
                return lines;
            }

            internal void Release() => Repin(new HashSet<string>(StringComparer.Ordinal), release: true);

            private void Repin(HashSet<string> next, bool release = false)
            {
                lock (_gate)
                {
                    if (_released) return;
                    foreach (var h in next) if (!_pinned.Contains(h)) _owner._seams.Store.Pin(h);
                    foreach (var h in _pinned) if (!next.Contains(h)) _owner._seams.Store.Unpin(h);
                    _pinned = next;
                    _released = release;
                }
            }
        }

        // The served hash for a picture turn, or null when it is not offered. `ensureHeld` puts the bytes back in the
        // store when it has let them go, for a row the phone is being sent now.
        internal string? HashFor(ChatTurn turn, PeerFileEnv? env, string? cwd, bool ensureHeld)
        {
            if (turn.PicturePath is { Length: > 0 } path)
            {
                if (env is null || PeerChatPictures.Servable(path, cwd, env) is not { } canonical) return null;
                var stat = env.Files.Stat(canonical);
                if (stat.Kind != PeerFileKind.Regular || stat.Size <= 0 || stat.Size > MusePictureOffer.MaxSourceBytes) return null;
                var key = "p:" + stat.MtimeMs + ":" + stat.Size + ":" + canonical;
                return Remembered(key, ensureHeld, () => _seams.RenditionOfPath(canonical), canonical);
            }
            // A picture turn carrying neither (no parser makes one) has nothing to offer, so it goes whole, caption and all.
            if (turn.ImageBytes is not { Length: > 0 } bytes) return null;
            return Remembered("b:" + MirrorProtocol.AvatarIdOf(bytes), ensureHeld, () => _seams.RenditionOfBytes(bytes), null);
        }

        private string? Remembered(string key, bool ensureHeld, Func<MusePictureOffer.Offered?> encode, string? canonical)
        {
            bool known;
            string? hash;
            lock (_gate) known = _memo.TryGetValue(key, out hash);
            if (known && (hash is null || !ensureHeld || _seams.Store.ByHash(hash) is not null)) return hash;

            var offered = encode();
            lock (_gate)
            {
                Encodes++;
                if (!_memo.ContainsKey(key))
                {
                    _memoOrder.Enqueue(key);
                    while (_memoOrder.Count > _memoCapacity) _memo.Remove(_memoOrder.Dequeue());
                }
                _memo[key] = offered?.Hash;
                if (offered is not null && canonical is not null)
                {
                    if (!_pathOf.ContainsKey(offered.Hash)) _pathOrder.Enqueue(offered.Hash);
                    _pathOf[offered.Hash] = canonical;
                    while (_pathOrder.Count > _memoCapacity) _pathOf.Remove(_pathOrder.Dequeue());
                }
            }
            if (offered is null) return null;
            _seams.Store.Hold(offered);
            return offered.Hash;
        }
    }
}
