namespace Orbweaver
{
    // The persona pictures this desktop can offer a phone right now, by the
    // path the persona names and by the hash the wire names (CB-321).
    //
    // Offer never reads or decodes anything: it stats the file (the scan already
    // stats every persona's picture each tick, see Persona.Watched) and either
    // answers with the hash of a finished bundle or starts one building on a
    // worker and answers null. So the roster offers an image_hash only once the
    // bundle behind it exists, and the phone's request is answered from that
    // bundle — a request never waits on a decode, and an image never reaches the
    // wire as anything but bounded windows (CB-322).
    //
    // Bounded: 32 bundles or 32 MB, oldest out. frames-v5 desktop_rules.offer
    // recommends eight, but that is a recommendation, not a limit the phone
    // checks, and eight was the CB-553 bug: a roster with more than eight
    // pictures offered them round-robin, each Offer found its bundle evicted by
    // the one before, and the log showed 1,592 rebuilds in seven minutes while
    // the phone saw image_hash come and go and drew a disc.
    //
    // CB-553 addendum: forgetting a bundle never forgets the answer. A path
    // whose file is unchanged always offers its hash, held or not, and a fetch
    // of a hash whose bundle was let go rebuilds it from the file (ById), so a
    // picture that is readable is never absent from a roster. unknown_image is
    // for a hash whose file is gone or has changed since.
    //
    // A picture whose file changed keeps answering its previous hash until the
    // new bundle is ready (CB-553), provided that bundle is still held, so the
    // roster swaps one picture for the next instead of passing through none.
    internal sealed class PersonaImageStore
    {
        internal const int Capacity = 32;
        internal const long MaxBytes = 32L * 1024 * 1024;

        // CB-340: the account icons' bound. Their inputs are normalised 256 px
        // PNGs, so sixty-four of them sit well inside MaxBytes, and a person
        // with more accounts than that is not who this is sized for.
        internal const int AccountCapacity = 64;

        private enum State { Building, Ready, Failed }

        // Prev: while a changed file rebuilds, the hash it answered before (CB-553).
        private sealed record Entry(long Length, DateTime Written, State State, string? Hash, string? Prev = null, bool Retried = false, string? Known = null);

        private readonly Func<string, (long Length, DateTime Written)?> _stat;
        private readonly Func<string, byte[]?> _read;
        private readonly Func<byte[], PersonaImageBundle?> _build;
        private readonly Action<Action> _startWorker;
        private readonly Action<string> _log;
        private readonly string _name;
        private readonly int _capacity;
        private readonly object _gate = new();
        // CB-553: the builder of each computed clip, so an offered hash stays fetchable while its bundle is evicted, and
        // one rebuild per hash at a time however many fetches (or windows of one fetch) ask for it.
        private readonly Dictionary<string, Func<PersonaImageBundle?>> _builders = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Lazy<PersonaImageBundle?>> _inflight = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Entry> _byPath = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PersonaImageBundle> _byHash = new(StringComparer.Ordinal);
        private readonly LinkedList<string> _age = new();

        internal PersonaImageStore(
            Func<string, (long Length, DateTime Written)?> stat, Func<string, byte[]?> read,
            Func<byte[], PersonaImageBundle?> build, Action<Action> startWorker, Action<string> log,
            int capacity = Capacity, string name = "persona")
        {
            _name = name;
            _capacity = capacity;
            _stat = stat;
            _read = read;
            _build = build;
            _startWorker = startWorker;
            _log = log;
        }

        // The app's: the real file system, Skia and a thread of its own.
        internal static PersonaImageStore Shared { get; } = new(
            PeerAvatarStore.StatFile, PersonaFiles.ReadAvatarFile, b => PersonaImageBundle.Build(b),
            OffThread.OnOwnThread, line => MirrorLog.Say("relay", line));

        // CB-340: the account icons, kept apart from the persona pictures. Both
        // are bounded at eight bundles, so one store would let a few account
        // icons push persona pictures out of the roster's offers (and the other
        // way round); two stores cost one rebuild at most, never an eviction
        // across kinds. A phone fetches either kind through the same frames-v5
        // exchange, so Find looks in both.
        //
        // Built for this one job, and it must terminate by construction: every
        // Built re-offers every account's icon (AccountOrbs.OnIconBundleBuilt),
        // so a store that rebuilt an evicted bundle on Offer would, past its
        // capacity, evict one icon to rebuild another for ever, flipping an
        // icon_hash — and so sending a usage frame to every phone — each turn.
        // Hence: a bundle that was built and then evicted is not rebuilt until
        // its file's length or mtime changes (it is simply not offered), and the
        // capacity is wide enough that this is a limit nobody reaches.
        internal static PersonaImageStore ForAccounts(
            Func<string, (long Length, DateTime Written)?> stat, Func<string, byte[]?> read,
            Func<byte[], PersonaImageBundle?> build, Action<Action> startWorker, Action<string> log) =>
            new(stat, read, build, startWorker, log, AccountCapacity, name: "accounts");

