using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Orbweaver
{
    // CB-568: hears an agent team's approvals as they are written. A teammate's
    // request sits in the lead's mailbox until the lead takes it, 0.07 to 0.71 s in
    // the four timed on Claude Code 2.1.348, so the two-second scan cannot be the
    // reader and neither can the ask store's 250 ms one. The folder is watched and
    // the file is read inside the watcher's own callback.
    //
    // One recursive FileSystemWatcher per `<config dir>/teams`. Measured on the Mac
    // mini with another process writing the way Claude Code does (a temp file
    // renamed over the mailbox), 200 messages a run: it read all 200 with each held
    // 70 ms and all 200 with each held 20 ms, idle and with ten busy loops running,
    // the slowest read 30.8 ms after the rename. kqueue was faster (5.8 ms at worst)
    // and caught no more, and it needs a handle per folder and its own code for a
    // team made later. A 20 ms poll missed one. No name filter is set because that is
    // how it was measured; a path that is not a mailbox costs one string comparison.
    //
    // What it can miss is a request written before the watcher is on: switching one
    // on took 0.4 to 2.6 s there and can take far longer (DeferredWatcher). The log
    // says when each folder went live and how long that took, so a missed request can
    // be told from a slow start. Whoever listens still needs an answer for a request
    // that was never heard.
    //
    // It reads. Nothing here writes, locks or deletes anything under `teams`.
    internal sealed class TeamMailboxWatch : IDisposable
    {
        // Watch switches a watcher on for one `teams` folder: `heard` is called with each
        // path that changed, `live` once when it is on, and `broke` when it has dropped
        // events or stopped. Later runs something away from the watcher's own thread.
        internal sealed record Seams(
            Func<string, Action<string>, Action, Action, IDisposable> Watch,
            Func<string, bool> FolderExists,
            Func<string, IReadOnlyList<string>> LiveMailboxes,
            Func<string, string?> Read,
            Func<long> Ticks,
            Action<Action> Later,
            Action<string> Log);

        internal const string Inboxes = "inboxes";

        // A mailbox is a few kilobytes. This bounds a file that is not one.
        internal const long MaxBytes = 1 << 20;

        // How many messages are remembered as already told. One message raised about four
        // events while it lay there, so it is needed for a second or so.
        internal const int Remembered = 256;

        private readonly Seams _seams;
        private readonly object _gate = new();
        private readonly Dictionary<string, Watched> _watches = new(StringComparer.Ordinal);
        private readonly HashSet<string> _told = new(StringComparer.Ordinal);
        private readonly Queue<string> _toldOrder = new();
        private bool _disposed;

        // How long a watcher must have lasted to be replaced at once when it breaks. One that
        // breaks sooner is left for the next Follow, so a folder that cannot be watched costs
        // one try each time the list is made and not a loop.
        internal const long Lasted = 10_000;

        private sealed class Watched { internal long From; internal IDisposable? Watcher; }

        internal TeamMailboxWatch(Seams seams) => _seams = seams;

        // The team's own folder (`<config dir>/teams/<team>`) and what is new in one of its
        // mailboxes. Raised on the watcher's thread, which every watcher in the app shares,
        // so a handler hands slow work on.
        internal event Action<string, TeamMailbox.Mail>? Said;

        // Listens in these `teams` folders as well from now on. Called again and again: one
        // that does not exist yet is picked up by a later call, and one that has gone from
        // disk is let go, so it is watched afresh if it comes back. A folder that is merely
        // not named this time stays: which sessions are running changes all day.
        internal void Follow(IEnumerable<string> teamsFolders)
        {
            var wanted = teamsFolders.Where(Watchable).Where(_seams.FolderExists).Distinct(StringComparer.Ordinal).ToList();
            List<IDisposable> gone;
            lock (_gate)
            {
                if (_disposed) return;
                gone = Take(k => !_seams.FolderExists(k));
                foreach (var folder in wanted.Where(f => !_watches.ContainsKey(f))) Start(folder);
            }
            foreach (var w in gone) w.Dispose();
        }

        // A WSL distro's files reach Windows over a network path, where change events are
        // not reliable. Not watched, rather than watched and trusted.
        internal static bool Watchable(string folder) => !folder.StartsWith(@"\\", StringComparison.Ordinal);

        // Callers hold _gate.
        private void Start(string folder)
        {
            var watched = new Watched { From = _seams.Ticks() };
            _watches[folder] = watched;
            watched.Watcher = _seams.Watch(folder, Heard, () =>
            {
                // The account's folder name, never the path: that holds a person's name.
                _seams.Log($"team-mailbox-live {Path.GetFileName(Path.GetDirectoryName(folder))} after {_seams.Ticks() - watched.From} ms");
                ReadLive(folder);
            }, () => _seams.Later(() => Restart(folder, watched)));
        }

        // A watcher that dropped events, stopped or never came on: a new one, which reads what
        // is there when it is on. Never from the watcher's own callback, which stopping it may
        // wait for, and only once however often it says so.
        private void Restart(string folder, Watched broken)
        {
            List<IDisposable> old;
            lock (_gate)
            {
                if (_watches.GetValueOrDefault(folder) != broken) return;
                old = Take(k => k == folder);
                if (_seams.Ticks() - broken.From >= Lasted && _seams.FolderExists(folder)) Start(folder);
            }
            _seams.Log("warning team-mailbox-watch-broke");
            foreach (var w in old) w.Dispose();
        }

        public void Dispose()
        {
            List<IDisposable> all;
            lock (_gate)
            {
                _disposed = true;
                all = Take(_ => true);
            }
            foreach (var w in all) w.Dispose();
        }

        // Callers hold _gate, and dispose what they are given after letting it go:
        // stopping a watcher may wait for its callback, and the callback takes _gate.
        private List<IDisposable> Take(Func<string, bool> which)
        {
            var taken = _watches.Where(w => which(w.Key)).ToList();
            foreach (var (folder, _) in taken) _watches.Remove(folder);
            return taken.Select(w => w.Value.Watcher!).ToList();
        }

        // Something at this path changed, or may have.
        internal void Heard(string path) => Read(path, found: false);

        // Read it again now, whatever the watcher has or has not said.
        internal void Reread(string path) => Read(path, found: true);

        // Never throws: an exception on the watcher's thread would end the app.
        private void Read(string path, bool found)
        {
            try
            {
                if (MailboxAt(path) is not { } box || _seams.Read(box.File) is not { } text) return;
                if (TeamMailbox.Parse(text) is not { } mail)
                {
                    // Written whole by rename, so this is a format nobody has recorded.
                    if (!string.IsNullOrWhiteSpace(text)) _seams.Log("warning team-mailbox-unreadable");
                    return;
                }

                // Requests and idle notices are the lead's mail and verdicts a teammate's, so a
                // row in the wrong mailbox says nothing. A verdict repeats its request's id.
                var fresh = box.IsLead
                    ? new TeamMailbox.Mail(mail.Requests.Where(r => First("ask " + r.RequestId)).ToList(), [],
                        mail.Idles.Where(i => First($"idle {box.Team} {i.Teammate} {i.At.UtcTicks}")).ToList()) { Unusable = mail.Unusable, Found = found }
                    : new TeamMailbox.Mail([], mail.Responses.Where(r => First("answer " + r.RequestId)).ToList(), []);
                if (fresh.Unusable || fresh.Requests.Count + fresh.Responses.Count + fresh.Idles.Count > 0) Said?.Invoke(box.Team, fresh);
            }
            catch (Exception ex) { _seams.Log($"warning team-mailbox-failed {ex.GetType().Name}"); }
        }

        // The lead's mailbox of every team whose lead is running: what may have been written
        // while the watcher was being switched on and is still there.
        private void ReadLive(string teamsFolder)
        {
            IReadOnlyList<string> files;
            try { files = _seams.LiveMailboxes(teamsFolder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            foreach (var file in files) Reread(file);
        }

        private bool First(string key)
        {
            lock (_gate)
            {
                if (!_told.Add(key)) return false;
                _toldOrder.Enqueue(key);
                if (_toldOrder.Count > Remembered) _told.Remove(_toldOrder.Dequeue());
                return true;
            }
        }

        // The mailbox a changed path belongs to, `<team>/inboxes/<name>.json`, or null.
        // Claude Code writes `<name>.json.tmp.<8 hex>` and renames it over the mailbox,
        // and macOS reports both names for one write, so either means "read the
        // mailbox". A team's other files (its config, a lock) mean nothing here, and a
        // team or a name of any other shape than Claude Code's is not opened.
        internal static (string Team, string File, bool IsLead)? MailboxAt(string path)
        {
            var name = Path.GetFileName(path);
            var temp = name.IndexOf(".json.tmp.", StringComparison.Ordinal);
            if (temp > 0) name = name[..(temp + ".json".Length)];
            if (!NameShape.IsMatch(name)) return null;

            var inbox = Path.GetDirectoryName(path);
            var team = Path.GetDirectoryName(inbox);
            if (Path.GetFileName(inbox) != Inboxes || AgentTeam.Sanitize(Path.GetFileName(team)).Length == 0) return null;
            return (team!, Path.Combine(inbox!, name), name == TeamMailbox.LeadName + ".json");
        }

        private static readonly Regex NameShape = new("^[A-Za-z0-9_-]+\\.json\\z", RegexOptions.CultureInvariant);

        // ---------------------------------------------------------------- the real files

        internal static Seams Real(TeamConfig.Reader configs, Func<int, bool> alive, Action<string> log) => new(
            (folder, heard, live, broke) => new DeferredWatcher(() => OrBroke(() => TurnOn(Build(folder)), broke), w => Wire(w, heard, live, broke), "TeamMailboxWatch"),
            Directory.Exists, folder => configs.LiveLeadMailboxes(folder, alive), ReadShared,
            () => Environment.TickCount64, work => System.Threading.Tasks.Task.Run(work), log);

        // Built and wired apart from being turned on, which is the call that can block
        // for as long as the disk is busy (DeferredWatcher), so a test covers both
        // without making it. The buffer is Windows' alone: macOS ignores its size.
        internal static FileSystemWatcher Build(string folder) => new(folder)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
        };

        // DeferredWatcher takes a watcher that cannot start as "the folder is gone" and says
        // nothing. Here that would leave a folder listed as watched and deaf for good.
        internal static FileSystemWatcher OrBroke(Func<FileSystemWatcher> start, Action broke)
        {
            try { return start(); }
            catch { broke(); throw; }
        }

        // Excluded from coverage: the one line that starts the operating system's own
        // watcher. TeamMailboxWatchDiskTests makes the call for real.
        [ExcludeFromCodeCoverage]
        private static FileSystemWatcher TurnOn(FileSystemWatcher watcher)
        {
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        internal static void Wire(FileSystemWatcher watcher, Action<string> heard, Action live, Action broke)
        {
            watcher.Created += (_, e) => heard(e.FullPath);
            watcher.Changed += (_, e) => heard(e.FullPath);
            watcher.Renamed += (_, e) => heard(e.FullPath);
            watcher.Error += (_, _) => broke();
            live();
        }

        // Shared for everything, delete included, so this read can never be what makes
        // the lead's or a teammate's own write fail. A link is not followed, from the
        // file up to its team's folder: above that is the person's own choice of place.
        internal static string? ReadShared(string file)
        {
            try
            {
                var at = new FileInfo(file);
                var folder = at.Directory!;
                var team = folder.Name == Inboxes ? folder.Parent! : folder;
                if (at.LinkTarget is not null || folder.LinkTarget is not null || team.LinkTarget is not null) return null;

                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > MaxBytes) return null;
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }
}
