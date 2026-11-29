using System.Text.Json;
using Xunit;
using static Orbweaver.Tests.ScriptedMuseGateway;
using MuseWorld = Orbweaver.Tests.MuseRemoteThreadTests.World;

namespace Orbweaver.Tests;

// CB-521 round 2 (frames-v21): a phone's watch and input on a Muse row, served by the real MuseRemoteThreads
// over a fake Muse gateway. No network, no UI thread.
public class RelayRemoteMuseTests
{
    private const string Chat = "muse:main";
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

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
        public readonly MuseWorld Muse;
        public readonly Sent Sent = new();
        public readonly MuseRemoteThreads Host;
        public readonly RelayRemote Remote;
        public bool Available = true;
        public readonly List<string> Logs = [];
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1794111792);

        public World(int events = 3, string id = Chat, bool withHost = true, IMuseRemoteHost? host = null)
        {
            Muse = new MuseWorld(events, id);
            Host = new MuseRemoteThreads(() => Available, () => Muse.Reply, _ => new MuseRemoteThread.Seams(
                () => Muse.Override ?? Muse.Gw, () => Muse.Reply, () => "0123456789abcdef", () => Muse.Signal,
                on => { Muse.Changed = on; return new Off(Muse); }, () => Muse.Clock.Now, Muse.Clock.Delay,
                (_, _) => Task.FromResult<string?>(null), TimeSpan.FromSeconds(30)));
            Remote = new RelayRemote(new RelayRemote.Seams(
                () => Now, _ => Task.CompletedTask,
                _ => throw new InvalidOperationException("no transcript for a Muse row"),
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => true, () => "", (_, _) => (null, null), _ => null),
                line => { lock (Logs) Logs.Add(line); })
            { Muse = host ?? (withHost ? Host : null), Now = () => Now }, Sent, new NonceWindow());
            Remote.OnStatuses([(id, new SessionStatus { Source = SessionSource.Muse, State = "idle", Title = "Muse" })]);
        }

        private sealed class Off(MuseWorld w) : IDisposable { public void Dispose() => w.Changed = null; }
        public void Tick() => Remote.Tick(Now);
        public string Code(int i) => Sent.Replies[i].Body.GetProperty("code").GetString()!;
        public string? Why(int i) => Sent.Replies[i].Body.TryGetProperty("why", out var w) ? w.GetString() : null;
        public long Total(int i) => Sent.Replies[i].Body.GetProperty("total").GetInt64();
        public async Task LoadedAsync() => await MuseWorld.WaitAsync(() => Muse.Thread.Current().Version > 0 || Host.Count > 0 && Muse.Convo.Reads > 0);
    }

    private sealed class NullHost : IMuseRemoteHost
    {
        public bool Available => true;
        public bool SendEnabled => true;
        public MuseRemoteThread? Acquire(string key) => null;
    }

    // A gateway whose reads really are asynchronous: they wait on a gate, as a socket does, instead of blocking the caller.
    private sealed class GatedGateway(Task gate, Func<MuseRequest, MuseReply> answer) : IMuseGateway
    {
        public async Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            return answer(request);
        }
        public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => throw new NotSupportedException();
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task WaitFor(Func<bool> c) => await MuseWorld.WaitAsync(c);

    // ---- watch -----------------------------------------------------------------------------

    [Fact]
    public async Task A_short_chat_backfills_from_zero_then_tails_in_place()
    {
        var w = new World(3);
        w.Muse.Gw = null;   // no gateway at first: the watch opens empty, and the first read lands later
        var gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? w.Muse.Convo.History(r) : Ok("{}"));
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal(("watching", 0L), (w.Code(0), w.Total(0)));   // not read yet: nothing in it
        Assert.True(w.Remote.IsWatching("ph", Chat));
        Assert.Equal(1, w.Remote.WatchCount);
        w.Muse.Gw = gw;
        w.Muse.Signal = "s0b"; w.Muse.Changed!();
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 1; });
        var backfill = w.Sent.Windows[0].Body;
        Assert.Equal((0, 3, false), (backfill.GetProperty("from_line").GetInt32(), backfill.GetProperty("total").GetInt32(), backfill.GetProperty("live").GetBoolean()));
        w.Tick();
        Assert.Single(w.Sent.Windows);

        w.Muse.Convo.Say("message.assistant", "new");
        w.Muse.Signal = "s1"; w.Muse.Changed!();
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 2; });
        var tail = w.Sent.Windows[1].Body;
        Assert.Equal((3, 4, true), (tail.GetProperty("from_line").GetInt32(), tail.GetProperty("total").GetInt32(), tail.GetProperty("live").GetBoolean()));

        // A held row changed in place: the tail restates from that row.
        w.Muse.Convo.Events[1] = Ev("message.assistant", 2, "id2", "m1 edited");
        w.Muse.Signal = "s2"; w.Muse.Changed!();
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 3; });
        Assert.Equal(1, w.Sent.Windows[2].Body.GetProperty("from_line").GetInt32());
    }

    [Fact]
    public async Task A_long_chat_is_numbered_from_one_hundred_thousand_and_before_loads_older_ending_at_before()
    {
        var w = new World(120);
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 1; });
        var first = w.Sent.Windows[0].Body;
        Assert.Equal((100000, 100050), (first.GetProperty("from_line").GetInt32(), first.GetProperty("total").GetInt32()));

        await w.Remote.HandleAsync("ph", [], new WatchRequest("r2", Chat, 100000));
        await WaitFor(() => w.Sent.Windows.Count == 2);
        var older = w.Sent.Windows[1].Body;
        Assert.Equal((99950, 100050, false), (older.GetProperty("from_line").GetInt32(), older.GetProperty("total").GetInt32(), older.GetProperty("live").GetBoolean()));
        Assert.Equal(50, older.GetProperty("lines").GetArrayLength());
        Assert.Equal(("watching", 100050L), (w.Code(1), w.Total(1)));
        w.Tick();
        Assert.Equal(2, w.Sent.Windows.Count);   // the watch already holds what it was sent

        // The next page reaches the start: one reset run renumbering from 0.
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r3", Chat, 99950));
        await WaitFor(() => w.Sent.Windows.Count == 3);
        var reset = w.Sent.Windows[2].Body;
        Assert.Equal((0, 120, true), (reset.GetProperty("from_line").GetInt32(), reset.GetProperty("total").GetInt32(), reset.GetProperty("reset").GetBoolean()));

        // Nothing older: the same total and no window.
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r4", Chat, 0));
        await WaitFor(() => w.Sent.Replies.Count == 4);
        Assert.Equal(("watching", 120L), (w.Code(3), w.Total(3)));
        Assert.Equal(3, w.Sent.Windows.Count);
    }

    [Fact]
    public async Task A_load_made_by_another_phone_does_not_reset_this_watch_and_its_own_load_honours_its_before()
    {
        var w = new World(400);
        await w.Remote.HandleAsync("a", [], new WatchRequest("r1", Chat, null));
        await w.Remote.HandleAsync("b", [], new WatchRequest("r1", Chat, null));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 2; });
        await w.Remote.HandleAsync("a", [], new WatchRequest("r2", Chat, 100000));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count >= 3; });
        for (var i = 0; i < 3; i++) w.Tick();
        // b was sent nothing: its indices are still the same rows, so there is nothing to renumber or restate.
        Assert.Single(w.Sent.Windows, x => x.Phone == "b");
        // b then asks for older with its own before, and is sent the page ending exactly there.
        await w.Remote.HandleAsync("b", [], new WatchRequest("r2", Chat, 100000));
        await WaitFor(() => w.Sent.Windows.Count(x => x.Phone == "b") == 2);
        var older = w.Sent.Windows.Last(x => x.Phone == "b").Body;
        Assert.Equal((99950, false), (older.GetProperty("from_line").GetInt32(), older.GetProperty("live").GetBoolean()));
        Assert.Equal(50, older.GetProperty("lines").GetArrayLength());
        await w.Remote.HandleAsync("b", [], new WatchRequest("r3", Chat, 0));   // a before at the first row: nothing below it
        await WaitFor(() => w.Sent.Replies.Count(x => x.Phone == "b") == 3);
        Assert.Equal(2, w.Sent.Windows.Count(x => x.Phone == "b"));
        await w.Remote.HandleAsync("b", [], new WatchRequest("r4", Chat, -5));
        await WaitFor(() => w.Sent.Replies.Count(x => x.Phone == "b") == 4);
        Assert.Equal(2, w.Sent.Windows.Count(x => x.Phone == "b"));
    }

    // A chat of more than 200 rows: the backfill is the last 200, and the rows below it are the phone's to ask for.
    [Fact]
    public async Task The_oldest_rows_of_a_long_chat_reach_the_phone_in_pages_served_from_rows_already_held()
    {
        var w = new World(0);
        for (var i = 0; i < 300; i++) w.Muse.Convo.Say(i % 2 == 0 ? "message.user" : "message.assistant", "r" + i);
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r0", Chat, null));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 1; });
        // Walk back to the start with `before` as the first index the phone holds, as the phones do.
        var first = w.Sent.Windows[0].Body.GetProperty("from_line").GetInt64();
        var seen = new SortedSet<string>(w.Sent.Windows[0].Body.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("text").GetString()!));
        for (var guard = 0; guard < 20 && seen.Count < 300; guard++)
        {
            var before = first;
            var windowsBefore = w.Sent.Windows.Count;
            await w.Remote.HandleAsync("ph", [], new WatchRequest("p" + guard, Chat, before));
            await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count > windowsBefore; });
            var window = w.Sent.Windows[^1].Body;
            if (window.TryGetProperty("reset", out _))
            {
                // The load reached the start: everything renumbered from 0 and the phone replaces by index.
                first = window.GetProperty("from_line").GetInt64();
                foreach (var l in window.GetProperty("lines").EnumerateArray()) seen.Add(l.GetProperty("text").GetString()!);
                continue;
            }
            Assert.True(window.GetProperty("from_line").GetInt64() < first, "each page is older than the last");
            first = window.GetProperty("from_line").GetInt64();
            foreach (var l in window.GetProperty("lines").EnumerateArray()) seen.Add(l.GetProperty("text").GetString()!);
        }
        Assert.Equal(300, seen.Count);   // r0 .. r299, none missing
        Assert.Contains("r0", seen);
    }

    [Fact]
    public async Task The_first_ok_watching_states_the_total_its_backfill_carries()
    {
        var w = new World(120);
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal(("watching", 100050L), (w.Code(0), w.Total(0)));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 1; });
        Assert.Equal(100050, w.Sent.Windows[0].Body.GetProperty("total").GetInt64());
        // A second phone finds the thread loaded and says the same without waiting.
        await w.Remote.HandleAsync("p2", [], new WatchRequest("r1", Chat, null));
        Assert.Equal(100050L, w.Total(1));
    }

    [Fact]
    public async Task A_first_watch_whose_read_never_comes_answers_with_what_it_has_after_the_wait()
    {
        var w = new World(3);
        var gate = new TaskCompletionSource();
        w.Muse.Gw = new ScriptedMuseGateway(r => { gate.Task.Wait(); return w.Muse.Convo.History(r); });
        var watch = w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await Task.Delay(50);
        Assert.Empty(w.Sent.Replies);                       // still waiting for the read
        gate.SetResult();
        await watch;
        Assert.Equal(3L, w.Total(0));
    }

    // A row that reaches the thread while this watch's older page is loading is still sent, as a tail.
    [Fact]
    public async Task A_row_that_arrives_during_an_older_load_is_sent_afterwards_not_swallowed()
    {
        var w = new World(400);
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 1; });
        var hold = new TaskCompletionSource();
        var gw = new ScriptedMuseGateway(r =>
        {
            if (r.Path.Contains("before_seq")) hold.Task.Wait();
            return w.Muse.Convo.History(r);
        });
        w.Muse.Gw = gw;
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r2", Chat, 100000));
        await WaitFor(() => gw.Requests.Count > 0);
        // While the load is out, a new message reaches the thread (its own read, not the watch's).
        w.Muse.Convo.Say("message.assistant", "arrived during the load");
        w.Muse.Signal = "s1"; w.Muse.Changed!();
        hold.SetResult();   // the thread's own read was queued behind the load: it lands right after the page does
        await WaitFor(() => w.Sent.Windows.Count >= 2);
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Any(x => x.Body.GetProperty("live").GetBoolean() && x.Body.GetProperty("lines")[0].GetProperty("text").GetString() == "arrived during the load"); });
    }

    // The phone leaves the screen while its first watch still waits for the chat's first read: the unwatch finds the watch and
    // ends it, and the wait finishing afterwards neither answers nor holds the thread.
    [Fact]
    public async Task An_unwatch_that_arrives_while_the_first_read_is_awaited_ends_the_watch_for_good()
    {
        var w = new World(3);
        var gate = new TaskCompletionSource();
        w.Muse.Override = new GatedGateway(gate.Task, r => w.Muse.Convo.History(r));
        var watch = w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await WaitFor(() => w.Remote.WatchCount == 1);                    // registered before it waits
        await w.Remote.HandleAsync("ph", [], new UnwatchRequest("r2", Chat));
        Assert.Equal(("unwatched", 0), (w.Code(0), w.Remote.WatchCount));
        gate.SetResult();
        await watch;
        Assert.Single(w.Sent.Replies);                                    // the watch answered nothing
        Assert.Empty(w.Sent.Windows);
        Assert.Equal((0, 0), (w.Remote.WatchCount, w.Host.Count));        // and holds nothing
    }

    [Fact]
    public async Task A_second_watch_during_the_wait_supersedes_the_first_which_answers_nothing()
    {
        var w = new World(3);
        var gate = new TaskCompletionSource();
        w.Muse.Override = new GatedGateway(gate.Task, r => w.Muse.Convo.History(r));
        var first = w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await WaitFor(() => w.Remote.WatchCount == 1);
        var second = w.Remote.HandleAsync("ph", [], new WatchRequest("r2", Chat, null));
        await Task.Delay(30);
        gate.SetResult();
        await Task.WhenAll(first, second);
        var oks = w.Sent.Replies.Where(r => r.Body.GetProperty("code").GetString() == "watching").ToList();
        Assert.Equal(["r2"], oks.Select(r => r.Body.GetProperty("ref").GetString()));
        Assert.Equal((1, 1), (w.Remote.WatchCount, w.Host.Count));
    }

    [Fact]
    public async Task A_tick_while_this_watch_is_loading_older_sends_nothing_of_its_own()
    {
        var w = new World(120);
        await w.Remote.HandleAsync("a", [], new WatchRequest("r1", Chat, null));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 1; });
        var hold = new TaskCompletionSource();
        var inner = w.Muse.Gw!;
        w.Muse.Gw = new ScriptedMuseGateway(r =>
        {
            if (r.Path.Contains("before_seq")) hold.Task.Wait();
            return w.Muse.Convo.History(r);
        });
        await w.Remote.HandleAsync("a", [], new WatchRequest("r2", Chat, 100000));
        await WaitFor(() => w.Muse.Gw is ScriptedMuseGateway g && g.Requests.Count > 0);
        for (var i = 0; i < 3; i++) w.Tick();
        Assert.Single(w.Sent.Windows);   // the load has not landed; a tick adds nothing
        hold.SetResult();
        await WaitFor(() => w.Sent.Windows.Count == 2);
        Assert.Equal(99950, w.Sent.Windows[1].Body.GetProperty("from_line").GetInt32());
        Assert.False(w.Sent.Windows[1].Body.TryGetProperty("reset", out _));
        GC.KeepAlive(inner);
    }

    [Fact]
    public async Task Before_with_no_watch_held_answers_total_zero()
    {
        var w = new World(3);
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, 5));
        Assert.Equal(("watching", 0L), (w.Code(0), w.Total(0)));
        Assert.Empty(w.Sent.Windows);
    }

    [Fact]
    public async Task Without_a_host_or_while_unavailable_a_watch_succeeds_empty_and_input_is_untypeable()
    {
        var none = new World(withHost: false);
        await none.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal(("watching", 0L), (none.Code(0), none.Total(0)));
        await none.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "hi"));
        Assert.Equal("untypeable", none.Code(1));
        Assert.Equal(0, none.Remote.WatchCount);

        var off = new World { Available = false };
        await off.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal("watching", off.Code(0));
        await off.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "hi"));
        Assert.Equal("untypeable", off.Code(1));

        var nullHost = new World(host: new NullHost());
        await nullHost.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        Assert.Equal(("watching", 0L), (nullHost.Code(0), nullHost.Total(0)));
        await nullHost.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "hi"));
        Assert.Equal("untypeable", nullHost.Code(1));
    }

    [Fact]
    public async Task A_task_row_is_watched_from_its_runs_and_input_is_untypeable()
    {
        var w = new World(0, "muse:task:J1");
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", "muse:task:J1", null));
        await WaitFor(() => { w.Tick(); return w.Muse.Gw!.Count("/tasks/runs") > 0; });
        await w.Remote.HandleAsync("ph", [], new InputRequest("r2", "muse:task:J1", "hi"));
        Assert.Equal("untypeable", w.Code(1));
    }

    // ---- lifetime ----------------------------------------------------------------------------

    [Fact]
    public async Task A_second_watch_replaces_the_first_and_unwatch_offline_disconnect_and_a_vanished_row_end_it()
    {
        var w = new World(2);
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r2", Chat, null));
        Assert.Equal((1, 1), (w.Remote.WatchCount, w.Host.Count));
        await w.Remote.HandleAsync("ph", [], new UnwatchRequest("r3", Chat));
        Assert.Equal(("unwatched", 0, 0), (w.Code(2), w.Remote.WatchCount, w.Host.Count));
        await w.Remote.HandleAsync("ph", [], new UnwatchRequest("r4", Chat));   // never held: still ok
        Assert.Equal("unwatched", w.Code(3));

        await w.Remote.HandleAsync("ph", [], new WatchRequest("r5", Chat, null));
        w.Remote.OnStatuses([(Chat, new SessionStatus { Source = SessionSource.Muse })]);
        Assert.Equal(1, w.Remote.WatchCount);
        w.Remote.OnStatuses([]);
        Assert.Equal((0, 0), (w.Remote.WatchCount, w.Host.Count));

        w.Remote.OnStatuses([(Chat, new SessionStatus { Source = SessionSource.Muse })]);
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r6", Chat, null));
        w.Remote.PhoneOffline("ph");
        Assert.Equal((0, 0), (w.Remote.WatchCount, w.Host.Count));
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r7", Chat, null));
        w.Remote.Disconnected();
        Assert.Equal((0, 0), (w.Remote.WatchCount, w.Host.Count));
    }

    // ---- input -------------------------------------------------------------------------------

    [Fact]
    public async Task A_confirmed_send_is_ok_typed_and_a_repeat_of_the_same_ref_is_answered_without_sending_again()
    {
        var w = new World(2);
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hello"));
        Assert.Equal("typed", w.Code(0));
        Assert.Equal(1, w.Muse.Gw!.Count("/chat/stream"));
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hello"));
        Assert.Equal("typed", w.Code(1));
        Assert.Equal(1, w.Muse.Gw!.Count("/chat/stream"));   // never double-sent
        Assert.Equal(0, w.Host.Count);                        // the share taken for each send is released
        // The memory is for 10 minutes only.
        w.Now += RelayRemote.MuseInputMemory + TimeSpan.FromSeconds(1);
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hello"));
        Assert.Equal(2, w.Muse.Gw!.Count("/chat/stream"));
    }

    [Fact]
    public async Task Replying_off_is_send_failed_with_the_desks_sentence_and_a_repeat_gets_the_same_answer()
    {
        var w = new World(2);
        w.Muse.Reply = false;
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal(("send_failed", MuseSend.OffNote), (w.Code(0), w.Why(0)));
        w.Muse.Reply = true;
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal(("send_failed", MuseSend.OffNote), (w.Code(1), w.Why(1)));   // the reply already given
        await w.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "hi"));
        Assert.Equal("typed", w.Code(2));                                           // a new ref asks the gate again
    }

    [Fact]
    public async Task An_unconfirmed_send_is_send_unconfirmed_with_the_unconfirmed_sentence_and_never_repeated()
    {
        var w = new World(2);
        w.Muse.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? w.Muse.Convo.History(r) : Ok("{}"), (_, _) => NoRecords());
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal(("send_unconfirmed", MuseSend.UnconfirmedNote), (w.Code(0), w.Why(0)));
        Assert.True(w.Why(0)!.Length <= RelayReplies.SendFailedWhyLimit);
        await w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal("send_unconfirmed", w.Code(1));
        Assert.Equal(1, w.Muse.Gw.Count("/chat/stream"));
    }

    [Fact]
    public async Task A_send_that_finds_no_connection_says_so_and_a_busy_chat_says_still_sending()
    {
        var w = new World(2);
        var gate = new TaskCompletionSource();
        w.Muse.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? w.Muse.Convo.History(r) : Ok("{}"),
            (_, ct) => Held(gate, ct));
        var first = w.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "one"));
        await MuseWorld.WaitAsync(() => w.Muse.Gw.Count("/chat/stream") == 1);
        await w.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "two"));
        Assert.Equal(("send_failed", MuseRemoteThread.StillSendingNote), (w.Code(0), w.Why(0)));
        // The busy refusal is about the moment, not the message, so it is not remembered.
        gate.SetResult();
        await first;
        await w.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "two"));
        Assert.Equal("typed", w.Code(2));

        var gone = new World(2);
        gone.Muse.Gw = null;
        await gone.Remote.HandleAsync("ph", [], new InputRequest("r1", Chat, "hi"));
        Assert.Equal(("send_failed", MuseSend.NotConnectedNote), (gone.Code(0), gone.Why(0)));
    }

    private static async IAsyncEnumerable<JsonElement> Held(TaskCompletionSource gate, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await gate.Task.WaitAsync(ct);
        yield return JsonDocument.Parse("{\"ok\":true}").RootElement.Clone();
    }

    [Fact]
    public async Task A_long_refusal_sentence_is_cut_to_the_140_character_limit()
    {
        Assert.Equal(RelayReplies.SendFailedWhyLimit, RelayRemote.Clip(new string('x', 500)).Length);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_send_on_a_watched_chat_leaves_the_watch_holding_the_thread()
    {
        var w = new World(2);
        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await w.Remote.HandleAsync("ph", [], new InputRequest("r2", Chat, "hi"));
        Assert.Equal(("typed", 1), (w.Code(1), w.Host.Count));
    }

    // Another phone walks the chat back to its first row, which renumbers the whole thread. A phone that was only
    // watching is told to start over (a reset window), since the numbers it holds no longer mean what they did.
    [Fact]
    public async Task A_watching_phone_is_reset_when_another_phones_load_renumbers_the_chat()
    {
        var w = new World(0);
        for (var i = 0; i < 300; i++) w.Muse.Convo.Say(i % 2 == 0 ? "message.user" : "message.assistant", "r" + i);
        await w.Remote.HandleAsync("watcher", [], new WatchRequest("w0", Chat, null));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 1; });
        await w.Remote.HandleAsync("walker", [], new WatchRequest("w1", Chat, null));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 2; });
        var first = w.Sent.Windows[1].Body.GetProperty("from_line").GetInt64();

        for (var guard = 0; guard < 20; guard++)
        {
            var seen = w.Sent.Windows.Count;
            await w.Remote.HandleAsync("walker", [], new WatchRequest("p" + guard, Chat, first));
            await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count > seen; });
            var window = w.Sent.Windows.Last(x => x.Phone == "walker").Body;
            first = window.GetProperty("from_line").GetInt64();
            if (window.TryGetProperty("reset", out _)) break;
        }

        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Any(x => x.Phone == "watcher" && x.Body.TryGetProperty("reset", out _)); });
        var reset = w.Sent.Windows.Last(x => x.Phone == "watcher").Body;
        // Told to start over from the newest 200 of a chat that is now numbered from its first row.
        Assert.Equal((100L, 300L), (reset.GetProperty("from_line").GetInt64(), reset.GetProperty("total").GetInt64()));
    }

    // ---- nothing the chat says reaches a log ---------------------------------------------------

    // Markers no real log line would hold. A title, a snippet, a message and a picture label go through the whole
    // phone path (watch, a tail, a restated row, an older page, three kinds of send, a picture offer), and the log
    // seam that carries this path's lines must hold none of them. The control first: the same markers do reach
    // the phone, so an empty search means the log is clean and not that the rig carried nothing.
    private const string MsgMark = "ZQMSG7f31", PicMark = "ZQPIC7f31", SentMark = "ZQSENT7f31", EditMark = "ZQEDIT7f31";

    [Fact]
    public async Task No_chat_text_title_or_picture_label_reaches_the_remote_log_on_the_phone_path()
    {
        var w = new World(0);
        w.Muse.Convo.Events.Clear();
        w.Muse.Convo.Extra = ",\"resources\":[{\"kind\":\"image\",\"label\":\"" + PicMark + "\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/a.png\"}]";
        for (var i = 0; i < 3; i++) w.Muse.Convo.Say(i % 2 == 0 ? "message.user" : "message.assistant", MsgMark + i);
        w.Remote.OnStatuses([(Chat, new SessionStatus { Source = SessionSource.Muse, State = "idle", Title = "ZQTITLE7f31" })]);

        await w.Remote.HandleAsync("ph", [], new WatchRequest("r1", Chat, null));
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 1; });

        w.Muse.Convo.Events[1] = Ev("message.assistant", 2, "id2", EditMark);   // a held row changed in place
        w.Muse.Signal = "s1"; w.Muse.Changed!();
        await WaitFor(() => { w.Tick(); return w.Sent.Windows.Count == 2; });

        await w.Remote.HandleAsync("ph", [], new WatchRequest("r2", Chat, 1));   // an older page

        await w.Remote.HandleAsync("ph", [], new InputRequest("s1", Chat, SentMark));          // confirmed
        w.Muse.Reply = false;
        await w.Remote.HandleAsync("ph", [], new InputRequest("s2", Chat, SentMark));          // refused
        w.Muse.Reply = true;
        w.Muse.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? w.Muse.Convo.History(r) : Ok("{}"), (_, _) => NoRecords());
        await w.Remote.HandleAsync("ph", [], new InputRequest("s3", Chat, SentMark));          // unconfirmed
        await w.Remote.HandleAsync("ph", [], new ChatImageRequest("c1", new string('a', 64)));  // a picture it never offered

        var onTheWire = string.Join("\n", w.Sent.Windows.Select(x => x.Body.ToString()));
        Assert.Contains(MsgMark, onTheWire);   // control: the markers do travel to the phone
        Assert.Contains(EditMark, onTheWire);

        string[] all;
        lock (w.Logs) all = w.Logs.ToArray();
        Assert.NotEmpty(all);   // control: the seam was live, and the sends logged their outcomes
        foreach (var mark in new[] { MsgMark, PicMark, SentMark, EditMark, "ZQTITLE7f31" })
            Assert.DoesNotContain(all, line => line.Contains(mark, StringComparison.Ordinal));
    }
}
