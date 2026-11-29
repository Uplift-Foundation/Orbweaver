using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-521 round 2: one Muse chat as a phone or a remote Buddy sees it, held headless and thread-safe. The
    // relay and the peer link both serve a chat from this class, the way PaperclipPhoneThread serves phones;
    // MuseChatSession is the UI thread's and is never reached from them.
    //
    // Rows are what the desktop panel shows (MuseHistory.Parse, the same order and text). They are read when
    // a holder arrives (the newest 50), and afterwards only when something says the chat moved: the desk's
    // existing Muse poll publishing a changed entry for this chat (MuseSessions.Changed, which does not name a
    // chat, so the thread compares its own entry in the snapshot), one safety re-read every 60 s while held, and
    // 2 s reads while one of its own sends waits for the reply. Nothing is read while nobody holds it.
    //
    // Numbering, since Muse pages newest-first and only says has_more: while there is more to load, the first
    // held row is BaseWhileMore (100000) and loading older extends downward from it; reaching the start
    // renumbers everything from 0 once (Epoch bumps, and a holder sends a reset). Rows are never dropped while
    // held, so an index a holder has been given keeps meaning the same row.
    internal sealed class MuseRemoteThread
    {
        internal const int BaseWhileMore = 100000;
        internal const int PageSize = 50;
        internal static readonly TimeSpan SafetyEvery = TimeSpan.FromSeconds(60);
        internal static readonly TimeSpan SendPollEvery = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan SendWaitFor = TimeSpan.FromSeconds(120);
        internal static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(1);
        internal const string StillSendingNote = "Still sending the last message.";
        // How long the desk's own "did not confirm" note stays in a thread: until the reply arrives, or this long,
        // whichever is first. After that the person has had every chance to look, and it must not float forever.
        internal static readonly TimeSpan NoteLives = TimeSpan.FromMinutes(10);
        // A re-read that does not reach back to what is held is widened until it does, up to this many events.
        internal const int GapReadLimit = 800;
        // A page is 50 events, not 50 messages: a chat full of non-message events can hold a handful of rows in a page. A first
        // read, and each request for older rows, keeps paging back until it has a screenful of rows or reaches the start, at
        // most this many pages per request (the next request carries on from where this one stopped).
        internal const int ScreenfulRows = 20, MaxPagesPerRequest = 8;

        internal sealed record Snapshot(IReadOnlyList<TranscriptWatch.WireLine> Lines, long Version, int Base, int Epoch, bool HasMore);

        // A held row. Local rows are the desk's own additions (the line just sent, an unconfirmed note) until
        // history carries the message itself.
        private sealed record Held(long Seq, string MessageId, TranscriptWatch.WireLine Line, bool Local, string? Text, DateTime? Until = null, string? Uri = null);

        // What the thread needs from the rest of the app, as constructor arguments so a test builds it with fakes.
        internal sealed record Seams(
            Func<IMuseGateway?> Gateway,
            Func<bool> ReplyEnabled,
            Func<string> NodeId,
            // This chat's entry in the published snapshot, as a string that changes when the entry does.
            Func<string?> Signal,
            // Subscribes to the poll's published changes; returns what ends it.
            Func<Action, IDisposable> OnChanged,
            Func<DateTime> Now,
            Func<TimeSpan, CancellationToken, Task> Delay,
            // The hash of the picture the desk will serve for a message, or null when none can be offered.
            Func<MuseMessage, CancellationToken, Task<string?>> Picture,
            TimeSpan SendConfirmWithin,
            // A picture the thread's rows name is held in the picture store for as long as the thread is held, so a
            // line a phone has been sent can still be answered however many other pictures have been offered since.
            Action<string>? Pin = null,
            Action<string>? Unpin = null);

        private readonly string _key;
        private readonly string? _muse;       // the session id Muse knows; null is the main chat
        private readonly string? _job;        // the task's job id when this is a task
        private readonly Seams _s;
        private readonly Action<MuseRemoteThread> _onEmpty;
        private readonly object _gate = new();
        private readonly object _life = new();
        private readonly SemaphoreSlim _read = new(1, 1);
        private List<Held> _rows = new();
        // By resource: the hash it was offered under, or how it failed. A failure is tried again, a few times and
        // not sooner than PictureRetryAfter, so one hiccup does not leave a line without its picture for good and a
        // picture that can never be offered does not loop.
        private sealed record PictureState(string? Hash, DateTime FailedAt, int Failures);
        private readonly Dictionary<string, PictureState> _pictures = new(StringComparer.Ordinal);
        internal static readonly TimeSpan PictureRetryAfter = TimeSpan.FromSeconds(60);
        internal const int PictureAttempts = 3;
        private long _version;
        private int _epoch;
        private int _base;
        private bool _hasMore;
        private bool _loaded;
        private int _holders;
        private string? _lastSignal;
        private DateTime _lastRead;
        private IDisposable? _subscription;
        private CancellationTokenSource? _life_cts;
        private int _sending;
        private long _newest;
        // The lowest seq of any event read so far, which an older page is asked for with (before_seq).
        private long _oldestRaw = long.MaxValue;
        private TaskCompletionSource _firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<string> _pinned = new(StringComparer.Ordinal);
        private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);

        internal MuseRemoteThread(string key, Seams seams, Action<MuseRemoteThread> onEmpty)
        {
            _key = key;
            _s = seams;
            _onEmpty = onEmpty;
            if (key.StartsWith(MuseScan.TaskKeyPrefix, StringComparison.Ordinal)) _job = key[MuseScan.TaskKeyPrefix.Length..];
            else _muse = key == MuseScan.MainKey ? null
                : key.StartsWith(MuseScan.KeyPrefix, StringComparison.Ordinal) ? key[MuseScan.KeyPrefix.Length..] : key;
        }

        internal string Key => _key;
        internal bool IsTask => _job is not null;
        internal int Holders { get { lock (_gate) return _holders; } }
        internal Task? Waiting { get; private set; }

        internal Snapshot Current()
        {
            lock (_gate) return new Snapshot(_rows.Select(r => r.Line).ToList(), _version, _base, _epoch, _hasMore);
        }

        // ---- lifetime ----------------------------------------------------------

        internal void Hold()
        {
            lock (_life)
            {
                bool first;
                lock (_gate) first = ++_holders == 1;
                if (!first) return;
                _life_cts = new CancellationTokenSource();
                _firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _lastSignal = _s.Signal();
                _subscription = _s.OnChanged(OnPublished);
                var ct = _life_cts.Token;
                _ = ReadAsync(ct);
                _ = SafetyLoopAsync(ct);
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
                _subscription?.Dispose();
                _subscription = null;
                _life_cts?.Cancel();
                _life_cts = null;
                List<string> pinned;
                lock (_gate) { pinned = _pinned.ToList(); _pinned.Clear(); }
                foreach (var hash in pinned) _s.Unpin?.Invoke(hash);
            }
            _onEmpty(this);
        }

        // ---- reads -------------------------------------------------------------

        // Completes when the first read of this hold has finished, whether it found anything or failed, or after `within`
        // has passed. A watch asks before it answers `ok watching`, so the total it states is the one its backfill carries.
        internal async Task WaitFirstReadAsync(TimeSpan within)
        {
            Task first;
            lock (_gate) first = _firstRead.Task;
            await Task.WhenAny(first, Task.Delay(within)).ConfigureAwait(false);
        }

        // The poll published something: re-read only when this chat's own entry moved.
        private void OnPublished()
        {
            var cts = _life_cts;
            if (cts is null) return;
            var now = _s.Signal();
            bool moved;
            lock (_gate)
            {
                moved = now != _lastSignal;
                _lastSignal = now;
            }
            if (moved) _ = ReadAsync(cts.Token);
        }

        // One cheap local check a second, never a read of its own: a read happens when the safety interval has
        // passed since the last one.
        private async Task SafetyLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _s.Delay(CheckEvery, ct).ConfigureAwait(false);
                    bool due;
                    lock (_gate) due = _s.Now() - _lastRead >= SafetyEvery;
                    if (due) await ReadAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        // The newest page of the chat (or a task's recent runs), merged into the held rows.
        internal async Task ReadAsync(CancellationToken ct)
        {
            if (_s.Gateway() is not { } gw) { lock (_gate) _firstRead.TrySetResult(); return; }
            try { await _read.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try
            {
                lock (_gate) _lastRead = _s.Now();
                if (_job is not null) { await ReadTaskAsync(gw, ct).ConfigureAwait(false); return; }
                bool first;
                lock (_gate) first = !_loaded;
                List<MuseMessage> messages;
                bool more;
                long rawOldest;
                if (first)
                {
                    // The first read: a screenful of rows, not just the newest page of events.
                    (messages, more, rawOldest) = await ReadPagesAsync(gw, null, ct).ConfigureAwait(false);
                }
                else
                {
                    var result = (await gw.RequestAsync(MuseRoutes.ChatHistory(_muse, PageSize), ct).ConfigureAwait(false)).Result();
                    messages = MuseHistory.Parse(result, out more).ToList();
                    rawOldest = MuseHistory.OldestSeq(result);
                    more = more && rawOldest != long.MaxValue;
                }
                long heldNewest;
                lock (_gate) heldNewest = _rows.Where(r => !r.Local).Select(r => r.Seq).DefaultIfEmpty(-1).Max();
                // A read that stops short of what is held (more than a page of events since the last one) would leave a
                // silent hole between them: page back with before_seq until it reaches what is held, or give up and start
                // over. before_seq, not a larger limit, because Muse returns at most 200 events whatever the limit.
                var newestPage = messages;
                var newestRaw = rawOldest;
                while (heldNewest >= 0 && more && messages.Count > 0 && messages.Min(m => m.Seq) > heldNewest)
                {
                    if (messages.Count >= GapReadLimit)
                    {
                        // Start over from the newest page, as a first read would, and say so with a new epoch.
                        lock (_gate) { _loaded = false; _rows = _rows.Where(r => r.Local).ToList(); _epoch++; _oldestRaw = long.MaxValue; }
                        messages = newestPage;
                        rawOldest = newestRaw;
                        more = true;
                        break;
                    }
                    var back = (await gw.RequestAsync(MuseRoutes.ChatHistory(_muse, PageSize, rawOldest), ct).ConfigureAwait(false)).Result();
                    var page = MuseHistory.Parse(back, out var pageMore);
                    var pageOldest = MuseHistory.OldestSeq(back);
                    if (pageOldest == long.MaxValue) { more = false; break; }
                    messages = page.Concat(messages).ToList();
                    rawOldest = pageOldest;
                    more = pageMore;
                }
                lock (_gate) _oldestRaw = Math.Min(_oldestRaw, rawOldest);
                var pending = new List<(MuseMessage, string)>();
                var fresh = Rows(messages, pending);
                lock (_gate)
                {
                    _newest = Math.Max(_newest, MuseHistory.NewestSeq(messages));
                    if (_awaitBaseline > 0 && MuseHistory.FindReply(messages, _awaitBaseline) != null) _replied = true;
                    if (!_loaded) { _hasMore = more; _base = more ? BaseWhileMore : 0; _loaded = true; }
                    _rows = Merge(_rows, fresh, messages);
                    _version++;
                }
                if (pending.Count > 0) _ = ResolvePicturesAsync(pending, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { /* a failed read keeps what is held; the next trigger tries again */ }
            finally
            {
                lock (_gate) _firstRead.TrySetResult();
                _read.Release();
            }
        }

        private async Task ReadTaskAsync(IMuseGateway gw, CancellationToken ct)
        {
            var result = (await gw.RequestAsync(MuseRoutes.TasksRuns(MuseTaskRunsSession.RunLimit, _job), ct).ConfigureAwait(false)).Result();
            var turns = MuseTaskRunsSession.Turns(result, _s.Now());
            var rows = turns.Select(t => new Held(0, "", TranscriptWatch.Line("system", t.Text, t.At.ToUnixTimeSeconds()), false, t.Text)).ToList();
            lock (_gate)
            {
                _loaded = true; _hasMore = false; _base = 0;
                _rows = rows;
                _version++;
            }
        }

        // The rows for some messages, at once: a picture that has been offered is on its line, and one that has not
        // is asked for after the rows are out (ResolvePicturesAsync), so a slow or failing picture never holds text
        // back. A message that is only a picture is a row from the start, saying what the picture is, so its index
        // never has to be made later.
        private List<Held> Rows(IReadOnlyList<MuseMessage> messages, List<(MuseMessage Message, string Uri)> pending)
        {
            var rows = new List<Held>();
            var now = _s.Now();
            foreach (var m in messages)
            {
                string? img = null;
                var image = m.Resources.FirstOrDefault(MuseHistory.IsImage);
                if (image is not null)
                {
                    lock (_gate)
                    {
                        if (_pictures.TryGetValue(image.Uri, out var state))
                        {
                            img = state.Hash;
                            if (img is null && state.Failures < PictureAttempts && now - state.FailedAt >= PictureRetryAfter)
                                pending.Add((m, image.Uri));
                        }
                        else pending.Add((m, image.Uri));
                        // One fetch per picture at a time, however many reads name it.
                        if (pending.Count > 0 && pending[^1].Uri == image.Uri && !_inFlight.Add(image.Uri)) pending.RemoveAt(pending.Count - 1);
                    }
                }
                var text = m.Text.Length > 0 ? m.Text : image is not null ? (image.Label.Length > 0 ? image.Label : "Picture") : "";
                if (text.Length == 0) continue;
                var line = TranscriptWatch.Line(m.IsUser ? "user" : "assistant", text,
                    m.AtUtc == DateTime.MinValue ? new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeSeconds()
                        : new DateTimeOffset(m.AtUtc, TimeSpan.Zero).ToUnixTimeSeconds()) with { Img = img };
                rows.Add(new Held(m.Seq, m.MessageId, line, false, null, null, image?.Uri));
            }
            return rows;
        }

        // Fetches and offers each pending picture, one at a time, and puts its hash on the row that names it (a new
        // version, so a watch restates that row). Off the read, so text is already out. A failure is noted for a
        // retry on a later read.
        private async Task ResolvePicturesAsync(List<(MuseMessage Message, string Uri)> pending, CancellationToken ct)
        {
            var landed = false;
            try
            {
                foreach (var (message, uri) in pending)
                {
                    string? hash = null;
                    try { hash = await _s.Picture(message, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception) { /* a failed offer is a failure like any other */ }
                    lock (_gate)
                    {
                        _inFlight.Remove(uri);
                        var failures = _pictures.TryGetValue(uri, out var old) ? old.Failures : 0;
                        _pictures[uri] = hash is null ? new PictureState(null, _s.Now(), failures + 1) : new PictureState(hash, default, 0);
                        if (hash is null) continue;
                        if (_pinned.Add(hash)) _s.Pin?.Invoke(hash);
                        // Every row that names this picture, since two messages can point at one file.
                        _rows = _rows.Select(r => !r.Local && r.Uri == uri ? r with { Line = r.Line with { Img = hash } } : r).ToList();
                        landed = true;
                    }
                }
            }
            finally
            {
                // One new version for the whole batch, not one per picture: the tail restates from the first changed row to
                // the end, so a page of pictures at the top of a long chat would otherwise send every row after it once each.
                lock (_gate)
                {
                    foreach (var (_, uri) in pending) _inFlight.Remove(uri);    // a cancelled batch must not leave its pictures unfetchable
                    if (landed) _version++;
                }
            }
        }

        // Under _gate. History rows at or after the read's oldest seq are replaced by the read (an edited or
        // re-sent event wins); older ones stay; the desk's local rows stay at the end until history has them.
        private List<Held> Merge(List<Held> held, List<Held> fresh, IReadOnlyList<MuseMessage> messages)
        {
            var oldest = messages.Count == 0 ? long.MaxValue : messages.Min(m => m.Seq);
            var ids = messages.Where(m => m.MessageId.Length > 0).Select(m => m.MessageId).ToHashSet(StringComparer.Ordinal);
            var userTexts = messages.Where(m => m.IsUser && m.Seq > _sendBaseline).Select(m => m.Text).ToList();
            var kept = held.Where(h => !h.Local && h.Seq < oldest).ToList();
            var local = new List<Held>();
            foreach (var h in held.Where(h => h.Local))
            {
                // The desk's own note ends when the reply came or its time ran out.
                if (h.Until is { } until && (_replied || _s.Now() >= until)) continue;
                if (h.MessageId.Length > 0 && ids.Contains(h.MessageId)) continue;           // history has it now
                if (h.MessageId.Length == 0 && h.Text is not null && userTexts.Remove(h.Text)) continue;
                local.Add(h);
            }
            return kept.Concat(fresh).Concat(local).ToList();
        }

        private long _sendBaseline;
        private long _awaitBaseline;
        private bool _replied;
        private int _waitGen;   // which send the reply wait is for; a newer send ends the older wait

        // Pages of 50 events back from `cursor` (the newest when null), until a screenful of messages is gathered, the start of
        // the chat is reached, or MaxPagesPerRequest pages have been read. A page with no event at all is the start whatever
        // has_more says. Returns the messages in order, whether there is more beyond, and the lowest seq of any event read.
        private async Task<(List<MuseMessage> Messages, bool More, long Oldest)> ReadPagesAsync(IMuseGateway gw, long? cursor, CancellationToken ct)
        {
            var all = new List<MuseMessage>();
            var more = true;
            var oldest = long.MaxValue;
            for (var pages = 0; pages < MaxPagesPerRequest && more && all.Count < ScreenfulRows; pages++)
            {
                var result = (await gw.RequestAsync(MuseRoutes.ChatHistory(_muse, PageSize, cursor), ct).ConfigureAwait(false)).Result();
                var page = MuseHistory.Parse(result, out var pageMore);
                var raw = MuseHistory.OldestSeq(result);
                if (raw == long.MaxValue) { more = false; break; }
                all.InsertRange(0, page);
                cursor = raw;
                oldest = Math.Min(oldest, raw);
                more = pageMore;
            }
            return (all, more, oldest);
        }

        // One more page of older rows. Muse's read is the newest N, so the page is the extra rows at the front.
        // Returns the count added; 0 when there was nothing older or the read failed.
        internal async Task<int> LoadOlderAsync(CancellationToken ct)
        {
            if (_job is not null || _s.Gateway() is not { } gw) return 0;
            lock (_gate) if (!_hasMore) return 0;
            try { await _read.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return 0; }
            try
            {
                long cursor;
                lock (_gate) cursor = _oldestRaw;
                var (messages, more, pageOldest) = await ReadPagesAsync(gw, cursor, ct).ConfigureAwait(false);
                long firstHeld;
                lock (_gate) firstHeld = _rows.Where(r => !r.Local).Select(r => r.Seq).DefaultIfEmpty(long.MaxValue).Min();
                var pendingOlder = new List<(MuseMessage, string)>();
                var older = Rows(messages.Where(m => m.Seq < firstHeld).ToList(), pendingOlder);
                lock (_gate)
                {
                    _hasMore = more;
                    _oldestRaw = Math.Min(_oldestRaw, pageOldest);
                    if (older.Count == 0 && more) return 0;
                    _rows = older.Concat(_rows).ToList();
                    if (more) _base -= older.Count;
                    else if (_base != 0) { _base = 0; _epoch++; }     // the start: renumber from 0, once
                    _version++;
                    if (pendingOlder.Count > 0) _ = ResolvePicturesAsync(pendingOlder, ct);
                    return older.Count;
                }
            }
            catch (OperationCanceledException) { return 0; }
            catch (Exception) { return 0; }
            finally { _read.Release(); }
        }

        // ---- sending -----------------------------------------------------------

        // A phone's or a remote Buddy's message, through the shared send rule under the desk's one send gate.
        // One at a time per chat. Never retried: an unconfirmed send is reported as such and the user line and the
        // note are in the thread, as the panel adds them.
        internal async Task<MuseSend.Result> SendAsync(string text)
        {
            if (_job is not null) return new MuseSend.Result(MuseSend.Kind.Refused, MuseSend.NotConnectedNote, null, 0);
            if (Interlocked.CompareExchange(ref _sending, 1, 0) != 0)
                return new MuseSend.Result(MuseSend.Kind.Refused, StillSendingNote, null, 0);
            try
            {
                var cts = new CancellationTokenSource();
                var r = await MuseSend.RunAsync(_s.Gateway, _muse, text, _s.ReplyEnabled, _s.NodeId, _s.SendConfirmWithin, () => cts).ConfigureAwait(false);
                if (r.Outcome == MuseSend.Kind.Refused) return r;
                var now = _s.Now();
                var at = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeSeconds();
                int wait;
                lock (_gate)
                {
                    _sendBaseline = r.Baseline;
                    // The wait for this send's reply is armed in the same lock that appends its rows, so no read can
                    // run between the two and see the last send's answer as this one's. A new generation also ends
                    // the wait of the send before it, which would otherwise poll on for a reply it is no longer owed.
                    wait = ++_waitGen;
                    _replied = false;
                    _awaitBaseline = r.Baseline;
                    _rows = _rows.Append(new Held(long.MaxValue, r.SentId ?? "", TranscriptWatch.Line("user", text, at), true, text)).ToList();
                    if (r.Outcome == MuseSend.Kind.Unconfirmed)
                        _rows = _rows.Append(new Held(long.MaxValue, "", TranscriptWatch.Line("system", MuseSend.UnconfirmedNote, at), true, null, now + NoteLives)).ToList();
                    _version++;
                }
                Waiting = WaitForReplyAsync(wait, _life_cts?.Token ?? CancellationToken.None);
                return r;
            }
            finally { Interlocked.Exchange(ref _sending, 0); }
        }

        // 2 s reads until the reply arrives or the wait runs out, and no longer.
        private async Task WaitForReplyAsync(int generation, CancellationToken ct)
        {
            var deadline = _s.Now() + SendWaitFor;
            try
            {
                while (_s.Now() < deadline)
                {
                    await _s.Delay(SendPollEvery, ct).ConfigureAwait(false);
                    await ReadAsync(ct).ConfigureAwait(false);
                    lock (_gate) if (_replied || _waitGen != generation) return;
                }
            }
            catch (OperationCanceledException) { }
        }
    }
}
