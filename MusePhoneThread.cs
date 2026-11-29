using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-521 round 2: what a phone's watch and input on a Muse row are served from. Shaped on
    // PaperclipPhoneThread: one headless chat session per Muse orb, shared by every phone watching it and
    // counted, opened by the first holder and closed by the last Release. The session is the same class the
    // desktop panel uses (MuseChatSession for the main chat and side chats, MuseTaskRunsSession for a task), so
    // history, pictures, "load older", the reply switch and the unconfirmed-send rule are the desktop's own and
    // cannot drift from it.
    internal interface IMusePhoneHost
    {
        // This desk can show a Muse chat right now: signed in and a gateway open.
        bool Available { get; }

        // Held until Release(), which the relay calls when the watch ends.
        MusePhoneThread? Acquire(string sessionId, string title);
    }

    internal enum MuseSendResult { Sent, Unconfirmed, Failed }

    internal sealed class MusePhoneThread
    {
        internal sealed record Snapshot(IReadOnlyList<TranscriptWatch.WireLine> Lines, long Version, bool HasMore);

        private readonly IRemoteChatSession _chat;
        private readonly Action<MusePhoneThread> _onEmpty;
        private readonly object _gate = new();
        private readonly object _life = new();
        private IReadOnlyList<TranscriptWatch.WireLine> _lines = Array.Empty<TranscriptWatch.WireLine>();
        private long _version;
        private int _holders;

        internal MusePhoneThread(string sessionId, IRemoteChatSession chat, Action<MusePhoneThread> onEmpty)
        {
            SessionId = sessionId;
            _chat = chat;
            _onEmpty = onEmpty;
        }

        internal string SessionId { get; }
        internal int Holders { get { lock (_gate) return _holders; } }

        internal Snapshot Current()
        {
            lock (_gate) return new Snapshot(_lines, _version, (_chat as IRemoteChatBacklog)?.HasMore ?? false);
        }

        // ---- lifetime ----------------------------------------------------------

        internal void Hold()
        {
            lock (_life)
            {
                bool first;
                lock (_gate) first = ++_holders == 1;
                if (!first) return;
                _chat.TurnAdded += OnTurn;
                _chat.TurnUpdated += OnTurn;
                _chat.StateChanged += OnState;
                if (_chat is IRemoteChatBacklog backlog)
                {
                    backlog.HistoryReplaced += Rebuild;
                    backlog.HistoryPrepended += OnPrepended;
                }
                // History the session already holds (a panel open on this chat, or an earlier holder) is the
                // first read, since no event will announce it.
                Rebuild();
                (_chat as IRemoteChatPanelLifetime)?.PanelOpened();
            }
        }

        internal void Release()
        {
            lock (_life)
            {
                bool last;
                lock (_gate)
                {
                    if (_holders == 0) return;
                    last = --_holders == 0;
                }
                if (!last) return;
                _chat.TurnAdded -= OnTurn;
                _chat.TurnUpdated -= OnTurn;
                _chat.StateChanged -= OnState;
                if (_chat is IRemoteChatBacklog backlog)
                {
                    backlog.HistoryReplaced -= Rebuild;
                    backlog.HistoryPrepended -= OnPrepended;
                }
                _chat.Cancel();
                (_chat as IRemoteChatPanelLifetime)?.PanelClosed();
            }
            _onEmpty(this);
        }

        // ---- reads -------------------------------------------------------------

        // Each event is raised right after the session changed its list, so the copy is taken here, on the
        // thread that changed it, rather than read later from another.
        private void OnTurn(ChatTurn _) => Rebuild();
        private void OnState(RemoteChatState _) => Rebuild();
        private void OnPrepended(int _) => Rebuild();

        private void Rebuild()
        {
            var lines = _chat.History.ToArray().Select(TranscriptWatch.From).ToList();
            lock (_gate)
            {
                _lines = lines;
                _version++;
            }
        }

        // One more page of older turns; false when there is none or the read failed.
        internal async Task<bool> LoadOlderAsync(CancellationToken ct) =>
            _chat is IRemoteChatBacklog b && await b.LoadOlderAsync(ct).ConfigureAwait(false);

        // ---- sending -----------------------------------------------------------

        // A phone's message, through the desktop's own send: refused when Replying from Orbweaver is off, never
        // retried, and a send Muse did not confirm is reported as such (the line is in the history) so the phone
        // says what the desktop says and the person checks before sending it again.
        internal async Task<(MuseSendResult Result, string? Why)> SendAsync(string text)
        {
            var before = _chat.History.Count;
            var outcome = await _chat.SendAsync(text).ConfigureAwait(false);
            var last = _chat.History.LastOrDefault(t => t.Role == ChatRole.System);
            if (outcome == ChatSendOutcome.Failed)
                return (MuseSendResult.Failed, last is not null && _chat.History.Count > before ? last.Text : null);
            return last is { Text: MuseChatSession.UnconfirmedNote } && _chat.History.Count > before
                ? (MuseSendResult.Unconfirmed, MuseChatSession.UnconfirmedNote)
                : (MuseSendResult.Sent, null);
        }
    }

    // The live host: one MusePhoneThread per Muse orb, created on the first Acquire and dropped at the last
    // Release. Every seam is a constructor argument, so a test builds it with fakes.
    internal sealed class MusePhoneThreads : IMusePhoneHost
    {
        private readonly Func<bool> _available;
        private readonly Func<string, string, IRemoteChatSession> _chats;
        private readonly object _gate = new();
        private readonly Dictionary<string, MusePhoneThread> _threads = new(StringComparer.Ordinal);

        internal MusePhoneThreads(Func<bool> available, Func<string, string, IRemoteChatSession> chats)
        {
            _available = available;
            _chats = chats;
        }

        // The desk's own: a headless copy of the panel's session. Excluded from coverage: one line into each of
        // the statics the constructor's seams stand for.
        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
        internal static MusePhoneThreads Live { get; } = new(
            () => OrbweaverSettings.MuseEnabled && SessionManager.MuseGatewayProvider() is not null,
            (id, title) => id.StartsWith(MuseScan.TaskKeyPrefix, StringComparison.Ordinal)
                ? new MuseTaskRunsSession(id, title, () => SessionManager.MuseGatewayProvider())
                : new MuseChatSession(id, title, () => SessionManager.MuseGatewayProvider(),
                    () => OrbweaverSettings.MuseReplyEnabled, MuseChatSession.EnsureNodeId, SessionManager.MuseMediaDir));

        public bool Available => _available();

        internal int Count { get { lock (_gate) return _threads.Count; } }

        public MusePhoneThread? Acquire(string sessionId, string title)
        {
            if (!_available()) return null;
            MusePhoneThread thread;
            lock (_gate)
            {
                if (!_threads.TryGetValue(sessionId, out var existing))
                    _threads[sessionId] = existing = new MusePhoneThread(sessionId, _chats(sessionId, title), Forget);
                thread = existing;
                // Held under the table's lock, so a Release that empties the thread cannot drop it between this
                // lookup and the hold.
                thread.Hold();
            }
            return thread;
        }

        private void Forget(MusePhoneThread thread)
        {
            lock (_gate)
                if (_threads.TryGetValue(thread.SessionId, out var held) && ReferenceEquals(held, thread) && thread.Holders == 0)
                    _threads.Remove(thread.SessionId);
        }
    }

    // One phone's watch on one Muse row: what it has been sent of the chat and what it is owed next. The
    // PaperclipPhoneWatcher's counterpart: it asks the shared thread for its lines on every relay tick (a version
    // compare) and says what changed with the same rule a Paperclip thread uses, which compares role, text and
    // error row by row rather than only the last.
    internal sealed class MusePhoneWatcher
    {
        private readonly MusePhoneThread _thread;
        private IReadOnlyList<TranscriptWatch.WireLine> _held = Array.Empty<TranscriptWatch.WireLine>();
        private long _version = -1;
        private bool _backfilled;
        private bool _released;

        internal MusePhoneWatcher(string phoneId, string sessionId, MusePhoneThread thread)
        {
            PhoneId = phoneId;
            SessionId = sessionId;
            _thread = thread;
        }

        internal string PhoneId { get; }
        internal string SessionId { get; }
        internal MusePhoneThread Thread => _thread;
        internal int Total => _held.Count;

        internal (int Total, IReadOnlyList<string> Windows) Start()
        {
            var snap = _thread.Current();
            _version = snap.Version;
            if (snap.Lines.Count == 0) return (0, Array.Empty<string>());
            Hold(snap.Lines);
            return (snap.Lines.Count, TranscriptWatch.Backfill(SessionId, snap.Lines));
        }

        internal IReadOnlyList<string> Poll()
        {
            var snap = _thread.Current();
            if (snap.Version == _version) return Array.Empty<string>();
            _version = snap.Version;
            if (snap.Lines.Count == 0) return Array.Empty<string>();
            if (!_backfilled)
            {
                Hold(snap.Lines);
                return TranscriptWatch.Backfill(SessionId, snap.Lines);
            }
            // Older turns arrive at the front, so the count grows and the first row differs: a reset backfill
            // is the only honest answer, and the phone replaces by index.
            var change = PaperclipWindowDiff.Diff(_held, null, snap.Lines, null);
            if (change.Kind == PaperclipWindowDiff.Change.Tail && change.From == 0) change = (PaperclipWindowDiff.Change.Reset, 0);
            var windows = PaperclipWindowDiff.Windows(SessionId, snap.Lines, change);
            Hold(snap.Lines);
            return windows;
        }

        // A watch with `before` asks for older turns. Muse's history is one growing window, so the session loads
        // another page and the rows it prepends move every held index: the next Poll sees the first row differ
        // and sends a reset backfill, which is how the phone replaces by index. False when there was nothing older.
        internal Task<bool> LoadOlderAsync(CancellationToken ct) => _thread.LoadOlderAsync(ct);

        internal void Release()
        {
            if (_released) return;
            _released = true;
            _thread.Release();
        }

        private void Hold(IReadOnlyList<TranscriptWatch.WireLine> lines)
        {
            _held = lines;
            _backfilled = true;
        }
    }
}
