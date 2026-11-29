using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-521 round 2 (frames-v21): one phone's watch on one Muse row. What it has been sent of the chat and what
    // it is owed next, over the shared MuseRemoteThread. Numbering is the thread's (while Muse has more to
    // load, the first held row is 100000, and loading older extends downward from it; reaching the start
    // renumbers from 0 once). The tail rule is the Paperclip one, a row-by-row compare of role, text and error,
    // with the picture hash compared too.
    internal sealed class MuseRelayWatcher
    {
        private readonly MuseRemoteThread _thread;
        private IReadOnlyList<TranscriptWatch.WireLine> _held = Array.Empty<TranscriptWatch.WireLine>();
        private long _version = -1;
        private int _base, _epoch;
        private bool _backfilled;
        private bool _released;

        internal MuseRelayWatcher(string phoneId, string sessionId, MuseRemoteThread thread)
        {
            PhoneId = phoneId;
            SessionId = sessionId;
            _thread = thread;
        }

        internal string PhoneId { get; }
        internal string SessionId { get; }
        internal MuseRemoteThread Thread => _thread;

        // `total` for `ok watching`: the number one past the last held line.
        internal long Total => _held.Count == 0 ? 0 : _base + _held.Count;

        internal (long Total, IReadOnlyList<string> Windows) Start()
        {
            var snap = _thread.Current();
            _version = snap.Version;
            if (snap.Lines.Count == 0) return (0, Array.Empty<string>());
            Hold(snap);
            return (Total, Backfill(snap, reset: false));
        }

        internal IReadOnlyList<string> Poll()
        {
            var snap = _thread.Current();
            if (snap.Version == _version) return Array.Empty<string>();
            _version = snap.Version;
            if (snap.Lines.Count == 0) return Array.Empty<string>();
            if (!_backfilled)
            {
                Hold(snap);
                return Backfill(snap, reset: false);
            }
            // The chat was renumbered, or lost rows, or its numbering moved under a load this watch did not ask
            // for: the phone replaces everything by index.
            if (snap.Epoch != _epoch || snap.Base != _base || snap.Lines.Count < _held.Count)
            {
                Hold(snap);
                return Backfill(snap, reset: true);
            }
            var first = -1;
            for (var i = 0; i < _held.Count; i++)
                if (!Same(_held[i], snap.Lines[i])) { first = i; break; }
            var from = first >= 0 ? first : _held.Count < snap.Lines.Count ? _held.Count : -1;
            Hold(snap);
            return from < 0 ? Array.Empty<string>()
                : TranscriptWatch.Chunk(SessionId, snap.Base + from, snap.Base + snap.Lines.Count, live: true, Slice(snap.Lines, from, snap.Lines.Count));
        }

        // `watch` with `before`: load another page and send the rows older than `before` as one window run ending
        // there, live false. When the load reached the start, every held row was renumbered, so it is a reset run
        // from 0 instead. Nothing older: no window, and the total unchanged.
        internal async Task<IReadOnlyList<string>> OlderAsync(CancellationToken ct)
        {
            var before = _thread.Current();
            var added = await _thread.LoadOlderAsync(ct).ConfigureAwait(false);
            var snap = _thread.Current();
            _version = snap.Version;
            if (added <= 0 && snap.Epoch == before.Epoch) return Array.Empty<string>();
            var renumbered = snap.Epoch != before.Epoch;
            Hold(snap);
            if (renumbered) return Backfill(snap, reset: true);
            return TranscriptWatch.Chunk(SessionId, snap.Base, snap.Base + snap.Lines.Count, live: false, Slice(snap.Lines, 0, added));
        }

        internal void Release()
        {
            if (_released) return;
            _released = true;
            _thread.Release();
        }

        private void Hold(MuseRemoteThread.Snapshot snap)
        {
            _held = snap.Lines;
            _base = snap.Base;
            _epoch = snap.Epoch;
            _backfilled = true;
        }

        private List<string> Backfill(MuseRemoteThread.Snapshot snap, bool reset)
        {
            var from = Math.Max(0, snap.Lines.Count - TranscriptWatch.BackfillLines);
            return TranscriptWatch.Chunk(SessionId, snap.Base + from, snap.Base + snap.Lines.Count, live: false,
                Slice(snap.Lines, from, snap.Lines.Count), reset);
        }

        private static List<TranscriptWatch.WireLine> Slice(IReadOnlyList<TranscriptWatch.WireLine> all, int from, int to) =>
            all.Skip(from).Take(to - from).ToList();

        internal static bool Same(TranscriptWatch.WireLine a, TranscriptWatch.WireLine b) =>
            a.Role == b.Role && a.Text == b.Text && a.Error == b.Error && a.Img == b.Img;
    }
}
