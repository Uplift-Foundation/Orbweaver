using System.Diagnostics.CodeAnalysis;

namespace Orbweaver
{
    // CB-437: ending a session, once, for every surface that can ask.
    //
    // The orb's own menu, another desktop over the peer link and the phone
    // over the relay all end a session through this, so the three cannot
    // disagree about what "end" means. Before this the rule lived inside
    // SessionManager.EndSession and read SessionManager's own UI-thread state,
    // which is exactly what a headless desk does not have: the mini is always
    // locked, its UI thread never starts, and a far-side handler written
    // against SessionManager.Instance would do nothing there. So the session
    // list is a seam. The local menu hands in SessionManager's statuses; the
    // peer and relay paths hand in RemoteControlSessions.LocalSessions, the
    // same headless snapshot the peer link serves its roster from.
    //
    // The order is the design, and each step is what the local item already
    // did, plus the two things a remote caller needs:
    //
    //   1. resolve the id in the snapshot                       unknown_session
    //   2. SessionPresence.CanEndSession                         not_endable
    //   3. the husk guard: a pid hosting the background daemon
    //      is refused, in SessionDependents' own words           hosting_daemon
    //   4. the session's teammates, collected from the same snapshot before
    //      anything is ended (every session whose Lead chain reaches this
    //      one, nested teams included, cycles cut by a visited set)
    //   5. the session itself: the daemon is asked to stop a background job
    //      (CB-264; signalling a parked job's worker only makes the daemon
    //      resume it on a new pid), otherwise the process is terminated
    //   6. each teammate the same way, carrying on past one that fails
    //   7. wait for the session's pid to go, 250 ms steps, 10 s cap:
    //      decided on the pid, not the snapshot, because the headless
    //      snapshot is memoized for 2 s                ended, or end_failed
    //
    // Between each slow read and the act it informs, the session is looked up
    // again, still on the same pid and still endable (QA's CB-228 finding: a
    // scan can hand an id a new pid while a read runs, and a kill aimed at the
    // old pid would land on whatever holds it now).
    //
    // It never types a key and never reads a pane, so a session sitting on a
    // permission dialog or on Claude Code's /exit background-work menu (CB-414)
    // ends like any other.
    //
    // Awaits deliberately capture the caller's context (no ConfigureAwait):
    // SessionManager calls this from the UI thread and its snapshot reads a
    // UI-thread dictionary, so every re-check must come back there. The slow
    // reads and the kills themselves run on the pool through Task.Run, as
    // CB-228 requires. The peer and relay callers have no context to return to.
    internal sealed class SessionEnder
    {
        internal sealed record Seams(
            Func<IReadOnlyList<(string SessionId, SessionStatus Status)>> Snapshot,
            Func<int, SessionDependents.Verdict> Dependents,
            Func<Dictionary<string, string>?> JobListing,
            Func<string, string?, bool> StopJob,
            Action<int, SessionDependents.Verdict> Terminate,
            Func<int, bool> IsRunning,
            Func<TimeSpan, Task> Delay)
        {
            // Where a teammate that could not be stopped is reported: code
            // and reason only, never a title or folder.
            internal Action<string>? Log { get; init; }
        }

        // What happened. Code is one of PeerEndCodes' far-side words; Why is
        // a sentence a person can be shown, set for the refusals that have one.
        internal sealed record EndOutcome(string Code, string? Why, int TeammatesStopped)
        {
            internal bool Ended => Code == PeerEndCodes.Ended;
        }

        internal static readonly TimeSpan PollStep = TimeSpan.FromMilliseconds(250);
        internal static readonly TimeSpan PollCap = TimeSpan.FromSeconds(10);

        internal const string NotEndableWhy = "It isn't a session this desktop can end.";
        internal const string ChangedWhy = "It changed while it was being ended, so nothing was stopped.";
        internal const string StillRunningWhy = "It was asked to stop and is still running.";

