using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Orbweaver
{
    // An IAskRequests with no directory behind it, for the panel, peer and phone
    // tests that need a request open without a helper process. Tests open and
    // close requests directly and read back what was answered.
    internal sealed class InMemoryAskRequests : IAskRequests
    {
        private readonly object _gate = new();
        private readonly List<AskRequest> _open = new();
        private readonly Dictionary<string, DateTimeOffset> _hooked = new();

        // What AnswerAsync returns, unless the request is gone or the step stale.
        internal AskOutcome NextOutcome { get; set; } = AskOutcome.Took;

        // Every answer AnswerAsync was given, in order.
        internal List<(string RequestId, string StepHash, AskAnswer Answer)> Answered { get; } = new();

        public event Action<string>? Changed;

        internal void Open(AskRequest request, bool notify = true)
        {
            lock (_gate)
            {
                _open.Add(request);
                _hooked[request.SessionId] = DateTimeOffset.MaxValue;
            }
            if (notify) Changed?.Invoke(request.SessionId);
        }

        // Replaces a request in place, as a form moving to its next step does. notify false
        // moves it without telling anyone, the instant between a store moving and its
        // listeners hearing of it.
        internal void Step(AskRequest request, bool notify = true)
        {
            lock (_gate)
            {
                var i = _open.FindIndex(r => r.Id == request.Id);
                if (i >= 0) _open[i] = request;
            }
            if (notify) Changed?.Invoke(request.SessionId);
        }

        internal void Close(string requestId, bool notify = true)
        {
            string? session;
            lock (_gate)
            {
                session = _open.FirstOrDefault(r => r.Id == requestId)?.SessionId;
                _open.RemoveAll(r => r.Id == requestId);
            }
            if (session is not null && notify) Changed?.Invoke(session);
        }

        // The session ran the hook at `touched` (default: always newer than any process).
        internal void MarkHooked(string sessionId, DateTimeOffset? touched = null) { lock (_gate) _hooked[sessionId] = touched ?? DateTimeOffset.MaxValue; }

        public AskRequest? OpenFor(string sessionId)
        {
            lock (_gate) return _open.FirstOrDefault(r => r.SessionId == sessionId);
        }

        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId)
        {
            lock (_gate) return _open.Where(r => r.SessionId == sessionId).ToList();
        }

        internal readonly List<string> Withdrawn = new();

        // A test sets it to see a caller survive a store whose Withdraw throws.
        internal bool ThrowOnWithdraw;

        public void Withdraw(string requestId)
        {
            if (ThrowOnWithdraw) throw new IOException("folder gone");
            string? session;
            lock (_gate)
            {
                session = _open.FirstOrDefault(r => r.Id == requestId)?.SessionId;
                _open.RemoveAll(r => r.Id == requestId);
                Withdrawn.Add(requestId);
            }
            if (session is not null) Changed?.Invoke(session);
        }

        // Sessions whose requests the store has just let go; a test sets it and clears it.
        internal readonly HashSet<string> LetGo = new();
        public bool JustLetGo(string sessionId) { lock (_gate) return LetGo.Contains(sessionId); }

        internal int Refreshes;
        public void Refresh() { lock (_gate) Refreshes++; OnRefresh?.Invoke(Refreshes); }

        // What a test has happen between two looks, by the number of the refresh.
        internal Action<int>? OnRefresh;

        // What the transcripts say before a key for a teammate (CB-568).
        internal bool Unanswered = true, LeadClear = true, Stopped;
        public bool StillAsked(string requestId) => Unanswered;
        public bool LeadHasNoOpenCall(string requestId) => LeadClear;
        public bool TeammateStopped(string requestId) => Stopped;

        public bool Answers(string sessionId, DateTimeOffset processStart)
        {
            lock (_gate) return _hooked.TryGetValue(sessionId, out var touched) && touched > processStart;
        }

        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer)
        {
            lock (_gate)
            {
                var current = _open.FirstOrDefault(r => r.Id == requestId);
                if (current is null || current.StepHash != stepHash) return Task.FromResult(AskOutcome.Changed);
                Answered.Add((requestId, stepHash, answer));
            }
            return Task.FromResult(NextOutcome);
        }
    }
}
