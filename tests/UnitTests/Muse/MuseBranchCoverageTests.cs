using System.Text.Json;
using Xunit;
using static Orbweaver.Tests.ScriptedMuseGateway;

namespace Orbweaver.Tests;

// The cancel catches and the branches of the Muse panels, history parser and live state that the
// scenario tests do not reach on their own. Test-only: each case drives a real code path with the
// input that selects the other arm, and says which.
[Collection("Settings")]
public class MuseBranchCoverageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "muse-branch-" + Guid.NewGuid().ToString("N"));
    private DateTime _t = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private MuseChatSession Session(IMuseGateway? gw, Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new("muse:S1", "Muse", () => gw, () => true, () => "0123456789abcdef", _dir,
            now: () => _t, delay: delay ?? ((d, ct) => { ct.ThrowIfCancellationRequested(); _t += d; return Task.CompletedTask; }));

    private static string Image(string uri) =>
        $",\"resources\":[{{\"kind\":\"image\",\"label\":\"p\",\"mime_type\":\"image/png\",\"uri\":\"{uri}\"}}]";

    // ---- MuseChatSession -----------------------------------------------------------

    [Fact]
    public async Task A_load_cancelled_during_its_read_ends_quietly_without_an_error_state()
    {
        using var cts = new CancellationTokenSource();
        var gw = new ScriptedMuseGateway(r => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });
        var s = Session(gw);
        await s.LoadInitialAsync(cts.Token);
        Assert.NotEqual(RemoteChatState.Error, s.State);
        Assert.Empty(s.History);
    }

    [Fact]
    public async Task Prepending_older_history_with_nobody_listening_is_fine()
    {
        var newest = Enumerable.Range(6, 20).Select(i => Ev("message.user", i, "e" + i, "new" + i)).ToArray();
        var gw = new ScriptedMuseGateway(r => r.Path.Contains("before_seq")
            ? Ok(History(false, Ev("message.user", 3, "c", "older")))
            : Ok(History(true, newest)));
        var s = Session(gw);
        await s.LoadInitialAsync(CancellationToken.None);   // no subscribers on any event
        Assert.True(await s.LoadOlderAsync(CancellationToken.None));
        Assert.Equal(21, s.History.Count);
    }

    [Fact]
    public async Task A_download_cancelled_before_the_request_is_rethrown()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var gw = new ScriptedMuseGateway(r => Ok("{}"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Session(gw).DownloadAsync(gw, new MuseResource("image", "", "image/png", "workspace/never.png"), cts.Token));
    }

    [Fact]
    public async Task A_picture_that_cannot_be_moved_into_place_leaves_no_temp_file_and_no_picture()
    {
        var res = new MuseResource("image", "", "image/png", "workspace/blocked.png");
        // The final name is a directory, so the move fails after the temp file was written.
        Directory.CreateDirectory(Path.Combine(_dir, MuseChatSession.FileNameFor(res)));
        var gw = new ScriptedMuseGateway(r => Raw([1, 2, 3]));
        Assert.Null(await Session(gw).DownloadAsync(gw, res, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void The_sent_message_id_is_found_only_in_a_string_in_an_object_that_has_one()
    {
        Assert.Null(MuseChatSession.MessageIdOf(J("{\"payload\":\"text\",\"result\":5}")));
        Assert.Null(MuseChatSession.MessageIdOf(J("{\"message_id\":7}")));
        Assert.Null(MuseChatSession.MessageIdOf(J("{\"message_id\":\"\",\"payload\":{\"message_id\":\"\"}}")));
        Assert.Equal("in-result", MuseChatSession.MessageIdOf(J("{\"payload\":{\"other\":1},\"result\":{\"message_id\":\"in-result\"}}")));
    }

    [Fact]
    public async Task A_late_event_pushes_the_deadline_out_and_a_message_without_an_id_is_still_shown()
    {
        var polls = 0;
        var sent = false;
        var gw = new ScriptedMuseGateway(r =>
        {
            if (r.Path.StartsWith("/chat/stream")) { sent = true; return Ok("{}"); }
            if (sent) polls++;
            var events = new List<string> { Ev("message.user", 1, "u1") };
            // an anonymous push (no message_id, a reply_to so it is not the reply) at 110 s
            if (sent && polls >= 55) events.Add(Ev("message.assistant", 2, "", "anon push", replyTo: "x"));
            return Ok(History(false, [.. events]));
        });
        var s = Session(gw);
        var added = new List<string>();
        s.TurnAdded += t => added.Add(t.Text);
        await s.SendAsync("ping");
        await s.Waiting!;
        // the event at t=110 s moves the deadline from 120 s to 130 s: polls at 2 s steps up to 130 s
        Assert.Equal(65, polls);
        Assert.Contains("anon push", added);
    }

    [Fact]
    public async Task Cancelling_the_wait_between_polls_leaves_the_chat_connected()
    {
        var gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/stream") ? Ok("{}") : Ok(History(false, Ev("message.user", 1, "u1"))));
        MuseChatSession? s = null;
        s = Session(gw, delay: (d, ct) => { s!.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        await s.SendAsync("ping");
        await s.Waiting!;
        Assert.Equal(RemoteChatState.Connected, s.State);
    }

    // ---- MuseHistory ---------------------------------------------------------------

    [Fact]
    public void An_event_with_no_seq_or_no_time_still_parses_with_defaults()
    {
        var m = MuseHistory.Parse(J("{\"chat_events\":[" +
            "{\"event_name\":\"message.user\",\"message_id\":\"a\",\"display_text\":\"no seq\"}," +
            "{\"event_name\":\"message.user\",\"seq\":3,\"message_id\":\"c\",\"display_text\":\"no time\"}]}"), out _);
        Assert.Equal(2, m.Count);
        Assert.Equal(-1, m.First(x => x.MessageId == "a").Seq);
        Assert.Equal(DateTime.MinValue, m.First(x => x.MessageId == "a").AtUtc);
        Assert.Equal(DateTime.MinValue, m.First(x => x.MessageId == "c").AtUtc);
    }

    [Fact]
    public void A_seq_or_time_that_is_a_string_null_or_out_of_range_falls_back_and_the_history_still_loads()
    {
        var m = MuseHistory.Parse(J("{\"chat_events\":[" +
            "{\"event_name\":\"message.user\",\"seq\":\"x\",\"message_id\":\"s\",\"display_text\":\"string\",\"occurred_at_ms\":\"y\"}," +
            "{\"event_name\":\"message.user\",\"seq\":null,\"message_id\":\"n\",\"display_text\":\"null\",\"occurred_at_ms\":null}," +
            "{\"event_name\":\"message.user\",\"seq\":4,\"message_id\":\"h\",\"display_text\":\"huge\",\"occurred_at_ms\":9223372036854775000}," +
            "{\"event_name\":\"message.user\",\"seq\":5,\"message_id\":\"ok\",\"display_text\":\"fine\",\"occurred_at_ms\":1795930213903}]}"), out _);
        Assert.Equal(4, m.Count);
        foreach (var id in new[] { "s", "n" })
        {
            Assert.Equal(-1, m.First(x => x.MessageId == id).Seq);
            Assert.Equal(DateTime.MinValue, m.First(x => x.MessageId == id).AtUtc);
        }
        Assert.Equal(DateTime.MinValue, m.First(x => x.MessageId == "h").AtUtc);
        Assert.Equal(4, m.First(x => x.MessageId == "h").Seq);
        Assert.Equal(5, m.First(x => x.MessageId == "ok").Seq);
        Assert.NotEqual(DateTime.MinValue, m.First(x => x.MessageId == "ok").AtUtc);
    }

    [Fact]
    public void A_presentations_list_that_says_nothing_falls_back_and_a_non_list_is_ignored()
    {
        string Card(string payload) => "{\"chat_events\":[{\"event_name\":\"delta.presentation\",\"seq\":1,\"message_id\":\"p\"," +
            "\"display_text\":\"shown instead\",\"payload\":" + payload + "}]}";
        Assert.Equal("shown instead", MuseHistory.Parse(J(Card("{\"presentations\":[{\"x\":1},{\"fallback_text\":\"\"}]}")), out _)[0].Text);
        Assert.Equal("shown instead", MuseHistory.Parse(J(Card("{\"presentations\":\"nope\"}")), out _)[0].Text);
        Assert.Equal("shown instead", MuseHistory.Parse(J(Card("{\"fallback_text\":\"\"}")), out _)[0].Text);
        Assert.Equal("direct", MuseHistory.Parse(J(Card("{\"fallback_text\":\"direct\",\"presentations\":[]}")), out _)[0].Text);
        Assert.Equal("a\nb", MuseHistory.Parse(J(Card("{\"presentations\":[{\"fallback_text\":\"a\"},{\"fallback_text\":\"b\"}]}")), out _)[0].Text);
        Assert.Equal("shown instead", MuseHistory.Parse(J(Card("\"not an object\"")), out _)[0].Text);
    }

    [Fact]
    public void Resources_without_a_uri_or_of_kind_html_are_dropped_and_odd_values_read_as_empty()
    {
        var m = MuseHistory.Parse(J("{\"chat_events\":[{\"event_name\":\"message.assistant\",\"seq\":1,\"message_id\":\"a\",\"display_text\":\"x\"," +
            "\"resources\":[{\"kind\":\"image\"},{\"kind\":\"html\",\"uri\":\"u\"},{\"kind\":5,\"uri\":\"keep\",\"label\":null}," +
            "\"not an object\"]}]}"), out _);
        var r = Assert.Single(m[0].Resources);
        Assert.Equal("keep", r.Uri);
        Assert.Equal("", r.Kind);
        Assert.Equal("", r.Label);
    }

    [Fact]
    public void A_non_object_result_and_a_non_object_event_are_no_messages()
    {
        Assert.Empty(MuseHistory.Parse(J("[1]"), out var more));
        Assert.False(more);
        Assert.Empty(MuseHistory.Parse(J("{\"chat_events\":[7,\"x\",null]}"), out _));
    }

    // ---- MuseTaskRunsSession --------------------------------------------------------

    [Fact]
    public async Task The_task_panel_works_with_its_own_post_seam_and_no_listeners()
    {
        var posted = 0;
        var gw = new ScriptedMuseGateway(r => Ok("{\"runs\":[{\"status\":5,\"result_summary\":null}]}"));
        var s = new MuseTaskRunsSession("muse:task:j", "T", () => gw, post: a => { posted++; a(); });
        await s.LoadAsync(CancellationToken.None);   // no StateChanged or HistoryReplaced subscribers
        Assert.True(posted >= 2);
        Assert.Equal("run", Assert.Single(s.History).Text);   // a non-string status and summary read as empty
        s.PanelOpened();
        await Task.Delay(50);
    }

    // ---- MuseLiveState --------------------------------------------------------------

    [Fact]
    public void An_empty_session_id_falls_back_to_the_primary_chat()
    {
        var s = new MuseLiveState();
        Assert.True(s.Apply(J("{\"event\":\"delta.message_start\",\"payload\":{\"session_id\":\"\"}}"), _t, "main"));
        Assert.True(s.IsGenerating("main", _t));
        Assert.False(s.Apply(J("{\"event\":\"delta.message_start\",\"payload\":{\"session_id\":7}}"), _t, null));
    }
}
