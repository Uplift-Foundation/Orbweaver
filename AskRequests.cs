using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // The outside effects the store has, as seams: a test supplies a clock, a process
    // table, a transcript and a session list, and runs every rule with no thread, no
    // sleep and no helper process.
    internal sealed record AskSeams(
        Func<DateTimeOffset> Now,
        Func<int, bool> PidAlive,
        Func<TimeSpan, Task> Delay,
        // What the app knows of a session: its status file, its process, its transcript.
        Func<string, AskOverRule.Facts> Facts,
        Func<string, IReadOnlyList<string>> TailLines,
        int AppPid,
        Action<string> Log,
        // Always-ask MCP tools (TerminalOnly) are withdrawn on read until AskKeyAnswer has passed
        // review: off, the prompt stays on today's screen path; on, the card comes from the request
        // and Yes calls AskKeyAnswer. One switch, like plans.
        bool AlwaysAskTools = false,
        // A background subagent's request is let go the moment it is read: measured on Claude Code
        // 2.1.348, while our hook is held the subagent's dialog appears nowhere in the terminal, and
        // without the hook it is up within 3 s. So nobody could answer it where it matters. Off, an
        // agent_id request is withdrawn on read (no card, no push, nothing in AllOpenFor); on, it is
        // held and answered like any other. CB-566: a request the helper marked detached (its helper
        // writes it and exits at once, so the terminal dialog is never held) is kept as a card whatever
        // this says; it is answered only by a key press, never by a verdict.
        bool HoldSubagentRequests = false);

    // CB-560: the app's end of the PermissionRequest hook. Owns <status dir>/ask: writes
    // .app, adopts the helpers' requests, drops and withdraws them, writes each verdict
    // once and binds it to one request and one step. docs/cb-560-plan.md section 1.
    //
    // Nothing here ever decides for a person. A request is answered only through
    // AnswerAsync, withdrawn only when the question is over by AskOverRule, and dropped
    // only when the helper that asked it is gone. There is no default answer.
    internal sealed class AskRequests : IAskRequests, IDisposable
    {
        internal static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(5);
        internal static readonly TimeSpan OverCheckEvery = TimeSpan.FromSeconds(2);
        // The helper polls once a second after its first minute, so two seconds was too tight.
        internal static readonly TimeSpan AckWait = TimeSpan.FromSeconds(5);
        internal static readonly TimeSpan AckPoll = TimeSpan.FromMilliseconds(50);
        internal static readonly TimeSpan ScanEvery = TimeSpan.FromMilliseconds(250);

        private sealed class Entry
        {
            internal required AskRequestFile File;
            internal required long Seq;
            internal int Step;
            // The answers to the questions before this step, and the boxes ticked on a multi-select step.
            internal List<string> Answers = new();
            internal List<string> Ticks = new();
            // A verdict is on disk for this request, waiting for the helper to take it.
            internal bool Written;
        }

        private readonly string _dir;
        private readonly AskSeams _seams;
        private readonly object _gate = new();
        private readonly Dictionary<string, Entry> _open = new(StringComparer.Ordinal);
        // Ids whose file may still be on disk but which are over (answered, withdrawn or
        // unreadable): not adopted again. Forgotten once the file is gone.
        private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
        // Requests whose helper has already exited (CB-566): nobody reads a verdict for them, so "writing"
        // one removes the request file instead, which is how the store lets them go.
        private readonly HashSet<string> _detachedIds = new(StringComparer.Ordinal);
        private long _seq, _beat;
        private readonly Dictionary<string, int> _goneStrikes = new();
        private DateTimeOffset _nextBeat, _nextOver;
        private Timer? _timer;
        private int _pumping;

        internal AskRequests(string statusDir, AskSeams seams)
        {
            _dir = Path.Combine(statusDir, "ask");
            _seams = seams;
        }

        // The store the app runs, null until startup sets it; a test sets its own.
        internal static IAskRequests? Shared { get; set; }

        // Startup: the real store over <status dir>/ask, shared by everything that reads
        // requests. Needs no window, so it runs with the relay's early start. Quitting the
        // app removes .app, so a helper sees it gone at once rather than at its next check.
        // Off until AskKeyAnswer has passed review; see AskSeams.AlwaysAskTools.
        internal const bool AlwaysAskToolsOn = false;

        // CB-568: the one switch for approvals read from an agent team's mailbox.
        internal static readonly bool TeammateRequestsOn = true;

        [ExcludeFromCodeCoverage]
        internal static void StartShared()
        {
            if (Shared is not null) return;
            var dirs = new[] { StatusDirectory.Path(), StatusDirectory.LegacyPath() };
            var seams = new AskSeams(() => DateTimeOffset.UtcNow, ClaudeDesktopManager.ProcessAlive, Task.Delay,
                id => AskSessionFacts.Read(dirs, id, ClaudeDesktopManager.ProcessAlive), TranscriptReader.TailLines,
                Environment.ProcessId, line => MirrorLog.Say("ask", line), AlwaysAskTools: AlwaysAskToolsOn);
            var store = new AskRequests(dirs[0], seams);
            // CB-568: a teammate's approvals come from its team's mailbox and need no ask folder, so
            // they are there even when this store cannot run.
            IReadOnlyList<IAskRequests> teammates = TeammateRequestsOn
                ? TeammateSessions.Start(store, dirs, ClaudeDesktopManager.ProcessAlive, line => MirrorLog.Say("ask", line)) : [];
            var started = store.Start();
            IAskRequests[] sources = started ? [store, .. teammates] : [.. teammates];
            Shared = sources.Length == 0 ? null : new AskRequestSources(sources);
            if (!started) return;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => store.Dispose();
        }

        internal string Directory => _dir;

        // False when the directory could not be made private to this user: no .app is
        // written, so every helper finds the app absent and the terminal form carries on.
        internal bool Enabled { get; private set; }

        public event Action<string>? Changed;

        // ---------------------------------------------------------------- lifecycle

        internal bool Start(bool timer = true)
        {
            Enabled = PrepareDirectory();
            if (!Enabled) return false;
            _nextBeat = _seams.Now() + HeartbeatEvery;
            _nextOver = _seams.Now() + OverCheckEvery;
            WriteApp();
            Scan();
            if (timer) _timer = new Timer(_ => Pump(), null, ScanEvery, ScanEvery);
            return true;
        }

        public void Dispose()
        {
            _timer?.Dispose();
            _timer = null;
            if (Enabled) TryDelete(Path.Combine(_dir, ".app"));
            Enabled = false;
        }

        private bool PrepareDirectory()
        {
            try
            {
                var parent = Path.GetDirectoryName(_dir)!;
                if (IsLink(parent) || IsLink(_dir)) { _seams.Log("ask-channel-refused symlink"); return false; }
                System.IO.Directory.CreateDirectory(_dir);
                var seen = Path.Combine(_dir, "seen");
                if (IsLink(seen)) { _seams.Log("ask-channel-refused symlink"); return false; }
                System.IO.Directory.CreateDirectory(seen);
                if (!OperatingSystem.IsWindows())
                {
                    const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                    File.SetUnixFileMode(_dir, Private);
                    File.SetUnixFileMode(seen, Private);
                    if (File.GetUnixFileMode(_dir) != Private) { _seams.Log("ask-channel-refused mode"); return false; }
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _seams.Log($"ask-channel-refused {ex.GetType().Name}");
                return false;
            }
        }

        private static bool IsLink(string path) => new DirectoryInfo(path).LinkTarget is not null;

        // One tick: adopt and drop every pass, beat and check for an ended question on
        // their own clocks. Public to tests so they walk it by hand.
        internal void Pump()
        {
            if (!Enabled || Interlocked.Exchange(ref _pumping, 1) == 1) return;
            try
            {
                Scan();
                var now = _seams.Now();
                if (now >= _nextBeat) { _nextBeat = now + HeartbeatEvery; Beat(); }
                if (now >= _nextOver) { _nextOver = now + OverCheckEvery; CheckOver(); }
            }
            catch (Exception ex) { _seams.Log($"warning ask-pump-failed {ex.GetType().Name}"); }
            finally { Volatile.Write(ref _pumping, 0); }
        }

        internal void Beat()
        {
            _beat++;
            WriteApp();
        }

        private void WriteApp() =>
            WriteAtomic(Path.Combine(_dir, ".app"), $"{{\"v\":1,\"pid\":{_seams.AppPid},\"beat\":{_beat}}}");

        // ---------------------------------------------------------------- reading

        public AskRequest? OpenFor(string sessionId)
        {
            lock (_gate) return Oldest(sessionId) is { } e ? Show(e) : null;
        }

        // Everything still open for the session, including a request a newer identical one hides and one
        // whose verdict is written but not yet taken: callers use it to ask "is anything else waiting?"
        // (the key press, the typing check), and leaving one out could let a key or a message land in
        // the wrong dialog. OpenFor is the one that hides them.
        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId)
        {
            lock (_gate)
                return _open.Values.Where(e => e.File.SessionId == sessionId)
                    .OrderBy(e => e.File.At).ThenBy(e => e.Seq).Select(Show).OfType<AskRequest>().ToList();
        }

        public void Refresh() => Scan();

        // How long after a request is let go on read that typing into its session is still refused. On the
        // shipped path a background subagent's dialog was on screen about 0.4 s before the session record
        // said `waiting` (measured at cbf52a1ff, one trial), and in a small pane it reads as nothing.
        internal static readonly TimeSpan LetGoWindow = TimeSpan.FromSeconds(5);
        private readonly Dictionary<string, DateTimeOffset> _letGo = new();

        public bool JustLetGo(string sessionId)
        {
            lock (_gate)
            {
                if (!_letGo.TryGetValue(sessionId, out var at)) return false;
                if (_seams.Now() - at < LetGoWindow) return true;
                _letGo.Remove(sessionId);
                return false;
            }
        }

        // Same ownership rule as the over-rule withdrawal: an entry already Written was claimed by an answer,
        // and is left alone.
        public void Withdraw(string requestId)
        {
            string? session = null;
            Entry? withdrawn = null;
            lock (_gate)
            {
                // A verdict that is written and not yet taken belongs to its answer: the request stays
                // until the helper takes it or AnswerAsync takes it back after five seconds.
                if (_open.TryGetValue(requestId, out var e) && !e.Written)
                {
                    _open.Remove(requestId);
                    withdrawn = e;
                    _closed.Add(requestId);
                    e.Written = true;
                    session = e.File.SessionId;
                }
            }
            if (session is null) return;
            TryWriteVerdict(requestId, AskPrompts.Envelope(requestId, "withdrawn"));
            _seams.Log($"ask-withdrawn-after-key {requestId[..Math.Min(8, requestId.Length)]}");
            var also = new List<string> { session };
            RetireOlderTwins(withdrawn!, also);
            foreach (var x in also.Distinct()) Changed?.Invoke(x);
        }

        // Callers hold _gate: an entry's step, ticks and answers change only under it.
        private static AskRequest? Show(Entry e) => AskPrompts.Build(e.File, e.Step, e.Ticks, e.Answers);

        // An entry whose verdict is written is no longer asking: it waits only for its helper to
        // take it (or for the scan to drop it), and must not hide a later request for the same
        // session behind it.
        private Entry? Oldest(string sessionId) =>
            _open.Values.Where(e => e.File.SessionId == sessionId && !e.Written && !HasNewerTwin(e))
                .OrderBy(e => e.File.At).ThenBy(e => e.Seq).FirstOrDefault();

        // Claude runs one hook and shows one dialog at a time, so of identical open requests (same
        // session, agent, tool and input) only the newest can be live: an older one is a call already
        // answered at the terminal whose helper has not noticed. Callers hold _gate.
        private bool HasNewerTwin(Entry e) => _open.Values.Any(o => o != e && IsNewer(o, e) && SameCall(o.File, e.File));

        private static bool IsNewer(Entry a, Entry b) => a.File.At != b.File.At ? a.File.At > b.File.At : a.Seq > b.Seq;

        private static bool SameCall(AskRequestFile a, AskRequestFile b) =>
            a.SessionId == b.SessionId && a.AgentId == b.AgentId && a.Tool == b.Tool
            && AskOverRule.Canonical(a.ToolInput) == AskOverRule.Canonical(b.ToolInput);

        // The newest of identical requests has closed (answered, withdrawn or its helper gone): close
        // the older ones with it and tell their helpers, so an old card never flashes up and pushes again.
        // Appends the sessions to notify to `changed`.
        private void RetireOlderTwins(Entry closed, List<string> changed)
        {
            var retired = new List<(Entry E, bool Claimed)>();
            lock (_gate)
            {
                foreach (var o in _open.Values.Where(o => o != closed && IsNewer(closed, o) && SameCall(o.File, closed.File)).ToList())
                {
                    _open.Remove(o.File.Id);
                    _closed.Add(o.File.Id);
                    var claimed = !o.Written;
                    o.Written = true;
                    retired.Add((o, claimed));
                }
            }
            foreach (var (o, claimed) in retired)
            {
                if (claimed) TryWriteVerdict(o.File.Id, AskPrompts.Envelope(o.File.Id, "withdrawn"));
                _seams.Log($"ask-withdrawn-older-twin {o.File.Id[..Math.Min(8, o.File.Id.Length)]}");
                changed.Add(o.File.SessionId);
            }
        }

        public bool Answers(string sessionId, DateTimeOffset processStart) =>
            Touched("seen", sessionId) is { } at && at > processStart;

        // When the helper last touched <folder>/<session id>, or null when it never has.
        private DateTimeOffset? Touched(string folder, string sessionId)
        {
            if (!AskRequestFile.SessionShape.IsMatch(sessionId)) return null;
            var path = Path.Combine(_dir, folder, sessionId);
            try { return File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        // Adopts every request in the directory that is whole, ours to read and still
        // being waited on, and drops every open one whose file or helper has gone. Also
        // the restart case: a new instance picks up questions still waiting, from step one.
        internal void Scan()
        {
            var changed = new List<string>();
            string[] names;
            try { names = System.IO.Directory.GetFiles(_dir, "*.req.json").Select(Path.GetFileName).ToArray()!; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            var onDisk = new HashSet<string>();
            var droppedAll = new List<Entry>();
            lock (_gate)
            {
                foreach (var name in names)
                {
                    if (AskRequestFile.IdOfName(name) is not { } id) continue;
                    onDisk.Add(id);
                    if (_open.ContainsKey(id) || _closed.Contains(id)) continue;
                    var entry = Adopt(id, out var result, out var letGoSession);
                    // A read that failed in passing (the file is being written, a permission
                    // flicker) is tried again next scan; it never closes the id.
                    if (result == AdoptResult.Retry) continue;
                    if (entry is not null) { _open[id] = entry; changed.Add(entry.File.SessionId); continue; }
                    _closed.Add(id);
                    // A request that was read and will not be presented is withdrawn, so its
                    // helper ends and the terminal carries on, instead of polling for a day.
                    if (result == AdoptResult.Withdraw)
                    {
                        TryWriteVerdict(id, AskPrompts.Envelope(id, "withdrawn"));
                        _seams.Log($"ask-withdrawn-on-read {id[..8]}");
                        // The dialog this request stood for may be about to appear (or already is) on the
                        // terminal, before the session record says `waiting`: typing is refused for a moment.
                        if (letGoSession is not null) _letGo[letGoSession] = _seams.Now();
                    }
                }
                _closed.RemoveWhere(id => !onDisk.Contains(id));
                _detachedIds.RemoveWhere(id => !onDisk.Contains(id));
                var dropped = new List<Entry>();
                foreach (var (id, e) in _open.ToList())
                {
                    if (onDisk.Contains(id) && (e.File.Detached || _seams.PidAlive(e.File.Pid)) && _seams.Now().ToUnixTimeSeconds() < e.File.Deadline) continue;
                    if (e.File.Detached) TryDelete(Path.Combine(_dir, id + ".req.json"));
                    _open.Remove(id);
                    _closed.Add(id);
                    changed.Add(e.File.SessionId);
                    dropped.Add(e);
                    _seams.Log($"ask-dropped {id[..8]}");
                }
                droppedAll = dropped;
            }
            foreach (var d in droppedAll) RetireOlderTwins(d, changed);
            foreach (var s in changed.Distinct()) Changed?.Invoke(s);
        }

        private enum AdoptResult { Adopted, Retry, Skip, Withdraw }

        // Skip: not ours to answer or already over, nothing to tell the helper (a link or a
        // dead helper). Withdraw: read, and will not be presented.
        private Entry? Adopt(string id, out AdoptResult result, out string? session)
        {
            session = null;
            var path = Path.Combine(_dir, id + ".req.json");
            result = AdoptResult.Skip;
            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is not null) return null;
                if (info.Length > AskRequestFile.MaxBytes) { result = AdoptResult.Withdraw; return null; }
                var file = AskRequestFile.Parse(File.ReadAllText(path), id);
                if (file is null) { result = AdoptResult.Withdraw; return null; }
                session = file.SessionId;
                if (file.Detached) _detachedIds.Add(id);
                if (_seams.Now().ToUnixTimeSeconds() >= file.Deadline)
                {
                    if (file.Detached) TryDelete(path);
                    return null;
                }
                // A detached request outlives its helper by design: only its deadline and its question
                // ending close it.
                if (!file.Detached && !_seams.PidAlive(file.Pid)) return null;
                // A request that cannot be shown whole, or a plan while plans are held on the
                // screen reader's path, is never offered.
                // CB-563: a plan is offered only when the transcript says what mode the session was in
                // before plan mode and that is one whose choices were captured; otherwise it stays on
                // the screen reader's path, as before.
                if (file.IsPlan) file = file with { PriorMode = PriorModeOf(file) };
                if ((file.IsPlan && !AskPrompts.PlanOffered(file.PriorMode)) || (file.TerminalOnly && !file.Detached && !_seams.AlwaysAskTools)
                    || (file.AgentId is not null && !file.Detached && !_seams.HoldSubagentRequests)
                    || (file.Detached && file.IsQuestion)
                    || AskPrompts.Build(file, 0) is null)
                {
                    result = AdoptResult.Withdraw;
                    return null;
                }
                result = AdoptResult.Adopted;
                return new Entry { File = file, Seq = ++_seq };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result = AdoptResult.Retry;
                return null;
            }
        }

        private string? PriorModeOf(AskRequestFile f)
        {
            try
            {
                var path = f.TranscriptFor(_seams.Facts(f.SessionId).TranscriptPath);
                return path is null ? null : AskPrompts.PriorModeOf(_seams.TailLines(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        // ---------------------------------------------------------------- ending

        // Withdraws every request whose question is over (AskOverRule), telling the helper
        // so it ends rather than waiting on a verdict that will never come.
        internal void CheckOver()
        {
            List<Entry> all;
            // Written entries too: one whose verdict nobody took is still over when its session
            // ends or its call has a result. They are never written to again, below.
            lock (_gate) all = _open.Values.ToList();
            var changed = new List<string>();
            // One look at each session per pass; a status file that is missing or unreadable ends
            // a session only when two passes in a row agree, so one missed read (a rewrite in
            // flight) never closes its questions.
            var looked = new Dictionary<string, AskOverRule.Facts>();
            // A strike belongs to a session with something open: one left behind by a request that
            // closed some other way must not make the next request's first missed read count as a second.
            var withOpen = all.Select(o => o.File.SessionId).ToHashSet();
            foreach (var stale in _goneStrikes.Keys.Where(k => !withOpen.Contains(k)).ToList()) _goneStrikes.Remove(stale);
            foreach (var sid in all.Select(o => o.File.SessionId).Distinct())
            {
                var f = _seams.Facts(sid);
                if (f.StatusGone) { _goneStrikes[sid] = _goneStrikes.GetValueOrDefault(sid) + 1; if (_goneStrikes[sid] < 2) f = f with { StatusGone = false }; }
                else _goneStrikes.Remove(sid);
                looked[sid] = f;
            }
            foreach (var e in all)
            {
                var facts = looked[e.File.SessionId];
                var path = e.File.TranscriptFor(facts.TranscriptPath ?? e.File.TranscriptPath);
                var transcript = AskOverRule.Transcript.Unknown;
                if (!string.IsNullOrEmpty(path))
                {
                    // Twins share the session, tool, input and agent: the same command from the main
                    // session and from a subagent are in different files and are not twins.
                    var twins = all.Where(o => o.File.SessionId == e.File.SessionId && o.File.Tool == e.File.Tool
                        && o.File.AgentId == e.File.AgentId
                        && AskOverRule.Canonical(o.File.ToolInput) == AskOverRule.Canonical(e.File.ToolInput))
                        .OrderBy(o => o.File.At).ThenBy(o => o.Seq).ToList();
                    try { transcript = AskOverRule.Read(_seams.TailLines(path), e.File.Tool, e.File.ToolInput, twins.IndexOf(e), twins.Count, e.File.At); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* unreadable: unknown */ }
                }
                var finished = false;
                if (e.File.Detached && e.File.MetaFor(facts.TranscriptPath ?? e.File.TranscriptPath) is { } meta)
                {
                    try { finished = AskOverRule.SubagentFinished(_seams.TailLines(meta)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* unreadable: not finished */ }
                }
                if (!AskOverRule.IsOver(transcript, facts, finished)) continue;
                bool claimed;
                lock (_gate)
                {
                    if (!_open.Remove(e.File.Id)) continue;
                    _closed.Add(e.File.Id);
                    // Whichever of an answer and a withdrawal claims the verdict first owns it:
                    // an entry already Written was claimed by an answer, which is never replaced.
                    claimed = !e.Written;
                    e.Written = true;
                }
                if (claimed) TryWriteVerdict(e.File.Id, AskPrompts.Envelope(e.File.Id, "withdrawn"));
                _seams.Log($"ask-withdrawn {e.File.Id[..8]}");
                changed.Add(e.File.SessionId);
                RetireOlderTwins(e, changed);
            }
            foreach (var s in changed.Distinct()) Changed?.Invoke(s);
        }

        // ---------------------------------------------------------------- answering

        public async Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer)
        {
            Entry e;
            string line2;
            string? movedSession = null;
            lock (_gate)
            {
                if (!_open.TryGetValue(requestId, out e!)) return AskOutcome.Changed;
                // Its helper is gone, so a verdict would reach nobody: the answer is the key press
                // (AskKeyAnswer), made by the caller and ended with Withdraw.
                if (e.File.Detached) return AskOutcome.Refused;
                if (e.Written) return AskOutcome.NoEffect;
                var current = Show(e);
                if (current is null || current.StepHash != stepHash) return AskOutcome.Changed;

                if (e.File.IsQuestion)
                {
                    var questions = AskPrompts.QuestionsOf(e.File.ToolInput)!;
                    if (e.Step == questions.Count)
                    {
                        // The review step of a multi-question form: Submit answers sends them all,
                        // Cancel declines the form, nothing else is an answer.
                        var only = answer.Key is not null && answer.Keys is null && answer.Text is null && !answer.Commit && answer.Note is null;
                        if (!only) return AskOutcome.Refused;
                        if (answer.Key == AskPrompts.SubmitKey) line2 = AskPrompts.QuestionVerdict(e.File, e.Answers);
                        else if (answer.Key == AskPrompts.CancelKey) line2 = AskPrompts.DeclineVerdict();
                        else return AskOutcome.Refused;
                    }
                    else
                    {
                        var r = AskPrompts.AnswerStep(questions[e.Step], current, e.Ticks, answer);
                        if (r.Kind == AskPrompts.StepKind.Refused) return AskOutcome.Refused;
                        if (r.Kind == AskPrompts.StepKind.Toggled)
                        {
                            e.Ticks = r.Ticks!.ToList();
                            movedSession = e.File.SessionId;
                            line2 = "";
                        }
                        else if (questions.Count > 1)
                        {
                            e.Answers.Add(r.Text!);
                            e.Ticks = new List<string>();
                            e.Step++;
                            movedSession = e.File.SessionId;
                            line2 = "";
                        }
                        else line2 = AskPrompts.QuestionVerdict(e.File, new[] { r.Text! });
                    }
                }
                else
                {
                    if (AskPrompts.Decide(e.File, answer) is not { } d) return AskOutcome.Refused;
                    // A hook allow is ignored for an always-ask tool, so one is never written: Allow is the
                    // key press (AskKeyAnswer), made by the caller, and ended with Withdraw.
                    if (e.File.TerminalOnly && d.Choice != AskPrompts.Choice.Deny) return AskOutcome.Refused;
                    line2 = AskPrompts.PermissionVerdict(e.File, d);
                }
                if (movedSession is null) e.Written = true;
            }
            if (movedSession is not null)
            {
                Changed?.Invoke(movedSession);
                return AskOutcome.Advanced;
            }
            if (!TryWriteVerdict(requestId, AskPrompts.Envelope(requestId, "answer") + "\n" + line2))
            {
                lock (_gate) e.Written = false;
                return AskOutcome.NoEffect;
            }
            var took = await WaitForAckAsync(requestId).ConfigureAwait(false);
            if (!took) took = !Retract(requestId, e);
            if (took)
            {
                lock (_gate) { _open.Remove(requestId); _closed.Add(requestId); }
                var also = new List<string> { e.File.SessionId };
                RetireOlderTwins(e, also);
                foreach (var x in also.Distinct()) Changed?.Invoke(x);
            }
            return took ? AskOutcome.Took : AskOutcome.NoEffect;
        }

        // Nobody took the verdict in the wait. Before the phone is told it can answer again, the
        // verdict is taken back by rename, so an old answer can never land after the person has
        // been told to try again. True when it was taken back (and the request is answerable
        // again). False when the file was already gone, which means the helper took it: the
        // answer is reported as taken. A rename that fails for another reason leaves the verdict
        // in place and the entry written, which is the safe side (nothing can answer twice).
        private bool Retract(string id, Entry e)
        {
            var path = Path.Combine(_dir, id + ".ans");
            var tomb = path + "." + Guid.NewGuid().ToString("N")[..8] + ".retracted";
            try
            {
                File.Move(path, tomb);
                TryDelete(tomb);
                lock (_gate) e.Written = false;
                _seams.Log($"ask-verdict-retracted {id[..8]}");
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _seams.Log($"warning ask-retract-failed {ex.GetType().Name}");
                return true;   // not taken, and not taken back either: stays written, reported as no effect
            }
        }

        // The helper deleting its request file is its acknowledgement.
        private async Task<bool> WaitForAckAsync(string id)
        {
            var path = Path.Combine(_dir, id + ".req.json");
            for (var waited = TimeSpan.Zero; waited < AckWait; waited += AckPoll)
            {
                if (!File.Exists(path)) return true;
                await _seams.Delay(AckPoll).ConfigureAwait(false);
            }
            return !File.Exists(path);
        }

        // ---------------------------------------------------------------- files

        // The verdict is written once: an existing one is never replaced, because it may
        // already have been read. The claim that decides who writes is the entry's Written
        // flag, taken under the lock; this is the second guard, a rename that refuses to
        // overwrite, so an answer that lost is reported as lost and never as taken.
        private bool TryWriteVerdict(string id, string content)
        {
            bool detached;
            lock (_gate) detached = _detachedIds.Contains(id);
            if (detached)
            {
                TryDelete(Path.Combine(_dir, id + ".req.json"));
                return true;
            }
            var path = Path.Combine(_dir, id + ".ans");
            if (File.Exists(path)) return false;
            try { WriteAtomic(path, content, overwrite: false); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _seams.Log($"warning ask-verdict-failed {ex.GetType().Name}");
                return false;
            }
        }

        // Written to a hidden temp file beside it and renamed into place, so a reader never
        // sees half a file; readable by this user alone. The temp name is unique, so two
        // writers never share one.
        private static void WriteAtomic(string path, string content, bool overwrite = true)
        {
            var tmp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
            try
            {
                File.WriteAllText(tmp, content, new UTF8Encoding(false));
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(tmp, path, overwrite);
            }
            catch
            {
                TryDelete(tmp);
                throw;
            }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
