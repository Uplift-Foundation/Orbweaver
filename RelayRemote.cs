using System.Diagnostics;

namespace Orbweaver
{
    // Where a phone's v4 requests are carried out (CB-316): watch / unwatch,
    // input, launch. RelayLink decides what a frame says and seals what goes
    // back; this decides what happens on the desk, through seams, so every arm
    // — a refusal per code, a launch that never checks in, a watch that dies
    // with its phone — is a test rather than a hope.
    //
    // Threads: requests arrive on RelayClient's event pump, the poll loop on
    // its own task, the scan's snapshot on the UI thread. The watch table is
    // under one lock; nothing here is ever called under RelayClient's lock, and
    // replies go out through IRemoteSender, which takes that lock itself.
    internal interface IRemoteSender
    {
        void Reply(string phoneId, string? sessionId, string plaintext);
        void Window(string phoneId, string sessionId, string plaintext);

        // CB-321: one persona_image window; false when nothing was produced
        // (the phone is offline or the link is down), which ends the transfer.
        bool ImageWindow(string phoneId, string hash, string plaintext);

        // CB-521 (frames-v21): one chat_image window, class chat, ck Ck("cimg:" + hash). A default so a sender that
        // predates it (a test's) simply produces nothing.
        bool ChatImageWindow(string phoneId, string hash, string plaintext) => false;

        // CB-363 (frames-v24): one `file` window, class chat, ck Ck("file:" + ref), online only. A default for the
        // same reason as ChatImageWindow.
        bool FileWindow(string phoneId, string reference, string plaintext) => false;

        // CB-404: a frames-v13 run state frame to a phone watching the session.
        void Run(string phoneId, string sessionId, string plaintext);
    }

    internal sealed partial class RelayRemote
    {
        internal static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(125);
        internal static readonly TimeSpan LaunchCheckIn = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan FirstMessageWait = TimeSpan.FromSeconds(60);
        internal static readonly TimeSpan LaunchPoll = TimeSpan.FromMilliseconds(500);

        internal const string UntypeableWhy = "that terminal can't be typed into from a phone";

        internal sealed record LaunchSeams(
            bool IsWindows,
            Func<string, string?> Locate,
            Func<string, bool> DirectoryExists,
            Func<string> Shell,
            Func<string, string, (string? Pane, string? Why)> PlaceMac,
            Func<ProcessStartInfo, int?> StartWindows,
            Func<string>? Home = null,
            LaunchRunner.TrustSeams? Trust = null,
            Func<string, string>? Resolve = null);

        internal sealed record Seams(
            Func<DateTimeOffset> Now,
            Func<TimeSpan, Task> Delay,
            Func<SessionStatus, TranscriptWatcher.Seams> WatchSeams,
            RelayInput Input,
            LaunchSeams Launch,
            Action<string> Log)
        {
            // CB-321: the finished bundle offered under a hash, or null. Off by
            // default so a test that does not care about pictures gets
            // unknown_image; the app's seams point it at PersonaImageStore.
            internal Func<string, PersonaImageBundle?> Images { get; init; } = _ => null;

            // The desktop's account choices per CLI and the one the user designated for
            // phone launches. A launch that names none runs under the designated one, else
            // the CLI's default, exactly as it always did (the last-used account of New
            // Chat is deliberately not consulted). Null means no accounts: a launch naming
            // one is unknown_account.
            internal AccountSeams? Accounts { get; init; }

            // The few spoken-style sentences a finished turn's reply comes to: the
            // desktop's own summariser, off by default so a test that does not care
            // gets no summaries.
            internal Func<SessionStatus, string, Task<string?>>? Summarize { get; init; }

            // Lets the transcript settle after a turn ends before it is read.
            internal Func<Task>? Settle { get; init; }

            // CB-339: the folder picker. Off by default so a test that does not care gets
            // forbidden_path for a list_dir, as a desk with nothing to share would.
            internal BrowseSeams? Browse { get; init; }

            // CB-434: resume. Null means this desk cannot resume (resume_unsupported)
            // and, with Past null too, does not advertise the cap.
            internal LaunchRunner.ResumeSeams? Resume { get; init; }

            // CB-434: the past-sessions page list_sessions answers from.
            internal PastSessionsRemote? Past { get; init; }

            // CB-404: the run controls a set_run drives and a run frame reports.
            // Null means none: no run frames, and every set_run is unavailable.
            internal IRunControls? RunControls { get; init; }

            // CB-447 (frames-v18): what a phone's watch and input on a Paperclip row are served from. Null, or
            // not Available, answers a Paperclip row exactly as frames-v15 did (watch is ok with total 0 and
            // no window, input is untypeable) and the desk does not advertise paperclip_chat.
            internal IPaperclipPhoneHost? Paperclip { get; init; }

            // CB-521 round 2: what a phone's watch and input on a Muse row are served from. Null, or not
            // Available, answers a Muse row as a Paperclip row without its cap is answered: watching succeeds
            // with nothing in it, and input is untypeable.
            internal IMuseRemoteHost? Muse { get; init; }

            // CB-521 (frames-v21): the picture offered under a hash a Muse line named. Null answers every chat_image
            // unknown_image.
            internal Func<string, MusePictureOffer.Offered?>? ChatImages { get; init; }

            // CB-552 (frames-v25): the pictures a watched Claude Code, Codex or Grok session's lines carry. Null offers
            // none, and a picture turn is then left out of the lines, as one the desk does not offer always is.
            internal RelayCliPictures? CliPictures { get; init; }

            // CB-505 (frames-v19): what an `interrupt` presses through, and what a `refresh_usage` makes due.
            // Null means this desk does neither: an interrupt is untypeable, a refresh unavailable.
            // CB-437 (frames-v26): the desk's one End core (SessionEnder), asked for a session of this desk. Null means
            // this desk cannot end a session for a phone: the cap is not offered and a request answers not_endable.
            internal Func<string, Task<EndReport>>? End { get; init; }

            // CB-584 (frames-v31): where a phone's picture is kept for the session to read, ChatAttachments.SaveBytes on a
            // real desk. Null means this desk keeps none: every picture is then no_pictures and the caption goes alone.
            internal Func<byte[], string, string?>? SavePicture { get; init; }

            internal InterruptSeams? Interrupt { get; init; }
            internal UsageRefreshSeams? Refresh { get; init; }
        }

        // The filesystem a list_dir reads, the settings it reads them under (resolved on each
        // request: the automatic roots follow the sessions), and how long a read may take before
        // the phone is told `unreadable` rather than left waiting (its own timeout is 10 s).
        // CB-363 (frames-v24): Files is what a file_request stats and reads, the peer link's own real-disk source
        // unless a test swaps it, under the same Fs and Settings, so a phone is never shown a file the folder picker
        // would not show it the folder of.
        internal sealed record BrowseSeams(IBrowseFileSystem Fs, Func<BrowseSettings> Settings, TimeSpan ReadTimeout)
        {
            internal IPeerFileSource Files { get; init; } = PeerFileSource.Instance;
        }

