using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // A Muse chat panel (CB-521): the main chat or a side chat, read through
    // chat.history and, only with museReplyEnabled on, written through
    // chat.stream. Shaped on the other remote sessions: a cached object per
    // orb, history loaded when the panel opens, events raised through `post` so
    // the owner can marshal them onto the UI thread.
    //
    // The awaits here do not use ConfigureAwait(false) on purpose: the panel calls in on the UI
    // thread, and resuming there is what keeps the history list's mutations on it.
    //
    // Only what v1 does is implemented, and the rest is absent rather than
    // stubbed: no image attach, no interrupt, no slash commands, no approvals.
    internal sealed class MuseChatSession :
        IRemoteChatSession, IRemoteChatBacklog, IRemoteChatReadOnly, IRemoteChatComposer, IRemoteChatPanelLifetime
    {
        internal const long MediaCapBytes = 20L * 1024 * 1024;
        internal const int PageSize = 50;
        internal static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan WaitFor = TimeSpan.FromSeconds(120);
        internal static readonly TimeSpan ExtendBy = TimeSpan.FromSeconds(20);
        internal static readonly TimeSpan SendConfirmWithin = TimeSpan.FromSeconds(30);

        private readonly string? _muse;                      // the session id Muse knows; null is the main chat
        private readonly Func<IMuseGateway?> _gateway;
        private readonly Func<bool> _replyEnabled;
        private readonly Func<string> _nodeId;
        private readonly string _mediaDir;
        private readonly Func<DateTime> _now;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Action<Action> _post;
        private readonly List<ChatTurn> _history = new();
        private readonly HashSet<string> _shown = new(StringComparer.Ordinal);
        // The lowest seq of any event read so far, which an older page is asked for with (before_seq).
        private long _oldestRaw = long.MaxValue;
        private bool _hasMore;
        private long _newest;
        private CancellationTokenSource? _wait;
        private bool _readOnlyWas;
        private readonly TimeSpan _sendConfirmWithin;

        internal MuseChatSession(
            string sessionKey, string title, Func<IMuseGateway?> gateway, Func<bool> replyEnabled,
            Func<string> nodeId, string mediaDir,
            Func<DateTime>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
            Action<Action>? post = null, TimeSpan? sendConfirmWithin = null)
        {
            _sendConfirmWithin = sendConfirmWithin ?? SendConfirmWithin;
            SessionId = sessionKey;
            _muse = sessionKey == MuseScan.MainKey ? null
                : sessionKey.StartsWith(MuseScan.KeyPrefix, StringComparison.Ordinal)
                    ? sessionKey[MuseScan.KeyPrefix.Length..] : sessionKey;
            DisplayName = title;
            _gateway = gateway;
            _replyEnabled = replyEnabled;
            _nodeId = nodeId;
            _mediaDir = mediaDir;
            _now = now ?? (() => DateTime.UtcNow);
            _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
            _post = post ?? (a => a());
            _readOnlyWas = IsReadOnly;
        }

        public string SessionId { get; }
        public string DisplayName { get; }
        public RemoteChatState State { get; private set; } = RemoteChatState.Disconnected;
        public IReadOnlyList<ChatTurn> History => _history;

        public event Action<ChatTurn>? TurnAdded;
        public event Action<ChatTurn>? TurnUpdated;
        public event Action<RemoteChatState>? StateChanged;
        public event Action? HistoryReplaced;
        public event Action<int>? HistoryPrepended;
        public event Action? ReadOnlyChanged;

        public bool HasMore => _hasMore;
        public bool IsReadOnly => !_replyEnabled();
        public string? ReplyUrl => null;

        // Said in place of the box when replying is off, so the panel does not look truncated.
        public string ComposerHint => IsReadOnly
            ? "Replying from Orbweaver is off. Turn it on in Settings, or reply in the Muse app."
            : $"Message {DisplayName}.";

        // Pushed by the owner when museReplyEnabled flips under an open panel.
        internal void ReplySettingChanged()
        {
            if (IsReadOnly == _readOnlyWas) return;
            _readOnlyWas = IsReadOnly;
            _post(() => ReadOnlyChanged?.Invoke());
        }

        private CancellationTokenSource? _panel;

        // The panel open also watches for turns typed elsewhere (CB-528): after the first load it reads the
        // newest events every PollEvery, until the panel closes.
        public void PanelOpened()
        {
            _panel?.Cancel();
            var cts = _panel = new CancellationTokenSource();
            _ = WatchAsync(cts.Token);
        }

        public void PanelClosed() { _panel?.Cancel(); _panel = null; }

        private async Task WatchAsync(CancellationToken ct)
        {
            await LoadInitialAsync(ct);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // The real clock, not _delay: a delay that returns at once (the tests') would spin this loop.
                    await Task.Delay(PollEvery, ct);
                    await PollOnceAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
        }

        // One read for events newer than any seen, added as turns. A send's own wait does the same reading,
        // so this stands aside while one runs; message ids already shown are never added again.
        internal async Task PollOnceAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _sending) > 0 || Waiting is { IsCompleted: false } || _gateway() is not { } gw) return;
            try
            {
                await _loadGate.WaitAsync(ct);
                try
                {
                    var result = (await gw.RequestAsync(MuseRoutes.ChatHistory(_muse, PageSize), ct)).Result();
                    // A send may have started while the read was out: its message is in this result.
                    if (Volatile.Read(ref _sending) > 0) return;
                    var newest = MuseHistory.Parse(result, out var more).ToList();
                    var rawOldest = MuseHistory.OldestSeq(result);
                    more = more && rawOldest != long.MaxValue;
                    // More events than a page since the last tick (status, task and delta events count): reach back to what is
                    // shown by the rule the phone path uses, or start over past its limit.
                    var reached = await MuseCatchUp.ReachBackAsync(gw, _muse, PageSize, _newest > 0 ? _newest : -1, newest, more, rawOldest, ct);
                    if (Volatile.Read(ref _sending) > 0) return;
                    if (reached.Reset)
                    {
                        await ReloadAsync(gw, ct);
                        EndPollFailure();
                        return;
                    }
                    EndPollFailure();
                    var held = _newest;
                    var fresh = reached.Messages.Where(m => m.Seq > held).ToList();
                    if (fresh.Count == 0) return;
                    _newest = fresh.Max(m => m.Seq);
                    foreach (var m in fresh)
                    {
                        if (m.MessageId.Length > 0 && !_shown.Add(m.MessageId))
                        {
                            // The same message id again with a higher seq is the message re-sent: update its turn in place.
                            if (_byId.TryGetValue(m.MessageId, out var seen) && m.Seq > seen.Seq
                                && MuseHistory.ToTurn(m, await FirstImageAsync(gw, m, ct)) is { } again)
                            {
                                seen.Turn.Text = again.Text;
                                _byId[m.MessageId] = (m.Seq, seen.Turn);
                                _post(() => TurnUpdated?.Invoke(seen.Turn));
                            }
                            continue;
                        }
                        if (MuseHistory.ToTurn(m, await FirstImageAsync(gw, m, ct)) is { } t)
                        {
                            if (m.MessageId.Length > 0) _byId[m.MessageId] = (m.Seq, t);
                            Add(t);
                        }
                    }
                }
                finally { _loadGate.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // Tried again at the next tick; until a poll succeeds the panel is told it is behind.
                _pollFailed = true;
                SetState(RemoteChatState.Error);
            }
        }

        // A failed poll shows as State Error; the next good poll puts it back.
        private bool _pollFailed;
        // What the panel shows for a message id: its seq and its turn, so a re-send can update it.
        private readonly Dictionary<string, (long Seq, ChatTurn Turn)> _byId = new(StringComparer.Ordinal);

        private void EndPollFailure()
        {
            if (!_pollFailed) return;
            _pollFailed = false;
            SetState(RemoteChatState.Connected);
        }

        private void SetState(RemoteChatState s)
        {
            if (State == s) return;
            State = s;
            _post(() => StateChanged?.Invoke(s));
        }

        // ---- history -----------------------------------------------------------

        // One load at a time: opening the panel starts one in the background, and a second
        // overlapping read would race the first over the history list and the media files.
        private readonly SemaphoreSlim _loadGate = new(1, 1);

        internal async Task LoadInitialAsync(CancellationToken ct)
        {
            if (_gateway() is not { } gw) { SetState(RemoteChatState.Disconnected); return; }
            try { await _loadGate.WaitAsync(ct); }
            catch (OperationCanceledException) { return; }
            SetState(RemoteChatState.Connecting);
            try
            {
                await ReloadAsync(gw, ct);
                SetState(RemoteChatState.Connected);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception)
            {
                SetState(RemoteChatState.Error);
            }
            finally { _loadGate.Release(); }
        }

        // The newest screenful read afresh and put in place of what is held (the load gate is held by the caller).
        private async Task ReloadAsync(IMuseGateway gw, CancellationToken ct)
        {
            _oldestRaw = long.MaxValue;
            _newest = 0;
            _byId.Clear();
            var turns = await ReadTurnsAsync(gw, null, ct);
            _history.Clear();
            _history.AddRange(turns);
            _post(() => HistoryReplaced?.Invoke());
        }

        public async Task<bool> LoadOlderAsync(CancellationToken ct)
        {
            if (!_hasMore || _gateway() is not { } gw) return false;
            try { await _loadGate.WaitAsync(ct); }
            catch (OperationCanceledException) { throw; }
            try
            {
                // One page of what is older than anything held: before_seq, not a longer read, since Muse returns at most
                // 200 events whatever the limit and a growing limit stopped there.
                var older = await ReadTurnsAsync(gw, _oldestRaw, ct);
                if (older.Count == 0) return false;
                _history.InsertRange(0, older);
                _post(() => HistoryPrepended?.Invoke(older.Count));
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return false; }
            finally { _loadGate.Release(); }
        }

        // One chat.history read as turns, remembering has_more, the newest seq
        // and which message ids are on screen.
        internal const int ScreenfulRows = 20, MaxPagesPerRequest = 8;

        private async Task<List<ChatTurn>> ReadTurnsAsync(IMuseGateway gw, long? beforeSeq, CancellationToken ct)
        {
            var firstPage = beforeSeq is null;
            // A page is 50 events, not 50 messages: keep paging back until a screenful of messages is gathered, the start of the
            // chat is reached, or MaxPagesPerRequest pages have been read (the next call carries on from where this one stopped).
            var messages = new List<MuseMessage>();
            var more = true;
            var rawOldest = long.MaxValue;
            for (var pages = 0; pages < MaxPagesPerRequest && more && messages.Count < ScreenfulRows; pages++)
            {
                var result = (await gw.RequestAsync(MuseRoutes.ChatHistory(_muse, PageSize, beforeSeq), ct)).Result();
                var page = MuseHistory.Parse(result, out var pageMore);
                var pageOldest = MuseHistory.OldestSeq(result);
                // A page with no event at all is the start of the chat, whatever has_more says.
                if (pageOldest == long.MaxValue) { more = false; break; }
                messages.InsertRange(0, page);
                beforeSeq = pageOldest;
                rawOldest = Math.Min(rawOldest, pageOldest);
                more = pageMore;
            }
            _hasMore = more;
            _oldestRaw = Math.Min(_oldestRaw, rawOldest);
            _newest = Math.Max(_newest, MuseHistory.NewestSeq(messages));
            if (firstPage) _shown.Clear();
            foreach (var m in messages) if (m.MessageId.Length > 0) _shown.Add(m.MessageId);
            var turns = new List<ChatTurn>();
            foreach (var m in messages)
                if (MuseHistory.ToTurn(m, await FirstImageAsync(gw, m, ct)) is { } t)
                {
                    turns.Add(t);
                    if (m.MessageId.Length > 0) _byId[m.MessageId] = (m.Seq, t);
                }
            return turns;
        }

        // ---- media -------------------------------------------------------------

        // The picture's bytes, read back from the cached file: the panel draws ImageBytes, since
        // ImageUrl is for the OpenClaw gateway's own media route and would be fetched from there.
        // The same, for one message; a test seam for the cancel path.
        internal Task<byte[]?> PictureOfAsync(IMuseGateway gw, MuseMessage m, CancellationToken ct) => FirstImageAsync(gw, m, ct);

        private async Task<byte[]?> FirstImageAsync(IMuseGateway gw, MuseMessage m, CancellationToken ct)
        {
            var image = m.Resources.FirstOrDefault(MuseHistory.IsImage);
            if (image == null || await DownloadAsync(gw, image, ct) is not { } file) return null;
            try { return await File.ReadAllBytesAsync(file, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }   // a file that cannot be read back: no picture
        }

        // The file name comes from a hash of the reference, never from the server's path, so nothing the VM names
        // can pick where this writes. The work is MuseMedia's, shared with the relay's picture offer.
        internal Task<string?> DownloadAsync(IMuseGateway gw, MuseResource r, CancellationToken ct) =>
            MuseMedia.DownloadAsync(gw, r, _mediaDir, ct);

        internal static string FileNameFor(MuseResource r) => MuseMedia.FileNameFor(r);

        // ---- send --------------------------------------------------------------

        // The task waiting for the reply, for the tests to await.
        internal Task? Waiting { get; private set; }

        // Non-zero from before a send's write starts until its own id is in _shown: the poll stands aside for that
        // whole time, or it would read the just-sent message back and show it a second time.
        private int _sending;

        public async Task<ChatSendOutcome> SendAsync(string text)
        {
            Interlocked.Increment(ref _sending);
            try { return await SendCoreAsync(text); }
            finally { Interlocked.Decrement(ref _sending); }
        }

        private async Task<ChatSendOutcome> SendCoreAsync(string text)
        {
            // The rule itself is MuseSend's, shared with the relay and the peer link; this adds what the panel
            // does with the outcome.
            CancellationTokenSource? cts = null;
            var r = await MuseSend.RunAsync(_gateway, _muse, text, _replyEnabled, _nodeId, _sendConfirmWithin, () =>
            {
                _wait?.Cancel();
                return cts = _wait = new CancellationTokenSource();
            });
            if (r.Outcome == MuseSend.Kind.Refused) return Note(r.Note!);
            var gw = r.Gateway!;
            var sentId = r.SentId;

            Add(new ChatTurn { Role = ChatRole.User, Text = text, IsComplete = true, At = DateTimeOffset.Now });
            if (sentId is { Length: > 0 }) _shown.Add(sentId);
            if (r.Outcome == MuseSend.Kind.Unconfirmed)
                Add(new ChatTurn { Role = ChatRole.System, Text = UnconfirmedNote, IsComplete = true, At = DateTimeOffset.Now });
            SetState(RemoteChatState.Connecting);   // working until the reply or the timeout
            Waiting = WaitForReplyAsync(gw, r.Baseline, sentId is null ? text : null, cts!.Token);
            return ChatSendOutcome.Sent;
        }

        internal const string CancelledNote = MuseSend.CancelledNote;

        internal const string UnconfirmedNote = MuseSend.UnconfirmedNote;

        internal static string? MessageIdOf(JsonElement record) => MuseSend.MessageIdOf(record);

        public void Cancel() { _wait?.Cancel(); }

        private ChatSendOutcome Note(string line)
        {
            Add(new ChatTurn { Role = ChatRole.System, Text = line, IsComplete = true, At = DateTimeOffset.Now });
            return ChatSendOutcome.Failed;
        }

        private void Add(ChatTurn t)
        {
            _history.Add(t);
            _post(() => TurnAdded?.Invoke(t));
        }

        private async Task WaitForReplyAsync(IMuseGateway gw, long baseline, string? echoText, CancellationToken ct)
        {
            var deadline = _now() + WaitFor;
            var seen = baseline;
            var echoed = false;
            try
            {
                while (_now() < deadline)
                {
                    await _delay(PollEvery, ct);
                    var result = (await gw.RequestAsync(MuseRoutes.ChatHistory(_muse, PageSize), ct)).Result();
                    var page = MuseHistory.Parse(result, out var more).ToList();
                    var rawOldest = MuseHistory.OldestSeq(result);
                    // The reply may sit past a page of events from the baseline: reach back to it (past the limit, the newest page stands).
                    var reached = await MuseCatchUp.ReachBackAsync(gw, _muse, PageSize, seen, page, more && rawOldest != long.MaxValue, rawOldest, ct);
                    var fresh = reached.Messages.Where(m => m.Seq > seen).ToList();
                    if (fresh.Count == 0) continue;
                    seen = fresh.Max(m => m.Seq);
                    _newest = Math.Max(_newest, seen);
                    var extended = _now() + ExtendBy;
                    if (extended > deadline) deadline = extended;
                    foreach (var m in fresh)
                    {
                        // Our own message comes back as an event and is already shown: matched
                        // by its id (put in _shown at send), and by its text once only when
                        // the send never told us the id.
                        if (echoText != null && m.IsUser && !echoed && m.Text == echoText) { echoed = true; continue; }
                        if (m.MessageId.Length > 0 && !_shown.Add(m.MessageId)) continue;
                        if (MuseHistory.ToTurn(m, await FirstImageAsync(gw, m, ct)) is { } t) Add(t);
                    }
                    if (MuseHistory.FindReply(fresh, baseline) != null) { SetState(RemoteChatState.Connected); return; }
                }
                SetState(RemoteChatState.Connected);   // timed out: the reply may still arrive on a later open
            }
            catch (OperationCanceledException) { SetState(RemoteChatState.Connected); }
            catch (Exception) { SetState(RemoteChatState.Error); }
        }

        // The id the app keeps for chat.stream: 16 hex digits, made on first use.
        internal static string EnsureNodeId()
        {
            var id = OrbweaverSettings.MuseNodeId;
            if (id.Length == 16) return id;
            id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            OrbweaverSettings.MuseNodeId = id;
            return id;
        }
    }
}
