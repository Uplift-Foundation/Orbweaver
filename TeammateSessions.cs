using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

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

        // The last rows of a member's transcript, or none while nothing says which it is.
        internal IReadOnlyList<string> TailOf(string teamFolder, string teammate, Func<string, IReadOnlyList<string>> tail)
        {
            var id = SessionOf(teamFolder, teammate);
            return id is null ? [] : tail(_sessions().First(s => s.SessionId == id).TranscriptPath);
        }

        // Whether a card with no buttons may stand for what is on this lead's terminal. The
        // question is the phone's own (PromptFingerprint.Of, with the transcript's help for a
        // question form): anything it can offer, buttons and all, is better than the card. Over
        // every captured screen in the tests it found all that ParseDialog and the peer link do,
        // and the forms taller than their pane besides.
        // A pane that cannot be read offers nothing.
        internal static async Task<TeammateWaitCards.Screen> LookAt(SessionStatus? lead, Func<SessionStatus, bool> answering, Func<SessionStatus, Task<string?>> capture)
        {
            if (lead is null) return TeammateWaitCards.Screen.NoCard;
            if (answering(lead)) return TeammateWaitCards.Screen.LeaveAsIs;
            string? screen;
            try { screen = await capture(lead).ConfigureAwait(false); }
            catch (Exception) { screen = null; }
            // CallForSession (CB-562): a teammate's question form is drawn in the lead's pane, and its call is in
            // the teammate's transcript, not the lead's. Read as the other surfaces read it, so the card never hides it.
            var offered = PromptFingerprint.Of(screen, AskFormTranscript.CallForSession(screen, lead));
            return offered is null || offered.Prompt.Options.Count == 0 ? TeammateWaitCards.Screen.MayShow : TeammateWaitCards.Screen.NoCard;
        }

        internal static SessionStatus? StatusOf(IEnumerable<string> statusDirs, string sessionId)
        {
            foreach (var file in statusDirs.Select(d => Path.Combine(d, sessionId + ".txt")).Where(File.Exists))
                try
                {
                    if (JsonSerializer.Deserialize<SessionStatus>(File.ReadAllText(file)) is not { } status) continue;
                    status.SessionId = sessionId;
                    return status;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* the next look */ }
            return null;
        }

        // When a process started, or null when it is not running or will not say. Not known: whether
        // this is right on a Mac that has slept since, where .NET may count only the time awake. It
        // would then look younger, and a request found in the mailbox after a sleep could be turned
        // away; the card for a request nobody heard is what is left then.
        internal static DateTimeOffset? StartedAt(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return new DateTimeOffset(process.StartTime);
            }
            catch (Exception) { return null; }
        }

        // What a screen path asks before a key (TeammateScreen), answered from what this store and its team list
        // already know: a card open for the lead, the members of the teams it leads, and whether a member is seen
        // stopped. Seen stopped means its status file still names a process that is gone: a member is found only
        // through its status file, so one whose file was removed (it ended cleanly) has no session here and reads as
        // unknown, which is allowed. StatusGone is asked too, for a file that goes between the two reads.
        internal static TeammateScreen.Seams ScreenSeams(IAskRequests store, Func<IReadOnlyList<(string Folder, TeamConfig Config)>> live,
            Func<string, string, string?> sessionOf, Func<string, AskOverRule.Facts> facts)
        {
            IEnumerable<(string Folder, TeamConfig Config)> Led(string lead) => live().Where(t => t.Config.LeadSessionId == lead);
            return new(
                lead => store.AllOpenFor(lead).Count > 0,
                lead => Led(lead).ToList() is { Count: > 0 } teams ? teams.SelectMany(t => t.Config.Members.Select(m => m.Name)).ToList() : null,
                (lead, name) => Led(lead).Any(t => sessionOf(t.Folder, name) is { } mate && facts(mate) is var f && (f.StatusGone || f.ProcessDead)));
        }

        // Excluded from coverage: the real clock, the real timer and this machine's own
        // folders, handed to classes that are tested with theirs. Kept for the life of the
        // app, like the stores it feeds. `hook` is the store of the hook's own requests.
        [ExcludeFromCodeCoverage]
        internal static IReadOnlyList<IAskRequests> Start(IAskRequests hook, IReadOnlyList<string> statusDirs, Func<int, bool> alive, Action<string> log)
        {
            var configs = new TeamConfig.Reader();
            var sessions = new TeammateSessions(() => ReadStatusFiles(statusDirs), p => AgentTeamFiles.ReadHead(p, AgentTeamFiles.HeadBytes));
            static bool Waiting(TeamConfig c) => SessionPark.RecordStatus(c.LeadPid, c.LeadSessionId) == "waiting";
            var watch = new TeamMailboxWatch(TeamMailboxWatch.Real(configs, alive, log));
            var store = new TeammateAskRequests(new TeammateAskSeams(() => DateTimeOffset.UtcNow, configs.Read, TeamConfig.Reader.Exists, alive, StartedAt,
                id => AskSessionFacts.Read(statusDirs, id, alive), Waiting, sessions.SessionOf, TranscriptReader.TailLines,
                files => { foreach (var f in files) watch.Reread(f); }, work => Task.Run(work), log));
            watch.Said += store.Hear;

            IReadOnlyList<(string Folder, TeamConfig Config)> live = [];
            var cards = new TeammateWaitCards(new TeammateWaitSeams(() => DateTimeOffset.UtcNow, () => live, Waiting,
                id => hook.AllOpenFor(id).Count > 0 || store.AllOpenFor(id).Count > 0 || hook.JustLetGo(id) || store.JustLetGo(id),
                (team, who) => sessions.TailOf(team, who, TranscriptReader.TailLines),
                id => LookAt(StatusOf(statusDirs, id), TypingGate.IsAnswering, s => LocalCliChatSession.PickCapture(TerminalFocuser.RouteFor(s))(s)).GetAwaiter().GetResult(), log));

            void List()
            {
                var folders = TeamsFolders(LocalPersona.UserConfigDirs(), ReadStatusFiles(statusDirs));
                watch.Follow(folders);
                live = folders.SelectMany(f => configs.LiveTeams(f, alive)).ToList();
            }
            List();
            TeammateScreen.Shared = ScreenSeams(store, () => live, sessions.SessionOf, id => AskSessionFacts.Read(statusDirs, id, alive));

            var (passes, busy, every) = (0, 0, TimeSpan.FromSeconds(2));
            var timer = new Timer(_ =>
            {
                if (Interlocked.Exchange(ref busy, 1) == 1) return;
                try
                {
                    if (++passes % RelistEvery == 0) List();
                    store.Refresh();
                    cards.Pass();
                }
                catch (Exception ex) { log($"warning team-mailbox-pass-failed {ex.GetType().Name}"); }
                finally { Volatile.Write(ref busy, 0); }
            }, null, every, every);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { timer.Dispose(); watch.Dispose(); };
            return [store, cards];
        }
    }
}
