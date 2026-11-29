using System.Text.Json;
using Xunit;
using static Orbweaver.Tests.ScriptedMuseGateway;

namespace Orbweaver.Tests;

// CB-521 round 2: the headless chat both the relay and the peer link serve from. A fake gateway holds a whole
// conversation and answers chat.history with its newest `limit` events, as Muse does.
public class MuseRemoteThreadTests
{
    internal sealed class Convo
    {
        public readonly List<string> Events = new();
        public int Reads;
        public bool Fail;
        public string? Extra;
        public long NextSeq = 1;

        public Convo(int count) { for (var i = 0; i < count; i++) Say(i % 2 == 0 ? "message.user" : "message.assistant", "m" + i); }
        public void Say(string name, string text, string id = "", string replyTo = "")
        {
            var seq = NextSeq++;
            Events.Add(Ev(name, seq, id.Length > 0 ? id : "id" + seq, text, replyTo, Extra ?? ""));
        }

        public MuseReply History(MuseRequest r)
        {
            Reads++;
            if (Fail) return Failed();
            var q = System.Web.HttpUtility.ParseQueryString(r.Path[(r.Path.IndexOf('?') + 1)..]);
            var limit = int.Parse(q["limit"]!);
            var slice = Events.Skip(Math.Max(0, Events.Count - limit)).ToList();
            return Ok(ScriptedMuseGateway.History(Events.Count > limit, slice.ToArray()));
        }
    }

    internal sealed class Clock
    {
        public DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        public readonly Queue<TaskCompletionSource> Waits = new();
        public Task Delay(TimeSpan d, CancellationToken ct)
        {
            lock (Waits)
            {
                var tcs = new TaskCompletionSource();
                ct.Register(() => tcs.TrySetCanceled());
                Waits.Enqueue(tcs);
                return tcs.Task;
            }
        }
        public void Tick(TimeSpan by)
        {
            Now += by;
            TaskCompletionSource[] all;
            lock (Waits) { all = Waits.ToArray(); Waits.Clear(); }
            foreach (var w in all) w.TrySetResult();
        }
    }

    internal sealed class World
    {
        public readonly Convo Convo;
        public readonly Clock Clock = new();
        public ScriptedMuseGateway? Gw;
        public bool Reply = true;
        public string? Signal = "s0";
        public Action? Changed;
        public int Subscribed, Unsubscribed;
        public Func<MuseMessage, string?> Picture = _ => null;
        public Func<MuseRequest, MuseReply>? Stream;
        public MuseRemoteThread Thread;
        public int Empties;

        public World(int events = 3, string key = "muse:S1", Func<MuseRequest, MuseReply>? tasks = null)
        {
            Convo = new Convo(events);
            Gw = new ScriptedMuseGateway(r =>
                r.Path.StartsWith("/chat/history") ? Convo.History(r)
                : r.Path.StartsWith("/tasks/runs") ? (tasks?.Invoke(r) ?? Ok("{\"runs\":[]}"))
                : Stream?.Invoke(r) ?? Ok("{}"));
            Thread = new MuseRemoteThread(key, new MuseRemoteThread.Seams(
                () => Gw, () => Reply, () => "0123456789abcdef", () => Signal,
                on => { Changed = on; Subscribed++; return new Off(this); },
                () => Clock.Now, Clock.Delay, (m, _) => Task.FromResult(Picture(m)), TimeSpan.FromSeconds(30)),
                _ => Empties++);
        }

        private sealed class Off(World w) : IDisposable { public void Dispose() { w.Unsubscribed++; w.Changed = null; } }

        public async Task<MuseRemoteThread.Snapshot> HoldAndLoadAsync()
        {
            Thread.Hold();
            await WaitAsync(() => Thread.Current().Version > 0);
            return Thread.Current();
        }

        public static async Task WaitAsync(Func<bool> cond)
        {
            for (var i = 0; i < 500 && !cond(); i++) await Task.Delay(10);
            Assert.True(cond(), "timed out waiting");
        }

        public async Task ChangeAsync(string signal, Func<bool> cond)
        {
            Signal = signal;
            Changed!();
            await WaitAsync(cond);
        }
    }