        internal sealed record AccountSeams(
            Func<NewChatCli, IReadOnlyList<NewChatAccounts.Choice>> Choices,
            Func<NewChatCli, string?> Designated);

        // CB-321: frames-v5 limits.image_windows_per_second, per phone.
        internal static readonly TimeSpan ImageWindowEvery = TimeSpan.FromSeconds(1.0 / PersonaFrames.ImageWindowsPerSecond);

        private readonly Seams _seams;
        private readonly IRemoteSender _send;
        private readonly NonceWindow _nonces;
        private readonly object _gate = new();
        private readonly Dictionary<(string Phone, string Session), TranscriptWatcher> _watches = new();
        // CB-447: a phone's watch on a Paperclip row. Held apart from the transcript watches, which read a file;
        // each holds a share of the agent's thread, released when the watch ends.
        private readonly Dictionary<(string Phone, string Session), PaperclipPhoneWatcher> _paperclipWatches = new();
        // CB-521: a phone's watch on a Muse row, held apart as the Paperclip ones are: each holds a share of the
        // chat's headless session, released when the watch ends.
        private readonly Dictionary<(string Phone, string Session), MuseRelayWatcher> _museWatches = new();
        private IReadOnlyList<(string SessionId, SessionStatus Status)> _snapshot = [];

        // CB-404: the run frame each watch was last sent, so one goes only when
        // its bytes change (the SendCaps rule). Dropped with the watch, so a
        // re-watch after a reconnect is sent the current state at once.
        private readonly Dictionary<(string Phone, string Session), string> _runSent = new();
        private int _ticks;

        // Run state is read from transcripts and panes, so it is looked at on
        // every eighth tick (one second) rather than at the window cadence.
        internal const int RunEveryTicks = 8;

        // CB-321: one picture per phone at a time, later requests queued, and a
        // generation per phone that going offline bumps, so a transfer in
        // flight notices it was abandoned at its next window.
        private readonly Dictionary<string, Queue<RelayRequest>> _imageQueues = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _imageGeneration = new(StringComparer.Ordinal);

        internal RelayRemote(Seams seams, IRemoteSender send, NonceWindow nonces)
        {
            _seams = seams;
            _send = send;
            _nonces = nonces;
        }

        internal int WatchCount { get { lock (_gate) return _watches.Count + _paperclipWatches.Count + _museWatches.Count; } }

        internal bool IsWatching(string phoneId, string sessionId)
        {
            lock (_gate) return _watches.ContainsKey((phoneId, sessionId)) || _paperclipWatches.ContainsKey((phoneId, sessionId))
                || _museWatches.ContainsKey((phoneId, sessionId));
        }

        // ---- the desk's sessions -----------------------------------------------

        // The scan's snapshot. A watched session that has left the roster ends
        // its watch: the roster removal is the phone's signal, so no final
        // window is sent.
        internal void OnStatuses(IReadOnlyList<(string SessionId, SessionStatus Status)> snapshot)
        {
            List<PaperclipPhoneWatcher> gone;
            List<MuseRelayWatcher> goneMuse;
            lock (_gate)
            {
                _snapshot = snapshot;
                NoteRecords(snapshot);
                foreach (var key in _watches.Keys.Where(k => Local(k.Session) is null).ToList()) Drop(key);
                // A Paperclip agent that left the roster ends its watch, as a local session does: the roster
                // removal is the phone's signal, so no final window is sent.
                gone = _paperclipWatches.Keys.Where(k => !Listed(k.Session)).Select(TakePaperclip).ToList();
                goneMuse = _museWatches.Keys.Where(k => !IsMuse(k.Session)).Select(TakeMuse).ToList();
            }
            foreach (var w in gone) w.Release();
            foreach (var w in goneMuse) w.Release();
        }

        // A local CLI session this desktop's book holds — never an OpenClaw
        // conversation, a cloud session or a peer's mirrored orb.
        internal SessionStatus? Local(string sessionId)
        {
            lock (_gate)
                foreach (var (sid, status) in _snapshot)
                    if (sid == sessionId && status.IsLocalCli) return status;
            return null;
        }

        // CB-422 (frames-v15): a Paperclip agent this desk is drawing. It is a
        // row the phone can see, so a request naming it is answered rather than
        // told the session is gone, but it has no transcript, terminal or run
        // controls, which is why Local() does not and must not include it.
        internal bool Listed(string sessionId)
        {
            lock (_gate)
                foreach (var (sid, status) in _snapshot)
                    if (sid == sessionId && status.Source is SessionSource.Paperclip or SessionSource.Muse) return true;
            return false;
        }

        // CB-521: the listed row is a Muse chat or task. Paperclip's paths are for the other kind of listed row.
        internal bool IsMuse(string sessionId)
        {
            lock (_gate)
                foreach (var (sid, status) in _snapshot)
                    if (sid == sessionId && status.Source == SessionSource.Muse) return true;
            return false;
        }

        private IReadOnlyList<(string SessionId, SessionStatus Status)> Snapshot()
        {
            lock (_gate) return _snapshot;
        }

        // ---- the summary ------------------------------------------------------

        // The phones watching a session.
        internal IReadOnlyList<string> Watchers(string sessionId)
        {
            lock (_gate) return _watches.Keys.Where(k => k.Session == sessionId).Select(k => k.Phone).Distinct().ToList();
        }

        // A session went generating -> idle: what it did, in the few sentences the desktop
        // would speak, and the phones that should hear it (those watching when it is ready).
        // Only watched sessions are summarised, since each one costs a model call, and only
        // the last assistant reply is. Null when there is nothing to say or no one to say it to.
        internal async Task<(string Text, IReadOnlyList<string> Phones)?> SummaryForAsync(string sessionId)
        {
            if (_seams.Summarize is not { } summarize || Watchers(sessionId).Count == 0) return null;
            if (Local(sessionId) is not { } status) return null;

            if (_seams.Settle is { } settle) await settle().ConfigureAwait(false);
            var seams = _seams.WatchSeams(status);
            var lines = seams.PathOf() is { } path ? seams.Parse(path) : null;
            var reply = lines?.LastOrDefault(l => l.Role == "assistant" && !string.IsNullOrWhiteSpace(l.Text)).Text;
            if (string.IsNullOrWhiteSpace(reply)) return null;

            string? text;
            try { text = await summarize(status, reply).ConfigureAwait(false); }
            catch (Exception e) { _seams.Log($"summary {sessionId}: summariser threw {e.GetType().Name}"); return null; }
            if (string.IsNullOrWhiteSpace(text)) return null;

            // Whoever is still watching after the wait: a phone that left meanwhile is not sent it.
            var phones = Watchers(sessionId);
            return phones.Count == 0 ? null : (text, phones);
        }

