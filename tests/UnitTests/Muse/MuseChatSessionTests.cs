using System.Text.Json;
using Xunit;
using static Orbweaver.Tests.ScriptedMuseGateway;

namespace Orbweaver.Tests;

[Collection("Settings")]
public class MuseChatSessionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "muse-chat-" + Guid.NewGuid().ToString("N"));
    private DateTime _t = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private MuseChatSession Session(IMuseGateway? gw, bool reply = true, string key = "muse:S1") =>
        new(key, "Muse", () => gw, () => reply, () => "0123456789abcdef", _dir,
            now: () => _t, delay: (d, ct) => { ct.ThrowIfCancellationRequested(); _t += d; return Task.CompletedTask; });

    private static ScriptedMuseGateway Chat(Func<MuseRequest, MuseReply> other) =>
        new(r => r.Path.StartsWith("/chat/history") ? Ok(History(false, Ev("message.user", 1, "u1", "hey"), Ev("message.assistant", 2, "a1", "yo"))) : other(r));

    [Fact]
    public async Task Initial_load_turns_history_into_turns_and_asks_for_the_session_without_its_prefix()
    {
        var gw = Chat(_ => Failed());
        var s = Session(gw);
        var states = new List<RemoteChatState>();
        var replaced = 0;
        s.StateChanged += states.Add;
        s.HistoryReplaced += () => replaced++;

        await s.LoadInitialAsync(CancellationToken.None);

        Assert.Equal(["hey", "yo"], s.History.Select(t => t.Text));
        Assert.Equal(ChatRole.User, s.History[0].Role);
        Assert.Equal([RemoteChatState.Connecting, RemoteChatState.Connected], states);
        Assert.Equal(1, replaced);
        Assert.Contains("session_id=S1", gw.Requests[0].Path);
        Assert.Equal("muse:S1", s.SessionId);
        Assert.Equal("Muse", s.DisplayName);
    }

    [Fact]
    public async Task A_user_turn_typed_in_muse_after_the_panel_opened_is_added_without_a_send()
    {
        var events = new List<string> { Ev("message.user", 1, "u1", "hey"), Ev("message.assistant", 2, "a1", "yo") };
        var gw = new ScriptedMuseGateway(r => Ok(History(false, events.ToArray())));
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        var added = new List<ChatTurn>();
        s.TurnAdded += added.Add;

        await s.PollOnceAsync(CancellationToken.None);   // nothing new: no turn
        Assert.Empty(added);

        events.Add(Ev("message.user", 3, "u2", "Find NAS deals"));
        await s.PollOnceAsync(CancellationToken.None);
        await s.PollOnceAsync(CancellationToken.None);   // read again: not added twice
        var t = Assert.Single(added);
        Assert.Equal(ChatRole.User, t.Role);
        Assert.Equal("Find NAS deals", t.Text);
        Assert.Equal(3, s.History.Count);
    }

    [Fact]
    public async Task An_orbweaver_send_is_not_added_again_by_the_panel_poll()
    {
        var events = new List<string> { Ev("message.user", 1, "u1", "hey") };
        var gw = new ScriptedMuseGateway(r => Ok(History(false, events.ToArray())));
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        events.Add(Ev("message.user", 2, "sent1", "mine"));
        var shown = (HashSet<string>)typeof(MuseChatSession).GetField("_shown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(s)!;
        shown.Add("sent1");   // what SendAsync does with the id the send returned
        var added = 0;
        s.TurnAdded += _ => added++;
        await s.PollOnceAsync(CancellationToken.None);
        Assert.Equal(0, added);
    }

    [Fact]
    public async Task A_poll_while_a_send_is_pending_does_not_show_the_sent_turn_twice()
    {
        var events = new List<string> { Ev("message.user", 1, "u1", "hey") };
        var hold = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gw = new ScriptedMuseGateway(r => Ok(History(false, events.ToArray())), (r, ct) => Held(hold, ct));
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        var added = new List<ChatTurn>();
        s.TurnAdded += added.Add;

        var send = s.SendAsync("mine");               // RunAsync is open: the stream has not confirmed yet
        Assert.False(send.IsCompleted);
        events.Add(Ev("message.user", 2, "sent1", "mine"));   // history already holds the sent message
        await s.PollOnceAsync(CancellationToken.None);
        Assert.Empty(added);                          // the poll stood aside

        hold.SetResult(JsonDocument.Parse("{\"message_id\":\"sent1\"}").RootElement.Clone());
        Assert.Equal(ChatSendOutcome.Sent, await send);
        await s.Waiting!;
        await s.PollOnceAsync(CancellationToken.None);
        Assert.Single(added.Where(t => t.Role == ChatRole.User && t.Text == "mine"));
        Assert.Single(s.History.Where(t => t.Text == "mine"));
    }

    private static async IAsyncEnumerable<JsonElement> Held(TaskCompletionSource<JsonElement> hold,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return await hold.Task.WaitAsync(ct);
    }

    [Fact]
    public async Task Closing_the_panel_stops_the_poll_loop_and_a_cancelled_poll_throws()
    {
        var gw = new ScriptedMuseGateway(r => Ok(History(false, Ev("message.user", 1, "u1", "hey"))));
        var s = Session(gw);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.PollOnceAsync(cts.Token));

        s.PanelOpened();
        for (var i = 0; i < 200 && s.State != RemoteChatState.Connected; i++) await Task.Delay(10);
        s.PanelClosed();
        await Task.Delay(50);
        var reads = gw.Count("/chat/history");
        await Task.Delay(TimeSpan.FromSeconds(3));    // longer than PollEvery: a live loop would read again
        Assert.Equal(reads, gw.Count("/chat/history"));
    }

    [Fact]
    public async Task Panel_open_polls_until_closed()
    {
        var events = new List<string> { Ev("message.user", 1, "u1", "hey") };
        var gw = new ScriptedMuseGateway(r => Ok(History(false, events.ToArray())));
        var s = Session(gw);
        var got = new TaskCompletionSource();
        s.TurnAdded += _ => got.TrySetResult();
        s.PanelOpened();
        for (var i = 0; i < 200 && s.State != RemoteChatState.Connected; i++) await Task.Delay(10);
        events.Add(Ev("message.user", 2, "u2", "typed in muse"));
        await got.Task.WaitAsync(TimeSpan.FromSeconds(15));
        s.PanelClosed();
        Assert.Equal("typed in muse", s.History[^1].Text);
    }

    [Fact]
    public async Task Panel_opened_loads_in_the_background()
    {
        var s = Session(Chat(_ => Failed()));
        var loaded = new TaskCompletionSource();
        s.HistoryReplaced += () => loaded.TrySetResult();
        s.PanelOpened();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        s.PanelClosed();
        Assert.Equal(2, s.History.Count);
    }

    [Fact]
    public async Task No_gateway_is_disconnected_and_a_failed_read_is_an_error()
    {
        var none = Session(null);
        await none.LoadInitialAsync(CancellationToken.None);
        Assert.Equal(RemoteChatState.Disconnected, none.State);

        var bad = Session(new ScriptedMuseGateway(_ => Failed()));
        await bad.LoadInitialAsync(CancellationToken.None);
        Assert.Equal(RemoteChatState.Error, bad.State);
        Assert.Empty(bad.History);
    }

    [Fact]
    public async Task A_cancelled_load_changes_nothing()
    {
        var s = Session(Chat(_ => Failed()));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await s.LoadInitialAsync(cts.Token);
        Assert.Empty(s.History);
    }

    [Fact]
    public async Task Load_older_pages_back_from_the_oldest_seq_held_and_prepends_only_that_page()
    {
        // A screenful (20 messages) on the first read, so it stops at one page; the older page is what is below its cursor.
        var newest = Enumerable.Range(6, 20).Select(i => Ev("message.user", i, "e" + i, "new" + i)).ToArray();
        var gw = new ScriptedMuseGateway(r => r.Path.Contains("before_seq")
            ? Ok(History(false, Ev("message.user", 3, "c", "older")))   // only what is below the cursor
            : Ok(History(true, newest)));
        var s = Session(gw);
        var prepended = 0;
        s.HistoryPrepended += n => prepended = n;
        await s.LoadInitialAsync(CancellationToken.None);
        Assert.True(s.HasMore);
        Assert.Equal(20, s.History.Count);

        Assert.True(await s.LoadOlderAsync(CancellationToken.None));

        Assert.Equal("older", s.History[0].Text);
        Assert.Equal(21, s.History.Count);
        Assert.Equal(1, prepended);
        Assert.False(s.HasMore);
        Assert.Contains("before_seq=6", gw.Requests[1].Path);   // the cursor, not a longer read
        Assert.Contains("limit=50", gw.Requests[1].Path);
        Assert.False(await s.LoadOlderAsync(CancellationToken.None));   // nothing more
    }

    // QA, on the real account: a read returns at most 200 events whatever `limit` says, so the old growing limit stopped at 200
    // rows in the desktop panel too. The fake enforces the same cap and honours before_seq.
    [Fact]
    public async Task The_panel_pages_a_450_message_chat_back_to_the_first_through_a_server_that_caps_reads_at_200()
    {
        var convo = new MuseRemoteThreadTests.Convo(450);
        var gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? convo.History(r) : Failed());
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        Assert.Equal((50, true), (s.History.Count, s.HasMore));
        var loads = 0;
        while (s.HasMore && loads < 20) { await s.LoadOlderAsync(CancellationToken.None); loads++; }
        Assert.False(s.HasMore);
        Assert.Equal(Enumerable.Range(0, 450).Select(i => "m" + i), s.History.Select(t => t.Text));
        Assert.Equal(8, loads);
    }

    [Fact]
    public async Task Load_older_is_false_on_a_failed_read_a_missing_gateway_and_no_growth()
    {
        var n = 0;
        var gw = new ScriptedMuseGateway(r => ++n switch
        {
            1 => Ok(History(true, Ev("message.user", 5, "e"))),
            2 => Failed(),
            _ => Ok(History(true)),   // a page with no event at all: the start of the chat, whatever has_more says
        });
        var s = Session(gw);
        Assert.False(await s.LoadOlderAsync(CancellationToken.None));   // nothing loaded yet: HasMore false
        await s.LoadInitialAsync(CancellationToken.None);
        Assert.False(await s.LoadOlderAsync(CancellationToken.None));   // read failed
        Assert.False(await s.LoadOlderAsync(CancellationToken.None));   // an empty page: nothing added, and no more to ask for
        Assert.False(s.HasMore);

        var nogw = Session(null);
        Assert.False(await nogw.LoadOlderAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Load_older_rethrows_its_own_cancellation()
    {
        var s = Session(new ScriptedMuseGateway(_ => Ok(History(true, Ev("message.user", 5, "e")))));
        await s.LoadInitialAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.LoadOlderAsync(cts.Token));
    }

    // ---- media -----------------------------------------------------------------

    private static string Image(string uri) =>
        $",\"resources\":[{{\"kind\":\"image\",\"label\":\"pic\",\"mime_type\":\"image/png\",\"uri\":\"{uri}\"}}]";

    [Fact]
    public async Task An_image_downloads_once_under_a_hash_name_and_attaches_to_its_turn()
    {
        var gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/media/raw/")
            ? Raw([1, 2, 3])
            : Ok(History(false, Ev("message.assistant", 2, "a1", "look", extra: Image("sandbox://workspace/../x.png".Replace("..", "up"))))));
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        await s.LoadInitialAsync(CancellationToken.None);   // a second read finds the cached file

        Assert.Equal([1, 2, 3], s.History[0].ImageBytes);
        Assert.Null(s.History[0].ImageUrl);          // the panel would fetch a url from the OpenClaw gateway
        var file = Assert.Single(Directory.GetFiles(_dir));
        Assert.Matches("^[0-9a-f]{32}\\.png$", Path.GetFileName(file));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(file));
        Assert.Equal(1, gw.Count("/media/raw/"));
    }

    [Fact]
    public async Task A_picture_over_the_cap_empty_or_refused_is_not_attached_and_nothing_is_written()
    {
        foreach (var reply in new[] { Raw(new byte[MuseChatSession.MediaCapBytes + 1]), Raw([]), Failed(404) })
        {
            var gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/media/raw/")
                ? reply : Ok(History(false, Ev("message.assistant", 2, "a1", "look", extra: Image("workspace/p.png")))));
            var s = Session(gw);
            await s.LoadInitialAsync(CancellationToken.None);
            Assert.Null(s.History[0].ImageBytes);
            Assert.Equal("look", s.History[0].Text);
        }
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task A_reference_that_leaves_the_media_folder_gives_no_picture_and_no_request()
    {
        var gw = new ScriptedMuseGateway(r => Ok(History(false, Ev("message.assistant", 2, "a1", "x", extra: Image("workspace/../../etc/passwd")))));
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        Assert.Null(s.History[0].ImageBytes);
        Assert.Equal(0, gw.Count("/media/raw/"));
    }

    [Fact]
    public void File_names_come_from_a_hash_of_the_reference_and_the_mime_type()
    {
        string N(string uri, string mime) => MuseChatSession.FileNameFor(new MuseResource("image", "", mime, uri));
        Assert.EndsWith(".png", N("a", "image/png"));
        Assert.EndsWith(".jpg", N("a", "image/jpeg"));
        Assert.EndsWith(".jpg", N("a", "IMAGE/JPG"));
        Assert.EndsWith(".gif", N("a", "image/gif"));
        Assert.EndsWith(".webp", N("a", "image/webp"));
        Assert.EndsWith(".bin", N("a", "application/pdf"));
        Assert.NotEqual(N("a", "image/png"), N("b", "image/png"));
        Assert.DoesNotContain("..", N("../../evil", "image/png"));
        Assert.Equal(32 + 4, N("../../evil", "image/png").Length);
    }

    // ---- send ------------------------------------------------------------------

    // A chat whose history grows as the script says; `after` is what a poll sees once sent.
    private sealed class Script
    {
        public List<string> Initial = [Ev("message.user", 1, "u1", "hey"), Ev("message.assistant", 2, "a1", "yo")];
        public List<string> AfterSend = [];
        public bool Sent;
        public bool StreamFails;
        public bool BaselineFails;
        public ScriptedMuseGateway Gateway => new(Answer);
        public MuseReply Answer(MuseRequest r)
        {
            if (r.Path.StartsWith("/chat/stream")) { if (StreamFails) return Failed(); Sent = true; return Ok("{}"); }
            if (BaselineFails && !Sent) return Failed();
            return Ok(History(false, [.. Initial, .. (Sent ? AfterSend : [])]));
        }
    }

    [Fact]
    public async Task Send_posts_the_message_and_ends_the_wait_on_the_reply_not_on_a_push()
    {
        var script = new Script
        {
            AfterSend =
            [
                Ev("message.user", 3, "u2", "ping"),
                Ev("message.assistant", 4, "push", "an unrelated push", replyTo: "push"),
                Ev("message.assistant", 5, "a2", "pong", extra: Image("workspace/i.png")),
            ],
        };
        var gw = script.Gateway;
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);

        Assert.Equal(ChatSendOutcome.Sent, await s.SendAsync("ping"));
        await s.Waiting!;

        // our own turn once (its echo is skipped), the push as a turn, then the reply
        Assert.Equal(["ping", "an unrelated push", "pong"], added);
        var stream = gw.Requests.Single(r => r.Path == "/chat/stream");
        var body = JsonDocument.Parse(stream.Body!).RootElement;
        Assert.Equal("S1", body.GetProperty("session_id").GetString());
        Assert.Equal("0123456789abcdef", body.GetProperty("node_id").GetString());
        Assert.Equal(RemoteChatState.Connected, s.State);
    }

    [Fact]
    public async Task Send_marks_the_chat_working_until_the_reply()
    {
        var script = new Script { AfterSend = [Ev("message.assistant", 3, "a2", "pong")] };
        var s = Session(script.Gateway);
        var states = new List<RemoteChatState>();
        s.StateChanged += states.Add;
        await s.SendAsync("ping");
        await s.Waiting!;
        Assert.Equal([RemoteChatState.Connecting, RemoteChatState.Connected], states);
    }

    [Fact]
    public async Task Without_a_reply_the_wait_ends_at_the_timeout_and_an_early_event_never_shortens_it()
    {
        var polls = 0;
        var sent = false;
        var gw = new ScriptedMuseGateway(r =>
        {
            if (r.Path.StartsWith("/chat/stream")) { sent = true; return Ok("{}"); }
            if (sent) polls++;
            // one unrelated push on the 10th poll, then nothing
            var events = new List<string> { Ev("message.user", 1, "u1") };
            if (sent && polls >= 10) events.Add(Ev("message.assistant", 2, "p", "push", replyTo: "p"));
            return Ok(History(false, [.. events]));
        });
        var s = Session(gw);
        await s.SendAsync("ping");
        await s.Waiting!;
        // 120 s of 2 s polls = 60. The push at poll 10 would move the deadline to 20 s + 20 s,
        // which is earlier than the one already set, so it must not shorten the wait.
        Assert.Equal(60, polls);
        Assert.Equal(RemoteChatState.Connected, s.State);
    }

    [Fact]
    public async Task Send_is_refused_when_replies_are_off_without_touching_the_gateway()
    {
        var gw = new ScriptedMuseGateway(_ => Ok("{}"));
        var s = Session(gw, reply: false);
        Assert.True(s.IsReadOnly);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("hi"));
        Assert.Empty(gw.Requests);
        Assert.Equal(ChatRole.System, s.History.Single().Role);
    }

    [Fact]
    public async Task Send_with_no_gateway_fails_with_a_note()
    {
        var s = Session(null);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("hi"));
        Assert.Contains("not connected", s.History.Single().Text);
    }

    [Fact]
    public async Task If_the_baseline_cannot_be_read_nothing_is_sent()
    {
        var script = new Script { BaselineFails = true };
        var gw = script.Gateway;
        var s = Session(gw);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("hi"));
        Assert.Equal(0, gw.Count("/chat/stream"));
        Assert.Contains("nothing was sent", s.History.Single().Text);
    }

    [Fact]
    public async Task A_refused_stream_is_a_failed_send_with_no_user_turn()
    {
        var s = Session(new Script { StreamFails = true }.Gateway);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("hi"));
        Assert.Equal(ChatRole.System, s.History.Single().Role);
        Assert.Null(s.Waiting);
    }

    [Fact]
    public async Task Cancel_stops_the_wait_and_a_second_send_replaces_it()
    {
        var script = new Script();
        var s = Session(script.Gateway);
        await s.SendAsync("one");
        s.Cancel();
        await s.Waiting!;
        Assert.Equal(RemoteChatState.Connected, s.State);
        s.Cancel();   // nothing in flight is fine
        await s.SendAsync("two");
        s.Cancel();
        await s.Waiting!;
    }

    [Fact]
    public async Task A_failing_poll_leaves_the_chat_in_error()
    {
        var sent = false;
        var gw = new ScriptedMuseGateway(r =>
        {
            if (r.Path.StartsWith("/chat/stream")) { sent = true; return Ok("{}"); }
            return sent ? Failed() : Ok(History(false));
        });
        var s = Session(gw);
        await s.SendAsync("x");
        await s.Waiting!;
        Assert.Equal(RemoteChatState.Error, s.State);
    }

    [Fact]
    public async Task A_message_already_on_screen_is_not_added_twice_by_the_poll()
    {
        var script = new Script { AfterSend = [Ev("message.assistant", 3, "a1", "yo"), Ev("message.assistant", 4, "a9", "done")] };
        var s = Session(script.Gateway);
        await s.LoadInitialAsync(CancellationToken.None);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);
        await s.SendAsync("go");
        await s.Waiting!;
        Assert.Equal(["go", "done"], added);
    }

    [Fact]
    public async Task An_event_that_is_not_a_turn_is_skipped_in_the_poll()
    {
        var script = new Script { AfterSend = [Ev("message.assistant", 3, "e1", ""), Ev("message.assistant", 4, "a2", "real")] };
        var s = Session(script.Gateway);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);
        await s.SendAsync("go");
        await s.Waiting!;
        Assert.Equal(["go", "real"], added);
    }

    // ---- read-only, node id ------------------------------------------------------

    [Fact]
    public void Read_only_follows_the_reply_setting_and_announces_a_flip_once()
    {
        var reply = false;
        var s = new MuseChatSession("muse:S1", "Muse", () => null, () => reply, () => "n", _dir);
        var flips = 0;
        s.ReadOnlyChanged += () => flips++;
        Assert.True(s.IsReadOnly);
        Assert.Null(s.ReplyUrl);
        s.ReplySettingChanged();            // unchanged
        Assert.Equal(0, flips);
        reply = true;
        s.ReplySettingChanged();
        s.ReplySettingChanged();            // already announced
        Assert.Equal(1, flips);
        Assert.False(s.IsReadOnly);
    }

    [Fact]
    public void Node_id_is_made_once_as_sixteen_hex_digits_and_kept()
    {
        var was = OrbweaverSettings.MuseNodeId;
        try
        {
            OrbweaverSettings.MuseNodeId = "";
            var a = MuseChatSession.EnsureNodeId();
            Assert.Matches("^[0-9a-f]{16}$", a);
            Assert.Equal(a, MuseChatSession.EnsureNodeId());
            Assert.Equal(a, OrbweaverSettings.MuseNodeId);
        }
        finally { OrbweaverSettings.MuseNodeId = was; }
    }

    [Fact]
    public async Task Events_go_through_the_post_seam()
    {
        var posted = 0;
        var s = new MuseChatSession("S1", "Muse", () => Chat(_ => Failed()), () => true, () => "n", _dir,
            post: a => { posted++; a(); });
        await s.LoadInitialAsync(CancellationToken.None);
        Assert.True(posted >= 2);   // state changes and the replaced signal
        Assert.Equal("S1", s.SessionId);
    }

    [Fact]
    public async Task The_fixed_main_key_reads_and_sends_with_no_session_id()
    {
        var script = new Script { AfterSend = [Ev("message.assistant", 3, "a2", "pong")] };
        var gw = script.Gateway;
        var s = Session(gw, key: MuseScan.MainKey);
        await s.LoadInitialAsync(CancellationToken.None);
        await s.SendAsync("ping");
        await s.Waiting!;
        Assert.All(gw.Requests, r => Assert.DoesNotContain("session_id", r.Path));
        var body = JsonDocument.Parse(gw.Requests.Single(r => r.Path == "/chat/stream").Body!).RootElement;
        Assert.False(body.TryGetProperty("session_id", out _));
    }

    // ---- the send path's failure modes (a double send acts on the user's account) ----

    private static string Record(string shape) => shape switch
    {
        "top" => "{\"message_id\":\"sent-1\"}",
        "payload" => "{\"event\":\"x\",\"payload\":{\"message_id\":\"sent-1\"}}",
        "result" => "{\"result\":{\"message_id\":\"sent-1\"}}",
        _ => "{\"nothing\":true}",
    };

    private Script WithSentEcho(string text) => new()
    {
        AfterSend = [Ev("message.user", 3, "sent-1", text), Ev("message.assistant", 4, "a2", "pong")],
    };

    [Theory]
    [InlineData("top")]
    [InlineData("payload")]
    [InlineData("result")]
    public async Task The_sent_message_id_is_read_from_any_shape_and_its_echo_is_matched_by_id(string shape)
    {
        // Same text as an older message would be ambiguous: the echo must go by id, so the
        // user's text shows once even though another user message already says it.
        var script = new Script { Initial = [Ev("message.user", 1, "old", "ping")], AfterSend = WithSentEcho("ping").AfterSend };
        var inner = script;
        var gw = new ScriptedMuseGateway(inner.Answer, (r, ct) => { inner.Answer(r); return ScriptedMuseGateway.One(Record(shape)); });
        var s = Session(gw);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);
        Assert.Equal(ChatSendOutcome.Sent, await s.SendAsync("ping"));
        await s.Waiting!;
        Assert.Equal(["ping", "pong"], added);
    }

    [Fact]
    public async Task A_record_with_no_id_falls_back_to_matching_the_echo_by_text_once()
    {
        var script = WithSentEcho("ping");
        var inner = script;
        var gw = new ScriptedMuseGateway(inner.Answer, (r, ct) => { inner.Answer(r); return ScriptedMuseGateway.One(Record("none")); });
        var s = Session(gw);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);
        await s.SendAsync("ping");
        await s.Waiting!;
        Assert.Equal(["ping", "pong"], added);
        Assert.Null(MuseChatSession.MessageIdOf(JsonDocument.Parse("[1]").RootElement));
    }

    [Fact]
    public async Task A_dropped_socket_after_the_write_is_unconfirmed_not_refused_and_the_wait_keeps_running()
    {
        var script = new Script { AfterSend = [Ev("message.assistant", 3, "a2", "pong")] };
        var inner = script;
        var gw = new ScriptedMuseGateway(inner.Answer, (r, ct) =>
        {
            inner.Answer(r);   // the write landed
            return Throwing(new MuseSocketClosedException("gone"));
        });
        var s = Session(gw);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);
        Assert.Equal(ChatSendOutcome.Sent, await s.SendAsync("ping"));
        Assert.Contains(MuseChatSession.UnconfirmedNote, added);
        await s.Waiting!;
        Assert.Contains("pong", added);   // the reply wait still ran
    }

    private static async IAsyncEnumerable<JsonElement> Throwing(Exception e)
    {
        await Task.CompletedTask;
        throw e;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public async Task A_confirmation_that_never_comes_is_unconfirmed_after_the_timeout()
    {
        var script = new Script();
        var inner = script;
        var gw = new ScriptedMuseGateway(inner.Answer, (r, ct) => Hang(ct));
        var s = new MuseChatSession("muse:S1", "Muse", () => gw, () => true, () => "n", _dir,
            now: () => _t, delay: (d, ct) => { _t += d; return Task.CompletedTask; },
            sendConfirmWithin: TimeSpan.FromMilliseconds(50));
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);
        Assert.Equal(ChatSendOutcome.Sent, await s.SendAsync("ping"));
        Assert.Contains(MuseChatSession.UnconfirmedNote, added);
        await s.Waiting!;
    }

    private static async IAsyncEnumerable<JsonElement> Hang([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    [Fact]
    public async Task Cancelling_while_waiting_for_the_confirmation_sends_nothing_further_and_fails()
    {
        var script = new Script();
        var inner = script;
        MuseChatSession? s = null;
        var gw = new ScriptedMuseGateway(inner.Answer, (r, ct) => { s!.Cancel(); return Hang(ct); });
        s = Session(gw);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("ping"));
        Assert.Equal(MuseChatSession.CancelledNote, s.History.Last().Text);
    }

    [Fact]
    public async Task A_picture_is_written_atomically_and_leaves_no_temp_file()
    {
        var gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/media/raw/")
            ? Raw([9, 9]) : Ok(History(false, Ev("message.assistant", 2, "a1", "look", extra: Image("workspace/q.png")))));
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Single(Directory.GetFiles(_dir, "*.png"));
    }

    [Fact]
    public async Task A_stream_that_ends_with_no_record_confirms_nothing_but_the_wait_still_runs()
    {
        var script = new Script { AfterSend = [Ev("message.assistant", 3, "a2", "pong")] };
        var gw = new ScriptedMuseGateway(script.Answer, (r, ct) => { script.Answer(r); return ScriptedMuseGateway.NoRecords(); });
        var s = Session(gw);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);
        Assert.Equal(ChatSendOutcome.Sent, await s.SendAsync("ping"));
        Assert.Contains(MuseChatSession.UnconfirmedNote, added);
        await s.Waiting!;
        Assert.Contains("pong", added);
    }

    [Fact]
    public async Task An_empty_end_after_the_user_cancelled_is_cancelled_not_sent_and_not_unconfirmed()
    {
        var script = new Script();
        MuseChatSession? s = null;
        var gw = new ScriptedMuseGateway(script.Answer, (r, ct) => { s!.Cancel(); return ScriptedMuseGateway.NoRecords(); });
        s = Session(gw);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("ping"));
        Assert.Equal(MuseChatSession.CancelledNote, s.History.Last().Text);
        Assert.DoesNotContain(s.History, t => t.Text == MuseChatSession.UnconfirmedNote);
        Assert.Null(s.Waiting);
    }

    [Fact]
    public async Task A_confirmed_send_carries_no_unconfirmed_note()
    {
        var script = new Script { AfterSend = [Ev("message.assistant", 3, "a2", "pong")] };
        var s = Session(script.Gateway);
        await s.SendAsync("ping");
        await s.Waiting!;
        Assert.DoesNotContain(s.History, t => t.Text == MuseChatSession.UnconfirmedNote);
    }

    [Fact]
    public async Task A_gateway_refusal_is_failed_and_starts_no_wait()
    {
        var s = Session(new Script { StreamFails = true }.Gateway);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("ping"));
        Assert.Null(s.Waiting);
        Assert.DoesNotContain(s.History, t => t.Role == ChatRole.User);
    }

    [Fact]
    public async Task The_media_request_carries_the_cap_so_an_over_size_reply_is_refused_before_buffering()
    {
        long? seen = null;
        var gw = new ScriptedMuseGateway(r =>
        {
            if (!r.Path.StartsWith("/media/raw/")) return Ok(History(false, Ev("message.assistant", 2, "a1", "look", extra: Image("workspace/big.png"))));
            seen = r.MaxBodyBytes;
            // what the real gateway does with the cap: refuse while reading
            throw new MuseGatewayException(0, null, "the reply is over the limit");
        });
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        Assert.Equal(MuseChatSession.MediaCapBytes, seen);
        Assert.Null(s.History[0].ImageBytes);
        Assert.Equal("look", s.History[0].Text);
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void The_cancel_wording_does_not_claim_the_message_was_never_sent()
    {
        Assert.Equal("Cancelled. It may already have been sent, check before resending.", MuseChatSession.CancelledNote);
        Assert.DoesNotContain("never", MuseChatSession.CancelledNote);
    }

    [Fact]
    public async Task A_cancelled_load_stops_at_the_cached_picture_read_and_does_not_swallow_it()
    {
        var uri = "workspace/c.png";
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, MuseChatSession.FileNameFor(new MuseResource("image", "", "image/png", uri))), [1]);
        var gw = new ScriptedMuseGateway(r => Ok(History(false, Ev("message.assistant", 2, "a1", "look", extra: Image(uri)))));
        var s = Session(gw);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        // The history read itself would throw on a cancelled token, so go straight to the picture.
        var m = new MuseMessage(2, "a1", "message.assistant", "look", "", DateTime.UtcNow,
            [new MuseResource("image", "", "image/png", uri)]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.PictureOfAsync(gw, m, cts.Token));
    }

    [Fact]
    public async Task A_cached_picture_that_cannot_be_read_back_is_no_picture()
    {
        if (OperatingSystem.IsWindows()) return;   // permission bits: covered on the other leg
        var uri = "workspace/locked.png";
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, MuseChatSession.FileNameFor(new MuseResource("image", "", "image/png", uri)));
        File.WriteAllBytes(file, [1]);
        File.SetUnixFileMode(file, UnixFileMode.None);
        try
        {
            var gw = new ScriptedMuseGateway(r => Ok(History(false, Ev("message.assistant", 2, "a1", "look", extra: Image(uri)))));
            var s = Session(gw);
            await s.LoadInitialAsync(CancellationToken.None);
            Assert.Null(s.History[0].ImageBytes);
            Assert.Equal("look", s.History[0].Text);
        }
        finally { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public async Task A_message_too_long_for_a_frame_is_refused_before_it_is_written_and_says_nothing_was_sent()
    {
        var script = new Script();
        var inner = script;
        var gw = new ScriptedMuseGateway(inner.Answer, (r, ct) => throw new ArgumentException("too long"));
        var s = Session(gw);
        Assert.Equal(ChatSendOutcome.Failed, await s.SendAsync("x"));
        Assert.Contains("too long", s.History.Last().Text);
        Assert.Null(s.Waiting);
        Assert.DoesNotContain(s.History, t => t.Role == ChatRole.User);
    }

    [Fact]
    public async Task Older_history_waits_for_an_initial_load_rather_than_racing_it()
    {
        var gate = new TaskCompletionSource();
        var calls = 0;
        var gw = new ScriptedMuseGateway(r =>
        {
            calls++;
            return calls == 1 ? Ok(History(true, Ev("message.user", 5, "e", "newest"))) : Ok(History(true));
        });
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);
        var both = await Task.WhenAll(s.LoadOlderAsync(CancellationToken.None), s.LoadOlderAsync(CancellationToken.None));
        Assert.Equal(2, calls);   // one initial, one older read; the second waits for the first, finds the start and asks nothing
        Assert.All(both, b => Assert.False(b));   // an empty page: nothing to prepend
        gate.SetResult();
    }

    [Fact]
    public async Task A_real_shaped_generated_picture_is_fetched_from_the_media_route_and_shown_with_the_turn()
    {
        const string path = "sandbox://workspace/imagine_media/media-generation-a-small-glowing-orb-0-a9d6.webp";
        var ev = "{\"event_name\":\"delta.presentation\",\"seq\":9,\"message_id\":\"img-1\",\"display_text\":\"!glowing orb\",\"occurred_at_ms\":1795930213903," +
                 "\"resources\":[],\"payload\":{\"image_path\":\"" + path + "\",\"fallback_text\":\"![glowing orb](" + path + ")\"," +
                 "\"data\":{\"images\":[{\"path\":\"" + path + "\",\"mime\":\"image/webp\",\"label\":\"glowing orb\",\"missing\":false}]}}}";
        string? asked = null;
        var gw = new ScriptedMuseGateway(r =>
        {
            if (!r.Path.StartsWith("/media/raw/")) return Ok(History(false, ev));
            asked = r.Path;
            return Raw([9, 8, 7]);
        });
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);

        Assert.Equal("/media/raw/workspace/imagine_media/media-generation-a-small-glowing-orb-0-a9d6.webp", asked);
        var turn = Assert.Single(s.History);
        Assert.Equal([9, 8, 7], turn.ImageBytes);
        Assert.Equal("glowing orb", turn.Text);
    }

    // ---- CB-534: the panel poll catches up past a page ------------------------------------------------------------

    // A gateway that answers chat.history the way Muse does: the newest `limit` events below before_seq, newest first.
    private sealed class Paged
    {
        public readonly List<(long Seq, string Json)> Events = [];
        public bool FailReads;
        public Action? OnStream;
        public ScriptedMuseGateway Gateway => new(Answer);

        public void Add(string name, long seq, string id, string text = "hi", string replyTo = "") => Events.Add((seq, Ev(name, seq, id, text, replyTo)));
        public void Status(long from, long to) { for (var i = from; i <= to; i++) Add("status.changed", i, "st" + i); }

        private MuseReply Answer(MuseRequest r)
        {
            if (r.Path.StartsWith("/chat/stream")) { OnStream?.Invoke(); return Ok("{}"); }
            if (FailReads) return Failed();
            var limit = int.Parse(System.Text.RegularExpressions.Regex.Match(r.Path, @"limit=(\d+)").Groups[1].Value);
            var before = System.Text.RegularExpressions.Regex.Match(r.Path, @"before_seq=(\d+)") is { Success: true } m ? long.Parse(m.Groups[1].Value) : long.MaxValue;
            var below = Events.Where(e => e.Seq < before).OrderByDescending(e => e.Seq).ToList();
            return Ok(History(below.Count > limit, [.. below.Take(limit).Select(e => e.Json)]));
        }
    }

    [Fact]
    public async Task More_events_than_a_page_between_two_ticks_still_shows_the_turn_typed_in_muse()
    {
        var chat = new Paged();
        chat.Add("message.user", 1, "u1", "hey");
        chat.Add("message.assistant", 2, "a1", "yo");
        var s = Session(chat.Gateway);
        await s.LoadInitialAsync(CancellationToken.None);

        // one exchange in the Muse app: the user's turn, then 65 status/task/delta events, then the answer
        chat.Add("message.user", 3, "u2", "Find NAS deals");
        chat.Status(4, 68);
        chat.Add("message.assistant", 69, "a2", "Here are some");
        await s.PollOnceAsync(CancellationToken.None);

        Assert.Equal(["hey", "yo", "Find NAS deals", "Here are some"], s.History.Select(t => t.Text));
    }

    [Fact]
    public async Task A_gap_past_the_limit_reloads_the_newest_screenful_cleanly()
    {
        var chat = new Paged();
        chat.Add("message.user", 1, "u1", "hey");
        var s = Session(chat.Gateway);
        await s.LoadInitialAsync(CancellationToken.None);
        var replaced = 0;
        s.HistoryReplaced += () => replaced++;

        for (var i = 0; i < MuseRemoteThread.GapReadLimit + 50; i++) chat.Add("message.assistant", 2 + i, "g" + i, "g" + i);
        await s.PollOnceAsync(CancellationToken.None);

        Assert.Equal(1, replaced);
        Assert.Equal(MuseChatSession.PageSize, s.History.Count);   // the newest page, as a first load reads it
        Assert.Equal("g" + (MuseRemoteThread.GapReadLimit + 49), s.History[^1].Text);
        Assert.DoesNotContain(s.History, t => t.Text == "hey");
        Assert.Equal(s.History.Count, s.History.Select(t => t.Text).Distinct().Count());
        await s.PollOnceAsync(CancellationToken.None);   // and the next tick finds nothing new
        Assert.Equal(MuseChatSession.PageSize, s.History.Count);   // the newest page, as a first load reads it
    }

    [Fact]
    public async Task A_message_re_sent_with_the_same_id_and_a_higher_seq_updates_its_turn_in_place()
    {
        var chat = new Paged();
        chat.Add("message.user", 1, "u1", "hey");
        chat.Add("message.assistant", 2, "a1", "draft");
        var s = Session(chat.Gateway);
        await s.LoadInitialAsync(CancellationToken.None);
        var turn = s.History[1];
        var updated = new List<ChatTurn>();
        s.TurnUpdated += updated.Add;
        var added = 0;
        s.TurnAdded += _ => added++;

        chat.Add("message.assistant", 3, "a1", "final");   // the same id again, a higher seq
        await s.PollOnceAsync(CancellationToken.None);

        Assert.Same(turn, Assert.Single(updated));
        Assert.Equal("final", turn.Text);
        Assert.Equal(0, added);
        Assert.Equal(2, s.History.Count);

        // a message of this id that is not newer changes nothing; a send's own id has no turn to update
        await s.PollOnceAsync(CancellationToken.None);
        Assert.Single(updated);
    }

    [Fact]
    public async Task A_re_sent_id_the_panel_has_no_turn_for_is_left_alone()
    {
        var chat = new Paged();
        chat.Add("message.user", 1, "u1", "hey");
        var s = Session(chat.Gateway);
        await s.LoadInitialAsync(CancellationToken.None);
        var shown = (HashSet<string>)typeof(MuseChatSession).GetField("_shown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(s)!;
        shown.Add("sent1");   // what SendAsync does with the id the send returned
        var updated = 0;
        s.TurnUpdated += _ => updated++;
        chat.Add("message.user", 2, "sent1", "mine");
        await s.PollOnceAsync(CancellationToken.None);
        Assert.Equal(0, updated);
        Assert.Single(s.History);
    }

    [Fact]
    public async Task A_failed_poll_shows_as_an_error_and_the_next_good_poll_clears_it()
    {
        var chat = new Paged();
        chat.Add("message.user", 1, "u1", "hey");
        var s = Session(chat.Gateway);
        await s.LoadInitialAsync(CancellationToken.None);
        var states = new List<RemoteChatState>();
        s.StateChanged += states.Add;

        chat.FailReads = true;
        await s.PollOnceAsync(CancellationToken.None);
        Assert.Equal(RemoteChatState.Error, s.State);

        chat.FailReads = false;
        await s.PollOnceAsync(CancellationToken.None);
        Assert.Equal(RemoteChatState.Connected, s.State);
        Assert.Equal([RemoteChatState.Error, RemoteChatState.Connected], states);
    }

    [Fact]
    public async Task The_wait_for_a_reply_also_reaches_back_past_a_page_of_events()
    {
        var chat = new Paged();
        chat.Add("message.user", 1, "u1", "hey");
        chat.Add("message.assistant", 2, "a1", "yo");
        chat.OnStream = () =>
        {
            chat.Add("message.user", 3, "u2", "ping");
            chat.Add("message.assistant", 4, "push", "a note first", replyTo: "push");
            chat.Status(5, 64);
            chat.Add("message.assistant", 65, "a2", "pong");
        };
        var s = Session(chat.Gateway);
        await s.LoadInitialAsync(CancellationToken.None);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);

        Assert.Equal(ChatSendOutcome.Sent, await s.SendAsync("ping"));
        await s.Waiting!;

        Assert.Equal(["ping", "a note first", "pong"], added);
    }
}