    [Fact]
    public async Task The_first_hold_reads_the_newest_fifty_and_a_short_chat_is_numbered_from_zero()
    {
        var w = new World(3);
        var snap = await w.HoldAndLoadAsync();
        Assert.Equal(["m0", "m1", "m2"], snap.Lines.Select(l => l.Text));
        Assert.Equal(["user", "assistant", "user"], snap.Lines.Select(l => l.Role));
        Assert.Equal((0, false, 0), (snap.Base, snap.HasMore, snap.Epoch));
        Assert.Equal(1, w.Subscribed);
        Assert.Equal(1, w.Convo.Reads);
        Assert.Contains("limit=50", w.Gw!.Requests[0].Path);
        w.Thread.Release();
    }

    [Fact]
    public async Task A_long_chat_is_numbered_from_one_hundred_thousand_while_there_is_more()
    {
        var w = new World(120);
        var snap = await w.HoldAndLoadAsync();
        Assert.Equal((50, 100000, true), (snap.Lines.Count, snap.Base, snap.HasMore));
        Assert.Equal("m70", snap.Lines[0].Text);
        w.Thread.Release();
    }

    [Fact]
    public async Task Older_pages_extend_downward_and_reaching_the_start_renumbers_once()
    {
        var w = new World(120);
        await w.HoldAndLoadAsync();
        Assert.Equal(50, await w.Thread.LoadOlderAsync(default));
        var a = w.Thread.Current();
        Assert.Equal((100, 99950, true, 0), (a.Lines.Count, a.Base, a.HasMore, a.Epoch));
        Assert.Equal("m20", a.Lines[0].Text);
        Assert.Equal(20, await w.Thread.LoadOlderAsync(default));
        var b = w.Thread.Current();
        Assert.Equal((120, 0, false, 1), (b.Lines.Count, b.Base, b.HasMore, b.Epoch));
        Assert.Equal("m0", b.Lines[0].Text);
        Assert.Equal(0, await w.Thread.LoadOlderAsync(default));   // nothing older
        w.Thread.Release();
    }

    [Fact]
    public async Task Older_is_zero_for_a_failed_read_a_task_and_no_gateway()
    {
        var w = new World(120);
        await w.HoldAndLoadAsync();
        w.Convo.Fail = true;
        Assert.Equal(0, await w.Thread.LoadOlderAsync(default));
        w.Convo.Fail = false;
        w.Gw = null;
        Assert.Equal(0, await w.Thread.LoadOlderAsync(default));
        var t = new World(2, "muse:task:J1");
        await t.HoldAndLoadAsync();
        Assert.Equal(0, await t.Thread.LoadOlderAsync(default));
    }

    [Fact]
    public async Task A_read_happens_only_when_this_chats_entry_moved()
    {
        var w = new World(3);
        await w.HoldAndLoadAsync();
        w.Changed!();   // the poll published, but this chat's entry did not move
        await Task.Delay(50);
        Assert.Equal(1, w.Convo.Reads);

        w.Convo.Say("message.assistant", "new");
        await w.ChangeAsync("s1", () => w.Thread.Current().Lines.Count == 4);
        Assert.Equal(2, w.Convo.Reads);
        Assert.Equal("new", w.Thread.Current().Lines[^1].Text);
        w.Thread.Release();
        Assert.Equal((1, null), (w.Unsubscribed, (object?)w.Changed));
    }

