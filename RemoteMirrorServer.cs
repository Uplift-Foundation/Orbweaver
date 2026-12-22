using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Orbweaver
{
    // This machine answering another machine's Buddy about the sessions running
    // here: what they are, what their transcripts actually say, and — when asked
    // — typing a line into one of them.
    //
    // The half that makes a mirror possible at all. A relay model can only ever
    // tell you what it *thinks* a session said, because that is all it has; this
    // opens the file and reads the bytes. Everything it sends is hashed on the
    // way out (MirrorProtocol), so the courier in the middle can lose or mangle
    // a frame but cannot quietly change one.
    //
    // Every seam that touches the operating system is a delegate rather than a
    // direct call — sending, listing sessions, reading the agent registry,
    // checking the reply setting, and typing. Not for elegance: it is what lets
    // the whole request/response contract be driven in a test with no tmux, no
    // relay, no second machine and no model, which is the only way any of this
    // could be covered at all. The defaults wire up the real ones.
    //
    // Two powers are gated here rather than trusted to the far side, because the
    // far side is exactly what cannot be trusted to gate them:
    //
    //  * **Typing** honours this machine's own "allow replying to sessions"
    //    setting, the same one a local panel obeys. A person who has turned
    //    replying off has said something about this machine, and a request
    //    arriving over a wire does not change it.
    //  * **Requests are only served to a peer the link allows** — see
    //    Seams.PeerAllowed below. Over the relay this was a name-prefix match, a
    //    weak check since the account is shared; the relay is gone (937de9ec)
    //    and the link's answer is a certificate somebody pinned with a pairing
    //    code — checked at TLS for a connection we dialled, and at its hello
    //    for one that dialled us, which sends nothing here before then (CB-344).
    internal sealed partial class RemoteMirrorServer
    {
        // Everything this needs from the world outside itself.
        internal sealed record Seams(
            Func<string, string, Task<bool>> SendFrame,
            Func<IReadOnlyList<(string SessionId, SessionStatus Status)>> LocalSessions,
            Func<IReadOnlyList<AgentRoster.Entry>> Agents,
            Func<SessionSource, bool> ReplyEnabled,
            Func<SessionStatus, bool> CanType,
            Func<SessionStatus, string, Task<bool>> TypeInto,

            // CB-105's second delivery path: whether this session's far end
            // can be handed text over its own messaging socket, for a
            // background or agent-mode job that has no pane at all. Null
            // (the default) means this server does not know how to ask, and
            // that has to behave exactly like "no": an older harness, or a
            // test built before this feature existed, gets the pre-CB-105
            // behaviour of ErrNoPane unchanged — see InputAsync's own note
            // and the regression test that pins it,
            // MirrorRoundTripTests.TypingIsRefusedWhenThereIsNoPaneToTypeInto.
            Func<SessionStatus, bool>? CanDeliver = null,

            // Actually attempts that delivery, once CanDeliver has said yes.
            // Kept as a separate delegate rather than folded into one call,
            // the same split CanType/TypeInto already make: the roster asks
            // the first question many times a minute and must never touch a
            // socket to answer it, while this one is the real send and runs
            // once, against a real INPUT.
            Func<SessionStatus, string, Task<DeliveryReceipt>>? Deliver = null,

            // Whether this peer is allowed to ask anything at all.
            //
            // **A seam because the answer depends on the transport, and the
            // hard-coded version was a second copy of a string.** Over the relay
            // it meant "the name starts with the relay prefix" (MachineNames)
            // — a guard rather than a boundary, since the account is
            // shared and anything on it could wear that name. Over a direct link
            // it means something much stronger: this peer presented a
            // certificate we pinned when a person typed a pairing code. That is
            // judged at TLS when we dialled, and at the hello when they did; an
            // inbound connection is never asked about before its hello is
            // accepted (CB-344).
            //
            // Null means nobody may ask; see MayAsk below.
            Func<string, bool>? PeerAllowed = null,

            // CB-252: the user-level config dirs (the ones holding a persona's
            // CLAUDE.md) a roster is resolved against. Null means what the app
            // has always done, ask the machine via LocalPersona.UserConfigDirs.
            // A seam because that call reads CLAUDE_CONFIG_DIR and the real
            // home, so a test that did not pass one resolved against whatever
            // persona the developer running it had, and went red on exactly
            // the machines that have one. SessionManager's userConfigDirs seam
            // (CB-143) is the precedent. Read once per roster build, never per
            // entry.
            Func<IReadOnlyList<string>>? UserConfigDirs = null,

            // CB-300: the roster together with the Claude Code config dirs it
            // was read from, in one call, so a hello's gap analysis is against
            // exactly the dirs that hello's roster used even when another
            // peer's hello re-reads in between. Null means no gap analysis
            // (every seam built before this existed), and Agents is used.
            Func<(IReadOnlyList<AgentRoster.Entry> Agents, IReadOnlyList<string> Dirs)>? RosterSnapshot = null,

            // CB-306: the slash commands this session offers and how each would
            // run on THIS machine, and the act of running one. Both answer from
            // the session's own channel routing (the LocalCliChatSession
            // bridge/peer-socket runner), which is the only code that knows
            // whether the session has a pane, a bridge or neither.
            //
            // Null on both is what a build that predates the runner looks like,
            // and it has to stay honest rather than optimistic: the catalogue
            // is then offered as Typed where the session has a pane and
            // Unavailable where it does not, and a slash INPUT is typed or
            // refused on the same test. The seam is where the runner plugs in
            // without this file changing.
            Func<SessionStatus, IReadOnlyList<SlashCommand>>? SlashCommandsFor = null,
            Func<SessionStatus, string, Task<SlashOutcome>>? RunSlash = null,

            // CB-306's second reopen: the persona each entry carries, given the
            // config dirs this roster resolves against and whether the asker
            // fetches pictures by id. Null resolves on the calling thread, as
            // every server built before this did; LiveSeams wires
            // PeerPersonaCache.Shared, because the calling thread is the peer
            // pump and the persona files live under the session's cwd and its
            // parents — the same walk the slash catalogue froze the link on.
            Func<SessionStatus, IReadOnlyList<string>, bool, MirrorProtocol.PeerPersona?>? PersonaFor = null,

            // CB-307: where a session's last turn is read from, for the parked
            // flag. Null means a cache of this server's own over the real
            // disk, which is what the app uses; a test passes one with
            // injected arms to count reads or to fail them.
            LastTurnCache? LastTurns = null,

            // CB-307 addendum: what TypingGate reads before anything is typed —
            // Claude Code's own session record, the pane's screen, and whether
            // that screen can be read at all on this session's route. Null on
            // both reads means ungated (TypingGate.GuardedTypeAsync), so every
            // harness built before this types exactly as it did; LiveSeams
            // wires all three.
            Func<SessionStatus, string?>? RecordStatus = null,
            Func<SessionStatus, Task<string?>>? CapturePane = null,
            Func<SessionStatus, bool>? CanReadPane = null,

            // CB-307 addendum item 3: press one key in the session's pane — a
            // dialog option's digit, never anything a person typed. Null means
            // this server cannot answer a dialog, and ANSWER is refused as
            // unsupported; LiveSeams wires TerminalFocuser.SendPaneKey.
            Func<SessionStatus, string, Task<bool>>? PressKey = null,

            // CB-307 item 3: type text into the pane literally, with no Enter —
            // the free-text row of a form, after the server has put the cursor
            // on it and seen it there. Null refuses free text as unsupported;
            // LiveSeams wires TerminalFocuser.SendPaneText.
            Func<SessionStatus, string, Task<bool>>? TypeLiteral = null,

            // CB-307: the typing gate's shadow mode on this machine — verdicts
            // logged, typing let through (TypingGate.GuardedTypeAsync). Null is
            // off; LiveSeams reads the same marker file and environment
            // variable as the local panel's gate.
            Func<bool>? Shadow = null,

            // CB-403: the clock the gate waits on while a screen settles into
            // a prompt. Null is real time.
            Func<TimeSpan, Task>? GateDelay = null,

            // CB-554: the pane's size and zoom, so a prompt box too short to draw is
            // named (and read zoomed when nobody is attached). Null: as before.
            PaneProbe? Probe = null,

            // CB-363: what a FILE request is answered against — the browse
            // settings, the disk BrowseRules reads, and the file reader. Read
            // once per request, off the frame loop. Null means this server does
            // not serve files: HELLO does not say rf=1 and FILE is refused as
            // unsupported, which is every harness built before this.
            Func<PeerFileEnv>? Files = null,

            // CB-363: the last roster already read, without reading it again.
            // A FILE uses it only to find the session's working folder, and
            // must never wait on `claude agents` to do that: RosterMemo holds
            // its lock across one launch per config dir, measured at 1.6 to
            // 6.1 s on the mini, inside the near side's 20 s of silence.
            // Null on a harness that predates it, which reads Agents as before;
            // a peek that has nothing yet answers null, and the request is then
            // judged against the browse roots alone.
            Func<IReadOnlyList<AgentRoster.Entry>?>? PeekAgents = null,

            // CB-404: the model and effort each session runs, for the roster's
            // `run` field, and the act of changing one for a `run` INPUT. Null is
            // a server that offers neither: no `run` in the roster, so a near
            // Buddy shows the controls disabled and never sends the flag.
            // RunControlsHost reads cached readings only, so asking it on the
            // peer pump costs no disk walk (the CB-306 freeze).
            IRunControls? RunControls = null,

            // CB-412: what a dialog or `/login` screen is read through, kept apart
            // from CapturePane/CanReadPane because those also feed the typing gate,
            // which stays on the tmux pane. Null falls back to that pair, so every
            // harness built before this reads exactly as it did; LiveSeams wires the
            // route-aware reader (tmux, iTerm2, kitty, WezTerm, a Windows console).
            Func<SessionStatus, Task<string?>>? DialogCapture = null,
            Func<SessionStatus, bool>? DialogCanRead = null,

            // CB-521: this desktop's Muse orbs (main chat, side chats, task crons) as MuseScan
            // draws them, which are not in LocalSessions: Muse writes no status file. Null means
            // this server offers none, as every build before this did. The cookie behind them never
            // leaves this machine; what a peer gets is what this desktop already renders.
            Func<IReadOnlyList<(string SessionId, SessionStatus Status)>>? MuseSessions = null,

            // CB-521: the one place a Muse chat is served from and its send gate is read.
            // `muse.send` on a roster entry is this host's SendEnabled and nothing else. Null
            // (no live host yet, or an older harness) reads as send off.
            IMuseRemoteHost? MuseHost = null,

            // CB-552: the pictures a Claude Code, Codex or Grok turn carries, offered under the MEDIA id a Muse
            // turn already uses. Null offers none, so every frame is byte for byte what it was; LiveSeams wires
            // the store, the FILE request's own scope rule and the display rendition.
            PeerChatPictures? ChatPictures = null,

            // CB-437: whether this desk answers a peer's `end`. Null or false
            // writes no `end` on any entry, which is every server built
            // before this and any host with no end handler wired: the roster
            // then never advertises a capability nobody would answer.
            Func<bool>? EndOffered = null,

            // CB-583: where a picture that arrived with a message is kept (bytes, the kind
            // PeerPictures.KindOf read off them), returning its path or null. Null means this
            // server does not take pictures: HELLO does not say ps=1 and PICS is refused as
            // unsupported, which is every harness built before this. LiveSeams wires
            // ChatAttachments.SaveBytes, the directory a local paste writes to.
            Func<byte[], string, string?>? SavePicture = null);

        // What running a slash line on the far machine came to: one of
        // MirrorProtocol.ViaTyped/ViaControl/ViaRefused, and for a refusal the
        // sentence that says why.
        internal readonly record struct SlashOutcome(string Via, string? Reason, string? Verdict = null);

        private readonly string _account;
        private readonly Seams _seams;

        private Func<SessionStatus, Task<string?>>? DialogCapture => _seams.DialogCapture ?? _seams.CapturePane;
        private Func<SessionStatus, bool>? DialogCanRead => _seams.DialogCanRead ?? _seams.CanReadPane;
        private readonly object _gate = new();

        // One subscription: someone is watching a session and wants what's new.
        private sealed class Subscription
        {
            public required string Watcher;
            public required string Name;
            public required string Id;
            public required string Cli;
            public long Offset;
            public long Gen;
            public DateTime Expires;
        }

        private readonly Dictionary<string, Subscription> _watches = new(StringComparer.Ordinal);

        // The pieces of recent transfers, so a frame that failed its hash on the
        // way over can be sent again without rebuilding — and, more to the
        // point, without re-reading a file that has moved on since. A resend
        // must be the *same bytes*, or the whole-payload hash the client is
        // holding could never match.
        private readonly Dictionary<string, Transfer> _transfers = new(StringComparer.Ordinal);
        private readonly Queue<string> _transferOrder = new();
        private const int KeepTransfers = 8;

        private sealed class Transfer
        {
            public required string Watcher;
            public required List<byte[]> Pieces;
            public required Dictionary<string, string> Fields;
            public required string WholeHash;
        }

        public RemoteMirrorServer(string account, Seams seams)
        {
            _account = account;
            _seams = seams;
        }

        // Injectable only so a subscription lapsing can be tested without
        // sleeping through its TTL. Never replaced in the app — same pattern,
        // and same reason, as RemoteControlSessions.Now.
        internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

        // The real wiring. Split out so the constructor above stays free of it
        // and a test never has to opt out of anything.
        public static Seams RealSeams(
            string profileDir,
            Func<string, string, Task<bool>> sendFrame,
            Func<IReadOnlyList<(string SessionId, SessionStatus Status)>> localSessions) =>
            LiveSeams(profileDir, sendFrame, localSessions);

        // The same, for a transport that is not account-scoped.
        //
        // **A socket has no account, and reading one account's roster made that
        // comment untrue where it mattered.** A relay signs into one Anthropic
        // account and can only ever see that account's sessions, so
        // RealSeams taking one profile dir is not a limitation there — it is the
        // shape of the thing. A direct link has no such excuse: the machine has
        // whatever sessions it has, under whatever config dirs the user set up,
        // and answering for only the first is answering the wrong question.
        //
        // Caught on real hardware and nowhere else. The mini's sessions live
        // under `.claude-board`; the peer server read `.claude`; the two
        // machines connected in 22 milliseconds and exchanged a roster of
        // exactly zero entries, with nothing failing anywhere.
        //
        // CB-300: the dirs are a function, read on every roster build. A profile
        // added in Settings → Claude Code while the app runs is offered by the
        // next hello, with no restart; the snapshot this used to take at
        // startup could not have seen it however the list was chosen.
        public static Seams AllAccountSeams(
            Func<IReadOnlyList<string>> profileDirs,
            Func<string, string, Task<bool>> sendFrame,
            Func<IReadOnlyList<(string SessionId, SessionStatus Status)>> localSessions,
            Func<string, AgentRoster.ReadResult>? readAgents = null,
            Func<DateTime>? now = null,
            RosterReadLog? readLog = null)
        {
            var first = profileDirs();
            var one = LiveSeams(
                first.Count > 0 ? first[0] : ".claude", sendFrame, localSessions);

            var memo = new RosterMemo(
                profileDirs, readAgents ?? AgentRosterReader, now ?? (() => DateTime.UtcNow), RosterMemoTtl,
                readLog ?? new RosterReadLog(MirrorLog.Say));

            return one with { Agents = memo.Read, RosterSnapshot = memo.Snapshot, PeekAgents = memo.Peek };
        }

        // CB-363: this machine's browse settings and disk, read per request.
        [ExcludeFromCodeCoverage]
        private static PeerFileEnv LiveFiles()
        {
            var fs = new BrowseFileSystem();
            return new PeerFileEnv(BrowseSettingsSource.Current(fs), fs, PeerFileSource.Instance);
        }

        // The one line that launches `claude agents`, held apart so RosterMemo
        // below is testable with a fake reader.
        [ExcludeFromCodeCoverage]
        private static AgentRoster.ReadResult AgentRosterReader(string dir) =>
            AgentRoster.ReadChecked(dir);

        // How long one merged roster is reused. Long enough that two peers
        // whose ten-second hellos are not phase-aligned share one read (2 s
        // would not), short enough that a new session reaches the far machine
        // within one hello interval of the memo expiring. Before CB-300 every
        // hello from every peer spawned `claude agents` once per dir before
        // the roster hash was even compared; the mini's three dirs and two
        // peers made six spawns every ten seconds, permanently.
        internal static readonly TimeSpan RosterMemoTtl = TimeSpan.FromSeconds(5);

        // A dir as the log may print it: as the user wrote it when relative
        // (".claude-loginid"), "~/..." when absolute under home, and by kind
        // otherwise — an absolute path elsewhere can carry a user name.
        internal static string DirLabel(string dir, string home)
        {
            var trimmed = dir.Trim();
            if (!IsRootedPath(trimmed)) return trimmed;

            var canon = CanonicalPath(home, trimmed);
            var homeCanon = CanonicalPath(home, "");
            return canon.StartsWith(homeCanon + "/", StringComparison.OrdinalIgnoreCase)
                ? "~/" + canon[(homeCanon.Length + 1)..]
                : "(outside home)";
        }

        // Every account's roster, as one list, memoised.
        //
        // Keyed by the dir list, so adding a profile invalidates it at once
        // instead of after the TTL. One memo is shared by every peer. The reader
        // and the clock are injected: RemoteControlSessions.LocalSessions' own
        // 2 s memo is the precedent, and it is what lets this be tested without
        // launching a process or sleeping.
        internal sealed class RosterMemo
        {
            private readonly Func<IReadOnlyList<string>> _dirs;
            private readonly Func<string, AgentRoster.ReadResult> _read;
            private readonly RosterReadLog _log;
            private readonly string _home;
            private readonly Func<DateTime> _now;
            private readonly TimeSpan _ttl;
            private readonly object _lock = new();

            private IReadOnlyList<string> _lastDirs = Array.Empty<string>();
            private IReadOnlyList<AgentRoster.Entry>? _merged;
            private DateTime _readAt;

            internal RosterMemo(
                Func<IReadOnlyList<string>> dirs,
                Func<string, AgentRoster.ReadResult> read,
                Func<DateTime> now,
                TimeSpan ttl,
                RosterReadLog? log = null,
                string? home = null)
            {
                _log = log ?? new RosterReadLog(MirrorLog.Say);
                _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                _dirs = dirs;
                _read = read;
                _now = now;
                _ttl = ttl;
            }

            internal IReadOnlyList<AgentRoster.Entry> Read() => Snapshot().Agents;

            // The last roster read, however old, or null before the first. Never
            // reads, and never takes _lock: that lock is held across the
            // `claude agents` launches, and waiting on it is the very wait this
            // exists to avoid. A reference read is atomic, and _merged is only
            // ever replaced whole.
            internal IReadOnlyList<AgentRoster.Entry>? Peek() => Volatile.Read(ref _merged);

            // The roster and the dirs it was read from, taken together under
            // one lock so they cannot come from two different reads.
            internal (IReadOnlyList<AgentRoster.Entry> Agents, IReadOnlyList<string> Dirs) Snapshot()
            {
                // Held across the read on purpose: peers that arrive together
                // wait for the one read instead of each launching their own.
                lock (_lock)
                {
                    var dirs = _dirs();
                    var now = _now();

                    if (_merged is not null
                        && now - _readAt < _ttl
                        && dirs.SequenceEqual(_lastDirs, StringComparer.Ordinal))
                        return (_merged, _lastDirs);

                    var all = new List<IReadOnlyList<AgentRoster.Entry>>();

                    foreach (var dir in dirs)
                    {
                        AgentRoster.ReadResult result;

                        try
                        {
                            result = _read(dir);
                        }
                        catch (Exception ex)
                        {
                            // One account that cannot be read must not take the
                            // others with it — a profile dir removed from disk
                            // but left in settings is the ordinary way this
                            // happens.
                            result = new AgentRoster.ReadResult(
                                Array.Empty<AgentRoster.Entry>(), "threw:" + ex.GetType().Name);
                        }

                        // Said here, on a real read, so a memo hit cannot say it
                        // again. A failed read is cached with the rest for one
                        // TTL: the next hello within it does not retry.
                        _log.Note(DirLabel(dir, _home), result.Failure);
                        all.Add(result.Entries);
                    }

                    _lastDirs = dirs;
                    _merged = MergeRosters(all);
                    _readAt = now;
                    return (_merged, _lastDirs);
                }
            }
        }

        // Several accounts' rosters, deduplicated by session id.
        //
        // By session id rather than by name, because two accounts genuinely can
        // hold sessions with the same name — the same person naming things the
        // same way twice is the normal case — while a session id is unique. The
        // first account to claim an id wins, which makes the order of
        // profileDirs the tie-break and keeps the answer stable across ticks.
        internal static IReadOnlyList<AgentRoster.Entry> MergeRosters(
            IReadOnlyList<IReadOnlyList<AgentRoster.Entry>> rosters)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var merged = new List<AgentRoster.Entry>();

            foreach (var roster in rosters)
            foreach (var entry in roster)
            {
                if (!seen.Add(entry.SessionId)) continue;

                merged.Add(entry);
            }

            return merged;
        }

        // Excluded from coverage: this is the wiring that makes the seams real,
        // and every delegate in it is one a test must not run — launching
        // `claude agents`, asking tmux whether a pane can be typed into, and
        // typing into it. The tests build their own Seams instead, which is what
        // the record exists for; everything behind these four delegates is
        // covered on its own terms.
        [ExcludeFromCodeCoverage]
        private static Seams LiveSeams(
            string profileDir,
            Func<string, string, Task<bool>> sendFrame,
            Func<IReadOnlyList<(string SessionId, SessionStatus Status)>> localSessions)
        {
            // Built once per server rather than per call — SessionMessenger
            // itself is stateless, but constructing it here rather than
            // inside CanDeliver/Deliver keeps this the same shape as every
            // other seam above: LiveSeams runs once, at startup, and what it
            // wires up is what runs on every tick after.
            var messenger = new SessionMessenger(SessionMessenger.Live(ClaudeConfigRoots.All()));

            // MachineNames.Tag(), not .Mine(): the other CB-105 slice
            // (LocalCliChatSession.DeliverViaMessengerAsync) already settled
            // on Tag() for this same "from" identity, and there is no reason
            // for the two delivery paths to attribute a message differently
            // depending on which machine's Buddy happened to make the call.
            var fromName = SessionMessenger.FromName(MachineNames.Tag());

            // CB-306: the same resolver a local panel uses, over this machine's
            // own pane, registry and cloud login.
            var cloudApi = new HttpCloudApi();
            var slash = new MirrorSlashHost(new MirrorSlashHost.Seams(
                status => TerminalFocuser.CanSendQuietly(status),
                status => RegistryEntryFor(status) is { } e && SessionRegistry.Speaks(e),
                status => LocalSlashChannel.BridgeIdFor(
                    status.IsDesktopHosted ? status.BridgeSessionId : null,
                    status.IsDesktopHosted ? null : RegistryEntryFor(status)?.BridgeSessionId),
                // Never the scan itself: this runs on the peer pump while a
                // HELLO is answered, and one folder whose opendir never returns
                // froze the whole link (CB-306's second reopen). The cache
                // scans off-thread and answers with what it already has.
                status => SlashCatalogueCache.Shared.Peek(status.Source, status.Cwd),
                (status, text) => TerminalFocuser.SendTextAndSubmit(status, text),
                MirrorSlashHost.GatedPost(
                    () => OrbweaverSettings.BridgeCommandsEnabled,
                    status => LocalSlashChannel.BridgeIdFor(
                        status.IsDesktopHosted ? status.BridgeSessionId : null,
                        status.IsDesktopHosted ? null : RegistryEntryFor(status)?.BridgeSessionId),
                    status => RegistryEntryFor(status)?.Version,
                    (status, bridgeId, request) => CloudTurnSender.PostControlAndReadAnswerAsync(
                        cloudApi,
                        CloudAccounts.SourceFor(ClaudeConfigRoots.RootOfTranscript(status.TranscriptPath)),
                        CredentialBudget.Unmeasured, bridgeId, request, Task.Delay,
                        System.Threading.CancellationToken.None)),
                RecordStatus: status => RecordStatusFor(status, localSessions),
                CapturePane: TerminalFocuser.CapturePane,
                CanReadPane: TerminalFocuser.CanReadPane,
                Probe: PaneProbe.Real,
                Shadow: RealShadowOn));

            return new(
                sendFrame,
                localSessions,
                () => AgentRoster.Read(profileDir),
                source => CliChatFormat.For(source).ReplyEnabled(),
                status => TerminalFocuser.CanSendQuietly(status),
                (status, text) => TerminalFocuser.SendTextAndSubmit(status, text),
                CanDeliver: status => RegistryEntryFor(status) is { } entry && SessionRegistry.Speaks(entry),
                Deliver: async (status, text) =>
                {
                    if (RegistryEntryFor(status) is not { } entry)
                        return new DeliveryReceipt(DeliveryResult.NoRegistryEntry, null);

                    return await messenger.DeliverAsync(entry.SessionId, fromName, text, CancellationToken.None)
                        .ConfigureAwait(false);
                },
                SlashCommandsFor: slash.CommandsFor,
                RunSlash: slash.RunAsync,
                PersonaFor: PeerPersonaCache.Shared.Peek,
                RecordStatus: status => RecordStatusFor(status, localSessions),
                CapturePane: TerminalFocuser.CapturePane,
                CanReadPane: TerminalFocuser.CanReadPane,
                Probe: PaneProbe.Real,
                PressKey: (status, key) => LocalCliChatSession.PickPress(TerminalFocuser.RouteFor(status))(status, key),
                TypeLiteral: (status, text) => LocalCliChatSession.PickType(TerminalFocuser.RouteFor(status))(status, text),
                Shadow: RealShadowOn,
                Files: LiveFiles,
                RunControls: RunControlsLive.Shared,
                DialogCapture: status => LocalCliChatSession.PickCapture(TerminalFocuser.RouteFor(status))(status),
                DialogCanRead: status => TerminalFocuser.CanReadPane(status) || ScreenReaders.For(status) is not null,
                MuseSessions: LiveMuseSessions,
                MuseHost: MuseHostProvider(),
                ChatPictures: LiveChatPictures,
                SavePicture: ChatAttachments.SaveBytes);
        }

        // CB-552: one for the process, so its inline cache and ChatPictureSource's path cache are shared by every
        // peer and every read. The canonical path PeerFileRules resolved is what gets read, never the path as the
        // agent wrote it.
        [ExcludeFromCodeCoverage]
        private static PeerChatPictures LiveChatPictures { get; } = new(
            PeerMuseMedia.Pictures,
            LiveFiles,
            path => ChatPictureSource.Shared.Resolve(path)?.Bytes,
            bytes => ChatPictureSource.FromBytes(bytes)?.Bytes);

        // CB-307: shadow mode, read the way the local panel's gate reads it —
        // the marker file in this machine's settings folder, or the env var.
        [ExcludeFromCodeCoverage]
        private static bool RealShadowOn() =>
            ShadowSwitch.IsOn(OrbweaverSettings.Directory, BrandEnv.Get(BrandEnv.LocalGateShadow), File.Exists);

        // CB-307 addendum: Claude Code's own record status for a session, for
        // the typing gate. SessionStatus carries the pid but not the session
        // id SessionPark needs to refuse a reused pid's record, so the id is
        // looked up in this server's own session list by reference — the same
        // list the status came out of. Excluded with the rest of LiveSeams:
        // it reads real files under the real config roots.
        [ExcludeFromCodeCoverage]
        private static string? RecordStatusFor(
            SessionStatus status,
            Func<IReadOnlyList<(string SessionId, SessionStatus Status)>> localSessions)
        {
            if (status.SessionPid <= 0) return null;

            foreach (var (sessionId, candidate) in localSessions())
                if (ReferenceEquals(candidate, status))
                    return SessionPark.RecordStatus(status.SessionPid, sessionId);

            return null;
        }

        // Seam so a test can say a pid has exited without a real process.
        internal static Func<int, bool> PidIsRunning { get; set; } = ProcessLiveness.IsRunning;

        // The one link back from a SessionStatus to a SessionRegistry.Entry.
        //
        // **SessionStatus carries the pid the hook wrote, never Claude
        // Code's own session id.** SessionMessenger.DeliverAsync needs that
        // id — it is how SessionRegistry.Find matches a registration — and
        // nothing upstream of here threads it through: Seams.CanDeliver and
        // Seams.Deliver both take a bare SessionStatus, the same shape
        // CanType and TypeInto already take, so this is the one place that
        // has to bridge the two. Matched on pid, which is the one thing a
        // registration and a status file agree on without either naming the
        // other, and confirmed alive through the same PidAlive check
        // SessionMessenger.Live uses internally, so a registration left
        // behind by a session that has since exited (its own file is not
        // always cleaned up on a crash) is not mistaken for a live one.
        //
        // Excluded from coverage along with the rest of LiveSeams: it scans
        // a real registry directory and checks a real process table.
        [ExcludeFromCodeCoverage]
        internal static SessionRegistry.Entry? RegistryEntryFor(SessionStatus status)
        {
            if (status.SessionPid <= 0) return null;

            foreach (var entry in SessionRegistry.ScanCached(ClaudeConfigRoots.All()))
            {
                if (entry.Pid == status.SessionPid && PidIsRunning(entry.Pid)) return entry;
            }

            return null;
        }

        // --- serving ---------------------------------------------------------

        public async Task HandleAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            // Only another Buddy's relay is answered. See the class note: this
            // is a guard rather than a boundary, and it is cheap enough to keep
            // for the one thing it does catch — a person on the same account
            // typing something that happens to look like a frame.
            if (!MayAsk(fromPeer))
            {
                MirrorLog.Say("serve-refused", $"t={frame.Type} from={fromPeer} not-a-relay-name");
                return;
            }

            MirrorLog.Say("serve", $"t={frame.Type} id={frame.Id} from={fromPeer}");

            switch (frame.Type)
            {
                case MirrorProtocol.Hello:
                    await HelloAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.Fetch:
                    if (IsMuseRoute(frame.Text("n"))) await MuseFetchAsync(fromPeer, frame).ConfigureAwait(false);
                    else await FetchAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.Watch:
                    if (IsMuseRoute(frame.Text("n"))) await MuseWatchAsync(fromPeer, frame).ConfigureAwait(false);
                    else await WatchAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.Unwatch:
                    lock (_gate) _watches.Remove(frame.Id);
                    MuseUnwatch(frame.Id);
                    break;

                case MirrorProtocol.Input:
                    if (IsMuseRoute(frame.Text("n"))) await MuseInputAsync(fromPeer, frame).ConfigureAwait(false);
                    else await InputAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.Resend:
                    await ResendAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.Avatar:
                case MirrorProtocol.Media:
                    await AvatarAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.Prompt:
                    await PromptAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.Answer:
                    await AnswerAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.ReadFile:
                    await FileAsync(fromPeer, frame).ConfigureAwait(false);
                    break;

                case MirrorProtocol.Pics:
                    await PicsAsync(fromPeer, frame).ConfigureAwait(false);
                    break;
            }
        }

        // Who is allowed to ask.
        //
        // **The default is now "nobody", and that is the right way round.** It
        // used to fall back to a name test — anything called `claude-buddy-rc-…`
        // was another Buddy's relay — which was a guess dressed as a check: a
        // name is not a credential, and anyone on the account could pick one.
        // The transport answers this properly now: a peer is one whose
        // certificate somebody pinned by typing a code. For a connection we
        // dialled that is checked at TLS; for one that dialled us it is checked
        // only at its hello, so PeerLink holds back everything sent before an
        // accepted hello and PeerMirrorHost.MayAsk refuses the unnamed entry
        // (CB-344).
        //
        // A server built with no PeerAllowed serves nothing, which is what a
        // half-wired server should do.
        private bool MayAsk(string fromPeer) =>
            _seams.PeerAllowed?.Invoke(fromPeer) ?? false;

        // What of this machine the asker can see.
        //
        // Answers only about the names it asked about, which is the reason HELLO
        // carries a payload at all. Listing everything running here would tell
        // the other machine about sessions its own peer list cannot see — a
        // session with Remote Control switched off is deliberately invisible
        // over there, and a roster is no place to undo that.
        private async Task HelloAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var asked = frame.Payload is null
                ? null
                : MirrorProtocol.UnpackRows(frame.Payload);

            IReadOnlyList<AgentRoster.Entry> agents;
            IReadOnlyList<string>? askedDirs = null;

            if (_seams.RosterSnapshot is { } snapshot)
                (agents, askedDirs) = snapshot();
            else
                agents = _seams.Agents();

            var sessions = _seams.LocalSessions();

            // Asking about nothing in particular means "what have you got?"
            //
            // **This used to be an error, and the reasoning behind that was
            // transport-specific.** Over the relay a peer already had its own
            // list of sessions from ListAgents, so a hello naming none of them
            // was a malformed question — and answering it would have told the
            // far machine about sessions its own peer list deliberately could
            // not see, which is a visibility rule this had no business undoing.
            //
            // A direct link has neither property. There is no prior list, so
            // without this there is nothing to put an orb on and no way to
            // learn a name to ask about — the question would have no first
            // answer. And the peer is not any process that happens to share an
            // account: it presented a certificate pinned when a person typed a
            // pairing code, and was let in only once that was checked — at TLS
            // or, for one that dialled us, at its hello (CB-344). Telling a machine the
            // user deliberately paired what sessions are here is the feature.
            //
            // Still only what this machine would show anyway: the same
            // IsLocalCli filter below applies either way, so nothing becomes
            // visible that was not already a session on this disk.
            var everything = asked is null || asked.Count == 0;

            // CB-216: an asker that can fetch pictures by id is sent ids, and
            // one that cannot is sent the bytes, as every Buddy before this was.
            var picturesById = frame.Get(MirrorProtocol.AvatarsByIdField) == "1";

            var wanted = everything
                ? agents.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : asked!;

            // CB-252: once per roster, so every entry in it is resolved against
            // the same answer.
            var userConfigDirs = (_seams.UserConfigDirs ?? (() => LocalPersona.UserConfigDirs()))();

            var entries = new List<MirrorProtocol.MirrorRosterEntry>();

            MirrorLog.Say("hello",
                $"asked={(everything ? "all" : wanted.Count.ToString())} "
                + $"agents={agents.Count} sessions={sessions.Count}"
                + (askedDirs is null ? "" : $" dirs={askedDirs.Count}"));

            foreach (var (name, resolved) in Offer(wanted, agents, sessions))
            {
                if (resolved is null)
                {
                    // Says which of the two halves failed to line up. An agent
                    // the registry knows and Buddy has no status file for, and a
                    // status file Buddy has for a session the registry does not
                    // list, are different problems — and both arrive here as an
                    // empty roster and a panel with nothing in it.
                    // Keyed per name and said once: a peer asks every ten
                    // seconds, so a session the registry knows and Buddy has
                    // never seen a status file for would otherwise write a line
                    // per name per tick, forever, for a condition that is not
                    // changing.
                    MirrorLog.SayOnce($"hello-unresolved:{name}", $"name={name}");
                    continue;
                }

                var status = resolved.Value.Status;

                // A local CLI only. An OpenClaw conversation has no transcript
                // on this disk and no pane to type into, so offering it here
                // would be offering something that cannot be delivered.
                if (!status.IsLocalCli) continue;

                var hasTranscript = !string.IsNullOrEmpty(status.TranscriptPath)
                                    && File.Exists(status.TranscriptPath);

                // CB-307: a session nobody has spoken to for a while is
                // offered parked, not left out. It used to be left out, on the
                // reasoning that a quiet session was an abandoned one; a quiet
                // long-lived session is how these are ordinarily used, and the
                // peer drew no orb for it at all. SessionLiveness has the full
                // account, and WithoutQuietDuplicates below keeps the one case
                // where leaving it out was right.
                //
                // Said once per name: a peer asks every ten seconds, and a
                // parked session usually stays parked.
                var parked = hasTranscript && ParkedNow(status);
                if (parked) QuietLog($"hello-parked:{name}", $"name={name}");

                var offered = Offered(status);
                entries.Add(new MirrorProtocol.MirrorRosterEntry(
                    name,
                    MirrorProtocol.CliFor(status.Source),
                    hasTranscript,
                    _seams.CanType(status),
                    string.IsNullOrWhiteSpace(status.Color) ? null : status.Color,
                    offered.Names,
                    status.State,
                    _seams.CanDeliver?.Invoke(status),
                    RouteFor(resolved.Value.SessionId),
                    PersonaFor(status, userConfigDirs, picturesById),
                    CommandRoutes: offered.Routes,
                    Parked: parked ? true : null,
                    Run: RunFor(status)));
            }

            // AgentRoster is Claude Code's authority, not a universal session
            // registry. Codex and Grok status files have no matching agent row,
            // so offer those live local CLIs directly when the peer asks for the
            // complete roster. Their route, not their display title, is the
            // round-trip identity and prevents two same-titled sessions from
            // being confused on fetch or input.
            if (everything)
            {
                foreach (var session in sessions.Where(s => s.Status.Source is SessionSource.Codex or SessionSource.Grok))
                {
                    if (entries.Any(e => string.Equals(e.Route, RouteFor(session.SessionId), StringComparison.Ordinal))) continue;
                    var status = session.Status;
                    var name = string.IsNullOrWhiteSpace(status.Title)
                        ? (string.IsNullOrWhiteSpace(status.Cwd) ? MirrorProtocol.CliFor(status.Source) : Path.GetFileName(status.Cwd))
                        : status.Title;
                    var hasTranscript = !string.IsNullOrEmpty(status.TranscriptPath) && File.Exists(status.TranscriptPath);
                    // CB-307: never parked. SessionLiveness reads Claude Code's
                    // turn rows (`user`/`assistant`), and neither a Codex rollout
                    // (response_item, event_msg, ...) nor Grok's updates.jsonl
                    // (untyped rows) has one — measured on real files on this
                    // machine — so their last turn is always "unknown", which
                    // is not parked. The host's scan reads last turns for Claude
                    // Code only, for the same reason, so saying so here rather
                    // than computing an answer that is always no keeps the two
                    // sides agreeing by construction, not by coincidence.
                    var offered = Offered(status);
                    entries.Add(new MirrorProtocol.MirrorRosterEntry(name, MirrorProtocol.CliFor(status.Source),
                        hasTranscript, _seams.CanType(status), string.IsNullOrWhiteSpace(status.Color) ? null : status.Color,
                        offered.Names, status.State, _seams.CanDeliver?.Invoke(status), RouteFor(session.SessionId),
                        PersonaFor(status, userConfigDirs, picturesById),
                    CommandRoutes: offered.Routes,
                    Run: RunFor(status)));
                }
            }

            // CB-307: the one case where a quiet session is still left out — a
            // parked copy beside a live copy of the same name, which is two
            // identical labels with the dim one meaning nothing. Before the
            // member block on purpose, so a suppressed lead cannot sponsor
            // members (the same ordering the old abandoned rule had).
            var (kept, suppressed) = WithoutQuietDuplicates(entries, sessions);
            entries = kept;
            foreach (var gone in suppressed)
                QuietLog($"hello-duplicate:{gone.Name}", $"name={gone.Name}");

            // CB-223: agent-team members. Claude Code's agent registry does not
            // list a team's members — measured: fifteen live member processes,
            // one registry row, and that a background daemon — so the loop
            // above, which walks the registry, never offered one. They have
            // status files like any session, and the snapshot now knows whose
            // team each is in, so they are offered from there, on the complete
            // roster only (as Codex and Grok are), and **only when their lead
            // is itself offered**. That keeps the visibility rule this method
            // opens with: a member of a team whose lead this peer cannot see
            // is not made visible by the back door.
            if (everything)
            {
                var offeredRoutes = entries.Where(e => e.Route is not null).Select(e => e.Route!).ToList();
                // CB-307: every member of an offered lead is offered; a quiet
                // one is offered parked. The duplicate rule never reaches a
                // member, because every member wears its lead's title.
                foreach (var (sessionId, status) in TeamMembersToOffer(offeredRoutes, sessions, _ => true))
                {
                    var name = string.IsNullOrWhiteSpace(status.Title)
                        ? (string.IsNullOrWhiteSpace(status.Cwd) ? MirrorProtocol.CliFor(status.Source) : Path.GetFileName(status.Cwd))
                        : status.Title;
                    var offered = Offered(status);
                    entries.Add(new MirrorProtocol.MirrorRosterEntry(name, MirrorProtocol.CliFor(status.Source),
                        HasTranscript(status), _seams.CanType(status),
                        string.IsNullOrWhiteSpace(status.Color) ? null : status.Color,
                        offered.Names, status.State, _seams.CanDeliver?.Invoke(status), RouteFor(sessionId),
                        PersonaFor(status, userConfigDirs, picturesById),
                    CommandRoutes: offered.Routes,
                    Parked: HasTranscript(status) && ParkedNow(status) ? true : null,
                    Run: RunFor(status)));
                }
            }

            // Every entry, offered by either path, says whose team it is in.
            entries = WithTeamFields(entries, sessions);

            // CB-306: and whether OpenClaw spawned it, for the near side's own
            // cluster settings to judge.
            entries = WithOpenClawFields(entries, sessions,
                OpenClawSessions.OwnerIndexSnapshot().AgentWorkspaces.Values.ToList());

            // CB-556: and whether its own PATH could find tmux. A code, never text.
            entries = WithWarnField(entries, sessions);

            // CB-583: and whether a picture pasted on the other machine can be handed to it.
            if (_seams.SavePicture is not null) entries = WithPicField(entries, sessions);

            // CB-437: and whether a peer may end it.
            if (_seams.EndOffered?.Invoke() == true) entries = WithEndField(entries, sessions);

            // CB-521: this desktop's Muse orbs, on the complete roster only (as Codex and Grok
            // are). They come from the Muse scan, not HeadlessSnapshot. Added after the passes
            // above and below that were written for sessions with status files (quiet duplicates,
            // team members, team fields), which match by name or route and must not meet a Muse orb.
            // Only to an asker that said it can draw them (mu=1), so an older Buddy's roster is
            // byte for byte what it was.
            if (everything && frame.Get(MirrorProtocol.MuseField) == "1" && _seams.MuseSessions is { } muse)
            {
                var museRows = muse().Where(m => m.Status.Source == SessionSource.Muse).ToList();
                foreach (var (museId, museStatus) in museRows)
                    entries.Add(MuseEntry(museId, museStatus, museRows.Any(m => m.SessionId == MuseScan.MainKey)));
            }

            // CB-300: a live session the roster never named leaves no trace in
            // the loops above — it is not in `wanted`, so it is never looked up,
            // never unresolved, never logged. Say so, on the complete roster
            // only (a named ask is a question about particular sessions).
            if (everything && askedDirs is not null)
                RecordRosterGaps(agents, sessions, askedDirs);

            // CB-216: hashed before it is compressed, so an asker holding this
            // exact roster is told so with a bare OK and no roster at all. See
            // MirrorProtocol.RosterHashField for what that saved and why it is
            // safe against a Buddy that has never heard of the field.
            entries = MirrorProtocol.CanonicalRoster(entries);
            var raw = MirrorProtocol.RosterBytes(entries);
            var hash = MirrorProtocol.Hash(raw);
            var reply = new Dictionary<string, string> { [MirrorProtocol.RosterHashField] = hash };
            if (_seams.CapturePane is not null && _seams.PressKey is not null) reply[MirrorProtocol.PromptsField] = "1";
            if (_seams.Files is not null) reply[MirrorProtocol.FilesField] = "1";
            if (_seams.SavePicture is not null) reply[MirrorProtocol.PicturesField] = "1";

            if (MirrorProtocol.RosterUnchanged(frame.Get(MirrorProtocol.RosterHashField), hash))
            {
                MirrorLog.Say("hello-unchanged", $"from={fromPeer} entries={entries.Count}");
                await SendAsync(fromPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id, reply))
                    .ConfigureAwait(false);
                return;
            }

            await SendTransferAsync(fromPeer, frame.Id, _rosterGzip.For(hash, raw), reply, sub: null)
                .ConfigureAwait(false);
        }

        // Shared by every peer, for the reason RosterGzipMemo gives: they are
        // all sent the same roster.
        private readonly RosterGzipMemo _rosterGzip = new(MirrorProtocol.Gzip);

        // This is intentionally on the serving side of the protocol. The
        // receiving Buddy must never ask LocalPersona to resolve a remote cwd:
        // equal path text on two machines says nothing about equal contents.
        //
        // LocalPersona already validates the markdown's avatar path while it
        // is still meaningful, and PersonaFiles applies its byte bound again
        // while reading. Sending no persona on any unreadable input is more
        // honest than sending a partial path for the receiver to reinterpret.
        //
        // CB-216: the picture comes from PeerAvatarStore, which reads it again
        // only when the file changes, and is sent as its id to an asker that can
        // fetch by id (picturesById) and as bytes to one that cannot.
        // Through the seam when one is wired (LiveSeams wires PeerPersonaCache,
        // so the pump never reads a persona file itself), and directly when not,
        // which is what every server built before CB-306's second reopen did.
        private MirrorProtocol.PeerPersona? PersonaFor(
            SessionStatus status, IReadOnlyList<string> userConfigDirs, bool picturesById) =>
            _seams.PersonaFor is { } cached
                ? cached(status, userConfigDirs, picturesById)
                : ResolvePeerPersona(status, userConfigDirs, picturesById);

        internal static MirrorProtocol.PeerPersona? ResolvePeerPersona(
            SessionStatus status, IReadOnlyList<string> userConfigDirs, bool picturesById = false) =>
            ToPeerPersona(ReadPeerPersona(status.Source, status.Cwd, status.Agent, userConfigDirs),
                picturesById, PeerAvatarStore.Shared.ById);

        // The half of resolving a persona that touches the disk: the persona
        // files under the cwd and its parents, and the picture they name. Split
        // from ToPeerPersona so PeerPersonaCache can run this on a worker and
        // the pump only ever does the other half (CB-306's second reopen).
        internal readonly record struct PersonaRead(
            string? Name, string? Voice, double? Rate, PeerAvatarStore.Picture? Picture);

        internal static PersonaRead? ReadPeerPersona(
            SessionSource source, string? cwd, string agent, IReadOnlyList<string> userConfigDirs)
        {
            if (source is not (SessionSource.ClaudeCode or SessionSource.Codex or SessionSource.Grok)
                || string.IsNullOrWhiteSpace(cwd)) return null;

            var candidates = LocalPersona.Candidates(cwd, userConfigDirs, source, agent);
            var local = LocalPersona.ResolveFrom(candidates, cwd);
            var picture = local.AvatarPath is null ? null : PeerAvatarStore.Shared.At(local.AvatarPath);
            return new PersonaRead(local.Name, local.Voice, local.Rate, picture);
        }

        // The wire half, with no IO. An id is sent only while the store still
        // answers for it: a cached read can outlive the picture's place in
        // PeerAvatarStore's bounded memory, and an id the AVATAR request would
        // refuse is worse than the bytes.
        internal static MirrorProtocol.PeerPersona? ToPeerPersona(
            PersonaRead? read, bool picturesById, Func<string, byte[]?> knownById)
        {
            if (read is not { } r) return null;
            var peer = r.Picture is not { } found
                ? new MirrorProtocol.PeerPersona(r.Name, r.Voice, r.Rate)
                : picturesById && knownById(found.Id) is not null
                    ? new MirrorProtocol.PeerPersona(r.Name, r.Voice, r.Rate, AvatarId: found.Id)
                    : new MirrorProtocol.PeerPersona(r.Name, r.Voice, r.Rate, found.Bytes);
            return peer.IsEmpty ? null : peer;
        }

        // An AVATAR request: one picture, by the id a roster named it with.
        // Only an id this machine offered is answered, and from the bytes it
        // offered under it, so the id cannot be used to read anything else.
        private async Task AvatarAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var id = frame.Get(MirrorProtocol.AvatarIdField);
            var bytes = PeerAvatarStore.Shared.ById(id) ?? PeerMuseMedia.Shared.ById(id) ?? PeerMuseMedia.Pictures.ById(id);

            if (bytes is null)
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoAvatar, "no such picture here")
                    .ConfigureAwait(false);
                return;
            }

            // In PictureChunkBytes pieces rather than one frame (CB-322): each
            // piece takes the link's write lock on its own, so a picture of
            // many megabytes lets every other frame through between pieces
            // instead of holding the connection for the whole of it.
            await SendTransferAsync(fromPeer, frame.Id, bytes,
                new Dictionary<string, string> { [MirrorProtocol.AvatarIdField] = id! }, sub: null,
                MirrorProtocol.PictureChunkBytes)
                .ConfigureAwait(false);
        }

        // --- a file a chat linked to (CB-363) ------------------------------------

        private readonly PeerFileGate _files = new();

        // The FILE refusals answered on the frame loop, cheapest first: the
        // rate limit (so a flood costs nothing more), the frame's own shape,
        // and one file in flight per peer. Everything that touches the disk
        // runs detached (FileInFlight), the SlashInFlight pattern, because a
        // 50 MB read and two hundred pieces must not hold up an INPUT or a
        // HELLO behind them on PeerLink's in-order loop.
        //
        // The log line names the id and the outcome and never the path: the
        // path is somebody's file name, and a log is the wrong place to keep
        // a record of which ones were asked for.
        private async Task FileAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            if (_seams.Files is null)
            {
                await FileRefuseAsync(fromPeer, frame.Id, MirrorProtocol.ErrUnsupported).ConfigureAwait(false);
                return;
            }

            if (!_files.TryRate(fromPeer, new DateTimeOffset(Now()).ToUnixTimeMilliseconds()))
            {
                await FileRefuseAsync(fromPeer, frame.Id, MirrorProtocol.ErrRateLimited).ConfigureAwait(false);
                return;
            }

            var path = frame.PayloadVerified ? PeerFileRules.PathOf(frame.Payload) : null;
            var name = frame.Text("n");
            if (path is null || name is null || !PeerFileRules.ShapeOk(path))
            {
                await FileRefuseAsync(fromPeer, frame.Id, MirrorProtocol.ErrBadFrame).ConfigureAwait(false);
                return;
            }

            var lease = _files.TryBegin(fromPeer);
            if (lease is null)
            {
                await FileRefuseAsync(fromPeer, frame.Id, MirrorProtocol.ErrBusy).ConfigureAwait(false);
                return;
            }

            FileInFlight = Task.Run(async () =>
            {
                // The lease is let go BEFORE the answer's last frame is sent: the
                // answer is the end of the request, and a peer that asks again the
                // instant it lands must not find the slot still held (CB-384). The
                // finally is only a backstop, for a path that never got that far; a
                // lease releases once and only its own hold, so it cannot free a
                // newer request's slot.
                try { await ServeFileAsync(fromPeer, frame, name, path, lease).ConfigureAwait(false); }
                finally { lease.Release(); }
            });
        }

        // The last detached FILE, so a test can wait on it. Nothing in
        // production reads it.
        internal Task FileInFlight { get; private set; } = Task.CompletedTask;

        internal Action<string, string> FileLog { get; set; } = (what, detail) => MirrorLog.Say(what, detail);

        // How long the disk half of one FILE (stat, open, read) may take before
        // it is given up on. A read can block for good on this fleet: a folder
        // whose privacy grant was never given on a locked machine (CB-306's
        // hang), an iCloud placeholder, a network share, or a FIFO swapped in
        // after the stat, where open() itself never returns and no check after
        // it can help. Without this the peer's one slot stays busy until the
        // app restarts. Sixty seconds is far longer than any honest 50 MB read
        // from a local disk, and short enough that the panel's note is still
        // being looked at. Settable for tests.
        internal TimeSpan FileDeadline { get; set; } = TimeSpan.FromSeconds(MirrorProtocol.FileReadDeadlineSeconds);

        // The last disk half that ran, abandoned or not, so a test can watch a
        // timed-out read finish later and see that it sends nothing.
        internal Task FileWork { get; private set; } = Task.CompletedTask;

        private readonly record struct FileOutcome(string? Err, PeerFileDecision? Decision, byte[]? Bytes);

        private FileOutcome DecideAndRead(MirrorProtocol.MirrorFrame frame, string name, string path)
        {
            var env = _seams.Files!();

            // The session's own folder counts as a root only for a session
            // this machine offers; a name it does not know adds nothing. The
            // roster is peeked, never re-read (see Seams.PeekAgents); with no
            // roster yet the session adds no folder and the roots alone decide.
            var agents = _seams.PeekAgents is { } peek ? peek() : _seams.Agents();
            var cwd = agents is null ? null : Resolve(name, agents, _seams.LocalSessions())?.Status.Cwd;

            var decision = PeerFileRules.Decide(path, frame.Get(MirrorProtocol.HaveField), cwd, env);
            if (decision.Err is not null || decision.Same) return new FileOutcome(decision.Err, decision, null);
            var (err, bytes) = PeerFileRules.Read(decision, env);
            return new FileOutcome(err, decision, bytes);
        }

        // The lease is released just before the last frame of every answer goes out,
        // never after (see FileAsync).
        private async Task ServeFileAsync(
            string fromPeer, MirrorProtocol.MirrorFrame frame, string name, string path, PeerFileGate.PeerFileLease lease)
        {
            // The disk half runs on its own task and is raced against the
            // deadline. It only RETURNS an outcome — every frame is sent from
            // here — so a read that wakes up long after it was abandoned has
            // nobody to send to: its answer is simply never awaited. The thread
            // it is blocked on cannot be taken back; the rate limit bounds how
            // many a peer can strand that way.
            var work = Task.Run(() => DecideAndRead(frame, name, path));
            FileWork = work;

            if (await Task.WhenAny(work, Task.Delay(FileDeadline)).ConfigureAwait(false) != work)
            {
                FileLog("file", $"id={frame.Id} -> timeout");
                _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                lease.Release();
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrUnreadable, MirrorProtocol.ErrUnreadable).ConfigureAwait(false);
                return;
            }

            FileOutcome outcome;
            try
            {
                outcome = await work.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                FileLog("file", $"id={frame.Id} -> err code={MirrorProtocol.ErrUnreadable} ({e.GetType().Name})");
                lease.Release();
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrUnreadable, MirrorProtocol.ErrUnreadable).ConfigureAwait(false);
                return;
            }

            var err = outcome.Err;
            var decision = outcome.Decision!;
            var bytes = outcome.Bytes;

            if (err is not null)
            {
                lease.Release();
                await FileRefuseAsync(fromPeer, frame.Id, err).ConfigureAwait(false);
                return;
            }

            if (decision.Same)
            {
                FileLog("file", $"id={frame.Id} -> same");
                lease.Release();
                await SendAsync(fromPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id,
                    new Dictionary<string, string>
                    {
                        [MirrorProtocol.SameField] = "1",
                        [MirrorProtocol.ExecField] = decision.Stat.Exec ? "1" : "0",
                    })).ConfigureAwait(false);
                return;
            }

            FileLog("file", $"id={frame.Id} -> ok bytes={bytes!.LongLength}");
            await SendTransferAsync(fromPeer, frame.Id, bytes,
                new Dictionary<string, string>
                {
                    [MirrorProtocol.SizeField] = bytes.LongLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    [MirrorProtocol.MtimeField] = decision.Stat.MtimeMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    [MirrorProtocol.ExecField] = decision.Stat.Exec ? "1" : "0",
                },
                sub: null, MirrorProtocol.PictureChunkBytes, retain: false, beforeLast: lease.Release).ConfigureAwait(false);
        }

        private Task FileRefuseAsync(string toPeer, string id, string code)
        {
            FileLog("file", $"id={id} -> err code={code}");
            return ErrAsync(toPeer, id, code, code);
        }

        // --- answering a dialog (CB-307 addendum item 3) -----------------------

        // What that session is waiting on, read off its own pane on this
        // machine and sent as parsed options, never as the screen.
        //
        // A peer panel used to show a session waiting on an AskUserQuestion
        // form as a bare "· AskUserQuestion" and nothing else, and the typing
        // gate then (rightly) refused a typed reply, so it could not be
        // answered from anywhere but the terminal. This, with ANSWER below, is
        // the way through: the far side reads its own screen, and presses only
        // a key it has just read there.
        // CB-560: the app's store of questions and approvals the hook reported. Set by the
        // host that owns one; null (a harness, or a build without it) means every session
        // is read off its screen exactly as before.
        // The seams a key-answered card (always-ask, a teammate's, a background subagent's) presses through. Null
        // refuses every such answer as key-unwired, so a harness that forgot it cannot press a real key; the app's
        // server gets AskKeyAnswerSeams.Real() from PeerMirrorHost.Serve.
        internal AskKeyAnswer.Seams? AskKeySeams { get; set; }

        internal IAskRequests? Ask { get => _ask ?? AskRequests.Shared; set => _ask = value; }
        private IAskRequests? _ask;

        // The request this machine holds open for a session, if any. While one is open the
        // peer is served from it: no screen is captured and no key is pressed, so the
        // pane's size, its terminal and whether it can be read at all stop mattering.
        // CB-568: what a teammate's dialog read off the screen is checked against. A test sets its own.
        internal TeammateScreen.Seams? Teammates { get; set; }

        private AskRequest? OpenAsk(SessionStatus status) => Ask?.OpenFor(status.SessionId);

        private async Task PromptAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var (status, name, refused) = await DialogSessionAsync(fromPeer, frame).ConfigureAwait(false);
            if (status is null) { AnswerLog("prompt", $"n={name} -> err code={refused}"); return; }

            if (OpenAsk(status) is { } open)
            {
                var served = MirrorProtocol.PromptFromRequest(open);
                AnswerLog("prompt", $"n={name} -> ok options={served.Options.Count} fp={served.Fingerprint} source=hook");
                await SendTransferAsync(fromPeer, frame.Id, MirrorProtocol.EncodePrompt(served),
                    new Dictionary<string, string> { [MirrorProtocol.FingerprintField] = served.Fingerprint }, sub: null)
                    .ConfigureAwait(false);
                return;
            }

            var (prompt, callWhy) = await ReadPromptAsync(status).ConfigureAwait(false);
            // call=yes, or call=no:<fixed word> naming the condition that found none; never content.
            var call = callWhy == AskFormTranscript.CallFound ? "call=yes" : "call=no:" + callWhy;
            if (prompt is null)
            {
                AnswerLog("prompt", $"n={name} -> err code={MirrorProtocol.ErrNoPrompt} {call}");
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoPrompt, name).ConfigureAwait(false);
                return;
            }

            AnswerLog("prompt", $"n={name} -> ok options={prompt.Options.Count} fp={prompt.Fingerprint} {call}");
            await SendTransferAsync(fromPeer, frame.Id, MirrorProtocol.EncodePrompt(prompt),
                new Dictionary<string, string> { [MirrorProtocol.FingerprintField] = prompt.Fingerprint }, sub: null)
                .ConfigureAwait(false);
        }

        // Take one option. The screen is read again first, and the key is
        // pressed only if the dialog there is still the one the answer was
        // chosen from (same fingerprint) and the key is one of its options.
        // Anything else is refused with nothing pressed: a panel a few seconds
        // stale must not answer the next question with the last one's choice.
        //
        // The answer itself is FormAnswer's, shared with the local panel so the
        // two can never drift; this adds the link's gates around it. Three
        // kinds of answer, each pinned to QA's real captures (item3/):
        //
        //  - an option's digit. On a single-select question it selects and
        //    moves on; on a multi-select one it toggles a box and stays.
        //  - "commit" (MirrorProtocol.ActionCommit), a multi-select question
        //    only: Right, which moves on with the ticks kept.
        //  - free text, the "Type something" option with text. That row is the
        //    field itself: the server moves the cursor onto it, sees it there,
        //    types the text, sees it in the row, and only then presses Enter.
        //
        // **Enter on an empty "Type something" declines the whole form**
        // (capture 03), and a digit on it on a single-select question selects
        // it empty, which is the same thing. So that option is never pressed by
        // its digit, never with empty, whitespace-only or multi-line text, and
        // Enter goes only after the typed text has been read back off the row.
        // Free text on a multi-select question is refused: QA did not capture
        // typing into its "[ ] Type something" row.
        private async Task AnswerAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var (status, name, refused) = await DialogSessionAsync(fromPeer, frame).ConfigureAwait(false);
            if (status is null) { AnswerLog("answer", $"n={name} -> err code={refused}"); return; }

            var key = frame.Get(MirrorProtocol.KeyField) ?? "";
            var action = frame.Get(MirrorProtocol.ActionField);
            var wanted = frame.Get(MirrorProtocol.FingerprintField) ?? "";
            var text = frame.Payload is { Length: > 0 } bytes ? Encoding.UTF8.GetString(bytes) : null;

            string? code, askWhy = null, asker = null;
            if (OpenAsk(status) is { } open)
                code = await FormAnswer.AnswerAskAsync(Ask!, open, wanted, key, action, text, status, AskKeySeams,
                    why => { (askWhy, asker) = (why, open.Teammate); AnswerLog("answer", $"n={name} always-ask {why}"); }).ConfigureAwait(false);
            else
                code = _seams.PressKey is not { } press
                    ? MirrorProtocol.ErrUnsupported
                    : await FormAnswer.AnswerAsync(status, DialogCapture!, press, _seams.TypeLiteral,
                        wanted, key, action, text, why => AnswerLog("answer", $"n={name} {why}"),
                        (why, teammate) => { (askWhy, asker) = (why, teammate); AnswerLog("answer", $"n={name} screen-teammate {why}"); },
                        Teammates).ConfigureAwait(false);

            var what = action is null ? $"key={key}" : $"act={action}";
            if (code is not null)
            {
                AnswerLog("answer", $"n={name} {what} -> err code={code}");
                // A refused always-ask Yes says in words where to answer it.
                await ErrAsync(fromPeer, frame.Id, code, askWhy is null ? name : AskKeyAnswer.Explain(askWhy, asker)).ConfigureAwait(false);
                return;
            }

            AnswerLog("answer", $"n={name} {what} -> ok");
            await SendAsync(fromPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id)).ConfigureAwait(false);
        }

        // The session a PROMPT or ANSWER names, with the same gates INPUT has:
        // a verified frame, a session that resolves, this machine's own reply
        // setting (answering a dialog is input), and a pane this machine can
        // read. On a refusal the ERR has been sent and Status is null.
        private async Task<(SessionStatus? Status, string Name, string? Refused)> DialogSessionAsync(
            string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var name = frame.Text("n") ?? "?";

            string? code = null;
            SessionStatus? status = null;

            var resolved = frame.Text("n") is null ? null : Resolve(name, _seams.Agents(), _seams.LocalSessions());

            if (frame.Payload is not null && !frame.PayloadVerified) code = MirrorProtocol.ErrBadHash;
            else if (resolved is null) code = MirrorProtocol.ErrNoSession;
            else if (!_seams.ReplyEnabled(resolved.Value.Status.Source)) code = MirrorProtocol.ErrReplyOff;
            // CB-560: a request the hook reported needs no pane, so one that cannot be read
            // (no capture on this route, a terminal that cannot be captured) is not a refusal.
            else if (OpenAsk(resolved.Value.Status) is null
                     && (DialogCapture is null || !(DialogCanRead?.Invoke(resolved.Value.Status) ?? true)))
                code = MirrorProtocol.ErrNoPane;
            else status = resolved.Value.Status;

            if (code is not null) await ErrAsync(fromPeer, frame.Id, code, name).ConfigureAwait(false);
            return (status, name, code);
        }

        private async Task<(MirrorProtocol.WirePrompt? Prompt, string CallWhy)> ReadPromptAsync(SessionStatus status)
        {
            string? screen;
            try { screen = await DialogCapture!(status).ConfigureAwait(false); }
            catch { screen = null; }

            var (call, why) = AskFormTranscript.CallForSessionWhy(screen, status);
            return (MirrorProtocol.WithPlan(MirrorProtocol.PromptFromScreen(screen, call), status.TranscriptPath), why);
        }

        // The sink for prompt and answer outcomes: the route, the key and the
        // fingerprint, never a label or the screen. Same arrangement as
        // InputLog.
        internal Action<string, string> AnswerLog { get; set; } = (what, detail) => MirrorLog.Say(what, detail);

        // The commands that session can actually run, read off this machine's
        // disk rather than asked of a model.
        //
        // This is the honest version of a question Buddy has been answering
        // badly. It used to ask the far session to *list* its commands, which
        // meant trusting a model to enumerate and punctuate — and it could only
        // ever return the custom ones, because a peer message never reaches a
        // command handler and built-ins genuinely could not run. Over a mirror
        // the input is typed into the session's own input line, so every
        // built-in works exactly as it does locally; and the catalogue reads the
        // real ~/.claude on the machine the commands live on.
        // The catalogue and, parallel to it, how each command would run here
        // (CB-306). One call so the names and the kinds can never disagree.
        internal const int MaxCatalogue = 1000;

        private (IReadOnlyList<string> Names, IReadOnlyList<string> Routes) Offered(SessionStatus status)
        {
            IReadOnlyList<SlashCommand> list;
            if (_seams.SlashCommandsFor is { } routed)
            {
                try { list = routed(status); }
                catch { list = Array.Empty<SlashCommand>(); }
            }
            else
            {
                var channel = _seams.CanType(status) ? SlashChannel.Terminal : SlashChannel.PeerSocket;
                list = SafeCommandNames(status)
                    .Select(n => new SlashCommand(n, "", SlashRouting.Resolve(channel, n, "").Kind))
                    .ToList();
            }

            // A safety bound, not a trim. The near side treats a name as a
            // command only if the roster lists it, so a name cut off here would
            // be sent to the far model as prose; the bound is far above any
            // real catalogue (names are short, so 1000 is about 20 KB at worst).
            list = list.Take(MaxCatalogue).ToList();

            return (list.Select(c => c.Name).ToList(),
                    list.Select(c => MirrorProtocol.RouteWord(c.Route)).ToList());
        }

        // The CLI's built-ins and nothing read off disk. This arm serves only a
        // server built without SlashCommandsFor — LiveSeams always wires it, so
        // in the app that is tests and nothing else — and it runs on the peer
        // pump while a HELLO is answered, where a scan of the session's cwd is
        // exactly what froze the mini's link (CB-306's second reopen). It used
        // to scan, behind a try/catch; a fixed list needs neither.
        private static IReadOnlyList<string> SafeCommandNames(SessionStatus status) =>
            SlashCommandCatalog.BuiltinsFor(status.Source)
                .Select(c => c.Name)
                .Take(MaxCatalogue)
                .ToList();

        // CB-307: whether this session is parked right now.
        //
        // Through `Now()` rather than `DateTime.UtcNow` for the reason that
        // property already exists: a rule about how long ago something happened
        // is untestable against a wall clock. It also keeps the fixtures
        // honest — MirrorRoundTripTests pins every row at a fixed instant
        // deliberately (its own comment says why), and a roster that read the
        // real clock would quietly park every one of those sessions.
        //
        // No try/catch, unlike the read this replaced: LastTurnCache already
        // turns a stat or read that throws into "no turn", which IsParked reads
        // as not parked — the same fail-open, decided in one place.
        private bool ParkedNow(SessionStatus status) =>
            SessionLiveness.IsParked(status.State, LastTurns.LastTurnFor(status.TranscriptPath), Now());

        private LastTurnCache LastTurns => _seams.LastTurns ?? _ownLastTurns;
        private readonly LastTurnCache _ownLastTurns = new();

        // A peer name, resolved to a session on this machine — or nothing.
        //
        // Nothing is a perfectly good answer and the caller turns it into "no
        // live view". See AgentRoster.Resolve for why an ambiguous name refuses
        // rather than picks.
        //
        // CB-568: the status it hands back names its own session. One read off its file does not, and everything
        // after this finds a hook's or a teammate's open request by that name: an answer, and the typing gate on
        // input and a slash command. Left empty, each missed the request and went ahead as if none were open.
        private static (string SessionId, SessionStatus Status)? Resolve(
            string name,
            IReadOnlyList<AgentRoster.Entry> agents,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var found = name.StartsWith(RoutePrefix, StringComparison.Ordinal) ? ByRoute(name[RoutePrefix.Length..], sessions) : Pick(name, agents, sessions);
            if (found is { } r && r.Status.SessionId.Length == 0) r.Status.SessionId = r.SessionId;
            return found;
        }

        private static (string SessionId, SessionStatus Status)? ByRoute(string id, IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var matched = sessions.Where(s => string.Equals(s.SessionId, id, StringComparison.Ordinal)).ToList();
            return matched.Count == 1 ? matched[0] : null;
        }

        // This desktop's live Muse host. Read when the seams are built; a test swaps it.
        internal static Func<IMuseRemoteHost?> MuseHostProvider { get; set; } = () => MuseRemoteThreads.Live;

        // This desktop's Muse orbs for a peer: the scan's own rows, nothing when Muse is off.
        internal static IReadOnlyList<(string SessionId, SessionStatus Status)> LiveMuseSessions() =>
            OrbweaverSettings.MuseEnabled
                ? MuseScan.Entries(
                        MuseSessions.Snapshot(), OrbweaverSettings.MuseSideChats,
                        OrbweaverSettings.MuseCronMode, DateTime.UtcNow, SessionManager.MuseSignedInProvider())
                    .Select(e => (e.SessionId, e.Status)).ToList()
                : Array.Empty<(string, SessionStatus)>();

        // One roster entry for a Muse orb. Dimmed (expired or not signed in) rides the existing
        // `parked` flag, which a peer already draws dimmed. A side chat names the main orb as its
        // lead when that orb is in the same roster.
        internal MirrorProtocol.MirrorRosterEntry MuseEntry(string sessionId, SessionStatus status, bool mainOffered)
        {
            var isTask = status.Kind == SessionKind.Cron;
            // A scheduled task is never sent to, so it never says it can be.
            var send = !isTask && (_seams.MuseHost?.SendEnabled ?? false);
            var parked = status.Presence == OrbPresence.Parked;
            var snapshot = MuseSessions.Snapshot();

            // The agent's picture and animated clips. A chat wears them (a side chat is the same agent);
            // a task carries none, as on the desktop.
            var art = isTask ? (Persona: null, Clips: null)
                : MusePeerArt.Offer(snapshot.Identity, snapshot.Identity?.Name ?? status.Title, PeerMuseMedia.Shared);

            // The words and numbers the scan already holds on the status, cut by the same functions the
            // relay uses, so a phone and a near Buddy are sent the same ones (2.13, 2.14). Nothing here moves
            // with the clock: a minute passing changes no roster byte.
            var muse = new MirrorProtocol.PeerMuse(
                isTask ? (status.Heartbeat ? MirrorProtocol.MuseKindHeartbeat : MirrorProtocol.MuseKindCron)
                       : MirrorProtocol.MuseKindChat,
                MuseScan.DetailOf(status),
                send ? true : null,
                ClipOverride(status),
                isTask ? null : MuseTint(),
                MuseScan.Seconds(status.MuseNextRun),
                MuseScan.Seconds(status.MuseLastRun),
                MuseScan.LastStatusOf(status),
                MuseScan.LastSummaryOf(status),
                art.Clips);

            return new(
                string.IsNullOrWhiteSpace(status.Title) ? "Muse" : status.Title,
                MirrorProtocol.CliMuse,
                HasTranscript: false,
                HasPane: false,
                Color: string.IsNullOrWhiteSpace(status.Color) ? null : status.Color,
                Status: status.State,
                CanDeliver: send,
                Route: sessionId,
                Lead: !isTask && sessionId != MuseScan.MainKey && mainOffered ? MuseScan.MainKey : null,
                Persona: art.Persona,
                Parked: parked ? true : null,
                Muse: muse);
        }

        // Written only when the clip being played is not the one the row's state implies
        // (generating implies working, anything else implies idle): waking, or idle-with-helpers.
        internal static string? ClipOverride(SessionStatus status)
        {
            var implied = status.State == "generating" ? "working" : "idle";
            var playing = status.MuseClipState;
            return string.IsNullOrEmpty(playing) || playing == implied ? null : playing;
        }

        // The agent's theme colour as #rrggbb, lowercase, or nothing when it is not one.
        internal static string? MuseTint()
        {
            var colour = MuseSessions.Snapshot().Identity?.ThemeColor?.Trim().ToLowerInvariant();
            return colour is { Length: 7 } && colour[0] == '#' && colour[1..].All(Uri.IsHexDigit) ? colour : null;
        }

        internal const string RoutePrefix = "sid:";
        internal static string RouteFor(string sessionId) => RoutePrefix + sessionId;

        private static bool HasTranscript(SessionStatus status) =>
            !string.IsNullOrEmpty(status.TranscriptPath) && File.Exists(status.TranscriptPath);

        // CB-223: the team members to add to a roster that already offers
        // `offeredRoutes`, in the order to add them.
        //
        // A member is added only once its lead is offered — and adding it can
        // make *its* members eligible, because a member can lead a team of its
        // own, so this runs to a fixpoint rather than one pass. It terminates
        // because the offered set only grows and is bounded by the sessions, so
        // a lead cycle (A leads B leads A, which a scan can produce mid-change)
        // adds nothing that neither half already had. `eligible` is the
        // caller's liveness rule, asked before a member counts as offered, so a
        // member dropped as abandoned cannot sponsor members of its own.
        //
        // Claude Code only: agent teams are a Claude Code concept, and a
        // gateway session uses Lead for its room.
        internal static IReadOnlyList<(string SessionId, SessionStatus Status)> TeamMembersToOffer(
            IEnumerable<string> offeredRoutes,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions,
            Func<SessionStatus, bool> eligible)
        {
            var offered = new HashSet<string>(offeredRoutes, StringComparer.Ordinal);
            var added = new List<(string, SessionStatus)>();

            bool grew;
            do
            {
                grew = false;
                foreach (var (sessionId, status) in sessions)
                {
                    if (status.Source != SessionSource.ClaudeCode || string.IsNullOrEmpty(status.Lead)) continue;

                    var route = RouteFor(sessionId);
                    if (offered.Contains(route) || !offered.Contains(RouteFor(status.Lead))) continue;
                    if (!eligible(status)) continue;

                    offered.Add(route);
                    added.Add((sessionId, status));
                    grew = true;
                }
            }
            while (grew);

            return added;
        }

        // CB-300: the sessions this machine is running that the roster read
        // never mentioned, grouped by the config root they live under.
        //
        // Root is home-relative ("~/.claude-loginid") where it can be, so
        // neither the log nor the settings line carries a home path.
        // Asked says the root's dir was one the roster was read from — a normal
        // state, because the registry does not list every session even under a
        // dir that was asked. Only an unasked root is the CB-300 signal, and
        // Actionable keeps the advice to roots the user can act on: not a WSL
        // path, not a session hosted by Claude Desktop.
        internal sealed record RosterGap(string Root, int Sessions, bool Asked, bool Actionable);

        internal const string NoTranscriptRoot = "(no transcript)";

        internal static IReadOnlyList<RosterGap> RosterGaps(
            IReadOnlyList<AgentRoster.Entry> agents,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions,
            IReadOnlyList<string> askedDirs,
            string home,
            Func<SessionStatus, bool> eligible)
        {
            var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in askedDirs)
                if (!string.IsNullOrWhiteSpace(dir)) asked.Add(CanonicalPath(home, dir.Trim()));

            var homeCanon = CanonicalPath(home, "");
            var groups = new Dictionary<string, (string Root, int Sessions, bool Asked, bool Actionable)>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var session in sessions)
            {
                var status = session.Status;

                // Team members are out of the registry by design (CB-223), and
                // only ever offered through a lead.
                if (status.Source != SessionSource.ClaudeCode) continue;
                if (!string.IsNullOrEmpty(status.Lead)) continue;
                if (!eligible(status)) continue;
                if (agents.Any(a => RowMatches(a, session))) continue;

                var raw = ClaudeConfigRoots.RootOfTranscript(status.TranscriptPath);

                string root;
                bool isAsked;
                bool underHome;

                if (raw is null)
                {
                    root = NoTranscriptRoot;
                    isAsked = false;
                    underHome = false;
                }
                else
                {
                    var canon = CanonicalPath(home, raw);
                    isAsked = asked.Contains(canon);
                    underHome = canon.StartsWith(homeCanon + "/", StringComparison.OrdinalIgnoreCase);
                    root = underHome ? "~/" + canon[(homeCanon.Length + 1)..] : raw;
                }

                var actionable = !isAsked && underHome && !status.IsDesktopHosted;

                // One group per root. Actionable is per session, so a root
                // holding both a Desktop-hosted session and a plain one is
                // actionable for the plain one's sake.
                groups.TryGetValue(root, out var g);
                groups[root] = (root, g.Sessions + 1, isAsked, g.Actionable || actionable);
            }

            return groups.Values
                .Select(g => new RosterGap(g.Root, g.Sessions, g.Asked, g.Actionable))
                .OrderByDescending(g => g.Sessions)
                .ThenBy(g => g.Root, StringComparer.Ordinal)
                .ToList();
        }

        // A path reduced to one comparable spelling: separators unified, "." and
        // ".." folded, trailing separator dropped. Not Path.GetFullPath, which
        // answers for the OS the test runs on — a Windows transcript path read
        // on a Mac would otherwise be resolved against the working directory.
        internal static bool IsRootedPath(string p) =>
            p.StartsWith('/') || p.StartsWith('\\')
            || (p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p[2] is '/' or '\\'));

        internal static string CanonicalPath(string home, string path)
        {
            var full = path.Length == 0 ? home : IsRootedPath(path) ? path : home.TrimEnd('/', '\\') + "/" + path;
            var parts = new List<string>();

            foreach (var seg in full.Replace('\\', '/').Split('/'))
            {
                if (seg == "." || (seg.Length == 0 && parts.Count > 0)) continue;
                if (seg == ".." && parts.Count > 1) { parts.RemoveAt(parts.Count - 1); continue; }
                parts.Add(seg);
            }

            return string.Join("/", parts);
        }

        // The latest complete-roster hello's gaps, for the settings line.
        private IReadOnlyList<RosterGap> _rosterGaps = Array.Empty<RosterGap>();

        internal IReadOnlyList<RosterGap> LastRosterGaps
        {
            get { lock (_gate) return _rosterGaps; }
        }

        // Where "home" is for the gap analysis. Injectable for the same reason
        // Now is: a test points it at a scratch directory.
        internal string Home { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // The sink for gap lines; MirrorLog.SayOnce in the app, a capture in a
        // test, since the real log is opt-in and decided once per process.
        internal Action<string, string> GapLog { get; set; } = (what, detail) => MirrorLog.SayOnce(what, detail);

        // CB-307: the sink for hello-parked and hello-duplicate, for the same
        // reason GapLog is one — the real log is opt-in and decided once per
        // process, so a test could not otherwise see what was said.
        internal Action<string, string> QuietLog { get; set; } = (what, detail) => MirrorLog.SayOnce(what, detail);

        private void RecordRosterGaps(
            IReadOnlyList<AgentRoster.Entry> agents,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions,
            IReadOnlyList<string> askedDirs)
        {
            // CB-307: every session is eligible now. A parked session is offered,
            // so it is a gap only if the registry missed it, like any other. A
            // session the duplicate rule suppressed never needs excluding here:
            // the rule only sees entries the registry loop offered, and such a
            // session matches a registry row, which RosterGaps already skips.
            // The plan's "not suppressed" predicate would therefore have been a
            // second, unreachable spelling of that same skip.
            var gaps = RosterGaps(agents, sessions, askedDirs, Home, _ => true);

            lock (_gate) _rosterGaps = gaps;

            // A root outside home is logged by kind, never by path: a WSL path
            // carries a user name. Several such roots share one label, so their
            // counts are summed rather than flip-flopping one SayOnce key.
            foreach (var group in gaps.GroupBy(g => LogLabel(g.Root)))
            {
                GapLog($"roster-gap:{group.Key}",
                    $"root={group.Key} sessions={group.Sum(g => g.Sessions)} "
                    + $"asked={(group.Any(g => g.Asked) ? "yes" : "no")}");
            }
        }

        internal static string LogLabel(string root) =>
            root.StartsWith("~/", StringComparison.Ordinal) || root == NoTranscriptRoot
                ? root
                : "(outside home)";

        // CB-307: the roster with every parked copy that a live copy of the
        // same name makes redundant taken out, and what was taken out (for the
        // log). Pure, like WithTeamFields: entries are matched to their
        // sessions by route, and only a session SessionLiveness lets the
        // duplicate rule see takes part — the host's scan uses the same
        // predicate and the same rule, which is what makes host and peer
        // agree. The name is the session's title, which is what the host
        // labels its orb with, and the entry's name only when it has none.
        // An entry with no route, or whose session is not in the list, is
        // kept untouched.
        internal static (List<MirrorProtocol.MirrorRosterEntry> Kept, List<(MirrorProtocol.MirrorRosterEntry Entry, string Name)> Suppressed)
            WithoutQuietDuplicates(
                List<MirrorProtocol.MirrorRosterEntry> entries,
                IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var byRoute = new Dictionary<string, SessionStatus>(StringComparer.Ordinal);
            foreach (var (sessionId, status) in sessions) byRoute[RouteFor(sessionId)] = status;

            var rows = new List<(string Key, string Name, bool Parked)>();
            var nameOf = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (entry.Route is null || !byRoute.TryGetValue(entry.Route, out var status)) continue;
                if (!SessionLiveness.EligibleForDuplicateRule(status)) continue;

                var name = string.IsNullOrWhiteSpace(status.Title) ? entry.Name : status.Title;
                nameOf[entry.Route] = name;
                rows.Add((entry.Route, name, entry.Parked == true));
            }

            var drop = SessionLiveness.SuppressedDuplicates(rows);
            var kept = new List<MirrorProtocol.MirrorRosterEntry>();
            var gone = new List<(MirrorProtocol.MirrorRosterEntry, string)>();
            foreach (var entry in entries)
            {
                if (entry.Route is not null && drop.Contains(entry.Route)) gone.Add((entry, nameOf[entry.Route]));
                else kept.Add(entry);
            }

            return (kept, gone);
        }

        // CB-223: each entry with its team fields, from the session it was
        // built from. Lead is the lead's route, and only when that route is in
        // this same roster — a near machine must never be pointed at an orb it
        // was not offered. An entry with no team, or whose lead is not here,
        // is returned unchanged, so a roster with no teams serialises (and
        // hashes) exactly as it did before.
        // CB-306: stamps OpenClawCluster and OpenClawWorkspace on every entry
        // whose session OpenClaw spawned, by route, as WithTeamFields stamps the
        // team. knownWorkspaces is this machine's own gateway's agents.list, and
        // cluster is the transcript read, a seam so a test needs no file.
        internal static List<MirrorProtocol.MirrorRosterEntry> WithOpenClawFields(
            List<MirrorProtocol.MirrorRosterEntry> entries,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions,
            IReadOnlyCollection<string> knownWorkspaces,
            Func<SessionStatus, IEnumerable<string>, OrbCluster?>? cluster = null)
        {
            var byRoute = new Dictionary<string, SessionStatus>(StringComparer.Ordinal);
            foreach (var (sessionId, status) in sessions) byRoute[RouteFor(sessionId)] = status;

            return entries.Select(entry =>
            {
                if (entry.Route is null || !byRoute.TryGetValue(entry.Route, out var status)) return entry;
                if ((cluster ?? OpenClawCliSession.ClusterOf)(status, knownWorkspaces) is not { } c) return entry;

                return entry with
                {
                    OpenClawCluster = OpenClawCliSession.Name(c),
                    OpenClawWorkspace = status.Cwd.TrimEnd('/', '\\')
                };
            }).ToList();
        }

        // CB-556: stamps `warn` on every entry whose session the hook found
        // unable to reach tmux (TmuxReach.Code), by route. Everything else is
        // returned unchanged, so a roster with nothing to warn about keeps its
        // bytes and its CB-216 hash.
        internal static List<MirrorProtocol.MirrorRosterEntry> WithWarnField(
            List<MirrorProtocol.MirrorRosterEntry> entries,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var byRoute = new Dictionary<string, SessionStatus>(StringComparer.Ordinal);
            foreach (var (sessionId, status) in sessions) byRoute[RouteFor(sessionId)] = status;

            return entries.Select(entry =>
                entry.Route is not null && byRoute.TryGetValue(entry.Route, out var status)
                && TmuxReach.Code(status) is { } code
                    ? entry with { Warn = code }
                    : entry).ToList();
        }

        // CB-583: stamps `pic` on every entry whose session is a local CLI, by route: "desktop"
        // for one Claude Desktop hosts (it has no terminal and takes no path), "yes" for the
        // rest. An entry with no matching session (a Muse orb) keeps no `pic`, so it reads as no.
        internal static List<MirrorProtocol.MirrorRosterEntry> WithPicField(
            List<MirrorProtocol.MirrorRosterEntry> entries,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var byRoute = new Dictionary<string, SessionStatus>(StringComparer.Ordinal);
            foreach (var (sessionId, status) in sessions) byRoute[RouteFor(sessionId)] = status;

            return entries.Select(entry =>
                entry.Route is not null && byRoute.TryGetValue(entry.Route, out var status) && status.IsLocalCli
                    ? entry with { Pic = PictureSendHandler.TakesPictures(status) ? MirrorProtocol.PicYes : MirrorProtocol.PicDesktop }
                    : entry).ToList();
        }

        // CB-437: stamps End on every entry whose session this desk could end
        // itself (SessionPresence.CanEndSession, the local menu's own rule), by
        // route. Everything else is returned unchanged, so a roster with
        // nothing endable in it keeps its bytes and its CB-216 hash.
        internal static List<MirrorProtocol.MirrorRosterEntry> WithEndField(
            List<MirrorProtocol.MirrorRosterEntry> entries,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var byRoute = new Dictionary<string, SessionStatus>(StringComparer.Ordinal);
            foreach (var (sessionId, status) in sessions) byRoute[RouteFor(sessionId)] = status;

            return entries.Select(entry =>
                entry.Route is not null && byRoute.TryGetValue(entry.Route, out var status)
                && SessionPresence.CanEndSession(status)
                    ? entry with { End = PeerEndContract.RosterCapability }
                    : entry).ToList();
        }

        internal static List<MirrorProtocol.MirrorRosterEntry> WithTeamFields(
            List<MirrorProtocol.MirrorRosterEntry> entries,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var offered = new HashSet<string>(entries.Where(e => e.Route is not null).Select(e => e.Route!),
                StringComparer.Ordinal);
            var byRoute = new Dictionary<string, SessionStatus>(StringComparer.Ordinal);
            foreach (var (sessionId, status) in sessions) byRoute[RouteFor(sessionId)] = status;

            return entries.Select(entry =>
            {
                if (entry.Route is null || !byRoute.TryGetValue(entry.Route, out var status)) return entry;
                if (status.Source != SessionSource.ClaudeCode || string.IsNullOrEmpty(status.Lead)) return entry;

                var leadRoute = RouteFor(status.Lead);
                if (!offered.Contains(leadRoute) || leadRoute == entry.Route) return entry;

                return entry with
                {
                    Lead = leadRoute,
                    Agent = string.IsNullOrWhiteSpace(status.Agent) ? null : status.Agent,
                    AgentColor = string.IsNullOrWhiteSpace(status.AgentColor) ? null : status.AgentColor,
                };
            }).ToList();
        }

        // Every session worth offering, and what to call each one.
        //
        // **Two live sessions can share a name, and refusing both was worse
        // than either answer.** One machine with the same session name under
        // two Claude accounts is ordinary — `.claude` and `.claude-board`, one
        // person, two logins — and Pick declines an ambiguous name on the sound
        // reasoning that typing into the wrong terminal is worse than typing
        // into none. For *typing* that is right. For a roster it is not: the
        // far user gets no live view of either session, and nothing anywhere
        // says why.
        //
        // Measured on the mini, which had exactly this: two sessions both called
        // `job-hunter-mac-mini`, both alive, and every roster it served came
        // back empty.
        //
        // So a shared name is disambiguated rather than refused, and only when
        // it is actually shared — a name belonging to one session is untouched,
        // which keeps the ordinary case free of noise and keeps an orb's
        // identity stable for as long as it is unambiguous.
        //
        // Pure, and returning the *name to publish* beside the session, because
        // the two are no longer the same thing.
        internal static List<(string Name, (string SessionId, SessionStatus Status)? Resolved)> Offer(
            IReadOnlyList<string> wanted,
            IReadOnlyList<AgentRoster.Entry> agents,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var offered = new List<(string, (string, SessionStatus)?)>();

            foreach (var name in wanted.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var candidates = Candidates(name, agents, sessions);

                if (candidates.Count == 0)
                {
                    offered.Add((name, null));
                    continue;
                }

                if (candidates.Count == 1)
                {
                    offered.Add((name, candidates[0]));
                    continue;
                }

                foreach (var candidate in candidates)
                    offered.Add((Qualified(name, candidate.SessionId), candidate));
            }

            return offered;
        }

        // A name with enough of the session id to tell two apart.
        //
        // Six characters, which is what git shows and for the same reason: long
        // enough to be unique in practice, short enough to read on an orb. The
        // separator is one a session name cannot contain, so splitting it back
        // apart is unambiguous.
        internal const char QualifierMark = '#';

        internal static string Qualified(string name, string sessionId) =>
            sessionId.Length >= 6 ? name + QualifierMark + sessionId[..6] : name;

        // Whether an agent row is this session: by id, or by the process id the
        // registry and the status file both carry. Pulled out of Candidates
        // (CB-300) so the gap analysis asks the very same question rather than
        // a paraphrase of it.
        internal static bool RowMatches(
            AgentRoster.Entry row,
            (string SessionId, SessionStatus Status) session) =>
            string.Equals(row.SessionId, session.SessionId, StringComparison.OrdinalIgnoreCase)
            || (row.Pid > 0 && row.Pid == session.Status.SessionPid);

        // The sessions a name could mean, in the order the roster lists them.
        internal static List<(string SessionId, SessionStatus Status)> Candidates(
            string name,
            IReadOnlyList<AgentRoster.Entry> agents,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            var bare = Unqualified(name, out var wantedId);

            var named = agents
                .Where(a => a.Name.Equals(bare, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (named.Count == 0) return new List<(string, SessionStatus)>();

            var found = new List<(string SessionId, SessionStatus Status)>();

            foreach (var session in sessions)
            {
                var matches = named.Any(a => RowMatches(a, session));

                if (!matches) continue;

                // A qualified name means exactly one of them.
                if (wantedId is not null
                    && !session.SessionId.StartsWith(wantedId, StringComparison.OrdinalIgnoreCase))
                    continue;

                found.Add(session);
            }

            return found;
        }

        // Splits a published name back into the name the far machine knows and
        // the session it was pointing at, if it carried one.
        internal static string Unqualified(string name, out string? sessionIdPrefix)
        {
            var mark = name.LastIndexOf(QualifierMark);

            if (mark <= 0 || mark == name.Length - 1)
            {
                sessionIdPrefix = null;
                return name;
            }

            sessionIdPrefix = name[(mark + 1)..];
            return name[..mark];
        }

        // Which local session a name refers to, across every account.
        //
        // **This used to defer to AgentRoster.Resolve, which refuses a name two
        // entries share — and that refusal is right for one account and wrong
        // the moment rosters from several are merged.** Within one account, two
        // sessions called the same thing genuinely are ambiguous and guessing
        // between them would type into the wrong terminal. Across accounts they
        // are usually the *same person's* two logins on one machine, and one of
        // them is the session Buddy actually holds a status file for. Refusing
        // there throws away the only answer there was.
        //
        // Measured, not imagined: the mini has `job-hunter-mac-mini` under both
        // `.claude` and `.claude-board`, with different session ids. Every
        // roster it sent came back empty, and the machine that asked showed no
        // orbs at all, with nothing in either log saying why until this ticket
        // added the line that named the dropped session.
        //
        // Still refuses when it is genuinely ambiguous — two *different* live
        // sessions both answering to one name is the case the original rule was
        // protecting, and it is still protected. What changed is that "one
        // candidate, one match" is now an answer rather than a tie.
        //
        // Pure, so both arms are a test rather than two machines and a log.
        internal static (string SessionId, SessionStatus Status)? Pick(
            string name,
            IReadOnlyList<AgentRoster.Entry> agents,
            IReadOnlyList<(string SessionId, SessionStatus Status)> sessions)
        {
            // Shares its candidate list with the roster, so a name the roster
            // published is a name this can resolve. That was the missing half:
            // a qualified name reaching a fetch would otherwise match no agent
            // at all and read as a session that had vanished.
            var matched = Candidates(name, agents, sessions);

            return matched.Count == 1 ? matched[0] : null;
        }

        // --- reading a transcript --------------------------------------------

        private async Task FetchAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var name = frame.Text("n");
            if (name is null)
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoSession, "no name").ConfigureAwait(false);
                return;
            }

            var resolved = Resolve(name, _seams.Agents(), _seams.LocalSessions());
            if (resolved is null)
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoSession, name).ConfigureAwait(false);
                return;
            }

            var status = resolved.Value.Status;
            if (string.IsNullOrEmpty(status.TranscriptPath))
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoTranscript, name).ConfigureAwait(false);
                return;
            }

            var cli = MirrorProtocol.CliFor(status.Source);
            var tail = string.Equals(frame.Get("w"), "tail", StringComparison.Ordinal);

            Window window;
            try
            {
                var pictures = _seams.ChatPictures?.Begin(status.Cwd);
                window = ReadFor(status.TranscriptPath, tail, frame.Num("from", 0), frame.Num("to", 0), cli, pictures is null ? null : pictures.IdFor);

                // Before the turns go out, so the near side's MEDIA for an id finds it.
                window = Offer(window, pictures);
            }
            catch
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoTranscript, name).ConfigureAwait(false);
                return;
            }

            // A watch on this session starts where its opening read ended, so
            // the two cannot overlap or leave a gap between them.
            if (tail) SetWatchOffset(fromPeer, name, window.To);

            var fields = new Dictionary<string, string>
            {
                ["wfrom"] = window.From.ToString(),
                ["wto"] = window.To.ToString(),
                ["flen"] = window.Length.ToString(),
                ["gen"] = GenFor(name).ToString()
            };

            await SendTransferAsync(
                fromPeer, frame.Id, MirrorProtocol.EncodeTurns(window.Turns), fields, sub: null)
                .ConfigureAwait(false);
        }

        // Sent holds each turn with whether the parser made it as a picture turn (CB-552), which the window's
        // sizing and the picture store's bound read and which never crosses the link; Turns is what does.
        private readonly struct Window
        {
            public Window(List<MirrorProtocol.SentTurn> sent, long from, long to, long length)
            {
                Sent = sent;
                Turns = sent.Select(t => t.Turn).ToList();
                From = from;
                To = to;
                Length = length;
            }

            public List<MirrorProtocol.SentTurn> Sent { get; }
            public List<MirrorProtocol.MirrorTurn> Turns { get; }
            public long From { get; }
            public long To { get; }
            public long Length { get; }

            // Conversation, by the parsers' marker: a picture turn's text is its file name, so text cannot say.
            public int Conversation => Sent.Count(t => !t.IsPicture);

            public Window With(List<MirrorProtocol.SentTurn> sent) => new(sent, From, To, Length);
        }

        // The window as it goes out: no more pictures than the store holds, and those offered before it is sent.
        private static Window Offer(Window window, PeerChatPictures.Batch? pictures)
        {
            if (pictures is null) return window;
            var fitted = window.With(pictures.Fit(window.Sent));
            pictures.OfferUsed(fitted.Turns);
            return fitted;
        }

        private static Window ReadFor(string path, bool tail, long from, long to, string cli, Func<ChatTurn, string?>? pictureId = null)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = fs.Length;

            if (tail) return ReadTailThatFits(fs, length, cli, pictureId);

            from = Math.Max(0, from);
            to = Math.Min(to <= 0 ? length : to, length);

            var read = ReadRange(fs, from, to, alignStart: true);
            return new Window(
                MirrorProtocol.MirroredTurnsFrom(read.Lines, cli, pictureId), read.From, read.To, length);
        }

        // The newest slice of a transcript that still fits in one chunk.
        //
        // A first paint has to arrive, and on this wire a chunk costs a model
        // turn — close to two minutes on the relay this was measured on. Two
        // chunks is therefore a four-minute first paint against a request
        // timeout of three, which is not a slow panel but an empty one: the
        // reply cannot exist before the request expires. CB-46 is that bug, and
        // the panel it was found on had shown nothing for hours.
        //
        // Measured rather than asserted, because a byte count cannot predict
        // this. What matters is how large the *encoded, compressed turns* are,
        // and the ratio between raw transcript bytes and that is wildly
        // variable: a chatty session compresses twenty to one, a session full of
        // hashes or base64 barely at all, and how many turns a byte range even
        // contains depends on how long its rows are. So this shrinks the window
        // and asks the real encoder, rather than picking a constant and hoping.
        //
        // Halving from the newest end, so what survives is always the most
        // recent conversation — the part somebody opening a panel is looking
        // for. Paging back supplies the rest on demand.
        //
        // The floor matters as much as the loop. A single turn can be bigger
        // than a chunk all by itself, and there is no window size that makes it
        // fit; when halving stops helping, the window is sent as-is and arrives
        // over several chunks. That is slow but correct, and it is why the
        // client's timeout extends while chunks are still coming rather than
        // being a flat deadline — the two changes are halves of one fix.
        private static Window ReadTailThatFits(FileStream fs, long length, string cli, Func<ChatTurn, string?>? pictureId = null)
        {
            var span = (long)MirrorProtocol.InitialBytes;
            var best = ReadTail(fs, length, span, cli, pictureId);

            // The binding constraint is the chunk, not the byte count, and the
            // two are only loosely related — so the window is searched for
            // rather than calculated, in whichever direction the first guess was
            // wrong.
            return FitsOneChunk(best.Turns)
                ? Grow(fs, length, span, best, cli, pictureId)
                : Shrink(fs, length, span, best, cli, pictureId);
        }

        // Bigger while it still fits, because a bigger window is more
        // conversation and the panel should show as much as one chunk can carry.
        //
        // This is not greed, it is the noise case. Most of a transcript is rows
        // no panel ever shows — tool results, and file-history snapshots that
        // run to hundreds of kilobytes each — and those contribute no turns, so
        // they contribute no payload either. A window that lands inside one is
        // spent entirely on something invisible: a fixed 128KB tail on a
        // transcript whose newest 200KB is a single snapshot row paints one
        // message where it could have painted the whole conversation. Growing
        // past such a row is free in the only currency that matters here.
        private static Window Grow(FileStream fs, long length, long span, Window best, string cli, Func<ChatTurn, string?>? pictureId)
        {
            // **Stops when it has enough conversation, not when it stops
            // fitting — and the difference is 27 seconds per panel open.**
            //
            // The old condition was "grow while it still fits one chunk", which
            // terminated quickly only because a chunk was 6KB. A chunk is now
            // the whole 32MB message, so everything fits and this doubled all
            // the way to MaxTailBytes every time — six passes, each re-reading
            // and re-gzipping up to eight megabytes. Measured at 27s on a
            // transcript that does not compress, which is a panel that looks
            // hung.
            //
            // The reason for growing at all survives intact and is the noise
            // case: most of a transcript is rows no panel shows — tool results,
            // file-history snapshots running to hundreds of kilobytes — and a
            // window landing inside one is spent entirely on something
            // invisible. So it grows while the window is *short of
            // conversation*, which is what that fault actually looks like, and
            // stops as soon as it has some. On an ordinary transcript the first
            // read already has plenty and this does nothing at all.
            // CB-552: the rule is ChatTailWindow's, shared with the local panel's first load, and it counts
            // conversation, not picture turns: a reply naming ten pictures is one turn, and counted whole a
            // picture-heavy session opened remotely on about two replies (measured on the mini: 46 turns, 41 of
            // them pictures). Still bounded by what the wire can carry, which can no longer bind in practice and
            // keeps the guarantee true if the ceiling ever moves.
            return ChatTailWindow.Grow(
                span, best,
                read: next => ReadTail(fs, length, next, cli, pictureId),
                from: w => w.From,
                conversation: w => w.Conversation,
                fits: w => FitsOneChunk(w.Turns));
        }

        // Enough to fill a panel and give somebody something to scroll, without
        // reaching for a whole conversation nobody asked for. Paging back
        // supplies the rest on demand, which is what paging is for.
        internal const int EnoughTurnsToOpenOn = ChatTailWindow.EnoughTurnsToOpenOn;

        // Smaller until it fits, halving from the newest end so what survives is
        // always the most recent conversation — the part somebody opening a
        // panel is looking for. Paging back supplies the rest on demand.
        private static Window Shrink(FileStream fs, long length, long span, Window best, string cli, Func<ChatTurn, string?>? pictureId)
        {
            while (!FitsOneChunk(best.Turns))
            {
                span /= 2;

                // Nothing left to give up. Either the newest single row is
                // larger than a chunk all by itself — no window size makes that
                // fit — or the file is smaller than the floor and shrinking
                // further would start returning nothing at all. An empty panel
                // is the failure being fixed, not an acceptable way to fix it,
                // so the oversized window is sent and arrives over several
                // chunks: slow, but correct, and the client's timeout extends
                // while chunks are still coming precisely so this case lands.
                if (span < MinTailBytes) break;

                var smaller = ReadTail(fs, length, span, cli, pictureId);

                // A smaller byte window that yields no turns has cut into the
                // middle of the newest row. Keep the larger one: too slow beats
                // nothing to show.
                if (smaller.Turns.Count == 0) break;

                best = smaller;
            }

            return best;
        }

        // A ceiling on the search rather than on the answer: each step re-reads
        // and re-parses, and past a few megabytes that is real CPU spent to
        // discover something a chunk was never going to hold anyway.
        // Internal so a paging test can size its fixture against the real cap.
        // It used to be sized against the chunk instead, which worked only while
        // a chunk was small — see the note in MirrorRoundTripTests.
        internal const int MaxTailBytes = (int)ChatTailWindow.MaxTailBytes;

        // Below this a window stops being a conversation. Four kilobytes is a
        // handful of turns, and if that still does not fit one chunk then no
        // window will, so the loop stops rather than shrinking towards zero.
        private const int MinTailBytes = 4 * 1024;

        private static Window ReadTail(FileStream fs, long length, long span, string cli, Func<ChatTurn, string?>? pictureId)
        {
            var read = ReadRange(fs, Math.Max(0, length - span), length, alignStart: true);

            return new Window(
                MirrorProtocol.MirroredTurnsFrom(read.Lines, cli, pictureId), read.From, read.To, length);
        }

        // Asked of the same encoder and splitter that will carry it, because a
        // prediction of that answer is exactly the thing that has been wrong.
        internal static bool FitsOneChunk(List<MirrorProtocol.MirrorTurn> turns) =>
            MirrorProtocol.Split(MirrorProtocol.EncodeTurns(turns)).Count <= 1;

        // A byte range as whole lines, and the two offsets that bound what was
        // actually read.
        //
        // **`alignStart` is the whole subtlety here, and getting it wrong drops
        // messages silently.** There are two different reads in this file and
        // they need opposite answers:
        //
        //  * An opening window or a page of backlog starts at a *computed*
        //    offset — "half a megabyte back from the end" — which almost
        //    certainly lands in the middle of a row. That partial row has to go,
        //    and `From` reports where the first whole row actually began, so the
        //    next page back stops there rather than reading it twice.
        //
        //  * Following a live transcript starts where the last read *finished*,
        //    which is exactly a row boundary. Dropping the first line there
        //    throws away a complete row — and it is always the newest one, so
        //    every single update loses its first message and nothing about the
        //    panel looks wrong. Caught by a test that appended one line and
        //    watched nothing arrive.
        //
        // The end is aligned in both cases: a transcript is being written to
        // while it is read, so the last line in a window is routinely a row the
        // writer has not finished. `To` reports the end of the last *complete*
        // row, which is where the next read must resume.
        //
        // The step-over rule is ported from LocalCliChatSession unchanged: a
        // window that lands entirely inside one row — which a megabyte-long
        // file-history snapshot manages — reports `from` rather than `to`, so
        // paging steps over it instead of asking for the same megabyte forever.
        internal static (List<string> Lines, long From, long To) ReadRange(
            FileStream fs, long from, long to, bool alignStart)
        {
            if (to <= from) return (new List<string>(), from, from);

            fs.Seek(from, SeekOrigin.Begin);
            var buffer = new byte[to - from];
            fs.ReadExactly(buffer);

            var start = 0;
            if (alignStart && from > 0)
            {
                var nl = Array.IndexOf(buffer, (byte)'\n');
                if (nl < 0) return (new List<string>(), from, from);

                start = nl + 1;
            }

            var last = Array.LastIndexOf(buffer, (byte)'\n');
            if (last < start) return (new List<string>(), from + start, from + start);

            var text = Encoding.UTF8.GetString(buffer, start, last + 1 - start);

            return (
                text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList(),
                from + start,
                from + last + 1);
        }

        // --- watching ---------------------------------------------------------

        private async Task WatchAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var name = frame.Text("n");
            if (name is null) return;

            var resolved = Resolve(name, _seams.Agents(), _seams.LocalSessions());
            if (resolved is null)
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNoSession, name).ConfigureAwait(false);
                return;
            }

            var ttl = frame.Num("ttl", MirrorProtocol.WatchTtlSeconds);
            if (ttl <= 0 || ttl > MirrorProtocol.WatchTtlSeconds) ttl = MirrorProtocol.WatchTtlSeconds;

            var from = frame.Num("from", -1);

            lock (_gate)
            {
                // Keyed by the watch's own id so renewing one is an update
                // rather than a second subscription — a panel left open for an
                // afternoon renews every ninety seconds, and thirty stacked
                // subscriptions would send the same delta thirty times.
                _watches[frame.Id] = new Subscription
                {
                    Watcher = fromPeer,
                    Name = name,
                    Id = frame.Id,
                    Cli = MirrorProtocol.CliFor(resolved.Value.Status.Source),
                    Offset = from >= 0 ? from : PendingOffset(fromPeer, name),
                    Gen = GenFor(name),
                        Expires = Now().AddSeconds(ttl)
                };
            }

            await SendAsync(fromPeer, MirrorProtocol.BuildFrame(
                MirrorProtocol.Ok, frame.Id)).ConfigureAwait(false);
        }

        // Where a watch should start when the client didn't say: exactly where
        // its opening read finished.
        private readonly Dictionary<string, long> _pendingOffsets = new(StringComparer.OrdinalIgnoreCase);

        private void SetWatchOffset(string watcher, string name, long offset)
        {
            lock (_gate) _pendingOffsets[watcher + "\0" + name] = offset;
        }

        private long PendingOffset(string watcher, string name)
        {
            lock (_gate)
            {
                return _pendingOffsets.TryGetValue(watcher + "\0" + name, out var at) ? at : 0;
            }
        }

        // Which incarnation of a transcript we are reading.
        //
        // /clear starts a new file, and Claude Code can rewrite one wholesale.
        // Without something to say so, a client holding a byte offset into the
        // old file would go on asking for a position that now means something
        // else entirely. Bumping a counter lets it throw away what it has and
        // re-anchor, which is the only correct answer.
        private readonly Dictionary<string, long> _gens = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _lengths = new(StringComparer.OrdinalIgnoreCase);

        private long GenFor(string name)
        {
            lock (_gate) return _gens.TryGetValue(name, out var gen) ? gen : 0;
        }

        // Anything new on any watched session. Called on a timer by
        // RemoteControlSessions — a local file read, so it costs nothing and can
        // run far more often than anything that spends a model turn.
        public async Task TickAsync()
        {
            await MuseTickAsync().ConfigureAwait(false);

            List<Subscription> due;
            var now = Now();

            lock (_gate)
            {
                foreach (var expired in _watches.Where(w => w.Value.Expires <= now).Select(w => w.Key).ToList())
                    _watches.Remove(expired);

                due = _watches.Values.ToList();
            }

            if (due.Count == 0) return;

            var agents = _seams.Agents();
            var sessions = _seams.LocalSessions();

            foreach (var watch in due)
            {
                var resolved = Resolve(watch.Name, agents, sessions);
                if (resolved is null) continue;

                var path = resolved.Value.Status.TranscriptPath;
                if (string.IsNullOrEmpty(path)) continue;

                Window window;
                long gen;

                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var length = fs.Length;

                    lock (_gate)
                    {
                        // Shorter than where this watch was reading means the
                        // file was replaced under it.
                        if (length < watch.Offset)
                        {
                            _gens[watch.Name] = GenFor(watch.Name) + 1;
                            watch.Offset = 0;
                        }

                        _lengths[watch.Name] = length;
                        gen = GenFor(watch.Name);
                    }

                    if (length <= watch.Offset) continue;

                    // alignStart false: this offset is where the last read
                    // finished, so it is already a row boundary and the first
                    // line here is a whole row. See ReadRange.
                    var read = ReadRange(fs, watch.Offset, length, alignStart: false);

                    var pictures = _seams.ChatPictures?.Begin(resolved.Value.Status.Cwd);
                    window = Offer(new Window(
                        MirrorProtocol.MirroredTurnsFrom(read.Lines, watch.Cli, pictures is null ? null : pictures.IdFor),
                        read.From, read.To, length), pictures);

                    // Only over the complete rows. A row the writer had not
                    // finished is left for the next tick rather than half-sent
                    // and then skipped.
                    watch.Offset = read.To;
                }
                catch
                {
                    // Mid-write, or gone. The next tick tries again.
                    continue;
                }

                // Nothing displayable in the new bytes — a stretch of tool
                // results, which is most of a transcript. The offset still
                // moved, so this is silence rather than a gap.
                if (window.Turns.Count == 0) continue;

                var fields = new Dictionary<string, string>
                {
                    ["wfrom"] = window.From.ToString(),
                    ["wto"] = window.To.ToString(),
                    ["flen"] = window.Length.ToString(),
                    ["gen"] = gen.ToString()
                };

                await SendTransferAsync(
                    watch.Watcher, MirrorProtocol.NewId(),
                    MirrorProtocol.EncodeTurns(window.Turns), fields, sub: watch.Id)
                    .ConfigureAwait(false);
            }
        }

        // --- typing ------------------------------------------------------------

        private async Task InputAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            // An unverified payload is refused before anything is resolved. This
            // one is not a display concern: typing text that arrived corrupted
            // into somebody's terminal is the worst thing in this file.
            if (!frame.PayloadVerified || frame.Payload is null)
            {
                await InputErrAsync(fromPeer, frame, "?", MirrorProtocol.ErrBadHash, "input failed its hash")
                    .ConfigureAwait(false);
                return;
            }

            // Decoded here rather than beside TypeInto below, where this used
            // to live: the messaging path below needs the same text, and it
            // is tried before CanType is even asked.
            var text = Encoding.UTF8.GetString(frame.Payload);

            var name = frame.Text("n");
            if (name is null)
            {
                await InputErrAsync(fromPeer, frame, "?", MirrorProtocol.ErrNoSession, "no name").ConfigureAwait(false);
                return;
            }

            var resolved = Resolve(name, _seams.Agents(), _seams.LocalSessions());
            if (resolved is null)
            {
                await InputErrAsync(fromPeer, frame, name, MirrorProtocol.ErrNoSession, name).ConfigureAwait(false);
                return;
            }

            var status = resolved.Value.Status;

            // This machine's own setting, not the asker's. See the class note.
            if (!_seams.ReplyEnabled(status.Source))
            {
                await InputErrAsync(fromPeer, frame, name, MirrorProtocol.ErrReplyOff, name).ConfigureAwait(false);
                return;
            }

            // CB-306: a slash line is resolved HERE, on the machine that owns
            // the session, because only this machine knows its channel.
            //
            // Not awaited (CB-306's product-readiness round): a control request
            // now waits up to five seconds for the far CLI's answer, and this
            // runs on the frame loop, which must not stall a HELLO or a watch
            // for that long. The reply carries the frame's id, so it can go
            // whenever it is ready; SlashAsync catches its own failures.
            // CB-404: a run change is resolved here too, and detached for the same
            // reason: a control request waits on the far CLI's answer.
            if (frame.Get(MirrorRun.Field) is { } runField)
            {
                RunInFlight = Task.Run(() => SetRunAsync(fromPeer, frame, status, runField, text));
                return;
            }

            if (frame.Num(MirrorProtocol.SlashField) == 1)
            {
                SlashInFlight = Task.Run(() => SlashAsync(fromPeer, frame, status, text));
                return;
            }

            if (!_seams.CanType(status))
            {
                // No pane to type into is no longer the end of it. A
                // background or agent-mode job never has a terminal at all,
                // and CB-105 gives it a second route: this machine's own
                // SessionMessenger hands the text to that session's own IPC
                // socket instead.
                //
                // Tried only when the seam is actually wired — CanDeliver and
                // Deliver default to null, and a harness or a build that
                // predates this feature must behave exactly as it always
                // has: straight to ErrNoPane, with nothing about this branch
                // observable. That back-compat guarantee is what
                // MirrorRoundTripTests.TypingIsRefusedWhenThereIsNoPaneToTypeInto
                // pins.
                if (_seams.CanDeliver?.Invoke(status) == true)
                {
                    DeliveryReceipt receipt;
                    try { receipt = await _seams.Deliver!(status, text).ConfigureAwait(false); }
                    catch
                    {
                        // The seam threw rather than answering — a registry
                        // scan mid-write, a socket that raised instead of
                        // just refusing. Read the same as SocketRefused:
                        // nothing reached the far side either way, and the
                        // caller sees a clean error rather than a connection
                        // torn down by an unhandled exception.
                        receipt = new DeliveryReceipt(DeliveryResult.SocketRefused, null);
                    }

                    if (receipt.Result == DeliveryResult.Accepted)
                    {
                        var okFields = new Dictionary<string, string> { ["via"] = MirrorProtocol.ViaMessage };
                        if (!string.IsNullOrEmpty(receipt.AgentStatus)) okFields["agent"] = receipt.AgentStatus;

                        InputLog("input", $"n={name} -> ok via={MirrorProtocol.ViaMessage}");

                        await SendAsync(fromPeer, MirrorProtocol.BuildFrame(
                            MirrorProtocol.Ok, frame.Id, okFields)).ConfigureAwait(false);
                        return;
                    }

                    var code = receipt.Result == DeliveryResult.NoRegistryEntry
                        ? MirrorProtocol.ErrNotRegistered
                        : MirrorProtocol.ErrDeliverFailed;

                    await InputErrAsync(fromPeer, frame, name, code, name).ConfigureAwait(false);
                    return;
                }

                await InputErrAsync(fromPeer, frame, name, MirrorProtocol.ErrNoPane, name).ConfigureAwait(false);
                return;
            }

            // CB-307 addendum: past the gate, or not at all. A refusal is its
            // own code with the reason as msg, logged with the reason and
            // never the text.
            (bool Typed, string? Refusal, string? Diagnostic) attempt;
            try { attempt = await GuardedTypeAsync(status, text, name).ConfigureAwait(false); }
            catch { attempt = (false, null, null); }

            if (attempt.Refusal is { } why)
            {
                InputLog("input", $"n={name} -> err code={MirrorProtocol.ErrNotAtPrompt} why={why}"
                    + (attempt.Diagnostic is { } diag ? " " + diag : ""));
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrNotAtPrompt, why).ConfigureAwait(false);
                return;
            }

            var typed = attempt.Typed;

            InputLog("input", typed
                ? $"n={name} -> ok via={MirrorProtocol.ViaTyped}"
                : $"n={name} -> err code={MirrorProtocol.ErrTypeFailed}");

            await SendAsync(fromPeer, typed
                ? MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id)
                : MirrorProtocol.BuildFrame(MirrorProtocol.Err, frame.Id, new Dictionary<string, string>
                {
                    // Not ErrNoPane. A route was found and it refused — see
                    // that constant's comment for why saying "there is nowhere
                    // to type" here is a wrong answer that reads like a right
                    // one.
                    ["code"] = MirrorProtocol.ErrTypeFailed,
                    ["msg"] = MirrorProtocol.Encode("the terminal refused the text")
                })).ConfigureAwait(false);
        }

        // CB-306: what happened to a chat send, by session name and never by
        // its text. The text is somebody's message; the outcome is the part a
        // log can safely say, and it is what was missing when a send vanished.
        private Task InputErrAsync(
            string fromPeer, MirrorProtocol.MirrorFrame frame, string name, string code, string detail)
        {
            InputLog("input", $"n={name} -> err code={code}");
            return ErrAsync(fromPeer, frame.Id, code, detail);
        }

        // The sink for outcome lines; MirrorLog.Say in the app, a capture in a
        // test. Same arrangement as GapLog above.
        internal Action<string, string> InputLog { get; set; } = (what, detail) => MirrorLog.Say(what, detail);

        // A slash INPUT. Answered with OK and a `via` saying how it ran, or
        // `refused` with a `why` — refusal is a normal answer to a slash line,
        // not an error, so it is not an ERR frame (those are for a request that
        // could not be served at all).
        private async Task SlashAsync(
            string fromPeer, MirrorProtocol.MirrorFrame frame, SessionStatus status, string line)
        {
            SlashOutcome outcome;
            try
            {
                outcome = _seams.RunSlash is { } run
                    ? await run(status, line).ConfigureAwait(false)
                    : await RunSlashByDefaultAsync(status, line).ConfigureAwait(false);
            }
            catch
            {
                outcome = new SlashOutcome(MirrorProtocol.ViaRefused, "that machine failed while running it");
            }

            InputLog("input", $"n={frame.Text("n")} -> ok via={outcome.Via}");

            var fields = new Dictionary<string, string> { ["via"] = outcome.Via };
            if (outcome.Via == MirrorProtocol.ViaRefused)
                fields["why"] = MirrorProtocol.Encode(outcome.Reason ?? "it can't run there");
            if (outcome.Via == MirrorProtocol.ViaControl && outcome.Verdict is { } verdict)
                fields[MirrorProtocol.VerdictField] = verdict;

            // Detached from the frame loop now, so a throw here would surface
            // nowhere — but SendAsync already catches everything the transport
            // throws and answers false, and the near side times out and says so.
            await SendAsync(fromPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id, fields))
                .ConfigureAwait(false);
        }

        // The last detached slash run, so a test can wait on it instead of
        // sleeping. Nothing in production reads it.
        internal Task SlashInFlight { get; private set; } = Task.CompletedTask;

        // CB-404: what a session's `run` roster field says, or null for none. A
        // host that throws costs that session its field, never the roster.
        private PeerRun? RunFor(SessionStatus status)
        {
            if (_seams.RunControls is not { } run) return null;
            try { return run.Read(status) is { } state ? MirrorRun.From(state) : null; }
            catch (Exception e)
            {
                QuietLog($"run-read:{e.GetType().Name}", $"run read threw {e.GetType().Name}");
                return null;
            }
        }

        // CB-404: a `run` INPUT, held to the rules a phone's set_run is: the
        // shape (field name, ID grammar), then the field's state as last read
        // (off or another change running, then a value outside its choices), then the
        // route.
        // Answered OK with via=set, or via=refused with why and kind; never ERR,
        // which is for a request that could not be served at all.
        private async Task SetRunAsync(string fromPeer, MirrorProtocol.MirrorFrame frame, SessionStatus status,
            string field, string value)
        {
            (string Code, string? Why)? answer;
            string? note = null;
            if (!RunFrames.FieldOk(field) || !RunFrames.IdOk(value))
                answer = (RunFrames.BadValue, "that can't be passed to the CLI");
            else if (_seams.RunControls is not { } run || run.Read(status) is not { } state)
                answer = (RunFrames.Unavailable, RelayRemote.NoRunControlsWhy);
            else if (RunFrames.Refusal(state, field, value, run.IsRunning(status)) is { } refused)
                answer = refused;
            else
            {
                RunSetResult result;
                try { result = await run.SetAsync(status, field, value).ConfigureAwait(false); }
                catch { result = new(RunSetKind.Failed, "that machine failed while changing it"); }
                answer = result.Kind == RunSetKind.Sent ? null : RunFrames.Answer(result);
                if (result.Kind == RunSetKind.Sent) note = result.Why;
            }

            var fields = MirrorRun.ReplyFields(answer?.Code, answer?.Why, note);
            // The code a refusal carried, never its sentence or the value: what a
            // hand check needs to tell busy from bad_value from a failed route.
            InputLog("input", $"n={frame.Text("n")} -> ok via={fields["via"]} run={field}"
                + (answer is { } a ? $" code={a.Code}" : ""));
            await SendAsync(fromPeer, MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id, fields)).ConfigureAwait(false);
        }

        // The last detached run change, for tests, as SlashInFlight is.
        internal Task RunInFlight { get; private set; } = Task.CompletedTask;

        // No runner wired: type it where there is a pane, refuse where there is
        // not. The same split Offered makes for the roster, so what was offered
        // is what runs.
        private async Task<SlashOutcome> RunSlashByDefaultAsync(SessionStatus status, string line)
        {
            if (!_seams.CanType(status))
                return new SlashOutcome(MirrorProtocol.ViaRefused, SlashRouting.PeerSocketReason);

            var (typed, refusal, _) = await GuardedTypeAsync(status, line, "slash").ConfigureAwait(false);
            if (refusal is not null)
                return new SlashOutcome(MirrorProtocol.ViaRefused, TypingGate.NotAtPromptReason(refusal));

            return typed
                ? new SlashOutcome(MirrorProtocol.ViaTyped, null)
                : new SlashOutcome(MirrorProtocol.ViaRefused, "the terminal refused the text");
        }

        // The only way this server types: TypingGate first, with this
        // server's seams as its reads.
        private Task<(bool Typed, string? Refusal, string? Diagnostic)> GuardedTypeAsync(
            SessionStatus status, string text, string who) =>
            TypingGate.GuardedTypeAsync(status, text, _seams.TypeInto,
                _seams.RecordStatus, _seams.CapturePane, _seams.CanReadPane, _seams.Shadow, InputLog, who, _seams.GateDelay, _seams.Probe, Ask);

        // --- sending ------------------------------------------------------------

        private async Task ResendAsync(string fromPeer, MirrorProtocol.MirrorFrame frame)
        {
            var seq = (int)frame.Num("seq", -1);

            Transfer? transfer;
            lock (_gate) _transfers.TryGetValue(frame.Id, out transfer);

            if (transfer is null || seq < 0 || seq >= transfer.Pieces.Count)
            {
                await ErrAsync(fromPeer, frame.Id, MirrorProtocol.ErrBadHash, "nothing to resend")
                    .ConfigureAwait(false);
                return;
            }

            await SendAsync(fromPeer, Piece(frame.Id, transfer, seq)).ConfigureAwait(false);
        }

        // Splits a payload, remembers the pieces, and sends them in order.
        private async Task SendTransferAsync(
            string toPeer, string id, byte[] payload,
            Dictionary<string, string> fields, string? sub,
            int chunkBytes = MirrorProtocol.ChunkBytes, bool retain = true, Action? beforeLast = null)
        {
            var pieces = MirrorProtocol.Split(payload, chunkBytes);

            var transfer = new Transfer
            {
                Watcher = toPeer,
                Pieces = pieces,
                Fields = fields,
                WholeHash = MirrorProtocol.Hash(payload)
            };

            if (sub is not null) transfer.Fields["sub"] = sub;

            // Not kept for RESEND when the caller says so (CB-363): eight
            // retained 50 MB files would pin 400 MB for the sake of a hash
            // failure TLS all but rules out. A RESEND for one is answered
            // bad-hash, and the near side asks for the file again.
            if (retain)
            {
                lock (_gate)
                {
                    _transfers[id] = transfer;
                    _transferOrder.Enqueue(id);

                    while (_transferOrder.Count > KeepTransfers)
                        _transfers.Remove(_transferOrder.Dequeue());
                }
            }

            for (var seq = 0; seq < pieces.Count; seq++)
            {
                // Just before the piece that ends the transfer, so the peer's slot
                // is free by the time it can act on the answer.
                //
                // The memory bound this leaves is at most TWO multi-piece transfers'
                // buffers per peer, not one, plus single-piece answers queued
                // behind a stalled send.
                //
                // Until this last send returns, this transfer still holds its
                // payload and the Split copies of it, and a new request may by then
                // have taken the slot and be reading its own file. A connection's
                // sends go through one writer (PeerLink's per-peer Writing
                // semaphore), so a newer MULTI-piece transfer's first frame queues
                // behind this last send, and it only reaches its own release -
                // before ITS last piece - once this send has returned and these
                // buffers can go.
                //
                // That does not hold for an answer that is a single frame: a
                // refusal, same, or a file small enough to be one piece releases
                // before its only frame, and that frame is the one queued. So while
                // this send is stalled any number of single-piece answers, each no
                // larger than one chunk, can queue behind it. They are bounded by the
                // per-peer rate bucket checked in FileAsync before the slot is taken,
                // and each request has to arrive over this same connection. Releasing
                // a single-piece answer after its send would tighten that and reopen
                // the race this release exists to close, so it is left as is.
                if (seq == pieces.Count - 1) beforeLast?.Invoke();

                if (!await SendAsync(toPeer, Piece(id, transfer, seq)).ConfigureAwait(false))
                {
                    // The relay refused or timed out. Stopping is right: the
                    // client will time the transfer out and can ask again, and
                    // pushing the rest would spend turns filling in a transfer
                    // nobody can complete.
                    return;
                }
            }
        }

        private static string Piece(string id, Transfer transfer, int seq)
        {
            var fields = new Dictionary<string, string>(transfer.Fields, StringComparer.Ordinal)
            {
                ["seq"] = seq.ToString(),
                ["of"] = transfer.Pieces.Count.ToString()
            };

            // The digest of the whole rides on the last piece, where it is the
            // signal that there is nothing further to wait for as well as the
            // final check.
            if (seq == transfer.Pieces.Count - 1) fields["H"] = transfer.WholeHash;

            return MirrorProtocol.BuildFrame(MirrorProtocol.Chunk, id, fields, transfer.Pieces[seq]);
        }

        private Task ErrAsync(string toPeer, string id, string code, string detail) =>
            SendAsync(toPeer, MirrorProtocol.BuildFrame(
                MirrorProtocol.Err, id, new Dictionary<string, string>
                {
                    ["code"] = code,
                    ["msg"] = MirrorProtocol.Encode(detail)
                }));

        // Excluded from coverage: exists to be the try/catch around the relay.
        // A relay that has gone away throws rather than answering, and this side
        // simply stops talking to a peer it cannot reach — there is nobody to
        // tell, which is what separates this from the client's version, where
        // there is a panel waiting.
        //
        // That behaviour is asserted in MirrorRoundTripTests through a courier
        // that throws; what is not measured is only the swallow itself.
        [ExcludeFromCodeCoverage]
        private async Task<bool> SendAsync(string toPeer, string frame)
        {
            try { return await _seams.SendFrame(toPeer, frame).ConfigureAwait(false); }
            catch { return false; }
        }

        public string Account => _account;

        // True while anything is being watched, which is what tells
        // RemoteControlSessions to keep draining the relay quickly.
        public bool Busy
        {
            get { lock (_gate) return _watches.Count > 0 || _museHolds.Count > 0; }
        }
    }
}
