using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-568: several stores of questions and approvals as one, so the panel, the peer link,
    // the phone and the typing check go on asking one IAskRequests and none of them knows
    // there are two. The sources' ids cannot collide (32 hex against `tm-`), so a call about
    // one request is put to each in turn and only its owner does anything.
    internal sealed class AskRequestSources : IAskRequests
    {
        private readonly IReadOnlyList<IAskRequests> _sources;

        internal AskRequestSources(params IAskRequests[] sources)
        {
            _sources = sources;
            foreach (var s in sources) s.Changed += id => Changed?.Invoke(id);
        }

        public event Action<string>? Changed;

        // The oldest of what each source would show, not the first of AllOpenFor: that list
        // holds requests a source counts as open and no longer shows (AskRequests has two kinds).
        public AskRequest? OpenFor(string sessionId) =>
            _sources.Select(s => s.OpenFor(sessionId)).OfType<AskRequest>().OrderBy(r => r.AskedAt).FirstOrDefault();

        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) =>
            _sources.SelectMany(s => s.AllOpenFor(sessionId)).OrderBy(r => r.AskedAt).ToList();

        public bool Answers(string sessionId, DateTimeOffset processStart) => _sources.Any(s => s.Answers(sessionId, processStart));

        public bool JustLetGo(string sessionId) => _sources.Any(s => s.JustLetGo(sessionId));

        public bool StillAsked(string requestId) => _sources.Any(s => s.StillAsked(requestId));

        public bool LeadHasNoOpenCall(string requestId) => _sources.Any(s => s.LeadHasNoOpenCall(requestId));

        public bool TeammateStopped(string requestId) => _sources.Any(s => s.TeammateStopped(requestId));

        public void Withdraw(string requestId) { foreach (var s in _sources) s.Withdraw(requestId); }

        public void Refresh() { foreach (var s in _sources) s.Refresh(); }

        // Changed is what a source says of a request it does not have, so it is the answer
        // only when every source says it.
        public async Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer)
        {
            foreach (var s in _sources)
                if (await s.AnswerAsync(requestId, stepHash, answer).ConfigureAwait(false) is var outcome and not AskOutcome.Changed) return outcome;
            return AskOutcome.Changed;
        }
    }
}
