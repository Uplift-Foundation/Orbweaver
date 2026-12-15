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
        Action<string> Log);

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
        internal static readonly TimeSpan AckWait = TimeSpan.FromSeconds(2);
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
        private long _seq, _beat;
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
        [ExcludeFromCodeCoverage]
        internal static void StartShared()
        {
            if (Shared is not null) return;
            var dirs = new[] { StatusDirectory.Path(), StatusDirectory.LegacyPath() };
            var seams = new AskSeams(() => DateTimeOffset.UtcNow, ClaudeDesktopManager.ProcessAlive, Task.Delay,
                id => AskSessionFacts.Read(dirs, id, ClaudeDesktopManager.ProcessAlive), TranscriptReader.TailLines,
                Environment.ProcessId, line => MirrorLog.Say("ask", line));
            var store = new AskRequests(dirs[0], seams);
            if (!store.Start()) return;
            Shared = store;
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

        // Callers hold _gate: an entry's step, ticks and answers change only under it.
        private static AskRequest? Show(Entry e) => AskPrompts.Build(e.File, e.Step, e.Ticks, e.Answers);

        private Entry? Oldest(string sessionId) =>
            _open.Values.Where(e => e.File.SessionId == sessionId).OrderBy(e => e.File.At).ThenBy(e => e.Seq).FirstOrDefault();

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
            lock (_gate)
            {
                foreach (var name in names)
                {
                    if (AskRequestFile.IdOfName(name) is not { } id) continue;
                    onDisk.Add(id);
                    if (_open.ContainsKey(id) || _closed.Contains(id)) continue;
                    if (Adopt(id) is { } entry) { _open[id] = entry; changed.Add(entry.File.SessionId); }
                    else _closed.Add(id);
                }
                _closed.RemoveWhere(id => !onDisk.Contains(id));
                foreach (var (id, e) in _open.ToList())
                {
                    if (onDisk.Contains(id) && _seams.PidAlive(e.File.Pid) && _seams.Now().ToUnixTimeSeconds() < e.File.Deadline) continue;
                    _open.Remove(id);
                    _closed.Add(id);
                    changed.Add(e.File.SessionId);
                    _seams.Log($"ask-dropped {id[..8]}");
                }
            }
            foreach (var s in changed.Distinct()) Changed?.Invoke(s);
        }

        private Entry? Adopt(string id)
        {
            var path = Path.Combine(_dir, id + ".req.json");
            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is not null || info.Length > AskRequestFile.MaxBytes) return null;
                var file = AskRequestFile.Parse(File.ReadAllText(path), id);
                if (file is null || !_seams.PidAlive(file.Pid) || _seams.Now().ToUnixTimeSeconds() >= file.Deadline) return null;
                // A request that cannot be shown whole is never offered: the terminal form carries on.
                if (AskPrompts.Build(file, 0) is null) return null;
                return new Entry { File = file, Seq = ++_seq };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        // ---------------------------------------------------------------- ending

        // Withdraws every request whose question is over (AskOverRule), telling the helper
        // so it ends rather than waiting on a verdict that will never come.
        internal void CheckOver()
        {
            List<Entry> all;
            lock (_gate) all = _open.Values.Where(e => !e.Written).ToList();
            var changed = new List<string>();
            foreach (var e in all)
            {
                var facts = _seams.Facts(e.File.SessionId);
                var path = facts.TranscriptPath ?? e.File.TranscriptPath;
                var transcript = AskOverRule.Transcript.Unknown;
                if (!string.IsNullOrEmpty(path))
                {
                    var twins = all.Where(o => o.File.SessionId == e.File.SessionId && o.File.Tool == e.File.Tool
                        && AskOverRule.Canonical(o.File.ToolInput) == AskOverRule.Canonical(e.File.ToolInput))
                        .OrderBy(o => o.File.At).ThenBy(o => o.Seq).ToList();
                    transcript = AskOverRule.Read(_seams.TailLines(path), e.File.Tool, e.File.ToolInput, twins.IndexOf(e), twins.Count);
                }
                var interrupted = AskOverRule.Interrupts(e.File.At, e.File.AgentId, Touched("interrupted", e.File.SessionId));
                if (!AskOverRule.IsOver(transcript, facts, interrupted)) continue;
                lock (_gate)
                {
                    if (!_open.Remove(e.File.Id)) continue;
                    _closed.Add(e.File.Id);
                }
                TryWriteVerdict(e.File.Id, AskPrompts.Envelope(e.File.Id, "withdrawn"));
                _seams.Log($"ask-withdrawn {e.File.Id[..8]}");
                changed.Add(e.File.SessionId);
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
            if (took)
            {
                lock (_gate) { _open.Remove(requestId); _closed.Add(requestId); }
                Changed?.Invoke(e.File.SessionId);
            }
            return took ? AskOutcome.Took : AskOutcome.NoEffect;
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
        // already have been read.
        private bool TryWriteVerdict(string id, string content)
        {
            var path = Path.Combine(_dir, id + ".ans");
            if (File.Exists(path)) return false;
            try { WriteAtomic(path, content); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _seams.Log($"warning ask-verdict-failed {ex.GetType().Name}");
                return false;
            }
        }

        // Written to a hidden temp file beside it and renamed into place, so a reader never
        // sees half a file; readable by this user alone.
        private static void WriteAtomic(string path, string content)
        {
            var tmp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".tmp");
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, path, overwrite: true);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