        // ---- watch lifetime ----------------------------------------------------

        internal void PhoneOffline(string phoneId)
        {
            List<PaperclipPhoneWatcher> gone;
            List<MuseRelayWatcher> goneMuse;
            lock (_gate)
            {
                foreach (var key in _watches.Keys.Where(k => k.Phone == phoneId).ToList()) Drop(key);
                gone = _paperclipWatches.Keys.Where(k => k.Phone == phoneId).Select(TakePaperclip).ToList();
                goneMuse = _museWatches.Keys.Where(k => k.Phone == phoneId).Select(TakeMuse).ToList();
                AbandonImages(phoneId);
                _refreshServed.Remove(phoneId);
            }
            foreach (var w in gone) w.Release();
            foreach (var w in goneMuse) w.Release();
        }

        private MuseRelayWatcher TakeMuse((string Phone, string Session) key)
        {
            var watcher = _museWatches[key];
            _museWatches.Remove(key);
            return watcher;
        }

        // Under _gate: the watch leaves the table; the caller releases it after the lock, since releasing the
        // last share closes a feed.
        private PaperclipPhoneWatcher TakePaperclip((string Phone, string Session) key)
        {
            var watcher = _paperclipWatches[key];
            _paperclipWatches.Remove(key);
            return watcher;
        }

        // Under _gate.
        private void Drop((string Phone, string Session) key)
        {
            // CB-552: the watch's picture pins go with it. Only the store's counts move, so this is safe under the lock.
            if (_watches.Remove(key, out var watcher)) watcher.Release();
            _runSent.Remove(key);
        }

        // Under _gate. The queue goes, and the transfer in flight stops at its
        // next window; the phone asks again when it is back (frames-v5: an
        // incomplete picture is discarded on the phone after 30 s).
        private void AbandonImages(string phoneId)
        {
            _imageQueues.Remove(phoneId);
            _imageGeneration[phoneId] = _imageGeneration.GetValueOrDefault(phoneId) + 1;
        }

        internal bool IsSendingImage(string phoneId)
        {
            lock (_gate) return _imageQueues.ContainsKey(phoneId);
        }

        // The socket closed: every watch dies, and the phone re-watches on
        // reconnect (frames-v4 watch.rules).
        internal void Disconnected()
        {
            List<PaperclipPhoneWatcher> gone;
            List<MuseRelayWatcher> goneMuse;
            lock (_gate)
            {
                foreach (var watcher in _watches.Values) watcher.Release();
                _watches.Clear();
                gone = _paperclipWatches.Values.ToList();
                _paperclipWatches.Clear();
                goneMuse = _museWatches.Values.ToList();
                _museWatches.Clear();
                _runSent.Clear();
                foreach (var phone in _imageQueues.Keys.ToList()) AbandonImages(phone);
            }
            foreach (var w in gone) w.Release();
            foreach (var w in goneMuse) w.Release();
        }

        // One tick of every watch: what each owes its phone.
        internal void Tick(DateTimeOffset now)
        {
            List<TranscriptWatcher> watchers;
            List<PaperclipPhoneWatcher> paperclip;
            List<MuseRelayWatcher> muse;
            lock (_gate)
            {
                watchers = _watches.Values.ToList();
                paperclip = _paperclipWatches.Values.ToList();
                muse = _museWatches.Values.ToList();
            }
            // CB-521: a Muse chat is held in memory by its headless session, so a tick is a version compare too.
            foreach (var w in muse)
                foreach (var window in w.Poll()) _send.Window(w.PhoneId, w.SessionId, window);
            // CB-447: a Paperclip thread is in memory, so each tick is a version compare and a diff.
            foreach (var w in paperclip)
                foreach (var window in w.Poll()) _send.Window(w.PhoneId, w.SessionId, window);
            foreach (var w in watchers)
            {
                IReadOnlyList<string> windows;
                try { windows = w.Poll(now); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _seams.Log($"watch {w.SessionId}: {ex.GetType().Name}");
                    continue;
                }
                foreach (var window in windows) _send.Window(w.PhoneId, w.SessionId, window);
            }
            if (++_ticks % RunEveryTicks == 0) SendRunStates();
            // CB-584: a picture message that has waited 30 s for its parts goes with what it has.
            _ = FinishDueAsync(now);
        }

        // CB-404: each watched session's run frame, to the phones watching it,
        // when its bytes changed since that phone was last sent one. The host
        // is read once per session, however many phones watch it.
        internal void SendRunStates(string? onlySession = null)
        {
            if (_seams.RunControls is not { } run) return;
            List<(string Phone, string Session)> keys;
            lock (_gate) keys = _watches.Keys.Where(k => onlySession is null || k.Session == onlySession).ToList();
            foreach (var session in keys.Select(k => k.Session).Distinct())
            {
                if (Local(session) is not { } status) continue;
                RunState? state;
                try { state = run.Read(status); }
                catch (Exception e)
                {
                    _seams.Log($"run {session}: {e.GetType().Name}");
                    continue;
                }
                if (state is null) continue;
                var frame = RunFrames.State(session, state);
                foreach (var key in keys.Where(k => k.Session == session))
                {
                    lock (_gate)
                    {
                        // A watch that ended while the host was being read is not sent to.
                        if (!_watches.ContainsKey(key)) continue;
                        if (_runSent.TryGetValue(key, out var last) && last == frame) continue;
                        _runSent[key] = frame;
                    }
                    _send.Run(key.Phone, session, frame);
                }
            }
        }

        internal async Task RunAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try { await _seams.Delay(PollEvery).WaitAsync(stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                Tick(_seams.Now());
            }
        }

        // ---- requests ------------------------------------------------------------

