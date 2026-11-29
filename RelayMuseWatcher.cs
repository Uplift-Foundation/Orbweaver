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
        private bool _loading;
        private bool _started;
        private readonly object _lock = new();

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
        internal long Total { get { lock (_lock) return _held.Count == 0 ? 0 : _base + _held.Count; } }

        internal (long Total, IReadOnlyList<string> Windows) Start()
        {
            lock (_lock)
            {
                _started = true;
                var snap = _thread.Current();
                _version = snap.Version;
                if (snap.Lines.Count == 0) return (0, Array.Empty<string>());
                Hold(snap);
                return (Total, Backfill(snap, reset: false));
            }
        }

        // Rows are numbered absolutely, so what this watch holds is a range of the thread's: its first held row is
        // thread index _base, wherever the thread's own base has since moved. A load that prepended older rows (made
        // by this phone or another) therefore changes nothing here, and only a renumber of the whole chat, or rows
        // that went missing, is a reset.
        internal IReadOnlyList<string> Poll()
        {
            lock (_lock)
            {
                // Another call of this watch is loading older rows: it will say what it sent. Leave the version
                // unread so the next tick judges the thread afresh.
                // Registered but not yet answered (the first read is awaited): the `ok watching` goes before any window.
                if (_loading || !_started) return Array.Empty<string>();
                var snap = _thread.Current();
                if (snap.Version == _version) return Array.Empty<string>();
                _version = snap.Version;
                if (snap.Lines.Count == 0) return Array.Empty<string>();
                if (!_backfilled)
                {
                    Hold(snap);
                    return Backfill(snap, reset: false);
                }
                var offset = _base - snap.Base;
                if (snap.Epoch != _epoch || offset < 0 || offset + _held.Count > snap.Lines.Count)
                {
                    Hold(snap);
                    return Backfill(snap, reset: true);
                }
                var windows = TailWindows(SessionId, _base, _held, snap.Lines.Skip(offset).ToList(), snap.Base + snap.Lines.Count);
                _held = snap.Lines.Skip(offset).ToList();
                return windows;
            }
        }

        // `watch` with `before`: load another page and send the rows older than `before` (at most a page of them) as
        // one window run ending there, live false. When the load reached the start every row was renumbered, so it is
        // a reset run from 0 instead. Nothing older, or a `before` at or below the first row: no window.
        internal async Task<IReadOnlyList<string>> OlderAsync(long before, CancellationToken ct)
        {
            lock (_lock)
            {
                if (!_started) return Array.Empty<string>();
                _loading = true;
            }
            try
            {
                var was = _thread.Current();
                // Rows the thread already holds below `before` are served as they are; a load is made only when there
                // are none, so a phone paging through a long chat is not made to wait on Muse for rows already here.
                var held = (int)Math.Clamp(before - was.Base, 0, was.Lines.Count);
                if (held == 0) await _thread.LoadOlderAsync(ct).ConfigureAwait(false);
                var snap = held == 0 ? _thread.Current() : was;
                lock (_lock)
                {
                    if (snap.Epoch != was.Epoch)
                    {
                        _version = snap.Version;
                        Hold(snap);
                        return Backfill(snap, reset: true);
                    }
                    var end = (int)Math.Clamp(before - snap.Base, 0, snap.Lines.Count);
                    if (end <= 0) return Array.Empty<string>();
                    var from = Math.Max(0, end - MuseRemoteThread.PageSize);
                    var windows = TranscriptWatch.Chunk(SessionId, snap.Base + from, snap.Base + snap.Lines.Count, live: false, Slice(snap.Lines, from, end));
                    // What was sent is the page, and the held range grows downward by exactly that. The tail (rows that reached
                    // the thread since this watch last polled) and the version are the next Poll's to judge, so a row or a
                    // picture that arrived while the page was loading is still sent.
                    var pageStart = snap.Base + from;
                    var pageEnd = snap.Base + end;
                    if (_backfilled && pageStart < _base && pageEnd >= _base)
                    {
                        var overlap = (int)(_base - snap.Base) - from;
                        _held = Slice(snap.Lines, from, from + overlap).Concat(_held).ToList();
                        _base = pageStart;
                    }
                    return windows;
                }
            }
            finally
            {
                lock (_lock) _loading = false;
            }
        }

        internal void Release()
        {
            if (_released) return;
            _released = true;
            _thread.Release();
        }

        // What the phone has been sent is the backfill's range, the last 200 rows at most, not every row the thread
        // holds: the rows below it are the phone's to ask for, and must still be there to send.
        private void Hold(MuseRemoteThread.Snapshot snap)
        {
            var from = Math.Max(0, snap.Lines.Count - TranscriptWatch.BackfillLines);
            _held = from == 0 ? snap.Lines : snap.Lines.Skip(from).ToList();
            _base = snap.Base + from;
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

        // The live tail the rule gives, pure: `held` is what was sent, starting at index `firstIndex`; `now` is the same
        // range as it reads now (it may have grown). Rows are compared by role, text, error and img (never `at`) and the
        // tail runs from the first that differs, or from the first new row, to the end; nothing differs and nothing is new:
        // no windows. `total` is the index one past the last row.
        internal static IReadOnlyList<string> TailWindows(string sessionId, int firstIndex,
            IReadOnlyList<TranscriptWatch.WireLine> held, IReadOnlyList<TranscriptWatch.WireLine> now, long total)
        {
            // Rows that went missing: the phone replaces everything by index, from the start of what it is sent.
            if (now.Count < held.Count)
            {
                var start = Math.Max(0, now.Count - TranscriptWatch.BackfillLines);
                return TranscriptWatch.Chunk(sessionId, firstIndex + start, total, live: false, Slice(now, start, now.Count), reset: true);
            }
            var first = -1;
            for (var i = 0; i < held.Count; i++)
                if (!Same(held[i], now[i])) { first = i; break; }
            var from = first >= 0 ? first : held.Count < now.Count ? held.Count : -1;
            return from < 0 ? Array.Empty<string>()
                : TranscriptWatch.Chunk(sessionId, firstIndex + from, total, live: true, Slice(now, from, now.Count));
        }

        internal static bool Same(TranscriptWatch.WireLine a, TranscriptWatch.WireLine b) =>
            a.Role == b.Role && a.Text == b.Text && a.Error == b.Error && a.Img == b.Img;
    }
}
