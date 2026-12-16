using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;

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
    // team made later. A 20 ms poll missed one.
    //
    // What it can miss is a request written before the watcher is on: switching one
    // on took 0.4 to 2.6 s there and can take far longer (DeferredWatcher). So this is not
    // the only source. Whoever listens still needs an answer for a request that was
    // never heard.
    //
    // It reads. Nothing here writes, locks or deletes anything under `teams`.
    internal sealed class TeamMailboxWatch : IDisposable
    {
        // Watch switches a watcher on for one `teams` folder, calling `heard` with each
        // path that changed and `lost` once it is on and whenever it has dropped
        // events, which is when every mailbox there has to be read again.
        internal sealed record Seams(
            Func<string, Action<string>, Action, IDisposable> Watch,
            Func<string, bool> FolderExists,
            Func<string, IReadOnlyList<string>> Mailboxes,
            Func<string, string?> Read,
            Action<string> Log);

        // A mailbox is a few kilobytes. This bounds a file that is not one.
        internal const long MaxBytes = 4 << 20;

        // How many ids are remembered as already told. One message raised about four
        // events while it lay there, so an id is needed for a second or so.
        internal const int Remembered = 256;

        private readonly Seams _seams;
        private readonly object _gate = new();
        private readonly Dictionary<string, IDisposable> _watches = new(StringComparer.Ordinal);
        private readonly HashSet<string> _told = new(StringComparer.Ordinal);
        private readonly Queue<string> _toldOrder = new();
        private bool _disposed;

        internal TeamMailboxWatch(Seams seams) => _seams = seams;

        // The team's own folder (`<config dir>/teams/<team>`) and what was said in it,
        // each once. Raised on the watcher's thread, which every watcher in the app
        // shares, so a handler hands slow work on.
        internal event Action<string, TeamMailbox.Request>? Asked;
        internal event Action<string, TeamMailbox.Response>? Answered;

        // The `teams` folders to listen in from now on. Called again whenever the list
        // may have changed: one that does not exist yet is picked up by a later call,
        // and one that has gone or is no longer named is let go.
        internal void Follow(IEnumerable<string> teamsFolders)
        {
            var wanted = teamsFolders.Where(_seams.FolderExists).ToHashSet(StringComparer.Ordinal);
            List<IDisposable> gone;
            lock (_gate)
            {
                if (_disposed) return;
                gone = Take(k => !wanted.Contains(k));
                foreach (var folder in wanted.Where(f => !_watches.ContainsKey(f)))
                    _watches[folder] = _seams.Watch(folder, Heard, () => ReadAll(folder));
            }
            foreach (var w in gone) w.Dispose();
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
            return taken.Select(w => w.Value).ToList();
        }

        // Something at this path changed. Never throws: an exception on the watcher's
        // thread would end the app.
        internal void Heard(string path)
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

                // A message's id is told under its kind: a verdict repeats its request's.
                foreach (var r in mail.Requests) if (First("ask " + r.RequestId)) Asked?.Invoke(box.Team, r);
                foreach (var r in mail.Responses) if (First("answer " + r.RequestId)) Answered?.Invoke(box.Team, r);
            }
            catch (Exception ex) { _seams.Log($"warning team-mailbox-failed {ex.GetType().Name}"); }
        }

        private void ReadAll(string teamsFolder)
        {
            IReadOnlyList<string> files;
            try { files = _seams.Mailboxes(teamsFolder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            foreach (var file in files) Heard(file);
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
        // mailbox". A team's other files (its config, a lock) mean nothing here.
        internal static (string Team, string File)? MailboxAt(string path)
        {
            var name = Path.GetFileName(path);
            var temp = name.IndexOf(".json.tmp.", StringComparison.Ordinal);
            if (temp > 0) name = name[..(temp + ".json".Length)];
            if (name.Length <= ".json".Length || !name.EndsWith(".json", StringComparison.Ordinal)) return null;

            var inbox = Path.GetDirectoryName(path);
            var team = Path.GetDirectoryName(inbox);
            if (Path.GetFileName(inbox) != "inboxes" || string.IsNullOrEmpty(team)) return null;
            return (team, Path.Combine(inbox!, name));
        }

        // ---------------------------------------------------------------- the real files

        internal static Seams Real(Action<string> log) => new(
            (folder, heard, lost) => new DeferredWatcher(() => TurnOn(Build(folder)), w => Wire(w, heard, lost), "TeamMailboxWatch"),
            Directory.Exists, MailboxesIn, ReadShared, log);

        // Built and wired apart from being turned on, which is the call that can block
        // for as long as the disk is busy (DeferredWatcher), so a test covers both
        // without making it.
        internal static FileSystemWatcher Build(string folder) => new(folder)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
        };

        // Excluded from coverage: the one line that starts the operating system's own
        // watcher. TeamMailboxWatchDiskTests makes the call for real.
        [ExcludeFromCodeCoverage]
        private static FileSystemWatcher TurnOn(FileSystemWatcher watcher)
        {
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        internal static void Wire(FileSystemWatcher watcher, Action<string> heard, Action lost)
        {
            watcher.Created += (_, e) => heard(e.FullPath);
            watcher.Changed += (_, e) => heard(e.FullPath);
            watcher.Renamed += (_, e) => heard(e.FullPath);
            watcher.Error += (_, _) => lost();
            // Whatever was written while it was being switched on and is still there.
            lost();
        }

        internal static IReadOnlyList<string> MailboxesIn(string teamsFolder) =>
            Directory.GetDirectories(teamsFolder).Select(t => Path.Combine(t, "inboxes")).Where(Directory.Exists)
                .SelectMany(i => Directory.GetFiles(i, "*.json")).ToList();

        // Shared for everything, delete included, so this read can never be what makes
        // the lead's or a teammate's own write fail.
        internal static string? ReadShared(string file)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > MaxBytes) return null;
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }
}