        // The hosting_daemon sentence, read on another machine or a phone.
        // Not SessionDependents.Explain: that is the local menu's own row
        // ("Can't end this: it is your view of ..."), which doubles the
        // "Couldn't end:" prefix and says "your" to the wrong person. Neutral,
        // with the job count, and used verbatim on every remote surface.
        internal static string HostingWhy(SessionDependents.Verdict verdict) => verdict.JobsBelow switch
        {
            0 => "It is hosting the background daemon, so ending it would stop the jobs that run under it.",
            1 => "It is hosting the background daemon and 1 background job, so ending it would stop that job.",
            var n => $"It is hosting the background daemon and {n} background jobs, so ending it would stop them.",
        };

        private readonly Seams _seams;
        private readonly object _gate = new();
        private readonly Dictionary<string, Task<EndOutcome>> _inFlight = new(StringComparer.Ordinal);

        internal SessionEnder(Seams seams) => _seams = seams;

        // One end per session at a time. A second request while the first is
        // out joins it and gets the same answer, rather than starting its own
        // read and racing it to a second kill (the CB-228 double-click
        // finding). The guard is released before the answer is published, so
        // a later request (the next gesture, not a double click) is never
        // swallowed by a finished one.
        //
        // `stopTeam` false ends the session alone. Every caller today passes
        // true: the local item, the peer path and the phone apply one rule
        // (lead decision on the plan's point 3).
        internal async Task<EndOutcome> EndAsync(string sessionId, bool stopTeam = true)
        {
            TaskCompletionSource<EndOutcome>? joined = null;
            Task<EndOutcome>? running;
            lock (_gate)
            {
                if (!_inFlight.TryGetValue(sessionId, out running))
                {
                    joined = new TaskCompletionSource<EndOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inFlight[sessionId] = joined.Task;
                }
            }
            if (running is not null) return await running;

            try
            {
                var outcome = await EndOnceAsync(sessionId, stopTeam);
                Release(sessionId);
                joined!.SetResult(outcome);
                return outcome;
            }
            catch (Exception e)
            {
                Release(sessionId);
                joined!.SetException(e);
                // Observed here: the joiners, if any, see it through their own
                // await; with none, it must not surface later as unobserved.
                _ = joined.Task.Exception;
                throw;
            }
        }

        private void Release(string sessionId)
        {
            lock (_gate) _inFlight.Remove(sessionId);
        }

        private async Task<EndOutcome> EndOnceAsync(string sessionId, bool stopTeam)
        {
            var snapshot = _seams.Snapshot();
            if (Find(snapshot, sessionId) is not { } status)
                return new EndOutcome(PeerEndCodes.UnknownSession, null, 0);
            if (!SessionPresence.CanEndSession(status))
                return new EndOutcome(PeerEndCodes.NotEndable, NotEndableWhy, 0);

            var pid = status.SessionPid;
            var members = stopTeam ? MembersOf(sessionId, snapshot) : [];

            // A read that throws escapes before anything is signalled, which is
            // the direction an irreversible action should fail in.
            var read = _seams.Dependents;
            var dependents = await Task.Run(() => read(pid));
            if (SessionDependents.BlocksTermination(dependents))
                return new EndOutcome(PeerEndCodes.HostingDaemon, HostingWhy(dependents), 0);

            if (!await StopOrTerminateAsync(sessionId, pid, status, dependents))
                return new EndOutcome(PeerEndCodes.UnknownSession, ChangedWhy, 0);

            var stopped = 0;
            foreach (var (memberId, member) in members)
            {
                try
                {
                    if (await EndMemberAsync(memberId, member)) stopped++;
                }
                catch (Exception e)
                {
                    // One teammate that could not be read or stopped does not
                    // keep the others running.
                    _seams.Log?.Invoke($"teammate not stopped: {e.GetType().Name}");
                }
            }

            return await GoneAsync(pid)
                ? new EndOutcome(PeerEndCodes.Ended, null, stopped)
                : new EndOutcome(PeerEndCodes.EndFailed, StillRunningWhy, stopped);
        }