    [Fact]
    public async Task A_safety_read_comes_after_sixty_seconds_and_not_before()
    {
        var w = new World(3);
        await w.HoldAndLoadAsync();
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });
        w.Convo.Say("message.assistant", "quiet");
        w.Clock.Tick(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        Assert.Equal(1, w.Convo.Reads);
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });
        w.Clock.Tick(TimeSpan.FromSeconds(55));
        await World.WaitAsync(() => w.Thread.Current().Lines.Count == 4);
        w.Thread.Release();
    }

    [Fact]
    public async Task A_re_read_replaces_an_edited_row_and_keeps_older_ones()
    {
        var w = new World(3);
        await w.HoldAndLoadAsync();
        w.Convo.Events[2] = Ev("message.user", 3, "id3", "m2 edited");
        await w.ChangeAsync("s1", () => w.Thread.Current().Lines[2].Text == "m2 edited");
        Assert.Equal(3, w.Thread.Current().Lines.Count);
        w.Thread.Release();
    }

    [Fact]
    public async Task A_failed_read_keeps_what_is_held_and_no_gateway_reads_nothing()
    {
        var w = new World(3);
        await w.HoldAndLoadAsync();
        w.Convo.Fail = true;
        await w.ChangeAsync("s1", () => w.Convo.Reads == 2);
        Assert.Equal(3, w.Thread.Current().Lines.Count);
        w.Gw = null;
        await w.Thread.ReadAsync(default);
        Assert.Equal(2, w.Convo.Reads);
        w.Thread.Release();
    }

    [Fact]
    public async Task A_message_with_a_picture_carries_its_hash_and_a_picture_only_message_is_a_row()
    {
        var w = new World(0);
        var image = ",\"resources\":[{\"kind\":\"image\",\"label\":\"cat\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/a.png\"}]";
        w.Convo.Extra = image;
        w.Convo.Say("message.assistant", "a cat");
        w.Convo.Say("message.assistant", "");
        w.Picture = _ => new string('a', 64);
        var snap = await w.HoldAndLoadAsync();
        Assert.Equal([new string('a', 64), new string('a', 64)], snap.Lines.Select(l => l.Img));
        Assert.Equal(["a cat", ""], snap.Lines.Select(l => l.Text));
        // The offer is asked once per resource, however many reads.
        var asked = 0;
        w.Picture = _ => { asked++; return null; };
        w.Convo.Say("message.assistant", "again");
        await w.ChangeAsync("s1", () => w.Thread.Current().Lines.Count == 3);
        Assert.Equal(0, asked);
        w.Thread.Release();

        var none = new World(0);
        none.Convo.Extra = image;
        none.Convo.Say("message.assistant", "");   // no words and no offer: not a row
        none.Convo.Say("message.assistant", "words");
        var s2 = await none.HoldAndLoadAsync();
        Assert.Equal(["words"], s2.Lines.Select(l => l.Text));
        Assert.All(s2.Lines, l => Assert.Null(l.Img));
    }

    [Fact]
    public async Task A_task_is_its_recent_runs_as_system_lines_numbered_from_zero()
    {
        var runs = "{\"runs\":[{\"scheduled_for_utc\":1795930000,\"status\":\"completed\",\"result_summary\":\"did it\"}]}";
        var w = new World(0, "muse:task:J1", _ => Ok(runs));
        var snap = await w.HoldAndLoadAsync();
        Assert.True(w.Thread.IsTask);
        var line = Assert.Single(snap.Lines);
        Assert.Equal("system", line.Role);
        Assert.Contains("did it", line.Text);
        Assert.Equal((0, false), (snap.Base, snap.HasMore));
        Assert.Contains("job_id=J1", w.Gw!.Requests[0].Path);
        var refused = await w.Thread.SendAsync("hi");
        Assert.Equal(MuseSend.Kind.Refused, refused.Outcome);
        w.Thread.Release();
    }

    // ---- sending -----------------------------------------------------------

    [Fact]
    public async Task A_confirmed_send_adds_the_line_then_history_takes_it_over_and_the_reply_ends_the_wait()
    {
        var w = new World(2);
        await w.HoldAndLoadAsync();
        var r = await w.Thread.SendAsync("hello");
        Assert.Equal(MuseSend.Kind.Sent, r.Outcome);
        var held = w.Thread.Current().Lines;
        Assert.Equal("hello", held[^1].Text);
        Assert.Equal("user", held[^1].Role);
        // The desk's own copy of the message and then the reply arrive in history.
        w.Convo.Say("message.user", "hello");
        w.Convo.Say("message.assistant", "hi back");
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });
        w.Clock.Tick(TimeSpan.FromSeconds(2));
        await w.Thread.Waiting!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["m0", "m1", "hello", "hi back"], w.Thread.Current().Lines.Select(l => l.Text));
        w.Thread.Release();
    }

    [Fact]
    public async Task An_unconfirmed_send_leaves_the_user_line_and_the_note_in_the_thread()
    {
        var w = new World(2);
        w.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? w.Convo.History(r) : Ok("{}"),
            (_, _) => NoRecords());
        await w.HoldAndLoadAsync();
        var r = await w.Thread.SendAsync("hello");
        Assert.Equal((MuseSend.Kind.Unconfirmed, MuseSend.UnconfirmedNote), (r.Outcome, r.Note));
        var lines = w.Thread.Current().Lines;
        Assert.Equal(["hello", MuseSend.UnconfirmedNote], lines.TakeLast(2).Select(l => l.Text));
        Assert.Equal(["user", "system"], lines.TakeLast(2).Select(l => l.Role));
        w.Thread.Release();
    }

    [Fact]
    public async Task A_send_with_replying_off_is_refused_with_the_desks_sentence_and_adds_nothing()
    {
        var w = new World(2) { Reply = false };
        await w.HoldAndLoadAsync();
        var r = await w.Thread.SendAsync("hello");
        Assert.Equal((MuseSend.Kind.Refused, MuseSend.OffNote), (r.Outcome, r.Note));
        Assert.Equal(2, w.Thread.Current().Lines.Count);
        w.Thread.Release();
    }

    [Fact]
    public async Task A_second_send_while_one_is_awaiting_confirmation_is_refused()
    {
        var w = new World(2);
        var gate = new TaskCompletionSource();
        w.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? w.Convo.History(r) : Ok("{}"),
            (_, ct) => Hold(gate, ct));
        await w.HoldAndLoadAsync();
        var first = w.Thread.SendAsync("one");
        var second = await w.Thread.SendAsync("two");
        Assert.Equal((MuseSend.Kind.Refused, MuseRemoteThread.StillSendingNote), (second.Outcome, second.Note));
        gate.SetResult();
        Assert.Equal(MuseSend.Kind.Sent, (await first).Outcome);
        w.Thread.Release();
    }

    private static async IAsyncEnumerable<JsonElement> Hold(TaskCompletionSource gate, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await gate.Task.WaitAsync(ct);
        yield return JsonDocument.Parse("{\"ok\":true}").RootElement.Clone();
    }

    [Fact]
    public async Task The_unconfirmed_note_ends_when_the_reply_arrives_or_after_ten_minutes()
    {
        var w = new World(2);
        w.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? w.Convo.History(r) : Ok("{}"), (_, _) => NoRecords());
        await w.HoldAndLoadAsync();
        await w.Thread.SendAsync("hello");
        Assert.Contains(w.Thread.Current().Lines, l => l.Text == MuseSend.UnconfirmedNote);

        // Time passes with nothing from Muse: still there, then gone once its time is up.
        w.Clock.Now += TimeSpan.FromMinutes(9);
        await w.Thread.ReadAsync(default);
        Assert.Contains(w.Thread.Current().Lines, l => l.Text == MuseSend.UnconfirmedNote);
        w.Clock.Now += TimeSpan.FromMinutes(2);
        await w.Thread.ReadAsync(default);
        Assert.DoesNotContain(w.Thread.Current().Lines, l => l.Text == MuseSend.UnconfirmedNote);

        // And a note ends at once when the reply shows up.
        var r = new World(2);
        r.Gw = new ScriptedMuseGateway(q => q.Path.StartsWith("/chat/history") ? r.Convo.History(q) : Ok("{}"), (_, _) => NoRecords());
        await r.HoldAndLoadAsync();
        await r.Thread.SendAsync("hello");
        r.Convo.Say("message.user", "hello");
        r.Convo.Say("message.assistant", "hi");
        await World.WaitAsync(() => { lock (r.Clock.Waits) return r.Clock.Waits.Count > 0; });
        r.Clock.Tick(TimeSpan.FromSeconds(2));
        await r.Thread.Waiting!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(r.Thread.Current().Lines, l => l.Text == MuseSend.UnconfirmedNote);
    }

    [Fact]
    public async Task More_than_a_page_of_new_events_widens_the_read_instead_of_leaving_a_hole()
    {
        var w = new World(10);
        await w.HoldAndLoadAsync();
        for (var i = 0; i < 70; i++) w.Convo.Say(i % 2 == 0 ? "message.user" : "message.assistant", "n" + i);
        await w.ChangeAsync("s1", () => w.Thread.Current().Lines.Count == 80);
        var lines = w.Thread.Current().Lines.Select(l => l.Text).ToList();
        Assert.Equal("m0", lines[0]);
        Assert.Equal("n69", lines[^1]);
        Assert.Equal(80, lines.Distinct().Count());   // contiguous, nothing doubled
        w.Thread.Release();
    }

    [Fact]
    public async Task A_gap_that_cannot_be_closed_starts_the_thread_over_with_a_new_epoch()
    {
        var w = new World(10);
        await w.HoldAndLoadAsync();
        for (var i = 0; i < MuseRemoteThread.GapReadLimit + 50; i++) w.Convo.Say("message.assistant", "g" + i);
        // The fake only ever shows its newest `limit`, so the widest read still stops short of what is held.
        await w.ChangeAsync("s1", () => w.Thread.Current().Epoch == 1);
        var snap = w.Thread.Current();
        Assert.Equal(50, snap.Lines.Count);
        Assert.Equal(("g" + (MuseRemoteThread.GapReadLimit + 49), true), (snap.Lines[^1].Text, snap.HasMore));
        w.Thread.Release();
    }

    // ---- lifetime ----------------------------------------------------------

    [Fact]
    public async Task Holds_are_counted_and_only_the_last_release_ends_it()
    {
        var w = new World(2);
        w.Thread.Release();   // nothing held: nothing happens
        Assert.Equal(0, w.Empties);
        w.Thread.Hold();
        w.Thread.Hold();
        Assert.Equal((2, 1), (w.Thread.Holders, w.Subscribed));
        w.Thread.Release();
        Assert.Equal((1, 0), (w.Thread.Holders, w.Empties));
        w.Thread.Release();
        Assert.Equal((0, 1), (w.Thread.Holders, w.Empties));
        Assert.Equal("muse:S1", w.Thread.Key);
        await Task.Delay(20);
        w.Changed?.Invoke();   // an event after the last release reads nothing
    }

    [Fact]
    public async Task A_publish_after_the_last_release_reads_nothing()
    {
        var w = new World(2);
        await w.HoldAndLoadAsync();
        var changed = w.Changed!;
        w.Thread.Release();
        w.Signal = "other";
        changed();
        await Task.Delay(50);
        Assert.Equal(1, w.Convo.Reads);
    }

    [Fact]
    public async Task The_host_shares_one_thread_per_key_and_drops_it_at_the_last_release()
    {
        var made = 0;
        World? last = null;
        var host = new MuseRemoteThreads(() => true, () => true, key => { made++; last = new World(2, key); return SeamsOf(last, key); });
        Assert.True(host.Available);
        Assert.True(host.SendEnabled);
        var a = host.Acquire("muse:main")!;
        var b = host.Acquire("muse:main")!;
        Assert.Same(a, b);
        Assert.Equal((1, 1, 2), (made, host.Count, a.Holders));
        a.Release();
        Assert.Equal(1, host.Count);
        b.Release();
        Assert.Equal(0, host.Count);
        Assert.NotNull(host.Acquire("muse:task:J")); 
        Assert.NotNull(host.Acquire("muse:abc"));
        Assert.Null(host.Acquire("claude:xyz"));
        Assert.Equal(3, made);
        Assert.Null(new MuseRemoteThreads(() => false, () => false, _ => throw new InvalidOperationException()).Acquire("muse:main"));
        Assert.False(new MuseRemoteThreads(() => false, () => false, _ => throw new InvalidOperationException()).SendEnabled);
        await Task.CompletedTask;
    }

    private static MuseRemoteThread.Seams SeamsOf(World w, string key) => new(
        () => w.Gw, () => true, () => "0123456789abcdef", () => "s", on => new Dummy(), () => w.Clock.Now, w.Clock.Delay,
        (_, _) => Task.FromResult<string?>(null), TimeSpan.FromSeconds(30));

    private sealed class Dummy : IDisposable { public void Dispose() { } }
}
