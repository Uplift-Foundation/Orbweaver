namespace Orbweaver
{
    // CB-552: the pictures a Claude Code, Codex or Grok chat carries, offered to a peer under the id MEDIA
    // already serves. Muse turns have done this since CB-521 (MirrorTurn's `i`, PeerMuseMedia.Pictures); a CLI
    // turn now does it too, so no new frame and no new key cross the link.
    //
    // Two kinds of picture, judged differently:
    //
    // - A path an agent wrote in a reply. Text alone must not pull a file off this machine that a click on
    //   the same link would be refused, so it is offered only when PeerFileRules.Decide would serve that path
    //   for this session: inside the browse roots or the session's working folder, never a system folder, never
    //   home or above it unless the user switched home on. That is the FILE request's own rule, run on the same
    //   env, so the two cannot disagree. A server that does not serve files (no Files seam) offers no path
    //   picture at all, which is the conservative reading of "would a click be served": no.
    // - Inline bytes, a Read result's picture. Those are transcript content this machine already sends in
    //   effect, so no scope gate applies.
    //
    // Either way what crosses is the display rendition (JPEG, longest side 1280, at most 600,000 bytes), never
    // the original, so a 50 MB file cannot wedge the link the way CB-322's 11 MB picture once did. The near side
    // never sees a path as anything but link text: it gets an id and fetches bytes by it.
    internal sealed class PeerChatPictures
    {
        private readonly PeerMuseMedia _store;
        private readonly Func<PeerFileEnv>? _files;
        private readonly Func<string, byte[]?> _renditionOfPath;
        private readonly Func<byte[], byte[]?> _renditionOfBytes;

        // Inline bytes are re-parsed on every read of the window that holds them, and the tail sizing reads the
        // same rows several times while it searches. Keyed by the source's own id, so the same Read result is
        // encoded once. Bounded like the store it feeds.
        private readonly object _gate = new();
        private readonly Dictionary<string, byte[]?> _inline = new(StringComparer.Ordinal);
        private readonly Queue<string> _inlineOrder = new();

        internal PeerChatPictures(
            PeerMuseMedia store,
            Func<PeerFileEnv>? files,
            Func<string, byte[]?> renditionOfPath,
            Func<byte[], byte[]?> renditionOfBytes)
        {
            _store = store;
            _files = files;
            _renditionOfPath = renditionOfPath;
            _renditionOfBytes = renditionOfBytes;
        }

        // One read of one session's transcript. IdFor is handed to MirrorProtocol.TurnsFrom and may be called
        // for windows that are then thrown away (the tail search grows and shrinks), so it only finds bytes;
        // OfferUsed puts into the store just the pictures of the window actually sent, so a discarded attempt
        // never pushes a picture out of it.
        internal Batch Begin(string? sessionCwd) => new(this, sessionCwd);

        internal sealed class Batch
        {
            private readonly PeerChatPictures _owner;
            private readonly string? _cwd;
            private readonly Dictionary<string, byte[]> _found = new(StringComparer.Ordinal);
            private PeerFileEnv? _env;
            private bool _envRead;

            internal Batch(PeerChatPictures owner, string? cwd)
            {
                _owner = owner;
                _cwd = cwd;
            }

            internal string? IdFor(ChatTurn turn)
            {
                var bytes = turn.PicturePath is { Length: > 0 } path ? FromPath(path)
                    : turn.ImageBytes is { Length: > 0 } inline ? _owner.FromInline(inline)
                    : null;
                if (bytes is null) return null;

                var id = MirrorProtocol.AvatarIdOf(bytes);
                _found[id] = bytes;
                return id;
            }

            // Held ones first, then new ones. The store forgets the least recently offered, and a session with
            // more pictures than it holds re-offers a whole window on every open: offered in order, each new one
            // would evict a held one this same window is about to offer, and the window would cascade itself out.
            // Touching every held id first makes the whole window the newest, so a new one evicts something
            // outside it. Measured on the mini (qa-mini N-5) as a reopen missing more than the one picture that
            // genuinely did not fit.
            internal void OfferUsed(IEnumerable<MirrorProtocol.MirrorTurn> sent)
            {
                var used = sent.Select(t => t.Picture)
                    .Where(id => id is not null && _found.ContainsKey(id))
                    .Select(id => id!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                // Both lists are taken before anything is offered, so neither pass can re-decide part way through.
                var held = used.Where(id => _owner._store.ById(id) is not null).ToList();
                var fresh = used.Where(id => _owner._store.ById(id) is null).ToList();
                foreach (var id in held) _owner._store.Offer(_found[id]);
                foreach (var id in fresh) _owner._store.Offer(_found[id]);
            }

            // The window as it may go out: never naming more pictures than the store holds, or the ones offered
            // first would be pushed out by the ones offered last before the near side had asked for them, and every
            // reopen would do it again. The newest pictures are kept, since the newest end is what a panel shows
            // first. An older picture turn is dropped whole (its path is still a link in the reply that named it);
            // an ordinary turn that also carried a picture keeps its text and loses only the id.
            internal List<MirrorProtocol.SentTurn> Fit(List<MirrorProtocol.SentTurn> turns)
            {
                var room = _owner._store.Holds;
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var keep = new bool[turns.Count];

                for (var i = turns.Count - 1; i >= 0; i--)
                {
                    if (turns[i].Turn.Picture is not { } id) { keep[i] = true; continue; }
                    keep[i] = ids.Contains(id) || ids.Count < room;
                    if (keep[i]) ids.Add(id);
                }

                if (keep.All(k => k)) return turns;

                var fitted = new List<MirrorProtocol.SentTurn>(turns.Count);
                for (var i = 0; i < turns.Count; i++)
                {
                    if (keep[i]) fitted.Add(turns[i]);
                    else if (!turns[i].IsPicture) fitted.Add(turns[i] with { Turn = turns[i].Turn with { Picture = null } });
                }
                return fitted;
            }

            private byte[]? FromPath(string path)
            {
                if (!_envRead)
                {
                    // Read once per batch, as a FILE request reads it once per request: a settings change counts
                    // from the next read.
                    _envRead = true;
                    _env = _owner._files?.Invoke();
                }

                if (_env is null) return null;
                if (Servable(path, _cwd, _env) is not { } canonical) return null;
                return _owner._renditionOfPath(canonical);
            }
        }

        // The canonical path a click on this path would be served from, or null when it would be refused.
        // `~/` is expanded against this machine's home first, because an agent writes it and Decide takes only
        // absolute paths; the expanded path then goes through exactly the same rule as any other.
        internal static string? Servable(string path, string? sessionCwd, PeerFileEnv env)
        {
            // Joined in the served filesystem's own spelling rather than with Path.Combine, which would use the
            // spelling of whatever machine runs the code: the rule reads env.Fs, so the path is built for it too.
            var tilde = path.StartsWith("~/", StringComparison.Ordinal)
                        || (env.Fs.IsWindows && path.StartsWith("~\\", StringComparison.Ordinal));
            var absolute = tilde
                ? env.Fs.Home.TrimEnd('/', '\\') + (env.Fs.IsWindows ? "\\" : "/") + path[2..]
                : path;

            if (!PeerFileRules.ShapeOk(absolute)) return null;
            var decision = PeerFileRules.Decide(absolute, have: null, sessionCwd, env);
            return decision.Err is null ? decision.Canonical : null;
        }

        private byte[]? FromInline(byte[] source)
        {
            var key = MirrorProtocol.AvatarIdOf(source);
            lock (_gate)
                if (_inline.TryGetValue(key, out var held)) return held;

            var rendition = _renditionOfBytes(source);

            lock (_gate)
            {
                if (_inline.TryAdd(key, rendition))
                {
                    _inlineOrder.Enqueue(key);
                    while (_inlineOrder.Count > PeerMuseMedia.PictureCapacity) _inline.Remove(_inlineOrder.Dequeue());
                }
            }

            return rendition;
        }
    }
}
