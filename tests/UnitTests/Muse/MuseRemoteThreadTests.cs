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

        // As Muse answers (measured on the real account): at most 200 events whatever `limit` says, the newest first, and a
        // `before_seq` cursor that returns those with a lower seq. has_more says whether anything older remains.
        public const int ServerCap = 200;
        public readonly List<string> Queries = new();

        public MuseReply History(MuseRequest r)
        {
            Reads++;
            if (Fail) return Failed();
            lock (Queries) Queries.Add(r.Path);
            var q = System.Web.HttpUtility.ParseQueryString(r.Path[(r.Path.IndexOf('?') + 1)..]);
            var limit = Math.Min(int.Parse(q["limit"]!), ServerCap);
            var before = q["before_seq"] is { } b ? long.Parse(b) : long.MaxValue;
            var older = Events.Where(e => SeqOf(e) < before).ToList();
            var slice = older.Skip(Math.Max(0, older.Count - limit)).ToList();
            return Ok(ScriptedMuseGateway.History(older.Count > limit, slice.ToArray()));
        }

        private static long SeqOf(string eventJson) => JsonDocument.Parse(eventJson).RootElement.GetProperty("seq").GetInt64();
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
        // A gateway whose reads are really asynchronous, in place of Gw, for a test that holds a read open.
        public IMuseGateway? Override;
        public bool Reply = true;
        public string? Signal = "s0";
        public Action? Changed;
        public int Subscribed, Unsubscribed;
        public Func<MuseMessage, string?> Picture = _ => null;
        public Func<MuseMessage, CancellationToken, Task<string?>>? PictureAsync;
        public Action<string>? Pin, Unpin;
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
                () => Override ?? Gw, () => Reply, () => "0123456789abcdef", () => Signal,
                on => { Changed = on; Subscribed++; return new Off(this); },
                () => Clock.Now, Clock.Delay, (m, ct) => PictureAsync?.Invoke(m, ct) ?? Task.FromResult(Picture(m)), TimeSpan.FromSeconds(30),
                h => Pin?.Invoke(h), h => Unpin?.Invoke(h)),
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

    // QA, on the real account: Muse returns at most 200 events whatever `limit` says. A growing limit stopped at 200 rows and
    // the phone could never reach row 0; before_seq goes further back. The fake gateway enforces the same cap.
    [Fact]
    public async Task A_450_row_chat_pages_back_to_row_0_through_a_server_that_caps_every_read_at_200()
    {
        var w = new World(450);
        var snap = await w.HoldAndLoadAsync();
        Assert.Equal((50, 100000, true), (snap.Lines.Count, snap.Base, snap.HasMore));
        var loads = 0;
        while (w.Thread.Current().HasMore && loads < 20)
        {
            await w.Thread.LoadOlderAsync(default);
            loads++;
        }
        var end = w.Thread.Current();
        Assert.Equal((450, 0, false, 1), (end.Lines.Count, end.Base, end.HasMore, end.Epoch));   // every row, renumbered once from 0
        Assert.Equal("m0", end.Lines[0].Text);
        Assert.Equal(Enumerable.Range(0, 450).Select(i => "m" + i), end.Lines.Select(l => l.Text));   // in order, none missing, none doubled
        Assert.Equal(8, loads);                                                                      // 400 older rows in pages of 50
        // Every read asked for a page, never for more than the server will give, and the older ones carry a cursor.
        lock (w.Convo.Queries)
        {
            Assert.All(w.Convo.Queries, q => Assert.Contains("limit=50", q));
            Assert.Equal(8, w.Convo.Queries.Count(q => q.Contains("before_seq=")));
        }
        w.Thread.Release();
    }

    [Fact]
    public async Task A_page_that_holds_only_events_that_are_not_messages_does_not_end_the_chat()
    {
        var w = new World(0);
        for (var i = 0; i < 30; i++) w.Convo.Say("message.user", "old" + i);
        // Sixty events between, none of them a message the panel shows.
        for (var i = 0; i < 60; i++) w.Convo.Events.Add(Ev("delta.noise", w.Convo.NextSeq++, "n" + i, "x"));
        for (var i = 0; i < 50; i++) w.Convo.Say("message.assistant", "new" + i);
        var snap = await w.HoldAndLoadAsync();
        Assert.Equal((50, true), (snap.Lines.Count, snap.HasMore));
        // The page below is all noise, but one request pages on through it to the 30 old messages: a screenful, not a blank.
        Assert.Equal(30, await w.Thread.LoadOlderAsync(default));
        Assert.Equal("old0", w.Thread.Current().Lines[0].Text);
        w.Thread.Release();
    }

    [Fact]
    public async Task A_request_gives_up_after_a_bounded_number_of_pages_of_noise_and_the_next_one_carries_on()
    {
        var w = new World(0);
        for (var i = 0; i < 30; i++) w.Convo.Say("message.user", "old" + i);
        for (var i = 0; i < MuseRemoteThread.MaxPagesPerRequest * 50 + 100; i++) w.Convo.Events.Add(Ev("delta.noise", w.Convo.NextSeq++, "n" + i, "x"));
        for (var i = 0; i < 50; i++) w.Convo.Say("message.assistant", "new" + i);
        await w.HoldAndLoadAsync();
        var before = w.Convo.Queries.Count;
        Assert.Equal(0, await w.Thread.LoadOlderAsync(default));       // all noise for the pages it may read
        Assert.Equal(MuseRemoteThread.MaxPagesPerRequest, w.Convo.Queries.Count - before);
        Assert.True(w.Thread.Current().HasMore);                        // and it says there is more, not that this is the start
        Assert.Equal(30, await w.Thread.LoadOlderAsync(default));       // the next request carries on from where this one stopped
        w.Thread.Release();
    }

    // The first read has the same shape: the newest page of events can hold a handful of messages.
    [Fact]
    public async Task The_first_read_keeps_paging_back_until_it_has_a_screenful()
    {
        var w = new World(0);
        for (var i = 0; i < 40; i++) w.Convo.Say("message.user", "old" + i);
        for (var i = 0; i < 45; i++) w.Convo.Events.Add(Ev("delta.noise", w.Convo.NextSeq++, "n" + i, "x"));
        for (var i = 0; i < 5; i++) w.Convo.Say("message.assistant", "new" + i);    // the newest 50 events hold only 5 messages
        var snap = await w.HoldAndLoadAsync();
        Assert.True(snap.Lines.Count >= MuseRemoteThread.ScreenfulRows, $"{snap.Lines.Count} rows");
        Assert.Equal("new4", snap.Lines[^1].Text);
        Assert.True(w.Convo.Queries.Count >= 2);                         // the first page alone was not a screenful
        Assert.Equal(snap.Lines.Select(l => l.Text).Distinct().Count(), snap.Lines.Count);   // none doubled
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

    private const string Image = ",\"resources\":[{\"kind\":\"image\",\"label\":\"cat\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/a.png\"}]";

    [Fact]
    public async Task A_message_with_a_picture_gets_its_hash_when_the_picture_lands_and_a_picture_only_message_is_a_row_from_the_start()
    {
        var w = new World(0);
        w.Convo.Extra = Image;
        w.Convo.Say("message.assistant", "a cat");
        w.Convo.Say("message.assistant", "");
        w.Picture = _ => new string('a', 64);
        w.Thread.Hold();
        await World.WaitAsync(() => w.Thread.Current().Lines.Count == 2 && w.Thread.Current().Lines.All(l => l.Img is not null));
        var snap = w.Thread.Current();
        Assert.Equal(["a cat", "cat"], snap.Lines.Select(l => l.Text));   // the empty one says what the picture is
        Assert.All(snap.Lines, l => Assert.Equal(new string('a', 64), l.Img));
        // The offer is asked once per resource, however many reads name it.
        var asked = 0;
        w.Picture = _ => { asked++; return null; };
        w.Convo.Say("message.assistant", "again");
        await w.ChangeAsync("s1", () => w.Thread.Current().Lines.Count == 3);
        Assert.Equal(0, asked);
        w.Thread.Release();
    }

    [Fact]
    public async Task Text_reaches_the_holder_before_a_slow_picture_does()
    {
        var w = new World(0);
        w.Convo.Extra = Image;
        w.Convo.Say("message.assistant", "a cat");
        var gate = new TaskCompletionSource<string?>();
        w.PictureAsync = (_, ct) => gate.Task.WaitAsync(ct);
        w.Thread.Hold();
        await World.WaitAsync(() => w.Thread.Current().Lines.Count == 1);
        Assert.Null(w.Thread.Current().Lines[0].Img);                 // the row is out, the picture is not
        var before = w.Thread.Current().Version;
        gate.SetResult(new string('c', 64));
        await World.WaitAsync(() => w.Thread.Current().Lines[0].Img is not null);
        Assert.True(w.Thread.Current().Version > before);             // so a watch restates that row
        w.Thread.Release();
    }

    [Fact]
    public async Task A_batch_of_pictures_is_one_new_version_not_one_each()
    {
        var w = new World(0);
        w.Convo.Extra = Image;
        w.Convo.Say("message.assistant", "one");
        w.Convo.Events.Add(Ev("message.assistant", w.Convo.NextSeq++, "b", "two", "", ",\"resources\":[{\"kind\":\"image\",\"label\":\"b\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/b.png\"}]"));
        w.Convo.Events.Add(Ev("message.assistant", w.Convo.NextSeq++, "c", "three", "", ",\"resources\":[{\"kind\":\"image\",\"label\":\"c\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/c.png\"}]"));
        var gate = new TaskCompletionSource<string?>();
        var n = 0;
        w.PictureAsync = async (m, ct) => { await gate.Task.WaitAsync(ct); return new string((char)('a' + Interlocked.Increment(ref n)), 64).Replace('{', 'f'); };
        w.Thread.Hold();
        await World.WaitAsync(() => w.Thread.Current().Lines.Count == 3);
        var published = w.Thread.Current().Version;
        gate.SetResult(null);
        await World.WaitAsync(() => w.Thread.Current().Lines.All(l => l.Img is not null));
        Assert.Equal(published + 1, w.Thread.Current().Version);          // three pictures, one restate
        w.Thread.Release();
    }

    [Fact]
    public async Task A_picture_batch_cancelled_by_the_last_release_does_not_leave_its_pictures_unfetchable()
    {
        var w = new World(0);
        w.Convo.Extra = Image;
        w.Convo.Say("message.assistant", "a cat");
        var asked = 0;
        var gate = new TaskCompletionSource<string?>();
        w.PictureAsync = async (m, ct) => { Interlocked.Increment(ref asked); return await gate.Task.WaitAsync(ct); };
        w.Thread.Hold();
        await World.WaitAsync(() => asked == 1);
        w.Thread.Release();                                               // cancels the batch mid-fetch
        await Task.Delay(30);
        w.PictureAsync = (m, ct) => { Interlocked.Increment(ref asked); return Task.FromResult<string?>(new string('f', 64)); };
        w.Thread.Hold();                                                  // held again: the picture is asked for again
        await World.WaitAsync(() => w.Thread.Current().Lines.Count == 1 && w.Thread.Current().Lines[0].Img is not null);
        Assert.Equal(2, asked);
        w.Thread.Release();
    }

    [Fact]
    public async Task A_failed_picture_is_tried_again_after_a_minute_a_few_times_and_then_left_alone()
    {
        var w = new World(0);
        w.Convo.Extra = Image;
        w.Convo.Say("message.assistant", "a cat");
        var asked = 0;
        w.Picture = _ => { asked++; return asked < 3 ? null : null; };   // always failing
        w.Thread.Hold();
        await World.WaitAsync(() => asked == 1);
        await w.Thread.ReadAsync(default);
        await Task.Delay(30);
        Assert.Equal(1, asked);                                       // not before the minute is up
        for (var attempt = 2; attempt <= MuseRemoteThread.PictureAttempts + 2; attempt++)
        {
            w.Clock.Now += MuseRemoteThread.PictureRetryAfter + TimeSpan.FromSeconds(1);
            await w.Thread.ReadAsync(default);
            await Task.Delay(30);
        }
        Assert.Equal(MuseRemoteThread.PictureAttempts, asked);        // and then no loop for a picture that never comes
        // A picture that comes on the retry is on its line.
        var w2 = new World(0);
        w2.Convo.Extra = Image;
        w2.Convo.Say("message.assistant", "a cat");
        var tries = 0;
        w2.Picture = _ => ++tries == 1 ? null : new string('d', 64);
        w2.Thread.Hold();
        await World.WaitAsync(() => tries == 1);
        w2.Clock.Now += MuseRemoteThread.PictureRetryAfter + TimeSpan.FromSeconds(1);
        await w2.Thread.ReadAsync(default);
        await World.WaitAsync(() => w2.Thread.Current().Lines[0].Img == new string('d', 64));
        w.Thread.Release();
        w2.Thread.Release();
    }

    [Fact]
    public async Task A_thread_pins_the_pictures_its_rows_name_and_lets_them_go_at_its_last_release()
    {
        var pins = new List<string>();
        var unpins = new List<string>();
        var w = new World(0);
        w.Pin = pins.Add;
        w.Unpin = unpins.Add;
        w.Convo.Extra = Image;
        w.Convo.Say("message.assistant", "a cat");
        w.Picture = _ => new string('e', 64);
        w.Thread.Hold();
        await World.WaitAsync(() => w.Thread.Current().Lines.Count == 1 && w.Thread.Current().Lines[0].Img is not null);
        w.Thread.Hold();
        Assert.Equal([new string('e', 64)], pins);
        w.Thread.Release();
        Assert.Empty(unpins);
        w.Thread.Release();
        Assert.Equal([new string('e', 64)], unpins);
    }

    [Fact]
    public async Task A_message_whose_picture_is_never_offered_is_a_text_row_with_no_img()
    {
        var none = new World(0);
        none.Convo.Extra = Image;
        none.Convo.Say("message.assistant", "");
        none.Convo.Say("message.assistant", "words");
        var s2 = await none.HoldAndLoadAsync();
        Assert.Equal(["cat", "words"], s2.Lines.Select(l => l.Text));
        Assert.All(s2.Lines, l => Assert.Null(l.Img));
        none.Convo.Events.Clear();
        none.Convo.Extra = null;
        none.Convo.Say("message.assistant", "");   // no words and no picture at all: not a row
        await none.ChangeAsync("s9", () => none.Thread.Current().Lines.Count == 2);
        none.Thread.Release();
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
        await AwaitWaitingWithDiagnosticsAsync(r);
        Assert.DoesNotContain(r.Thread.Current().Lines, l => l.Text == MuseSend.UnconfirmedNote);
    }

    // CB-574 diagnostic: when the wait for the reply does not end, say what the thread saw instead of a bare timeout.
    private static async Task AwaitWaitingWithDiagnosticsAsync(World w)
    {
        var waiting = w.Thread.Waiting;
        try
        {
            if (waiting is null) throw new TimeoutException("Thread.Waiting was null");
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            int pending; lock (w.Clock.Waits) pending = w.Clock.Waits.Count;
            var lines = w.Thread.Current().Lines;
            var events = w.Convo.Events.Count;
            throw new Xunit.Sdk.XunitException(
                $"CB-574 diagnostic: {e.GetType().Name} waiting for the reply to end the wait. " +
                $"waiting task: {(waiting is null ? "null" : waiting.Status.ToString())}; " +
                $"reply found in thread lines: {lines.Any(l => l.Text == "hi")}; " +
                $"unconfirmed note present: {lines.Any(l => l.Text == MuseSend.UnconfirmedNote)}; " +
                $"lines: [{string.Join(" | ", lines.Select(l => l.Role + ":" + l.Text))}]; " +
                $"convo events: {events}; history reads: {w.Convo.Reads}; " +
                $"fake clock pending delays: {pending}; fake clock now: {w.Clock.Now:O}; " +
                $"ThreadPool threads busy: {ThreadPool.ThreadCount}, pending work items: {ThreadPool.PendingWorkItemCount}. " +
                "A read that threw inside ReadAsync is swallowed by its catch and not observable from the test.");
        }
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

    // The forced order: a row reaches the thread after this watch last polled and before its older page is answered.
    // The page must not swallow it, or the phone gets later rows with a hole beneath them.
    [Fact]
    public async Task A_row_that_reached_the_thread_before_an_older_page_was_answered_is_still_sent_as_a_tail()
    {
        var w = new World(400);
        var snap = await w.HoldAndLoadAsync();
        var watcher = new MuseRelayWatcher("ph", "muse:S1", w.Thread);
        Assert.Empty(watcher.Poll());                                 // registered but not yet answered: no window before the ok
        Assert.Empty(await watcher.OlderAsync(100000, default));
        w.Thread.Hold();   // the watch's own share
        var (total, _) = watcher.Start();
        Assert.Equal(100050L, total);

        w.Convo.Say("message.assistant", "the new row");
        await w.Thread.ReadAsync(default);                       // in the thread, not yet polled by the watch
        var older = await watcher.OlderAsync(100000, default);
        Assert.Single(older);                                    // the page, ending at before
        Assert.Equal(99950, JsonDocument.Parse(older[0]).RootElement.GetProperty("from_line").GetInt32());

        var tail = watcher.Poll();
        var window = JsonDocument.Parse(Assert.Single(tail)).RootElement;
        Assert.True(window.GetProperty("live").GetBoolean());
        Assert.Equal("the new row", window.GetProperty("lines")[0].GetProperty("text").GetString());
        Assert.Equal(100050, window.GetProperty("from_line").GetInt32());     // right after the last row it had, no hole
        Assert.Empty(watcher.Poll());
        w.Thread.Release();
        w.Thread.Release();
        _ = snap;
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

    [Fact]
    public void The_host_serves_a_picture_only_by_a_hash_that_was_offered_and_a_host_that_predates_it_serves_none()
    {
        var offered = new MusePictureOffer.Offered(new string('a', 64), "image/jpeg", [1, 2, 3]);
        var host = new MuseRemoteThreads(() => true, () => true, _ => throw new InvalidOperationException(),
            h => h == offered.Hash ? offered : null);
        Assert.Equal(new byte[] { 1, 2, 3 }, host.Picture(offered.Hash));
        Assert.Null(host.Picture(new string('b', 64)));
        Assert.Null(new MuseRemoteThreads(() => true, () => true, _ => throw new InvalidOperationException()).Picture(offered.Hash));
        IMuseRemoteHost old = new OldHost();
        Assert.Null(old.Picture(offered.Hash));
    }

    private sealed class OldHost : IMuseRemoteHost
    {
        public bool Available => true;
        public bool SendEnabled => true;
        public MuseRemoteThread? Acquire(string key) => null;
    }

    private static MuseRemoteThread.Seams SeamsOf(World w, string key) => new(
        () => w.Gw, () => true, () => "0123456789abcdef", () => "s", on => new Dummy(), () => w.Clock.Now, w.Clock.Delay,
        (_, _) => Task.FromResult<string?>(null), TimeSpan.FromSeconds(30));

    // ---- cancellation and failure paths (CB-521 coverage) -----------------------------------

    private static CancellationToken Cancelled() => new(true);

    [Fact]
    public async Task Releasing_the_last_hold_ends_the_safety_loop_while_it_waits()
    {
        var w = new World(2);
        await w.HoldAndLoadAsync();
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });   // the loop is waiting out its second
        TaskCompletionSource[] waits;
        lock (w.Clock.Waits) waits = w.Clock.Waits.ToArray();

        w.Thread.Release();

        Assert.All(waits, t => Assert.True(t.Task.IsCanceled));   // the wait was cancelled, and the loop took it quietly
        Assert.Equal(0, w.Thread.Holders);
    }

    [Fact]
    public async Task A_read_asked_with_a_token_already_cancelled_returns_without_asking_the_gateway()
    {
        var w = new World(2);
        await w.HoldAndLoadAsync();
        var before = w.Gw!.Count("/chat/history");

        await w.Thread.ReadAsync(Cancelled());

        Assert.Equal(before, w.Gw.Count("/chat/history"));
        w.Thread.Release();
    }

    [Fact]
    public async Task An_older_page_asked_with_a_cancelled_token_adds_nothing_and_so_does_one_cancelled_in_flight()
    {
        var w = new World(120);
        await w.HoldAndLoadAsync();

        Assert.Equal(0, await w.Thread.LoadOlderAsync(Cancelled()));   // cancelled while waiting for the read slot

        w.Gw = new ScriptedMuseGateway(_ => throw new OperationCanceledException());
        Assert.Equal(0, await w.Thread.LoadOlderAsync(CancellationToken.None));   // cancelled under the gateway's read
        w.Thread.Release();
    }

    [Fact]
    public async Task A_picture_offer_that_throws_is_a_failed_offer_and_the_rows_stand()
    {
        var w = new World(0);
        w.Convo.Extra = Image;
        w.Convo.Say("message.assistant", "a cat");
        var asked = 0;
        w.PictureAsync = (_, _) => { Interlocked.Increment(ref asked); throw new InvalidOperationException("no picture today"); };

        w.Thread.Hold();
        await World.WaitAsync(() => Volatile.Read(ref asked) > 0 && w.Thread.Current().Lines.Count == 1);

        Assert.Null(w.Thread.Current().Lines[0].Img);
        Assert.Equal("a cat", w.Thread.Current().Lines[0].Text);
        w.Thread.Release();
    }

    [Fact]
    public async Task Releasing_the_thread_ends_the_wait_for_a_reply()
    {
        var w = new World(2);
        await w.HoldAndLoadAsync();
        await w.Thread.SendAsync("hello");
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });   // waiting out its 2 s

        w.Thread.Release();

        await w.Thread.Waiting!.WaitAsync(TimeSpan.FromSeconds(5));   // ends through the cancel, not by timing out
    }

    // Two sends one after the other. The reply wait is armed with the rows of its own send, and a newer send ends
    // the older send's wait: that wait is not owed a reply any more, and must not go on polling (or end on the
    // newer send's answer) as if it were. The first send's reply is already in when the second goes out, so a
    // stale "replied" left over from it would end the second wait at once.
    [Fact]
    public async Task A_second_send_ends_the_first_sends_wait_and_waits_for_its_own_reply()
    {
        var w = new World(2);
        await w.HoldAndLoadAsync();
        Assert.Equal(MuseSend.Kind.Sent, (await w.Thread.SendAsync("one")).Outcome);
        var first = w.Thread.Waiting!;
        w.Convo.Say("message.user", "one");
        w.Convo.Say("message.assistant", "reply one");
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });
        w.Clock.Tick(TimeSpan.FromSeconds(2));
        await first.WaitAsync(TimeSpan.FromSeconds(5));   // answered: the first wait is over and "replied" was set

        Assert.Equal(MuseSend.Kind.Sent, (await w.Thread.SendAsync("two")).Outcome);
        var second = w.Thread.Waiting!;
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });
        w.Clock.Tick(TimeSpan.FromSeconds(2));
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });   // polling again: not ended by the last send's answer
        Assert.False(second.IsCompleted);

        w.Convo.Say("message.user", "two");
        w.Convo.Say("message.assistant", "reply two");
        w.Clock.Tick(TimeSpan.FromSeconds(2));
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("reply two", w.Thread.Current().Lines.Select(l => l.Text));
        w.Thread.Release();
    }

    [Fact]
    public async Task A_send_made_while_the_last_ones_wait_is_still_polling_supersedes_it()
    {
        var w = new World(2);
        await w.HoldAndLoadAsync();
        await w.Thread.SendAsync("one");
        var first = w.Thread.Waiting!;
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count > 0; });   // polling, no reply yet

        await w.Thread.SendAsync("two");
        w.Clock.Tick(TimeSpan.FromSeconds(2));

        await first.WaitAsync(TimeSpan.FromSeconds(5));   // ended by the newer send, not by a reply or the deadline
        Assert.False(w.Thread.Waiting!.IsCompleted);
        w.Thread.Release();
        await w.Thread.Waiting!.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // The reply wait is cancelled while it is inside its own 2 s delay: both the safety loop's wait and the reply
    // wait are registered before the hold is released, so the cancel can only land on the reply wait's delay.
    [Fact]
    public async Task A_cancel_that_lands_inside_the_reply_waits_own_delay_ends_it_quietly()
    {
        var w = new World(2);
        await w.HoldAndLoadAsync();
        await w.Thread.SendAsync("hello");
        var waiting = w.Thread.Waiting!;
        await World.WaitAsync(() => { lock (w.Clock.Waits) return w.Clock.Waits.Count >= 2; });   // safety loop and reply wait
        TaskCompletionSource[] waits;
        lock (w.Clock.Waits) waits = w.Clock.Waits.ToArray();

        w.Thread.Release();

        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(waiting.IsFaulted);
        Assert.All(waits, t => Assert.True(t.Task.IsCanceled));
    }

    private sealed class Dummy : IDisposable { public void Dispose() { } }
}

