using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // The panel for a Muse task orb (CB-521): read-only, the last 20 runs of that
    // task from /tasks/runs as one turn each. There is nothing to type into a
    // schedule, so the composer is hidden and the hint says why.
    internal sealed class MuseTaskRunsSession : IRemoteChatSession, IRemoteChatReadOnly, IRemoteChatComposer, IRemoteChatPanelLifetime
    {
        internal const int RunLimit = 20;

        private readonly string _jobId;
        private readonly Func<IMuseGateway?> _gateway;
        private readonly Func<DateTime> _now;
        private readonly Action<Action> _post;
        private readonly List<ChatTurn> _history = new();

        internal MuseTaskRunsSession(
            string sessionKey, string title, Func<IMuseGateway?> gateway,
            Func<DateTime>? now = null, Action<Action>? post = null)
        {
            SessionId = sessionKey;
            _jobId = sessionKey.StartsWith(MuseScan.TaskKeyPrefix, StringComparison.Ordinal)
                ? sessionKey[MuseScan.TaskKeyPrefix.Length..] : sessionKey;
            DisplayName = title;
            _gateway = gateway;
            _now = now ?? (() => DateTime.UtcNow);
            _post = post ?? (a => a());
        }

        public string SessionId { get; }
        public string DisplayName { get; }
        public RemoteChatState State { get; private set; } = RemoteChatState.Disconnected;
        public IReadOnlyList<ChatTurn> History => _history;
        public bool IsReadOnly => true;
        public string? ReplyUrl => null;
        public string ComposerHint => "A scheduled task has nothing to reply to. This shows its recent runs.";

        public event Action<ChatTurn>? TurnAdded { add { } remove { } }
        public event Action<ChatTurn>? TurnUpdated { add { } remove { } }
        public event Action<RemoteChatState>? StateChanged;
        public event Action? ReadOnlyChanged { add { } remove { } }
        public event Action? HistoryReplaced;

        public void PanelOpened() => _ = LoadAsync(CancellationToken.None);
        public void PanelClosed() { }
        public void Cancel() { }

        public Task<ChatSendOutcome> SendAsync(string text) => Task.FromResult(ChatSendOutcome.Failed);

        private void SetState(RemoteChatState s)
        {
            if (State == s) return;
            State = s;
            _post(() => StateChanged?.Invoke(s));
        }

        internal async Task LoadAsync(CancellationToken ct)
        {
            if (_gateway() is not { } gw) { SetState(RemoteChatState.Disconnected); return; }
            SetState(RemoteChatState.Connecting);
            try
            {
                var result = (await gw.RequestAsync(MuseRoutes.TasksRuns(RunLimit, _jobId), ct).ConfigureAwait(false)).Result();
                _history.Clear();
                _history.AddRange(Turns(result, _now()));
                SetState(RemoteChatState.Connected);
                _post(() => HistoryReplaced?.Invoke());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception) { SetState(RemoteChatState.Error); }
        }

        // Pure: a /tasks/runs result as turns, oldest first. The words are the run's
        // result_summary, or its error_text when it has none.
        internal static IReadOnlyList<ChatTurn> Turns(JsonElement result, DateTime now)
        {
            if (!result.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) return [];
            var rows = new List<(double At, ChatTurn Turn)>();
            foreach (var r in runs.EnumerateArray())
            {
                var at = r.TryGetProperty("scheduled_for_utc", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDouble() : 0;
                var when = MuseSessions.FromEpoch(at > 0 ? at : null);
                var status = Str(r, "status");
                var words = Str(r, "result_summary");
                if (words.Length == 0) words = Str(r, "error_text");
                var head = (when is { } w ? PaperclipHover.Ago(now - w) : "run") + (status.Length > 0 ? " · " + status : "");
                rows.Add((at, new ChatTurn
                {
                    Role = ChatRole.Assistant,
                    Text = words.Length > 0 ? head + "\n" + MuseHistory.CleanText(words) : head,
                    IsComplete = true,
                    At = when is { } t ? new DateTimeOffset(t, TimeSpan.Zero).ToLocalTime() : DateTimeOffset.Now,
                }));
            }
            return rows.OrderBy(x => x.At).Select(x => x.Turn).ToList();
        }

        private static string Str(JsonElement e, string n) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }
}
