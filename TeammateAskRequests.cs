using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Orbweaver
{
    // The outside effects the teammate store has, as seams, for the reason AskSeams are:
    // every rule runs in a test with no thread, no file and no process.
    internal sealed record TeammateAskSeams(
        Func<DateTimeOffset> Now,
        // A team folder's config.json, or null when it is gone or cannot be read, and whether it is there.
        Func<string, TeamConfig?> Config,
        Func<string, bool> TeamExists,
        Func<int, bool> PidAlive,
        // When that process started, or null when that cannot be told.
        Func<int, DateTimeOffset?> StartedAt,
        // What the app knows of a session, the lead's or a teammate's.
        Func<string, AskOverRule.Facts> Facts,
        // The lead's own record says a dialog is up (SessionPark: only a yes means anything).
        Func<TeamConfig, bool> LeadWaiting,
        // The session id of one team's member, or null while the app has no session for it.
        Func<string, string, string?> SessionOf,
        Func<string, IReadOnlyList<string>> TailLines,
        // Reads these mailboxes again, now.
        Action<IReadOnlyList<string>> Reread,
        // Runs the pass away from the watcher's thread; a test runs it in place.
        Action<Action> Later,
        Action<string> Log);

    // CB-568: the approvals an agent team's teammates wait for, read from the mailbox they
    // ask their lead through. A second source behind IAskRequests and not more entries in
    // AskRequests: that store is a file protocol with a helper at the other end, and here
    // nobody is waiting for a file. docs/cb-568-plan.md sections 1 and 2.
    //
    // In memory only. A request is shown on the LEAD's session, because that is where
    // Claude Code draws the dialog, and it is answered by that dialog's own keys
    // (AskKeyAnswer). Nothing here ever decides for a person, and nothing is written
    // under `teams`: the verdict is the lead's to sign.
    //
    // What does NOT end a request matters as much as what does. The lead empties its
    // mailbox within a second of every request, a session record that stops saying
    // `waiting` proves nothing (SessionPark), and an approval can wait for hours, so none
    // of those closes a card.
    internal sealed class TeammateAskRequests : IAskRequests
    {
        internal const string IdPrefix = "tm-";
        internal const int MostOpenPerTeam = 32;

        // How long a team, a lead or a teammate must have been gone before its requests are.
        // Two looks of the two-second pass, with room for a timer that runs early: one
        // missed read of a file being rewritten closes nothing.
        internal static readonly TimeSpan GoneFor = TimeSpan.FromSeconds(1.5);

        // A request older than this when first seen was not just written, and how long one like
        // that is kept aside for its lead to say it is waiting.
        internal static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(10), AsideFor = TimeSpan.FromSeconds(30);

        // A process that started later than this after a request is not the one it was written to.
        // Start times are to the second.
        internal static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(2);

        private static readonly Regex IdShape = new("^[A-Za-z0-9_-]{1,80}\\z", RegexOptions.CultureInvariant);

        private sealed class Entry
        {
            internal required string Team;
            internal required TeamMailbox.Request Asked;
            internal required DateTimeOffset At;
            internal required DateTimeOffset Heard;
            internal required long Seq;
            // Not heard as it was written: shown only once its lead says it is waiting.
            internal required bool Late;
            // Why it will not be shown, when it will not: its lead is marked let go instead.
            internal string? NotShown;
            // The request as shown, once its lead is known and running. Null until then.
            internal AskRequest? Shown;
            // The team's config as last read: one that cannot be read now has not changed whose this is.
            internal TeamConfig? Config;
            internal DateTimeOffset? TeamGone, LeadGone, TeammateDone;
            // The teammate's session and transcript as last known. Both come from its status file,
            // which is cleared away some time after the process stops, and a request outlives that.
            internal string? Mate, MateTranscript;
            internal bool LeadChecked;
        }

        private readonly TeammateAskSeams _seams;
        private readonly object _gate = new();
        // One pass at a time: a request arriving, the timer and a key press all ask for one.
        private readonly object _passing = new();
        private readonly List<Entry> _open = new();
        private readonly Dictionary<string, DateTimeOffset> _letGo = new(StringComparer.Ordinal);
        private long _seq;

        internal TeammateAskRequests(TeammateAskSeams seams) => _seams = seams;

        public event Action<string>? Changed;

        // ---------------------------------------------------------------- hearing

        // New messages from one team's mailboxes. On the watcher's thread, so it only takes
        // them down: the files are read, and Changed raised, away from it.
        internal void Hear(string team, TeamMailbox.Mail mail)
        {
            var ended = new List<(Entry, string)>();
            var (arrived, unusable) = (false, mail.Unusable);
            lock (_gate)
            {
                foreach (var r in mail.Requests)
                {
                    if (!IdShape.IsMatch(r.RequestId) || !IdShape.IsMatch(r.ToolUseId) || !IdShape.IsMatch(r.Teammate)
                        // A name the card would cut (past 48) never matches its own dialog's heading.
                        || AgentTeam.SanitizeName(r.Teammate) != r.Teammate) { unusable = true; continue; }
                    if (_open.Any(e => e.Asked.RequestId == r.RequestId)) continue;
                    var now = _seams.Now();
                    var entry = new Entry
                    {
                        Team = team, Asked = r, At = r.At ?? now, Heard = now, Seq = ++_seq, NotShown = WhyNotShown(team, r),
                        Late = mail.Found || r.At is null || now - r.At.Value > FreshFor,
                    };
                    _open.Add(entry);
                    _seams.Log($"team-ask-caught {Name(entry)}");
                    arrived = true;
                }

                // Both ids: the verdict names the request and repeats its tool call.
                foreach (var v in mail.Responses)
                    ended.AddRange(Take(e => e.Asked.RequestId == v.RequestId && e.Asked.ToolUseId == v.ToolUseId, v.Allowed ? "allowed" : "refused"));
                foreach (var i in mail.Idles)
                    ended.AddRange(Take(e => e.Team == team && e.Asked.Teammate == i.Teammate && i.At > e.At, "teammate-idle"));
            }
            if (ended.Count > 0) _seams.Later(() => Tell(ended));
            if (arrived) _seams.Later(Pass);
            if (!unusable) return;
            _seams.Log("warning team-ask-unusable");
            _seams.Later(() => { if (_seams.Config(team) is { } config) LetGo(config.LeadSessionId); });
        }

        // This lead has a dialog on its terminal that nothing here shows: typing into it is
        // refused until its own session record has had time to say it is waiting.
        private void LetGo(string lead) { lock (_gate) _letGo[lead] = _seams.Now(); }

        // A question is another ticket's (CB-562), and a plan's choices depend on a mode the
        // message does not carry (CB-563). Callers hold _gate.
        private string? WhyNotShown(string team, TeamMailbox.Request r) =>
            r.Tool is AskFormTranscript.ToolName or AskFormTranscript.PlanToolName ? "not-an-approval"
            : _open.Count(e => e.Team == team && e.NotShown is null) >= MostOpenPerTeam ? "too-many" : null;

        // ---------------------------------------------------------------- the pass

        // Every request looked at once: shown when its lead is known and running, closed when
        // it is over. Runs when one arrives, every two seconds, and just before a key press.
        internal void Pass()
        {
            lock (_passing)
            {
                List<Entry> all;
                lock (_gate) all = _open.ToList();
                var facts = new Dictionary<string, AskOverRule.Facts>(StringComparer.Ordinal);
                AskOverRule.Facts Of(string session) => facts.TryGetValue(session, out var f) ? f : facts[session] = _seams.Facts(session);
                foreach (var e in all) Look(e, Of);
            }
        }

        private void Look(Entry e, Func<string, AskOverRule.Facts> facts)
        {
            // Until a config has been read nothing says whose session this is, so it is not shown.
            // Only a config that is not there ends it, and not at once: the team may have been
            // made a moment ago. One that cannot be read ends nothing.
            e.Config = _seams.Config(e.Team) ?? e.Config;
            if (Gone(ref e.TeamGone, !_seams.TeamExists(e.Team))) { End(e, "team-gone"); return; }
            if (e.Config is not { } config) return;

            var lead = facts(config.LeadSessionId);
            var leadGone = lead.StatusGone || lead.ProcessDead || (config.LeadPid > 0 && !_seams.PidAlive(config.LeadPid));
            if (Gone(ref e.LeadGone, leadGone)) { End(e, "lead-gone"); return; }
            // A lead that died leaves its last requests in the file. They are never shown, not
            // even for the moment it takes to be sure.
            if (leadGone) return;
            // And its process number may belong to something else by now. Asked once, and only of one
            // that was not heard as it was written: a running lead empties its mailbox in a second.
            if (e.Late && !e.LeadChecked)
            {
                e.LeadChecked = true;
                if (config.LeadPid > 0 && _seams.StartedAt(config.LeadPid) is { } started && started - e.At > StartSlack) { End(e, "lead-replaced"); return; }
            }

            if (e.NotShown is { } why)
            {
                LetGo(config.LeadSessionId);
                End(e, why);
                return;
            }

            // A teammate the app has no session for yet is unknown, never over.
            if (MateOf(e, facts) is { } mate)
            {
                if (e.MateTranscript is { } path && TeammateTranscript.HasResult(Tail(path), e.Asked.ToolUseId)) { End(e, "answered-in-transcript"); return; }
                // A teammate that stopped while asking leaves its dialog on the lead's screen, and the
                // lead stuck behind it until somebody answers (measured on 2.1.348). So the card stays
                // for as long as the lead says it is waiting. This is the one place where the lead not
                // saying so helps to close one, and only together with the stopped process.
                if (Gone(ref e.TeammateDone, HasStopped(mate) && !_seams.LeadWaiting(config))) { End(e, "teammate-gone"); return; }
            }

            if (e.Shown is not null) return;
            // A live one does not wait for this, because the record lags the dialog. One that was
            // found lying there may have been left by a lead that has since been started again.
            if (e.Late && !_seams.LeadWaiting(config)) { if (_seams.Now() - e.Heard >= AsideFor) End(e, "never-waiting"); return; }
            lock (_gate)
            {
                // Closed by a verdict while this pass was looking.
                if (!_open.Contains(e)) return;
                e.Shown = AskPrompts.BuildTeammate(IdPrefix + e.Asked.RequestId, config.LeadSessionId, e.Asked, e.At);
            }
            Changed?.Invoke(config.LeadSessionId);
        }

        // What the app knows of the teammate that asked, or null while it has no session for it.
        private AskOverRule.Facts? MateOf(Entry e, Func<string, AskOverRule.Facts> facts)
        {
            e.Mate = _seams.SessionOf(e.Team, e.Asked.Teammate) ?? e.Mate;
            if (e.Mate is not { } session) return null;
            var mate = facts(session);
            e.MateTranscript = mate.TranscriptPath ?? e.MateTranscript;
            return mate;
        }

        private static bool HasStopped(AskOverRule.Facts mate) => mate.StatusGone || mate.ProcessDead;

        private bool Gone(ref DateTimeOffset? since, bool gone)
        {
            if (!gone) { since = null; return false; }
            since ??= _seams.Now();
            return _seams.Now() - since.Value >= GoneFor;
        }

        private IReadOnlyList<string> Tail(string path)
        {
            try { return _seams.TailLines(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }

        // ---------------------------------------------------------------- ending

        private void End(Entry e, string why)
        {
            List<(Entry, string)> ended;
            lock (_gate) ended = Take(x => x == e, why);
            Tell(ended);
        }

        // Callers hold _gate and then Tell, without it.
        private List<(Entry, string)> Take(Func<Entry, bool> which, string why)
        {
            var taken = _open.Where(which).ToList();
            foreach (var e in taken) _open.Remove(e);
            return taken.Select(e => (e, why)).ToList();
        }

        private void Tell(List<(Entry E, string Why)> ended)
        {
            foreach (var (e, why) in ended) _seams.Log($"team-ask-closed {Name(e)} {why}");
            foreach (var lead in ended.Select(x => x.E.Shown?.SessionId).OfType<string>().Distinct()) Changed?.Invoke(lead);
        }

        // For the log: the ids and the tool, never the command or any other input.
        private static string Name(Entry e) => $"{e.Asked.RequestId} {e.Asked.ToolUseId} {AgentTeam.SanitizeName(e.Asked.Tool)}";

        // ---------------------------------------------------------------- IAskRequests

        public AskRequest? OpenFor(string sessionId) => AllOpenFor(sessionId).FirstOrDefault();

        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId)
        {
            lock (_gate)
                return _open.Where(e => e.Shown?.SessionId == sessionId).OrderBy(e => e.At).ThenBy(e => e.Seq).Select(e => e.Shown!).ToList();
        }

        // The dialog was seen to go after our own key.
        public void Withdraw(string requestId)
        {
            List<(Entry, string)> ended;
            lock (_gate) ended = Take(e => e.Shown?.Id == requestId, "key-pressed");
            Tell(ended);
        }

        // Reads the two mailboxes of every team with a request open, and looks at each request.
        public void Refresh()
        {
            List<string> files;
            lock (_gate)
                files = _open.SelectMany(e => new[] { TeamMailbox.LeadName, e.Asked.Teammate }
                    .Select(n => Path.Combine(e.Team, TeamMailboxWatch.Inboxes, n + ".json"))).Distinct().ToList();
            _seams.Reread(files);
            Pass();
        }

        public bool JustLetGo(string sessionId)
        {
            lock (_gate)
            {
                if (!_letGo.TryGetValue(sessionId, out var at)) return false;
                if (_seams.Now() - at < AskRequests.LetGoWindow) return true;
                _letGo.Remove(sessionId);
                return false;
            }
        }

        // The last two looks before a key goes in, each read now. False is "not seen to be so",
        // and then no key is pressed.
        //
        // The teammate's transcript has this very call, with no result.
        public bool StillAsked(string requestId) =>
            Shown(requestId) is { } e && MateOf(e, _seams.Facts) is not null
                && e.MateTranscript is { } path && TeammateTranscript.IsOpen(Tail(path), e.Asked.ToolUseId);

        // The teammate that asked is not running any more, so a Yes could start nothing. No still
        // clears the dialog off its lead's screen.
        public bool TeammateStopped(string requestId) =>
            Shown(requestId) is { } e && MateOf(e, _seams.Facts) is { } mate && HasStopped(mate);

        // The lead is not waiting on a call of its own, whose dialog would be in the same pane.
        public bool LeadHasNoOpenCall(string requestId) =>
            Shown(requestId) is { } e && _seams.Facts(e.Shown!.SessionId).TranscriptPath is { } path
                && Tail(path) is { Count: > 0 } rows && !TeammateTranscript.HasOpenCall(rows);

        private Entry? Shown(string requestId) { lock (_gate) return _open.Find(e => e.Shown?.Id == requestId); }

        // There is no verdict to write: Yes and No are keys, and a caller that came here with
        // one has missed KeyOnly. Refused, so a mistake presses and grants nothing.
        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer)
        {
            lock (_gate)
                return Task.FromResult(_open.Any(e => e.Shown?.Id == requestId && e.Shown.StepHash == stepHash) ? AskOutcome.Refused : AskOutcome.Changed);
        }
    }
}