        internal Task HandleAsync(string phoneId, byte[] phoneIdPublic, RelayRequest request) => request switch
        {
            // CB-521: a Muse row's answer waits for its first read, so it is async; every other watch is as it was.
            WatchRequest w when IsMuse(w.SessionId) => Task.Run(() => WatchMuseAsync(phoneId, w)),
            WatchRequest w => Task.Run(() => Watch(phoneId, w)),
            UnwatchRequest u => Task.Run(() => Unwatch(phoneId, u)),
            InputRequest i => InputAsync(phoneId, i),
            LaunchRequest l => LaunchAsync(phoneId, phoneIdPublic, l),
            // Off the event pump: chunking a picture is milliseconds, but the
            // pump is the one place CB-322 says must never wait on a picture.
            PersonaImageRequest p => Task.Run(() => ImageAsync(phoneId, p)),
            // CB-521: a chat picture goes the same way, queued behind any picture already going to this phone.
            ChatImageRequest c => Task.Run(() => ImageAsync(phoneId, c)),
            // CB-339: a folder listing, built off the pump with its own clock on the read.
            ListDirRequest d => ListDirAsync(phoneId, d),
            // CB-434: a past-sessions page, off the pump: it reads transcript heads.
            ListSessionsRequest s => Task.Run(() => ListSessions(phoneId, s)),
            // CB-404: a run change, off the pump — a control request waits on the CLI's answer.
            SetRunRequest r => Task.Run(() => SetRunAsync(phoneId, r)),
            // CB-505 (frames-v19): Stop and Refresh, off the pump: one waits on a press, the other takes a lock.
            InterruptRequest i => Task.Run(() => InterruptAsync(phoneId, i)),
            RefreshUsageRequest u => Task.Run(() => RefreshUsage(phoneId, u)),
            // CB-516 (frames-v23): the answer to a question a launch is waiting on.
            LaunchAnswerRequest a => Task.Run(() => LaunchAnswer(phoneId, a)),
            // CB-363 (frames-v24): a batch of a linked file, off the pump: it stats and reads the disk.
            FileRequest f => Task.Run(() => FileAsync(phoneId, f)),
            // CB-437 (frames-v26): End, off the pump: it waits on the process leaving.
            EndSessionRequest e => Task.Run(() => EndAsync(phoneId, phoneIdPublic, e)),
            // CB-584 (frames-v31): a phone's pictures. Applied in order in the handler's own prefix, delivered off the pump.
            PicSendRequest p => PicSendAsync(phoneId, p),
            PicPartRequest p => PicPart(phoneId, p),
            // The only other kind RelayRequests makes.
            _ => Task.Run(() => Err(phoneId, request.Ref, RelayReplies.BadFrame, ((BadFrameRequest)request).SessionId)),
        };

        private readonly BrowseRateLimiter _browseRate = new();

        // frames-v11 resolve.steps 1 and 2 here (the rate limit, then the request's shape), 3 to 10 in
        // BrowseRules. One reply per request: the listing's dir frames or exactly one err. The desk
        // logs the ref and the outcome, never a path or a folder name.
        private async Task ListDirAsync(string phoneId, ListDirRequest r)
        {
            if (!_browseRate.TryAccept(phoneId, _seams.Now().ToUnixTimeMilliseconds()))
            {
                Err(phoneId, r.Ref, RelayReplies.RateLimited);
                return;
            }
            if (r.Path is null)
            {
                Err(phoneId, r.Ref, RelayReplies.BadFrame);
                return;
            }
            if (_seams.Browse is not { } browse)
            {
                Err(phoneId, r.Ref, RelayReplies.ForbiddenPath);
                return;
            }

            BrowseOutcome outcome;
            try
            {
                outcome = await Task.Run(() => BrowseRules.Resolve(r.Path, r.Hidden, browse.Settings(), browse.Fs))
                    .WaitAsync(browse.ReadTimeout).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // A read that did not finish in time, or one the filesystem refused in a way the
                // seam did not name: the phone is told the folder could not be read.
                _seams.Log($"list_dir {RelayLink.Safe(r.Ref)} {e.GetType().Name}");
                Err(phoneId, r.Ref, RelayReplies.Unreadable);
                return;
            }

            if (outcome.Err is { } code)
            {
                Err(phoneId, r.Ref, code);
                return;
            }
            var frames = BrowseFrames.Dir(r.Ref, outcome.Listing!);
            _seams.Log($"list_dir {RelayLink.Safe(r.Ref)} {outcome.Listing!.Items.Count} entries");
            foreach (var frame in frames) _send.Reply(phoneId, null, frame);
        }

        // CB-434 (frames-v17 list_sessions): list_dir's rate limit first, then
        // the shape, then the page, kept to the browse scope (amendment 2). A
        // desk with no Past seams answers unreadable. Logged as the ref, the
        // code and a count, never a title, a folder or an id.
        private void ListSessions(string phoneId, ListSessionsRequest r)
        {
            if (!_browseRate.TryAccept(phoneId, _seams.Now().ToUnixTimeMilliseconds()))
            {
                Err(phoneId, r.Ref, RelayReplies.RateLimited);
                return;
            }
            if (r.Query is not { } query)
            {
                Err(phoneId, r.Ref, RelayReplies.BadFrame);
                return;
            }
            if (_seams.Past is not { } past)
            {
                Err(phoneId, r.Ref, RelayReplies.Unreadable);
                return;
            }

            var page = past.Page(query, PhoneScope());
            if (!page.Ok)
            {
                Err(phoneId, r.Ref, page.Code);
                return;
            }
            _seams.Log($"list_sessions {RelayLink.Safe(r.Ref)} {page.Rows.Count}/{page.Total}");
            foreach (var frame in SessionFrames.Sessions(r.Ref, query.Cli, page)) _send.Reply(phoneId, null, frame);
        }

        // The phone's browse scope, read on each request as list_dir's is. With
        // no browse seams nothing is in scope, as a desk with nothing to share
        // answers forbidden_path to every list_dir.
        private Func<string?, bool> PhoneScope()
        {
            if (_seams.Browse is not { } browse) return _ => false;
            var settings = browse.Settings();
            return cwd => BrowseRules.PhoneMaySee(cwd, settings, browse.Fs);
        }

        // frames-v13 set_run, after the parser's bad_frame: unknown_session, then
        // the field's state (unavailable when it is off or the host is running
        // another change to the session,
        // bad_value when the value is not one of its choices as last written),
        // then the route, whose failure is set_failed. `ok set` says the route
        // ran, not that it took: the confirming run frame says that.
        private async Task SetRunAsync(string phoneId, SetRunRequest r)
        {
            if (Listed(r.SessionId))
            {
                RunErr(phoneId, r, RunFrames.Unavailable, NoRunControlsWhy);
                return;
            }
            if (Local(r.SessionId) is not { } status)
            {
                RunErr(phoneId, r, RelayReplies.UnknownSession);
                return;
            }
            if (_seams.RunControls is not { } run || run.Read(status) is not { } state)
            {
                RunErr(phoneId, r, RunFrames.Unavailable, NoRunControlsWhy);
                return;
            }
            if (RunFrames.Refusal(state, r.Field, r.Value, run.IsRunning(status)) is { } refused)
            {
                RunErr(phoneId, r, refused.Code, refused.Why);
                return;
            }

            var result = await run.SetAsync(status, r.Field, r.Value).ConfigureAwait(false);
            if (result.Kind != RunSetKind.Sent)
            {
                var (code, why) = RunFrames.Answer(result);
                RunErr(phoneId, r, code, why);
                return;
            }
            _seams.Log($"ok {RelayLink.Safe(r.Ref)} {RunFrames.SetOk} {r.Field}");
            _send.Reply(phoneId, r.SessionId, RelayReplies.Ok(r.Ref, RunFrames.SetOk, r.SessionId));
            // The pending frame now, rather than at the next one-second look.
            SendRunStates();
        }