        internal static PersonaImageStore Accounts { get; } = ForAccounts(
            PeerAvatarStore.StatFile, PersonaFiles.ReadAvatarFile, b => PersonaImageBundle.Build(b),
            OffThread.OnOwnThread, line => MirrorLog.Say("relay", line));

        // The bundle under a hash in whichever store offered it.
        internal static PersonaImageBundle? Find(string hash, PersonaImageStore first, PersonaImageStore second) =>
            first.ById(hash) ?? second.ById(hash);

        // CB-521 round 2: the Muse agent's clips, in a store of their own so a few of them cannot push persona
        // pictures out of the roster's offers, and the other way round.
        internal static PersonaImageStore Muse { get; } = new(
            PeerAvatarStore.StatFile, PersonaFiles.ReadAvatarFile, b => PersonaImageBundle.Build(b),
            OffThread.OnOwnThread, line => MirrorLog.Say("relay", line), name: "muse");

        internal static PersonaImageBundle? Find(string hash, PersonaImageStore first, PersonaImageStore second, PersonaImageStore third) =>
            Find(hash, first, second) ?? third.ById(hash);

        // Raised (on the worker that built it) when a bundle becomes offerable,
        // so a caller that was told "not yet" can offer again. An account icon
        // is set a moment before its hash exists, and nothing else would tell
        // the phone it is ready.
        internal event Action? Built;

        internal int Count { get { lock (_gate) return _byHash.Count; } }

        internal long TotalBytes { get { lock (_gate) return _byHash.Values.Sum(b => b.Bytes); } }

        // The hash a roster may offer for the picture at path, or null while it
        // is building, when it cannot be offered at all, or when there is no
        // picture. A changed file (length or mtime) is rebuilt.
        internal string? Offer(string? path)
        {
            if (string.IsNullOrEmpty(path) || _stat(path) is not { } stat) return null;
            string? started;
            lock (_gate)
            {
                if (_byPath.TryGetValue(path, out var e) && e.Length == stat.Length && e.Written == stat.Written)
                {
                    switch (e.State)
                    {
                        case State.Building:
                            return HeldPrev(e);
                        // D10: a failure with a hash already answered (a write lock, a file mid-rewrite) is tried once
                        // more, answering that hash meanwhile; only a second failure, or a file that is gone, is null.
                        case State.Failed when e.Prev is null:
                            return null;
                        case State.Failed:
                            break;
                        // CB-553: a path whose file is unchanged always answers its hash, held or evicted.
                        // An evicted bundle is rebuilt when somebody fetches it (ById), not on every offer,
                        // so a roster of more pictures than the store holds neither blinks nor rebuilds.
                        case State.Ready:
                            return e.Hash;
                    }
                }
                var prev = HeldPrev(e);
                _byPath[path] = new Entry(stat.Length, stat.Written, State.Building, null, prev, Retried: e?.State == State.Failed && e.Prev is not null);
                started = prev;
            }
            _startWorker(() => BuildFor(path, stat));
            return started;
        }

        // Under _gate: the hash this path last answered, held or not (a fetch rebuilds an evicted bundle).
        private static string? HeldPrev(Entry? e) =>
            e?.State switch { State.Ready => e.Hash, State.Building => e.Known ?? e.Prev, State.Failed => e.Prev, _ => null };

        // Under _gate: the bundle becomes offerable, and the oldest go past the capacity or the byte budget.
        private void Insert(PersonaImageBundle bundle)
        {
            if (_byHash.ContainsKey(bundle.Hash)) _age.Remove(bundle.Hash);
            _byHash[bundle.Hash] = bundle;
            _age.AddLast(bundle.Hash);
            while (_byHash.Count > 1 && (_byHash.Count > _capacity || _byHash.Values.Sum(b => b.Bytes) > MaxBytes))
            {
                _byHash.Remove(_age.First!.Value);
                _age.RemoveFirst();
            }
        }

        // CB-521 round 2: the hash for a bundle that is computed rather than read from a file (a Muse clip's decoded
        // frames), under a key that changes whenever the clip does. Null while it is building, when it could not be
        // built, or when it has been let go (it is then built again). Built off the caller's thread, as Offer is.
        internal string? OfferComputed(string key, Func<PersonaImageBundle?> build)
        {
            string? started;
            lock (_gate)
            {
                _builders[key] = build;
                if (_byPath.TryGetValue(key, out var e))
                {
                    if (e.State == State.Building) return e.Prev;
                    if (e.State == State.Failed) return null;
                    if (e.State == State.Ready && _byHash.ContainsKey(e.Hash!)) return e.Hash;
                }
                // CB-553: an evicted clip keeps answering its last hash while it is built again.
                var last = _byPath.TryGetValue(key, out var old) && old.State == State.Ready ? old.Hash : null;
                _byPath[key] = new Entry(0, default, State.Building, null, last);
                started = last;
            }
            _startWorker(() =>
            {
                PersonaImageBundle? bundle = null;
                try { bundle = build(); }
                catch (Exception ex) { _log($"persona_image build threw {ex.GetType().Name}"); }
                lock (_gate)
                {
                    if (bundle is null)
                    {
                        _byPath[key] = _byPath[key] with { State = State.Failed, Prev = null };
                        _log("persona_image not offered: no frames fit");
                        return;
                    }
                    _byPath[key] = _byPath[key] with { State = State.Ready, Hash = bundle.Hash, Prev = null };
                    Insert(bundle);
                }
                _log(ReadyLine(bundle, key));
                Built?.Invoke();
            });
            return started;
        }

