using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2: a phone's watch and input on a Muse row, served by the real MusePhoneThreads over a fake
// chat session. No Muse gateway, no network, no UI thread.
public class RelayRemoteMuseTests
{
    private const string Chat = "muse:main";
    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1794111000);

    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    private class FakeChat : IRemoteChatSession, IRemoteChatBacklog, IRemoteChatPanelLifetime
    {
        public readonly List<ChatTurn> Turns = new();
        public string SessionId => "muse:main";
        public string DisplayName => "Muse";
        public RemoteChatState State { get; private set; } = RemoteChatState.Disconnected;
        public IReadOnlyList<ChatTurn> History => Turns;
        public bool HasMore { get; set; } = true;
        public event Action<ChatTurn>? TurnAdded;
        public event Action<ChatTurn>? TurnUpdated;
        public event Action<RemoteChatState>? StateChanged;
        public event Action? HistoryReplaced;
        public event Action<int>? HistoryPrepended;
        public int Opened, Closed, Cancels, OlderCalls;
        public readonly List<string> Sent = new();
        public ChatSendOutcome Outcome = ChatSendOutcome.Sent;
        public string? NoteOnSend;
        public bool OlderResult = true;
        public int OlderAdds = 2;

        public void PanelOpened() => Opened++;
        public void PanelClosed() => Closed++;
        public void Cancel() => Cancels++;
        public static ChatTurn T(ChatRole role, string text) => new() { Role = role, Text = text, IsComplete = true, At = At };
        public void Replace(params ChatTurn[] turns) { Turns.Clear(); Turns.AddRange(turns); HistoryReplaced?.Invoke(); }
        public void Add(ChatTurn t) { Turns.Add(t); TurnAdded?.Invoke(t); }
        public void Update(ChatTurn t) => TurnUpdated?.Invoke(t);
        public void SetState(RemoteChatState s) { State = s; StateChanged?.Invoke(s); }

        public Task<bool> LoadOlderAsync(CancellationToken ct)
        {
            OlderCalls++;
            if (!OlderResult) return Task.FromResult(false);
            var older = Enumerable.Range(0, OlderAdds).Select(i => T(ChatRole.Assistant, "old" + i)).ToList();
            Turns.InsertRange(0, older);
            HistoryPrepended?.Invoke(older.Count);
            return Task.FromResult(true);
        }

        public Task<ChatSendOutcome> SendAsync(string text)
        {
            Sent.Add(text);
            if (NoteOnSend is { } note) Turns.Add(T(ChatRole.System, note));
            return Task.FromResult(Outcome);
        }
    }

    // A task session: not a backlog, so its history arrives through the state change.
    private sealed class FakeTask : IRemoteChatSession
    {
        public readonly List<ChatTurn> Turns = new();
        public string SessionId => "muse:task:1";
        public string DisplayName => "Task";
        public RemoteChatState State => RemoteChatState.Connected;
        public IReadOnlyList<ChatTurn> History => Turns;
        public event Action<ChatTurn>? TurnAdded { add { } remove { } }
        public event Action<ChatTurn>? TurnUpdated { add { } remove { } }
        public event Action<RemoteChatState>? StateChanged;
        public Task<ChatSendOutcome> SendAsync(string text) => Task.FromResult(ChatSendOutcome.Failed);
        public void Cancel() { }
        public void Fire() => StateChanged?.Invoke(RemoteChatState.Connected);
    }

    private sealed class Sent : IRemoteSender
    {
        public readonly List<(string Phone, string? Session, JsonElement Body)> Replies = [];
        public readonly List<(string Phone, string Session, JsonElement Body)> Windows = [];
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add((phoneId, sessionId, J(plaintext))); }
        public void Window(string phoneId, string sessionId, string plaintext) { lock (this) Windows.Add((phoneId, sessionId, J(plaintext))); }
        public void Run(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => false;
    }

    private sealed class World
    {
        public readonly FakeChat Chat = new();
        public readonly Sent Sent = new();
        public bool Available = true;
        public readonly MusePhoneThreads Host;
        public readonly RelayRemote Remote;

        public World(bool withHost = true, IMusePhoneHost? host = null, string id = RelayRemoteMuseTests.Chat, Func<string, string, IRemoteChatSession>? chats = null)
        {
            Host = new MusePhoneThreads(() => Available, chats ?? ((_, _) => Chat));
            Remote = new RelayRemote(new RelayRemote.Seams(
                () => DateTimeOffset.FromUnixTimeSeconds(1794111792), _ => Task.CompletedTask,
                _ => throw new InvalidOperationException("no transcript for a Muse row"),
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => true, () => "", (_, _) => (null, null), _ => null),
                _ => { })
            { Muse = host ?? (withHost ? Host : null) }, Sent, new NonceWindow());
            Remote.OnStatuses([(id, new SessionStatus { Source = SessionSource.Muse, State = "idle", Title = "Muse" })]);
        }

        public void Tick() => Remote.Tick(DateTimeOffset.FromUnixTimeSeconds(1794111792));
        public string Code(int i) => Sent.Replies[i].Body.GetProperty("code").GetString()!;
        public string? Why(int i) => Sent.Replies[i].Body.TryGetProperty("why", out var w) ? w.GetString() : null;
    }

    private sealed class NullHost : IMusePhoneHost
    {
        public bool Available => true;
        public MusePhoneThread? Acquire(string sessionId, string title) => null;
    }

    private static ChatTurn U(string t) => FakeChat.T(ChatRole.User, t);
    private static ChatTurn A(string t) => FakeChat.T(ChatRole.Assistant, t);

    // ---- watch -----------------------------------------------------------------------------

    [Fact]
    public async Task A_watch_answers_zero_first_then_the_backfill_when_history_lands_then_tails_and_resets()
    {
        var w = new World();
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal(("watching", 0), (w.Code(0), w.Sent.Replies[0].Body.GetProperty("total").GetInt32()));
        Assert.Equal(1, w.Chat.Opened);
        Assert.True(w.Remote.IsWatching("ph", Chat));
        Assert.Equal(1, w.Remote.WatchCount);
        w.Tick();
        Assert.Empty(w.Sent.Windows);   // nothing read yet

        w.Chat.Replace(U("hi"), A("hello"));
        w.Tick();
        var backfill = Assert.Single(w.Sent.Windows).Body;
        Assert.Equal((0, 2, false), (backfill.GetProperty("from_line").GetInt32(), backfill.GetProperty("total").GetInt32(), backfill.GetProperty("live").GetBoolean()));
        w.Tick();
        Assert.Single(w.Sent.Windows);   // a quiet tick sends nothing

        w.Chat.Add(U("more"));
        w.Tick();
        var tail = w.Sent.Windows[1].Body;
        Assert.Equal((2, 3, true), (tail.GetProperty("from_line").GetInt32(), tail.GetProperty("total").GetInt32(), tail.GetProperty("live").GetBoolean()));

        // Older turns land at the front: every index moved, so a reset backfill.
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r2", Chat, 1));
        Assert.Equal(1, w.Chat.OlderCalls);
        Assert.Equal(("watching", 3), (w.Code(1), w.Sent.Replies[1].Body.GetProperty("total").GetInt32()));
        w.Tick();
        var reset = w.Sent.Windows[2].Body;
        Assert.Equal((0, 5, true), (reset.GetProperty("from_line").GetInt32(), reset.GetProperty("total").GetInt32(), reset.GetProperty("reset").GetBoolean()));

        // An update to a held turn's text restates from that row.
        w.Chat.Turns[4].Text = "more!";
        w.Chat.Update(w.Chat.Turns[4]);
        w.Tick();
        Assert.Equal(4, w.Sent.Windows[3].Body.GetProperty("from_line").GetInt32());
    }

    [Fact]
    public async Task A_watch_on_a_chat_that_already_has_turns_answers_its_total_and_sends_the_backfill_at_once()
    {
        var w = new World();
        w.Chat.Turns.AddRange([U("a"), A("b"), U("c")]);
        w.Chat.SetState(RemoteChatState.Connected);   // history already read by an earlier holder
        await w.Remote.HandleAsync("p1", [], new WatchRequest("r1", Chat, null));
        // The second phone shares the thread: one open, a total, the backfill.
        await w.Remote.HandleAsync("p2", [], new WatchRequest("r2", Chat, null));
        Assert.Equal(1, w.Chat.Opened);
        Assert.Equal(3, w.Sent.Replies[1].Body.GetProperty("total").GetInt32());
        Assert.Single(w.Sent.Windows, x => x.Phone == "p2");
        Assert.Equal(1, w.Host.Count);   // one thread, shared
    }

    [Fact]
    public async Task A_second_watch_by_the_same_phone_replaces_the_first_and_releases_its_share()
    {
        var w = new World();
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r2", Chat, null));
        Assert.Equal(1, w.Remote.WatchCount);
        Assert.Equal(0, w.Chat.Closed);   // the new watch holds it before the old one lets go
        await w.Remote.HandleAsync("ph", [], new UnwatchRequest("r3", Chat));
        Assert.Equal(("unwatched", 1), (w.Code(2), w.Chat.Closed));
        Assert.Equal(0, w.Remote.WatchCount);
        Assert.Equal(0, w.Host.Count);
    }

    [Fact]
    public async Task Without_a_host_or_while_it_is_unavailable_a_watch_succeeds_empty_and_input_is_untypeable()
    {
        var none = new World(withHost: false);
        await none.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal(("watching", 0), (none.Code(0), none.Sent.Replies[0].Body.GetProperty("total").GetInt32()));
        await none.Remote.HandleAsync("ph", [], new WatchRequest("r2", Chat, 5));
        Assert.Equal("watching", none.Code(1));
        await none.Remote.HandleAsync("ph", [], new InputRequest("r3", Chat, "hi"));
        Assert.Equal("untypeable", none.Code(2));
        Assert.Equal(0, none.Remote.WatchCount);

        var off = new World { Available = false };
        await off.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal("watching", off.Code(0));
        Assert.Equal(0, off.Chat.Opened);
        await off.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "hi"));
        Assert.Equal("untypeable", off.Code(1));
    }

    [Fact]
    public async Task A_host_that_cannot_make_a_thread_answers_an_empty_watch_and_a_send_failed()
    {
        var w = new World(host: new NullHost());
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal("watching", w.Code(0));
        await w.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "hi"));
        Assert.Equal(("send_failed", RelayRemote.MuseNotConnectedWhy), (w.Code(1), w.Why(1)));
    }

    [Fact]
    public async Task Older_with_no_watch_held_loads_nothing_and_a_watch_on_a_task_is_served_from_its_runs()
    {
        var w = new World();
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, 10));
        Assert.Equal(("watching", 0, 0), (w.Code(0), w.Sent.Replies[0].Body.GetProperty("total").GetInt32(), w.Chat.OlderCalls));

        var task = new FakeTask();
        var t = new World(id: "muse:task:1", chats: (_, _) => task);
        await t.Remote.HandleAsync("ph", [], new WatchRequest("r1", "muse:task:1", null));
        task.Turns.Add(A("run ok"));
        task.Fire();
        t.Tick();
        Assert.Equal(1, Assert.Single(t.Sent.Windows).Body.GetProperty("total").GetInt32());
        // No backlog on a task: older loads nothing, and a send is refused by the session itself.
        await t.Remote.HandleAsync("ph", [], new WatchRequest("r2", "muse:task:1", 1));
        await t.Remote.HandleAsync("ph", [], new InputRequest("r3", "muse:task:1", "hi"));
        Assert.Equal("send_failed", t.Code(2));
    }

    // ---- lifetime ----------------------------------------------------------------------------

    [Fact]
    public async Task A_row_that_leaves_the_roster_a_phone_going_offline_and_a_disconnect_each_end_the_watch()
    {
        var w = new World();
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        w.Remote.OnStatuses([("muse:main", new SessionStatus { Source = SessionSource.Muse })]);
        Assert.Equal(1, w.Remote.WatchCount);   // still listed
        w.Remote.OnStatuses([]);
        Assert.Equal((0, 1), (w.Remote.WatchCount, w.Chat.Closed));

        var o = new World();
        await o.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        o.Remote.PhoneOffline("ph");
        Assert.Equal((0, 1), (o.Remote.WatchCount, o.Chat.Closed));

        var d = new World();
        await d.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        d.Remote.Disconnected();
        Assert.Equal((0, 1), (d.Remote.WatchCount, d.Chat.Closed));
        Assert.True(d.Chat.Cancels >= 1);
    }

    [Fact]
    public async Task Unwatching_a_row_never_watched_is_still_ok()
    {
        var w = new World();
        await w.Remote.HandleAsync("ph", [], new UnwatchRequest("r1", Chat));
        Assert.Equal("unwatched", w.Code(0));
    }

    [Fact]
    public void A_release_with_no_hold_does_nothing_and_a_second_release_does_nothing()
    {
        var chat = new FakeChat();
        var empties = 0;
        var thread = new MusePhoneThread("muse:main", chat, _ => empties++);
        thread.Release();
        Assert.Equal(0, empties);
        thread.Hold();
        thread.Hold();
        thread.Release();
        Assert.Equal((0, 0), (empties, chat.Closed));
        thread.Release();
        Assert.Equal((1, 1), (empties, chat.Closed));
        var watcher = new MusePhoneWatcher("ph", "muse:main", thread);
        thread.Hold();
        watcher.Release();
        watcher.Release();
        Assert.Equal(2, empties);
    }

    [Fact]
    public void Events_after_the_last_release_no_longer_move_the_version()
    {
        var chat = new FakeChat();
        var thread = new MusePhoneThread("muse:main", chat, _ => { });
        thread.Hold();
        chat.Add(U("a"));
        var v = thread.Current().Version;
        Assert.True(v > 0);
        Assert.True(thread.Current().HasMore);
        thread.Release();
        chat.Add(U("b"));
        Assert.Equal(v, thread.Current().Version);
    }

    // ---- sending -----------------------------------------------------------------------------

    [Fact]
    public async Task A_confirmed_send_is_ok_typed_and_goes_to_the_desktops_own_send_once()
    {
        var w = new World();
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hello muse"));
        Assert.Equal(("typed", 1, 0), (w.Code(0), w.Chat.Sent.Count, w.Host.Count));   // a share taken for the send, released after
        Assert.Equal("hello muse", w.Chat.Sent[0]);
    }

    [Fact]
    public async Task A_send_while_watching_uses_the_watchs_share()
    {
        var w = new World();
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await w.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "hi"));
        Assert.Equal(("typed", 1, 1), (w.Code(1), w.Chat.Opened, w.Host.Count));
    }

    [Fact]
    public async Task A_refused_send_is_send_failed_with_the_sessions_sentence()
    {
        var w = new World();
        w.Chat.Outcome = ChatSendOutcome.Failed;
        w.Chat.NoteOnSend = "Replying from Orbweaver is switched off in Settings.";
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal(("send_failed", "Replying from Orbweaver is switched off in Settings."), (w.Code(0), w.Why(0)));
    }

    [Fact]
    public async Task A_failed_send_that_left_no_note_says_muse_is_not_connected()
    {
        var w = new World();
        w.Chat.Outcome = ChatSendOutcome.Failed;
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal(("send_failed", RelayRemote.MuseNotConnectedWhy), (w.Code(0), w.Why(0)));
    }

    [Fact]
    public async Task An_unconfirmed_send_reads_as_the_desktop_does_and_is_never_retried()
    {
        var w = new World();
        w.Chat.NoteOnSend = MuseChatSession.UnconfirmedNote;
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal(("send_failed", MuseChatSession.UnconfirmedNote, 1), (w.Code(0), w.Why(0), w.Chat.Sent.Count));
        Assert.Contains("did not confirm", w.Why(0));
        Assert.Contains("before sending it again", w.Why(0));
    }

    [Fact]
    public async Task A_sent_message_with_some_other_system_note_is_still_sent()
    {
        var w = new World();
        w.Chat.NoteOnSend = "something else";
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal("typed", w.Code(0));
    }

    // ---- the host ----------------------------------------------------------------------------

    [Fact]
    public void The_host_makes_one_thread_per_row_shares_it_and_drops_it_at_the_last_release()
    {
        var made = 0;
        var host = new MusePhoneThreads(() => true, (_, _) => { made++; return new FakeChat(); });
        var a = host.Acquire("muse:main", "Muse")!;
        var b = host.Acquire("muse:main", "Muse")!;
        Assert.Same(a, b);
        Assert.Equal((1, 1, 2), (made, host.Count, a.Holders));
        a.Release();
        Assert.Equal(1, host.Count);
        b.Release();
        Assert.Equal(0, host.Count);
        Assert.NotSame(a, host.Acquire("muse:main", "Muse"));
        Assert.Equal(2, made);
    }

    [Fact]
    public void An_unavailable_host_makes_nothing()
    {
        var host = new MusePhoneThreads(() => false, (_, _) => throw new InvalidOperationException());
        Assert.False(host.Available);
        Assert.Null(host.Acquire("muse:main", "Muse"));
    }

    [Fact]
    public async Task Load_older_is_false_for_a_session_with_no_backlog_and_true_when_it_loads()
    {
        var task = new MusePhoneThread("t", new FakeTask(), _ => { });
        Assert.False(await task.LoadOlderAsync(CancellationToken.None));
        var chat = new FakeChat();
        var thread = new MusePhoneThread("m", chat, _ => { });
        Assert.True(await thread.LoadOlderAsync(CancellationToken.None));
        chat.OlderResult = false;
        Assert.False(await thread.LoadOlderAsync(CancellationToken.None));
    }

    [Fact]
    public void A_watcher_starting_on_an_empty_chat_gets_nothing_and_a_poll_of_an_emptied_one_sends_nothing()
    {
        var chat = new FakeChat();
        var thread = new MusePhoneThread("m", chat, _ => { });
        thread.Hold();
        var watcher = new MusePhoneWatcher("ph", "m", thread);
        Assert.Equal(0, watcher.Start().Total);
        chat.Replace();   // a read that came back empty moves the version with no lines
        Assert.Empty(watcher.Poll());
        chat.Replace(U("x"));
        Assert.Single(watcher.Poll());   // the first rows: a backfill
    }
}
