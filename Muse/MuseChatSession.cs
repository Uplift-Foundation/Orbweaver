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
        private int _limit = PageSize;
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

        public void PanelOpened() => _ = LoadInitialAsync(CancellationToken.None);
        public void PanelClosed() { }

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
                var turns = await ReadTurnsAsync(gw, _limit, ct);
                _history.Clear();
                _history.AddRange(turns);
                SetState(RemoteChatState.Connected);
                _post(() => HistoryReplaced?.Invoke());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception)
            {
                SetState(RemoteChatState.Error);
            }
            finally { _loadGate.Release(); }
        }

        public async Task<bool> LoadOlderAsync(CancellationToken ct)
        {
            if (!_hasMore || _gateway() is not { } gw) return false;
            try { await _loadGate.WaitAsync(ct); }
            catch (OperationCanceledException) { throw; }
            var before = _history.Count;
            try
            {
                var limit = _limit + PageSize;
                var turns = await ReadTurnsAsync(gw, limit, ct);
                _limit = limit;
                var added = turns.Count - before;
                if (added <= 0) return false;
                // The older ones are the front of a longer read of the same chat.
                var older = turns.Take(added).ToList();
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
        private async Task<List<ChatTurn>> ReadTurnsAsync(IMuseGateway gw, int limit, CancellationToken ct)
        {
            var result = (await gw.RequestAsync(MuseRoutes.ChatHistory(_muse, limit), ct)).Result();
            var messages = MuseHistory.Parse(result, out var more);
            _hasMore = more;
            _newest = Math.Max(_newest, MuseHistory.NewestSeq(messages));
            _shown.Clear();
            foreach (var m in messages) if (m.MessageId.Length > 0) _shown.Add(m.MessageId);
            var turns = new List<ChatTurn>();
            foreach (var m in messages)
                if (MuseHistory.ToTurn(m, await FirstImageAsync(gw, m, ct)) is { } t) turns.Add(t);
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

        // The file name comes from a hash of the reference, never from the
        // server's path, so nothing the VM names can pick where this writes.
        internal async Task<string?> DownloadAsync(IMuseGateway gw, MuseResource r, CancellationToken ct)
        {
            try
            {
                var file = Path.Combine(_mediaDir, FileNameFor(r));
                if (File.Exists(file)) return file;
                // The cap goes on the request, so the gateway refuses an over-size reply while reading
                // it instead of buffering it whole; the length check below is a second guard.
                var reply = await gw.RequestAsync(MuseRoutes.MediaRaw(r.Uri) with { MaxBodyBytes = MediaCapBytes }, ct);
                if (!reply.Ok || reply.Body.LongLength > MediaCapBytes || reply.Body.Length == 0) return null;
                Directory.CreateDirectory(_mediaDir);
                // Written under a temp name and moved into place, so a panel that finds the
                // file never reads half of one, and two panels fetching it cannot interleave.
                var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, reply.Body, ct);
                    File.Move(temp, file, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                return file;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }   // a bad reference, a reset, a full disk: no picture
        }

        internal static string FileNameFor(MuseResource r)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(r.Uri)))[..32].ToLowerInvariant();
            var ext = r.Mime.ToLowerInvariant() switch
            {
                "image/png" => ".png",
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                _ => ".bin",
            };
            return hash + ext;
        }

        // ---- send --------------------------------------------------------------

        // The task waiting for the reply, for the tests to await.
        internal Task? Waiting { get; private set; }

        public async Task<ChatSendOutcome> SendAsync(string text)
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
                    var result = (await gw.RequestAsync(MuseRoutes.ChatHistory(_muse, 20), ct)).Result();
                    var fresh = MuseHistory.Parse(result, out _).Where(m => m.Seq > seen).ToList();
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
