using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Orbweaver
{
    internal sealed record TeammateWaitSeams(
        Func<DateTimeOffset> Now,
        // Every team whose lead is running.
        Func<IReadOnlyList<(string Folder, TeamConfig Config)>> LiveTeams,
        Func<TeamConfig, bool> LeadWaiting,
        // Another source has a request open for this session, or has just let one go.
        Func<string, bool> OtherOpen,
        // The last rows of a member's transcript; none while the app has no session for it.
        Func<string, string, IReadOnlyList<string>> TailOf,
        Func<string, TeammateWaitCards.Screen> LeadScreen,
        Action<string> Log);

    // CB-568: the answer for a teammate's request nobody heard, because the app was started
    // after it or the watcher missed it: a card on the lead that says a teammate is waiting
    // at the terminal, and nothing it does not know. docs/cb-568-plan.md section 4.
    //
    // It never shows a command and has no Yes or No. What there is to go on is that the
    // lead's record says `waiting` and that a teammate has a call with no result, and an
    // approved `sleep 45` looks exactly the same (measured), so even one candidate can be the
    // wrong one. "May be" is as much as it says.
    //
    // It is the last of the sources and gives way to everything else: to a real request the
    // moment there is one, and to the screen. The panel, the phone and the peer link stop
    // reading a session's screen while the store has something for it, so a card with no
    // buttons would otherwise take the place of a dialog they could have offered whole.
    internal sealed class TeammateWaitCards : IAskRequests
    {
        // NoCard: there is a dialog the screen readers can offer, or no session to show a card
        // on. LeaveAsIs: the pane is being answered in right now and says nothing.
        internal enum Screen { NoCard, MayShow, LeaveAsIs }

        internal const string IdPrefix = TeammateAskRequests.IdPrefix + "wait-";
        internal const string Title = "A teammate is waiting for approval at the terminal";
        internal const int MostNames = 3;

        private readonly TeammateWaitSeams _seams;
        private readonly object _gate = new();
        private readonly Dictionary<string, AskRequest> _cards = new(StringComparer.Ordinal);
        // Since when everything but the screen has said so, for a lead with no card yet.
        private readonly Dictionary<string, DateTimeOffset> _since = new(StringComparer.Ordinal);

        internal TeammateWaitCards(TeammateWaitSeams seams) => _seams = seams;

        public event Action<string>? Changed;

        // Every two seconds, after the real requests have been looked at.
        internal void Pass()
        {
            var teams = _seams.LiveTeams();
            foreach (var (folder, config) in teams)
            {
                var lead = config.LeadSessionId;
                var names = !_seams.LeadWaiting(config) || _seams.OtherOpen(lead) ? []
                    : config.Members.Where(m => m.Backend != "in-process" && TeammateTranscript.HasOpenCall(_seams.TailOf(folder, m.Name)))
                        .Select(m => AgentTeam.SanitizeName(m.Name)).ToList();
                if (names.Count == 0) { Drop(lead, "over"); continue; }

                // Held for two looks: between a call and its result every teammate looks like this.
                bool shown;
                lock (_gate)
                {
                    shown = _cards.ContainsKey(lead);
                    if (!shown && _since.TryAdd(lead, _seams.Now())) continue;
                    if (!shown && _seams.Now() - _since[lead] < TeammateAskRequests.GoneFor) continue;
                }

                // Last, because it runs a process.
                var screen = _seams.LeadScreen(lead);
                if (screen == Screen.NoCard) Drop(lead, "on-screen");
                if (screen == Screen.MayShow && !shown) Show(lead, names);
            }

            List<string> gone;
            lock (_gate) gone = _cards.Keys.Concat(_since.Keys).Except(teams.Select(t => t.Config.LeadSessionId)).ToList();
            foreach (var lead in gone) Drop(lead, "team-gone");
        }

        // The names are those of this moment and stay: teammates' calls come and go, and a card
        // that changed with them would be a new card, with a new push, each time.
        private void Show(string lead, IReadOnlyList<string> names)
        {
            // The title again as the first line of the preview: the phone shows no title for an
            // approval, and names alone under its "Allow this command to run?" would say nothing.
            var preview = new List<string> { Title };
            if (names.Count <= MostNames) preview.Add("May be: " + string.Join(", ", names));
            var id = IdPrefix + lead;
            lock (_gate)
                _cards[lead] = new AskRequest(id, lead, "", AskRequest.PermissionKind, null, new ChatPrompt(Title, []), preview,
                    AskPrompts.StepHash(id, 0, Title, [], string.Join("\n", preview)), null)
                {
                    TerminalOnly = true, KeyOnly = true, AskedAt = _seams.Now(),
                };
            _seams.Log($"team-wait-shown {lead}");
            Changed?.Invoke(lead);
        }

        private void Drop(string lead, string why)
        {
            bool had;
            lock (_gate) { _since.Remove(lead); had = _cards.Remove(lead); }
            if (!had) return;
            _seams.Log($"team-wait-closed {lead} {why}");
            Changed?.Invoke(lead);
        }

        // ---------------------------------------------------------------- IAskRequests

        public AskRequest? OpenFor(string sessionId)
        {
            AskRequest? card;
            lock (_gate) card = _cards.GetValueOrDefault(sessionId);
            // Asked again at every look, so a real request never shares the session with it.
            return card is not null && !_seams.OtherOpen(sessionId) ? card : null;
        }

        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => OpenFor(sessionId) is { } card ? [card] : [];

        // There is nothing on it to answer.
        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer)
        {
            lock (_gate)
                return Task.FromResult(_cards.Values.Any(c => c.Id == requestId && c.StepHash == stepHash) ? AskOutcome.Refused : AskOutcome.Changed);
        }

        public bool JustLetGo(string sessionId) => false;
        public void Withdraw(string requestId) { }
        public void Refresh() { }
    }
}