        // The daemon first for a background job, the signal otherwise. False
        // when the session changed under a read and nothing was done.
        private async Task<bool> StopOrTerminateAsync(
            string sessionId, int pid, SessionStatus status, SessionDependents.Verdict dependents)
        {
            if (!StillEndable(sessionId, pid)) return false;

            var source = status.Source;
            var transcript = status.TranscriptPath;
            var listing = _seams.JobListing;
            var stop = _seams.StopJob;
            var stoppedByDaemon = await Task.Run(() =>
                BackgroundJobs.WorthAskingTheDaemon(source, listing(), sessionId)
                && stop(sessionId, transcript));
            if (stoppedByDaemon) return true;

            if (!StillEndable(sessionId, pid)) return false;

            var terminate = _seams.Terminate;
            await Task.Run(() => terminate(pid, dependents));
            return true;
        }

        // A teammate gets the same husk guard and the same daemon-first rule
        // as the session it belongs to. True when it was asked to stop.
        private async Task<bool> EndMemberAsync(string memberId, SessionStatus member)
        {
            var pid = member.SessionPid;
            var read = _seams.Dependents;
            var dependents = await Task.Run(() => read(pid));
            if (SessionDependents.BlocksTermination(dependents))
            {
                _seams.Log?.Invoke($"teammate not stopped: {PeerEndCodes.HostingDaemon}");
                return false;
            }

            return await StopOrTerminateAsync(memberId, pid, member, dependents);
        }

        private async Task<bool> GoneAsync(int pid)
        {
            for (var waited = TimeSpan.Zero; ; waited += PollStep)
            {
                if (!_seams.IsRunning(pid)) return true;
                if (waited >= PollCap) return false;
                await _seams.Delay(PollStep);
            }
        }

        private bool StillEndable(string sessionId, int pid) =>
            Find(_seams.Snapshot(), sessionId) is { } now
            && now.SessionPid == pid
            && SessionPresence.CanEndSession(now);

        private static SessionStatus? Find(IReadOnlyList<(string SessionId, SessionStatus Status)> snapshot, string sessionId)
        {
            foreach (var (id, status) in snapshot)
                if (string.Equals(id, sessionId, StringComparison.Ordinal)) return status;
            return null;
        }

        // Every endable session whose Lead chain reaches `leadId`, in snapshot
        // order. Lead is the lead's session id, the pairing the peer roster's
        // TeamMembersToOffer already relies on. A chain that loops, or that
        // runs into a session not in the snapshot, simply stops.
        internal static IReadOnlyList<(string SessionId, SessionStatus Status)> MembersOf(
            string leadId, IReadOnlyList<(string SessionId, SessionStatus Status)> snapshot)
        {
            var leads = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (id, status) in snapshot)
                if (!string.IsNullOrEmpty(status.Lead)) leads.TryAdd(id, status.Lead);

            var members = new List<(string, SessionStatus)>();
            foreach (var (id, status) in snapshot)
            {
                if (string.Equals(id, leadId, StringComparison.Ordinal) || !SessionPresence.CanEndSession(status)) continue;

                var visited = new HashSet<string>(StringComparer.Ordinal) { id };
                for (var at = id; leads.TryGetValue(at, out var next) && visited.Add(next); at = next)
                {
                    if (!string.Equals(next, leadId, StringComparison.Ordinal)) continue;
                    members.Add((id, status));
                    break;
                }
            }

            return members;
        }

        // The headless desk: the same snapshot the peer link serves its roster
        // from, and the same process seams SessionManager uses. One instance
        // for the process, so a peer and a phone asking to end one session at
        // once join a single attempt. Excluded: each seam is a real process
        // table, daemon or signal.
        [ExcludeFromCodeCoverage]
        internal static SessionEnder Shared => SharedEnder.Value;

        private static readonly Lazy<SessionEnder> SharedEnder = new(() => new SessionEnder(new Seams(
            RemoteControlSessions.LocalSessions,
            SessionDependents.Of,
            BackgroundJobs.SnapshotForScan,
            BackgroundJobs.Stop,
            SessionTerminator.Terminate,
            ProcessLiveness.IsRunning,
            Task.Delay)
        {
            Log = line => MirrorLog.Say("end", line),
        }));
    }
}