        // CB-553: which store built it and for which key (a short digest, never the path itself), and how full the
        // store is, so a rebuild that repeats can be traced to the one key driving it.
        private string ReadyLine(PersonaImageBundle bundle, string key)
        {
            int count; long bytes;
            lock (_gate) { count = _byHash.Count; bytes = _byHash.Values.Sum(b => b.Bytes); }
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..8].ToLowerInvariant();
            return $"persona_image {PersonaFrames.Short(bundle.Hash)} ready frames {bundle.Frames.Count} {bundle.W}x{bundle.H} {bundle.Bytes}B store {_name} key {digest} held {count}/{bytes}B";
        }

        // The bundle offered under a hash, or null for one this desktop never
        // offered or has since forgotten.
        //
        // CB-553: a hash this store offered for a picture file stays fetchable after its bundle was evicted. The
        // bundle is rebuilt from the file on the spot, and only served if it still hashes to what was offered, so a
        // file that has since changed answers unknown rather than somebody else's picture. The hash is of the
        // source bytes, so it is the same after an app restart.
        //
        // Thread: the caller's. The relay's image request (RelayRemote.ImageAsync) is the caller and it is not the UI
        // thread; the rebuild is a decode, so it is done once per hash however many callers ask at the same time.
        // A computed clip (Muse) is rebuilt from its own builder, also while its new bundle is still building, so a
        // hash the roster offered is never answered unknown while it rebuilds.
        internal PersonaImageBundle? ById(string hash)
        {
            Lazy<PersonaImageBundle?> job;
            lock (_gate)
            {
                if (_byHash.TryGetValue(hash, out var held)) return held;
                var key = _byPath.FirstOrDefault(kv =>
                    (kv.Value.State == State.Ready && kv.Value.Hash == hash) ||
                    (kv.Value.State != State.Ready && (kv.Value.Prev == hash || kv.Value.Known == hash))).Key;
                if (key is null) return null;
                if (!_inflight.TryGetValue(hash, out job!))
                {
                    var computed = _builders.GetValueOrDefault(key);
                    job = _inflight[hash] = new Lazy<PersonaImageBundle?>(() => Rebuild(key, hash, computed));
                }
            }
            try { return job.Value; }
            finally { lock (_gate) _inflight.Remove(hash); }
        }

        private PersonaImageBundle? Rebuild(string key, string hash, Func<PersonaImageBundle?>? computed)
        {
            PersonaImageBundle? bundle = null;
            try
            {
                if (computed is not null) bundle = computed();
                else if (_stat(key) is not null && _read(key) is { } bytes) bundle = _build(bytes);
            }
            catch (Exception ex) { _log($"persona_image build threw {ex.GetType().Name}"); }
            if (bundle is null || bundle.Hash != hash) return null;
            lock (_gate) Insert(bundle);
            return bundle;
        }

        private void BuildFor(string path, (long Length, DateTime Written) stat)
        {
            PersonaImageBundle? bundle = null;
            try
            {
                if (_read(path) is { } bytes)
                {
                    // CB-553 cold start: the hash is of the source bytes, so it is known the moment the file is
                    // read, seconds before the decode finishes. Offering it now means a phone that already holds
                    // this picture never sees the roster without it while a first build is in flight. Done here on
                    // the worker, so an Offer on the roster's thread never reads or hashes a file.
                    var known = PersonaImageBundle.HashOf(bytes);
                    lock (_gate)
                    {
                        if (_byPath.TryGetValue(path, out var cur) && cur.Length == stat.Length && cur.Written == stat.Written
                            && cur.State == State.Building)
                            _byPath[path] = cur with { Known = known };
                    }
                    bundle = _build(bytes);
                }
            }
            // A Skia failure on a picture it accepted the header of: the same
            // answer as an unreadable one — the disc — rather than a dead worker
            // and a path stuck building for ever.
            catch (Exception ex)
            {
                _log($"persona_image build threw {ex.GetType().Name}");
            }

            lock (_gate)
            {
                // A newer stat has superseded this build; its own build answers.
                // Entries are never removed, only replaced, so the path is here.
                var e = _byPath[path];
                if (e.Length != stat.Length || e.Written != stat.Written) return;
                if (bundle is null)
                {
                    _byPath[path] = e with { State = State.Failed, Prev = e.Retried ? null : e.Prev, Known = null };
                    _log("persona_image not offered: unreadable, over the cap, or no frames fit");
                    return;
                }
                _byPath[path] = e with { State = State.Ready, Hash = bundle.Hash, Prev = null, Retried = false, Known = null };
                Insert(bundle);
            }
            _log(ReadyLine(bundle, path));
            Built?.Invoke();
        }
    }
}