        // frames-v13: every set_run reply travels under the session's ck, the
        // unknown_session one included, since the request named it.
        private void RunErr(string phoneId, SetRunRequest r, string code, string? why = null)
        {
            _seams.Log($"err {RelayLink.Safe(r.Ref)} {code}{LogText.Why(why)}");
            _send.Reply(phoneId, r.SessionId, RelayReplies.Err(r.Ref, code, r.SessionId, why));
        }

        internal const string NoRunControlsWhy = "This desk can't change that session's model or effort.";

        // logWhy is the launch path's alone (CB-525). Other replies carry a sentence the log has
        // never held, and RelayInterruptRefreshTests pins that the usage sentence stays out of it.
        private void Err(string phoneId, string reference, string code, string? sessionId = null, string? why = null, bool logWhy = false)
        {
            _seams.Log($"err {RelayLink.Safe(reference)} {code}{(logWhy ? LogText.Why(why) : "")}");
            ErrReply(phoneId, reference, code, sessionId, why);
        }

        // The reply alone, for a caller that writes its own log line (CB-544: a file request logs in the peer path's shape).
        private void ErrReply(string phoneId, string reference, string code, string? sessionId, string? why)
        {
            _send.Reply(phoneId, sessionId is not null && (Local(sessionId) is not null || Listed(sessionId)) ? sessionId : null,
                RelayReplies.Err(reference, code, sessionId, why));
        }

        private void Ok(string phoneId, string reference, string code, string sessionId, long? total = null)
        {
            _seams.Log($"ok {RelayLink.Safe(reference)} {code}");
            OkReply(phoneId, reference, code, sessionId, total);
        }

        private void OkReply(string phoneId, string reference, string code, string sessionId, long? total = null)
        {
            _send.Reply(phoneId, sessionId, RelayReplies.Ok(reference, code, sessionId, total));
        }

        private void Watch(string phoneId, WatchRequest w)
        {
            if (Listed(w.SessionId))
            {
                WatchPaperclip(phoneId, w);
                return;
            }
            if (Local(w.SessionId) is null)
            {
                Err(phoneId, w.Ref, RelayReplies.UnknownSession, w.SessionId);
                return;
            }
            var watcher = new TranscriptWatcher(phoneId, w.SessionId, WatchSeamsFor(w.SessionId));
            if (w.Before is { } before)
            {
                // A page: one window run, and no change to the subscription. The subscription's own watcher holds
                // the pins; this one only read the file.
                try { foreach (var window in watcher.Page(before)) _send.Window(phoneId, w.SessionId, window); }
                finally { watcher.Release(); }
                return;
            }
            // Subscribe (idempotent): a fresh watcher and a fresh backfill, so a
            // phone that re-watches after a reconnect starts from a clean slate.
            var (total, windows) = watcher.Start();
            lock (_gate)
            {
                if (_watches.TryGetValue((phoneId, w.SessionId), out var replaced)) replaced.Release();
                _watches[(phoneId, w.SessionId)] = watcher;
                _runSent.Remove((phoneId, w.SessionId));
            }
            Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, total);
            // frames-v13: the run frame between `ok watching` and the backfill,
            // always, so a phone that re-watches is never left holding a stale one.
            SendRunStates(w.SessionId);
            foreach (var window in windows) _send.Window(phoneId, w.SessionId, window);
        }

