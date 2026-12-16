using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Orbweaver
{
    // CB-568: which session is a team's member, and which `teams` folders to listen in, both
    // answered from the status files the hooks write. Those are there with no window and
    // with the screen locked, when SessionManager's own scan may not be running.
    //
    // A member is found by what its transcript's first rows say of it (AgentTeamFiles), the
    // team's name and its own, and the newest session wins: a teammate started again under
    // the same name is a new session in the same team.
    internal sealed class TeammateSessions
    {
        // Every status file: the session id, its transcript and when it was last written.
        internal readonly record struct Known(string SessionId, string TranscriptPath, DateTime Written);

        private readonly Func<IReadOnlyList<Known>> _sessions;
        private readonly Func<string, string?> _head;
        private readonly object _gate = new();
        // Only an answer that names a member is kept: a transcript that says nothing yet may.
        private readonly Dictionary<string, AgentTeamFiles.Identity> _members = new(StringComparer.Ordinal);

        internal TeammateSessions(Func<IReadOnlyList<Known>> sessions, Func<string, string?> head) { _sessions = sessions; _head = head; }

        internal string? SessionOf(string teamFolder, string teammate)
        {
            var team = Path.GetFileName(teamFolder);
            foreach (var s in _sessions().OrderByDescending(s => s.Written))
                if (IdentityOf(s.TranscriptPath) is var who && who.Team == team && who.Agent == teammate) return s.SessionId;
            return null;
        }

        private AgentTeamFiles.Identity IdentityOf(string transcript)
        {
            lock (_gate) if (_members.TryGetValue(transcript, out var known)) return known;
            var who = AgentTeamFiles.IdentityIn(_head(transcript));
            if (who != AgentTeamFiles.Nobody)
                lock (_gate)
                {
                    if (_members.Count >= 256) _members.Clear();
                    _members[transcript] = who;
                }
            return who;
        }

        // `<config dir>/teams` for every account the app knows, and for every one a running
        // session's transcript is in (`<config dir>/projects/<project>/<id>.jsonl`), which
        // covers an account nobody has told the app about.
        internal static IReadOnlyList<string> TeamsFolders(IEnumerable<string> configDirs, IEnumerable<Known> sessions) =>
            configDirs.Concat(sessions.Select(s => ConfigDirOf(s.TranscriptPath)).OfType<string>())
                .Select(d => Path.Combine(d.TrimEnd('/', '\\'), "teams")).Distinct(StringComparer.Ordinal).ToList();

        private static string? ConfigDirOf(string transcript)
        {
            var projects = Path.GetDirectoryName(Path.GetDirectoryName(transcript));
            return Path.GetFileName(projects) == "projects" ? Path.GetDirectoryName(projects) : null;
        }

        // The status files as they are now. One that is unreadable or half-written is left out
        // of this look; the next is two seconds away.
        internal static IReadOnlyList<Known> ReadStatusFiles(IEnumerable<string> statusDirs)
        {
            var found = new List<Known>();
            foreach (var dir in statusDirs.Where(Directory.Exists))
                foreach (var file in new DirectoryInfo(dir).GetFiles("*.txt"))
                    try
                    {
                        if (JsonSerializer.Deserialize<SessionStatus>(File.ReadAllText(file.FullName)) is { TranscriptPath.Length: > 0 } status)
                            found.Add(new Known(Path.GetFileNameWithoutExtension(file.Name), status.TranscriptPath, file.LastWriteTimeUtc));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* the next look */ }
            return found;
        }

        // How often the list of folders is made again, in passes of the two-second timer.
        internal const int RelistEvery = 5;

        // Excluded from coverage: the real clock, the real timer and this machine's own
        // folders, handed to classes that are tested with theirs. Kept for the life of the
        // app, like the store it feeds.
        [ExcludeFromCodeCoverage]
        internal static TeammateAskRequests Start(IReadOnlyList<string> statusDirs, Func<int, bool> alive, Action<string> log)
        {
            var configs = new TeamConfig.Reader();
            var sessions = new TeammateSessions(() => ReadStatusFiles(statusDirs), p => AgentTeamFiles.ReadHead(p, AgentTeamFiles.HeadBytes));
            var watch = new TeamMailboxWatch(TeamMailboxWatch.Real(configs, alive, log));
            var store = new TeammateAskRequests(new TeammateAskSeams(() => DateTimeOffset.UtcNow, configs.Read, TeamConfig.Reader.Exists, alive,
                id => AskSessionFacts.Read(statusDirs, id, alive),
                c => SessionPark.RecordStatus(c.LeadPid, c.LeadSessionId) == "waiting", sessions.SessionOf, TranscriptReader.TailLines,
                files => { foreach (var f in files) watch.Reread(f); }, work => System.Threading.Tasks.Task.Run(work), log));
            watch.Said += store.Hear;
            void List() => watch.Follow(TeamsFolders(LocalPersona.UserConfigDirs(), ReadStatusFiles(statusDirs)));
            List();
            var (passes, busy, every) = (0, 0, TimeSpan.FromSeconds(2));
            var timer = new Timer(_ =>
            {
                if (Interlocked.Exchange(ref busy, 1) == 1) return;
                try
                {
                    if (++passes % RelistEvery == 0) List();
                    store.Refresh();
                }
                catch (Exception ex) { log($"warning team-mailbox-pass-failed {ex.GetType().Name}"); }
                finally { Volatile.Write(ref busy, 0); }
            }, null, every, every);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { timer.Dispose(); watch.Dispose(); };
            return store;
        }
    }
}