        // CB-447 (frames-v18). With the cap, a Paperclip row has a thread: `ok watching` with its row count, the
        // backfill, then tails as it changes. Without it (a desk not connected to Paperclip) it is frames-v15's
        // answer: watching succeeds with nothing in it, no window, no run frame and no subscription, so a phone
        // that opens one shows an empty conversation instead of "That session is gone from the desk."
        private void WatchPaperclip(string phoneId, WatchRequest w)
        {
            var key = (phoneId, w.SessionId);
            if (_seams.Paperclip is not { Available: true } host)
            {
                Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, 0);
                return;
            }
            if (w.Before is not null)
            {
                // There is nothing older than the thread's 200 rows: the same total, and no window.
                PaperclipPhoneWatcher? held;
                lock (_gate) _paperclipWatches.TryGetValue(key, out held);
                Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, held?.Total ?? 0);
                return;
            }
            var thread = host.Acquire(w.SessionId, TitleOf(w.SessionId));
            if (thread is null)
            {
                Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, 0);
                return;
            }
            // Idempotent, with a fresh backfill, as a phone that re-watches after a reconnect expects.
            var watcher = new PaperclipPhoneWatcher(phoneId, w.SessionId, thread);
            PaperclipPhoneWatcher? replaced;
            lock (_gate)
            {
                _paperclipWatches.TryGetValue(key, out replaced);
                _paperclipWatches[key] = watcher;
            }
            replaced?.Release();
            var (total, windows) = watcher.Start();
            Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, total);
            foreach (var window in windows) _send.Window(phoneId, w.SessionId, window);
        }

        // CB-521. With a Muse host available the row has a chat: `ok watching` with its turn count, the backfill,
        // then tails as it changes. Without one (signed out, no gateway) watching succeeds with nothing in it,
        // so a phone that opens a dim Muse orb shows an empty conversation instead of "That session is gone".
        // A watch with `before` asks for older turns: the session loads another page, and the rows it prepends
        // reach the phone as a reset backfill on the next tick.
        // How long a first watch waits for the chat's first read before answering with what it has.
        internal static readonly TimeSpan MuseFirstReadWait = TimeSpan.FromSeconds(8);

        private async Task WatchMuseAsync(string phoneId, WatchRequest w)
        {
            var key = (phoneId, w.SessionId);
            if (_seams.Muse is not { Available: true } host)
            {
                Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, 0);
                return;
            }
            if (w.Before is not null)
            {
                MuseRelayWatcher? held;
                lock (_gate) _museWatches.TryGetValue(key, out held);
                if (held is null)
                {
                    Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, 0);
                    return;
                }
                // The load is awaited off the relay's tick, and the answer goes out when it lands.
                _ = Task.Run(async () =>
                {
                    var windows = await held.OlderAsync(w.Before!.Value, CancellationToken.None).ConfigureAwait(false);
                    Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, held.Total);
                    foreach (var window in windows) _send.Window(phoneId, w.SessionId, window);
                });
                return;
            }
            var thread = host.Acquire(w.SessionId);
            if (thread is null)
            {
                Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, 0);
                return;
            }
            // Registered before the wait, so an unwatch (or a second watch) that arrives meanwhile finds it and ends it, instead
            // of the wait finishing afterwards and holding the thread for a phone that is no longer looking.
            var watcher = new MuseRelayWatcher(phoneId, w.SessionId, thread);
            MuseRelayWatcher? replaced;
            lock (_gate)
            {
                _museWatches.TryGetValue(key, out replaced);
                _museWatches[key] = watcher;
            }
            replaced?.Release();
            // The first holder of a chat has nothing yet: the total it states is the one its backfill carries, so wait for the
            // read (a later holder finds the thread already loaded and does not wait).
            await thread.WaitFirstReadAsync(MuseFirstReadWait).ConfigureAwait(false);
            bool current;
            lock (_gate) current = _museWatches.TryGetValue(key, out var now) && ReferenceEquals(now, watcher);
            if (!current) { watcher.Release(); return; }   // unwatched, or watched again, while it waited: nothing to answer
            var (total, windows) = watcher.Start();
            Ok(phoneId, w.Ref, RelayReplies.Watching, w.SessionId, total);
            foreach (var window in windows) _send.Window(phoneId, w.SessionId, window);
        }

        private string TitleOf(string sessionId)
        {
            lock (_gate)
                foreach (var (sid, status) in _snapshot)
                    if (sid == sessionId)
                        return TrayController.DisplayName(new TrayController.SessionEntry(sid, status));
            return sessionId;
        }

        // The watcher reads the session's latest status every time it looks,
        // so a transcript path the hook names later — or a rotated one — is
        // picked up without re-watching.
        private TranscriptWatcher.Seams WatchSeamsFor(string sessionId)
        {
            var initial = _seams.WatchSeams(Local(sessionId)!);
            var seams = initial with
            {
                PathOf = () => Local(sessionId) is { } now ? _seams.WatchSeams(now).PathOf() : null,
            };
            // CB-552 (frames-v25): with a picture host, the session's turns become lines through this watch's lease,
            // gated by the phone's browse roots plus the session's working folder, read as a file_request reads them.
            if (_seams.CliPictures is not { } pictures || initial.Turns is not { } turns) return seams;
            var browse = _seams.Browse;
            var lease = pictures.Watch(
                () => browse is null ? null : new PeerFileEnv(browse.Settings(), browse.Fs, browse.Files),
                () => Local(sessionId)?.Cwd);
            return seams with
            {
                Parse = path => turns(path) is { } read ? lease.Lines(read) : null,
                Release = lease.Release,
            };
        }

        private void Unwatch(string phoneId, UnwatchRequest u)
        {
            if (IsMuse(u.SessionId))
            {
                MuseRelayWatcher? endedMuse = null;
                lock (_gate)
                    if (_museWatches.ContainsKey((phoneId, u.SessionId))) endedMuse = TakeMuse((phoneId, u.SessionId));
                endedMuse?.Release();
                Ok(phoneId, u.Ref, RelayReplies.Unwatched, u.SessionId);
                return;
            }
            if (Listed(u.SessionId))
            {
                PaperclipPhoneWatcher? ended = null;
                lock (_gate)
                    if (_paperclipWatches.ContainsKey((phoneId, u.SessionId))) ended = TakePaperclip((phoneId, u.SessionId));
                ended?.Release();
                Ok(phoneId, u.Ref, RelayReplies.Unwatched, u.SessionId);
                return;
            }
            if (Local(u.SessionId) is null)
            {
                Err(phoneId, u.Ref, RelayReplies.UnknownSession, u.SessionId);
                return;
            }
            lock (_gate) Drop((phoneId, u.SessionId));
            Ok(phoneId, u.Ref, RelayReplies.Unwatched, u.SessionId);
        }

        private async Task InputAsync(string phoneId, InputRequest i)
        {
            if (IsMuse(i.SessionId))
            {
                await InputMuseAsync(phoneId, i).ConfigureAwait(false);
                return;
            }
            if (Listed(i.SessionId))
            {
                await InputPaperclipAsync(phoneId, i).ConfigureAwait(false);
                return;
            }
            if (Local(i.SessionId) is not { } status)
            {
                Err(phoneId, i.Ref, RelayReplies.UnknownSession, i.SessionId);
                return;
            }
            var outcome = await _seams.Input.TypeAsync(status, i.Text, sessionId: i.SessionId).ConfigureAwait(false);
            if (outcome.Typed) Ok(phoneId, i.Ref, RelayReplies.Typed, i.SessionId);
            else Err(phoneId, i.Ref, outcome.Code!, i.SessionId, outcome.Why);
        }

        // CB-447 (frames-v18). With the cap the text is a comment on the agent's current task, or opens a task when
        // it has none: `ok typed` on Paperclip's 2xx, and the line then arrives in the next tail window as a user
        // line. A post that did not go through is `send_failed` with the desk's sentence. frames-v4's "a waiting
        // session is not at a prompt" does not apply: a blocked agent is the one a person most wants to tell
        // something. Without the cap it is frames-v15's untypeable, which carries no `why`, so the phone's own
        // copy says it.
        private async Task InputPaperclipAsync(string phoneId, InputRequest i)
        {
            if (_seams.Paperclip is not { Available: true } host)
            {
                Err(phoneId, i.Ref, RelayReplies.Untypeable, i.SessionId);
                return;
            }
            // A phone typing into a row it is watching uses that watch's share of the thread; one that is not
            // takes a share for the length of the send.
            PaperclipPhoneWatcher? watching;
            lock (_gate) _paperclipWatches.TryGetValue((phoneId, i.SessionId), out watching);
            var thread = watching?.Thread ?? host.Acquire(i.SessionId, TitleOf(i.SessionId));
            if (thread is null)
            {
                Err(phoneId, i.Ref, RelayReplies.SendFailed, i.SessionId, PaperclipChatSession.NotConnectedText);
                return;
            }
            try
            {
                var (result, why) = await thread.SendAsync(i.Text).ConfigureAwait(false);
                if (result == PaperclipSendResult.Sent) Ok(phoneId, i.Ref, RelayReplies.Typed, i.SessionId);
                else Err(phoneId, i.Ref, RelayReplies.SendFailed, i.SessionId, Clip(why));
            }
            finally
            {
                if (watching is null) thread.Release();
            }
        }

        // CB-521 (frames-v21 input). The text goes through the shared Muse send rule under the desk's one send
        // gate, asked now. `ok typed` when Muse took it; `send_failed` with the desk's own sentence when nothing
        // was sent (switch off, not connected, baseline unread, refused, too long, another send still waiting);
        // `send_unconfirmed` with the unconfirmed sentence when the write may have landed. A task row is
        // untypeable. Each input ref is remembered for 10 minutes and a repeat is answered with the reply already
        // given, so a resend by the phone or the relay never sends twice.
        internal static readonly TimeSpan MuseInputMemory = TimeSpan.FromMinutes(10);
        private readonly Dictionary<(string Phone, string Ref), (DateTimeOffset Until, bool Ok, string Code, string? Why)> _museInputs = new();

        private async Task InputMuseAsync(string phoneId, InputRequest i)
        {
            var now = _seams.Now();
            (DateTimeOffset Until, bool Ok, string Code, string? Why) given;
            lock (_gate)
            {
                foreach (var stale in _museInputs.Where(e => e.Value.Until <= now).Select(e => e.Key).ToList()) _museInputs.Remove(stale);
                if (!_museInputs.TryGetValue((phoneId, i.Ref), out given)) given = default;
            }
            if (given.Code is not null)
            {
                if (given.Ok) Ok(phoneId, i.Ref, given.Code, i.SessionId);
                else Err(phoneId, i.Ref, given.Code, i.SessionId, given.Why);
                return;
            }
            // Refused before anything is asked of Muse, and not remembered: nothing was sent and a repeat is the
            // same refusal.
            if (_seams.Muse is not { Available: true } host || host.Acquire(i.SessionId) is not { } thread)
            {
                Err(phoneId, i.Ref, RelayReplies.Untypeable, i.SessionId);
                return;
            }
            MuseRelayWatcher? watching;
            lock (_gate) _museWatches.TryGetValue((phoneId, i.SessionId), out watching);
            try
            {
                if (thread.IsTask)
                {
                    Err(phoneId, i.Ref, RelayReplies.Untypeable, i.SessionId);
                    return;
                }
                var r = await thread.SendAsync(i.Text).ConfigureAwait(false);
                var (ok, code, why) = r.Outcome switch
                {
                    MuseSend.Kind.Sent => (true, RelayReplies.Typed, (string?)null),
                    MuseSend.Kind.Unconfirmed => (false, RelayReplies.SendUnconfirmed, MuseSend.UnconfirmedNote),
                    _ => (false, RelayReplies.SendFailed, Clip(r.Note ?? MuseSend.NotConnectedNote)),
                };
                // A reply is remembered once the message is out of our hands. A refusal that was only "still
                // sending the last one" is not, since that one is about the moment, not the message.
                if (r.Note != MuseRemoteThread.StillSendingNote)
                    lock (_gate) _museInputs[(phoneId, i.Ref)] = (now + MuseInputMemory, ok, code, why);
                if (ok) Ok(phoneId, i.Ref, code, i.SessionId);
                else Err(phoneId, i.Ref, code, i.SessionId, why);
            }
            finally
            {
                thread.Release();   // the share taken for this send; a watch holds its own
            }
        }

        // send_failed's `why` is at most 140 characters; a long agent name in "Reconnect to Paperclip to message
        // <name>." is what could pass it. Cut on a scalar boundary, with the ellipsis the other cuts use.
        internal static string Clip(string? why)
        {
            why ??= "";
            if (why.Length <= RelayReplies.SendFailedWhyLimit) return why;
            var cut = RelayReplies.SendFailedWhyLimit - 1;
            if (char.IsHighSurrogate(why[cut - 1])) cut--;
            return why[..cut] + "…";
        }

        // ---- persona pictures (CB-321) ---------------------------------------------

        // A hash this desktop does not hold is refused at once; one it does is
        // queued behind any picture already going to this phone, and the first
        // request to find the phone idle carries the queue.
        private static string HashOf(RelayRequest r) => r is ChatImageRequest c ? c.Hash : ((PersonaImageRequest)r).Hash;

        private bool Offered(RelayRequest r) => r is ChatImageRequest c
            ? _seams.ChatImages?.Invoke(c.Hash) is not null
            : _seams.Images(HashOf(r)) is not null;

        private async Task ImageAsync(string phoneId, RelayRequest r)
        {
            if (!Offered(r))
            {
                UnknownImage(phoneId, r);
                return;
            }
            lock (_gate)
            {
                if (_imageQueues.TryGetValue(phoneId, out var queue))
                {
                    queue.Enqueue(r);
                    return;
                }
                _imageQueues[phoneId] = new Queue<RelayRequest>();
            }

            for (RelayRequest? next = r; next is not null;)
            {
                await SendImageAsync(phoneId, next).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_imageQueues.TryGetValue(phoneId, out var queue) && queue.Count > 0) next = queue.Dequeue();
                    else
                    {
                        _imageQueues.Remove(phoneId);
                        next = null;
                    }
                }
            }
        }

        private void UnknownImage(string phoneId, RelayRequest r)
        {
            _seams.Log($"unknown_image {PersonaFrames.Short(HashOf(r))}");
            _send.Reply(phoneId, null, RelayReplies.Err(r.Ref, RelayReplies.UnknownImage));
        }

        // The bundle's windows at ten a second. Looked up again here, since a
        // queued request can outlive the bundle's place in the bounded store.
        // Stops when the phone went offline (its generation moved) or the link
        // produced nothing for a window.
        private async Task SendImageAsync(string phoneId, RelayRequest r)
        {
            var hash = HashOf(r);
            var chat = r is ChatImageRequest;
            IReadOnlyList<(string Json, int From, int Count)> windows;
            int frames;
            if (chat)
            {
                if (_seams.ChatImages?.Invoke(hash) is not { } picture) { UnknownImage(phoneId, r); return; }
                var js = MusePictureFrames.Windows(hash, picture.Mime, picture.Bytes);
                windows = js.Select((j, i) => (j, i, 1)).ToList();
                frames = js.Count;
            }
            else
            {
                if (_seams.Images(hash) is not { } bundle) { UnknownImage(phoneId, r); return; }
                windows = bundle.Windows.Select(w => (w.Json, w.From, w.Count)).ToList();
                frames = bundle.Frames.Count;
            }
            var kind = chat ? "chat_image" : "persona_image";
            int generation;
            lock (_gate) generation = _imageGeneration.GetValueOrDefault(phoneId);
            foreach (var window in windows)
            {
                if (window.From > 0) await _seams.Delay(ImageWindowEvery).ConfigureAwait(false);
                lock (_gate)
                    if (_imageGeneration.GetValueOrDefault(phoneId) != generation)
                    {
                        _seams.Log($"{kind} {PersonaFrames.Short(hash)} abandoned at frame {window.From}: phone offline");
                        return;
                    }
                var sent = chat ? _send.ChatImageWindow(phoneId, hash, window.Json) : _send.ImageWindow(phoneId, hash, window.Json);
                if (!sent)
                {
                    _seams.Log($"{kind} {PersonaFrames.Short(hash)} abandoned at frame {window.From}: not sent");
                    return;
                }
                _seams.Log($"{kind} {PersonaFrames.Short(hash)} frames {window.From}..{window.From + window.Count - 1}/{frames}");
            }
        }

        // ---- launch ----------------------------------------------------------------

        // The gate here, with the phone as signer; the account, the start and
        // the check-in in LaunchRunner, which the peer path shares (CB-357).
        private async Task LaunchAsync(string phoneId, byte[] phoneIdPublic, LaunchRequest r)
        {
            var f = r.Fields;
            var runner = Runner();
            // CB-525: the shape of the request, never its folder or message: which CLI, the
            // default account or a named one, a resume or not. "default vs named" is what the
            // missing launch_failed reason needed.
            _seams.Log($"launch {RelayLink.Safe(r.Ref)} {LogText.Shape(f)}");
            if (LaunchGate.Decide(r, phoneId, phoneIdPublic, _seams.Now(), _nonces, runner.Environment()) is { } refused)
            {
                Err(phoneId, r.Ref, refused);
                return;
            }

            // CB-434 (amendment 2): a phone's Codex resume must carry a first
            // message. Without one Codex fires no hook, so the phone would wait
            // on a session that never appears in its roster.
            if (f.ResumeSessionId.Length > 0 && LaunchGate.CliFor(f.Cli) == NewChatCli.Codex && f.FirstMessage.Length == 0)
            {
                Err(phoneId, r.Ref, RelayReplies.BadInput);
                return;
            }

            var outcome = await runner.RunAsync(f, LaunchRunner.TrustPolicy.RelayDialog).ConfigureAwait(false);
            // CB-516: Claude Code's imports question goes to the phone that asked, and the launch carries on
            // from its answer; a phone that does not answer in time gets the desk-only sentence.
            if (outcome.Held is { Dialog: { } dialog } held)
                outcome = await AskPhoneAsync(runner, phoneId, r.Ref, f, held, dialog).ConfigureAwait(false);
            if (outcome.SessionId is not { } sessionId)
            {
                Err(phoneId, r.Ref, outcome.Code, why: outcome.Why, logWhy: true);
                return;
            }
            // launched, or CB-434's already_running and resume_started, each with the id.
            Ok(phoneId, r.Ref, outcome.Code, sessionId);
            // Already running: nothing was started, so nothing is typed into
            // somebody's live session on the strength of a resume request. The
            // phone opens that chat and the person types there.
            if (f.FirstMessage.Length == 0 || outcome.Code == RelayReplies.AlreadyRunning) return;

            // Codex and Grok were handed the message as their launch prompt, so
            // it is delivered the moment the session exists: `typed` here means
            // "delivered as the launch prompt" (PM decision, frames-v4 note).
            if (NewChatCommand.PromptAsArgument(LaunchGate.CliFor(f.Cli)))
            {
                Ok(phoneId, r.Ref, RelayReplies.Typed, sessionId);
                return;
            }

            var (typed, why) = await TypeFirstMessageAsync(sessionId, f.FirstMessage).ConfigureAwait(false);
            if (typed) Ok(phoneId, r.Ref, RelayReplies.Typed, sessionId);
            else Err(phoneId, r.Ref, RelayReplies.NotAtPrompt, sessionId, why, logWhy: true);
        }

        // CB-516 (frames-v23). One question per launch, keyed by phone and the launch's ref: an answer from
        // another phone, or for a ref nothing waits on, resolves nothing.
        private readonly Dictionary<(string Phone, string Launch), TaskCompletionSource<bool>> _questions = new();

        private async Task<LaunchRunner.Outcome> AskPhoneAsync(LaunchRunner runner, string phoneId, string launchRef, LaunchFields f,
            LaunchRunner.HeldTrust held, string dialog)
        {
            var asked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _questions[(phoneId, launchRef)] = asked;
            _seams.Log($"question {RelayLink.Safe(launchRef)} asked");
            _send.Reply(phoneId, null, LaunchQuestionFrames.Frame(launchRef, dialog));
            try
            {
                var timeout = _seams.Delay(LaunchQuestionFrames.Wait);
                if (await Task.WhenAny(asked.Task, timeout).ConfigureAwait(false) == asked.Task)
                {
                    var yes = await asked.Task.ConfigureAwait(false);
                    _seams.Log($"question {RelayLink.Safe(launchRef)} {(yes ? "yes" : "no")}");
                    return await runner.AnswerTrustAsync(f, held, yes).ConfigureAwait(false);
                }
            }
            finally { lock (_gate) _questions.Remove((phoneId, launchRef)); }

            _seams.Log($"question {RelayLink.Safe(launchRef)} unanswered");
            await runner.CloseIfStillAskingAsync(f.Cwd, LaunchGate.CliFor(f.Cli), held.Pane).ConfigureAwait(false);
            return new(RelayReplies.LaunchFailed, LaunchQuestionFrames.UnreachedWhy, null);
        }

        private void LaunchAnswer(string phoneId, LaunchAnswerRequest a)
        {
            TaskCompletionSource<bool>? waiting;
            lock (_gate) _questions.TryGetValue((phoneId, a.Launch), out waiting);
            if (waiting is null || !waiting.TrySetResult(a.Yes))
            {
                Err(phoneId, a.Ref, RelayReplies.BadInput);
                return;
            }
            // The launch's own ok or err answers the launch; this request has nothing more to say.
            _seams.Log($"answer {RelayLink.Safe(a.Ref)} taken");
        }

        private LaunchRunner Runner() =>
            new(new LaunchRunner.Seams(_seams.Launch, _seams.Accounts, Snapshot, _seams.Now, _seams.Delay)
            {
                Resume = _seams.Resume is { } resume ? resume with { InScope = cwd => PhoneScope()(cwd) } : null,
            });

        // Kept where RelayRemote's callers already look for it.
        internal static bool SameFolder(string? a, string b, bool isWindows) => LaunchRunner.SameFolder(a, b, isWindows);

        // The first message: once the new session is at its prompt (a
        // first-run trust dialog holds it until someone at the desk clears it),
        // typed through the same route as `input`. Up to 60 s, polled every
        // 500 ms; a session that can never be typed into stops at once.
        private async Task<(bool Typed, string? Why)> TypeFirstMessageAsync(string sessionId, string message)
        {
            var deadline = _seams.Now() + FirstMessageWait;
            string? why = null;
            while (true)
            {
                if (Local(sessionId) is not { } status) return (false, "the session ended");
                var outcome = await _seams.Input.TypeAsync(status, message, sessionId: sessionId).ConfigureAwait(false);
                if (outcome.Typed) return (true, null);
                why = outcome.Why;
                if (outcome.Code == RelayReplies.Untypeable) return (false, UntypeableWhy);
                if (outcome.Code != RelayReplies.NotAtPrompt) return (false, why);
                if (_seams.Now() >= deadline) return (false, why);
                await _seams.Delay(LaunchPoll).ConfigureAwait(false);
            }
        }
    }
}
