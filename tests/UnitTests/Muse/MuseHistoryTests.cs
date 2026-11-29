using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

public class MuseHistoryTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Ev(string name, long seq, string id, string text = "hi", string replyTo = "",
        string extra = "", long at = 1795930213903) =>
        $"{{\"event_name\":\"{name}\",\"seq\":{seq},\"message_id\":\"{id}\",\"display_text\":\"{text}\"," +
        $"\"reply_to_message_id\":\"{replyTo}\",\"occurred_at_ms\":{at}{extra}}}";

    private static JsonElement Result(params string[] events) =>
        J("{\"has_more\":false,\"chat_events\":[" + string.Join(",", events) + "]}");

    [Fact]
    public void Messages_come_back_in_seq_order_with_their_fields()
    {
        var m = MuseHistory.Parse(Result(Ev("message.assistant", 5, "b", "yo"), Ev("message.user", 4, "a", "hey")), out var more);
        Assert.False(more);
        Assert.Equal([4L, 5L], m.Select(x => x.Seq));
        Assert.True(m[0].IsUser);
        Assert.True(m[1].IsAssistant);
        Assert.Equal("hey", m[0].Text);
        Assert.Equal("a", m[0].MessageId);
        Assert.Equal(new DateTime(2026, 11, 29, 5, 30, 13, 903, DateTimeKind.Utc), m[0].AtUtc);
    }

    [Fact]
    public void A_repeated_message_id_keeps_the_highest_seq_and_events_with_no_id_are_all_kept()
    {
        var m = MuseHistory.Parse(Result(
            Ev("message.assistant", 5, "x", "old"), Ev("message.assistant", 9, "x", "new"),
            Ev("message.user", 6, "", "n1"), Ev("message.user", 7, "", "n2")), out _);
        Assert.Equal(["n1", "n2", "new"], m.Select(x => x.Text));
    }

    [Fact]
    public void Direction_isolates_are_stripped_from_the_text()
    {
        var m = MuseHistory.Parse(Result(Ev("message.assistant", 1, "a", "hi \\u2068Ann\\u2069 \\u2066x\\u2067\\u2068")), out _);
        Assert.Equal("hi Ann x", m[0].Text);
        Assert.Equal("", MuseHistory.CleanText(null));
    }

    [Fact]
    public void Text_falls_back_to_payload_content_and_has_more_is_reported()
    {
        var e = "{\"event_name\":\"message.assistant\",\"seq\":1,\"message_id\":\"a\",\"payload\":{\"content\":\"from payload\"}}";
        var m = MuseHistory.Parse(J("{\"has_more\":true,\"chat_events\":[" + e + "]}"), out var more);
        Assert.True(more);
        Assert.Equal("from payload", m[0].Text);
        Assert.Equal(DateTime.MinValue, m[0].AtUtc);
        Assert.Equal(-1, MuseHistory.Parse(J("{\"chat_events\":[{\"event_name\":\"message.user\"}]}"), out _)[0].Seq);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"chat_events\":5}")]
    [InlineData("{\"chat_events\":[5,{\"event_name\":\"model_lock.updated\"},{}]}")]
    public void A_reply_that_is_not_a_list_of_messages_is_no_messages(string json) =>
        Assert.Empty(MuseHistory.Parse(J(json), out _));

    [Fact]
    public void A_presentation_shows_its_fallback_text_from_the_payload_a_list_or_the_display_text()
    {
        var direct = "{\"event_name\":\"delta.presentation\",\"seq\":1,\"message_id\":\"a\",\"payload\":{\"fallback_text\":\"card A\"}}";
        var listed = "{\"event_name\":\"delta.presentation\",\"seq\":2,\"message_id\":\"b\",\"payload\":{\"presentations\":[{\"fallback_text\":\"one\"},{\"kind\":\"x\"},{\"fallback_text\":\"two\"}]}}";
        var shown = "{\"event_name\":\"delta.presentation\",\"seq\":3,\"message_id\":\"c\",\"display_text\":\"plain\",\"payload\":{\"presentations\":[{\"kind\":\"x\"}]}}";
        var bare = "{\"event_name\":\"delta.presentation\",\"seq\":4,\"message_id\":\"d\",\"display_text\":\"bare\"}";
        var m = MuseHistory.Parse(Result(direct, listed, shown, bare), out _);
        Assert.Equal(["card A", "one\ntwo", "plain", "bare"], m.Select(x => x.Text));
    }

    [Fact]
    public void Resources_are_collected_and_an_html_one_is_never_kept()
    {
        var res = ",\"resources\":[{\"kind\":\"image\",\"label\":\"pic\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/a.png\"}," +
                  "{\"kind\":\"html\",\"uri\":\"sandbox://workspace/p.html\"},{\"kind\":\"file\",\"uri\":\"\"},{\"kind\":\"file\",\"label\":\"doc\",\"uri\":\"d.pdf\"}]";
        var m = MuseHistory.Parse(Result(Ev("message.assistant", 1, "a", "see", extra: res)), out _)[0];
        Assert.Equal(["image", "file"], m.Resources.Select(r => r.Kind));
        Assert.True(MuseHistory.IsImage(m.Resources[0]));
        Assert.False(MuseHistory.IsImage(m.Resources[1]));
        Assert.True(MuseHistory.IsImage(new MuseResource("", "", "IMAGE/JPEG", "x")));
    }

    [Fact]
    public void A_turn_carries_role_text_picture_and_local_time_and_an_empty_message_is_no_turn()
    {
        var u = MuseHistory.Parse(Result(Ev("message.user", 1, "a", "q")), out _)[0];
        var turn = MuseHistory.ToTurn(u, null)!;
        Assert.Equal(ChatRole.User, turn.Role);
        Assert.Equal("q", turn.Text);
        Assert.True(turn.IsComplete);
        Assert.Equal(u.AtUtc, turn.At.UtcDateTime);
        Assert.Null(turn.ImageBytes);

        var empty = new MuseMessage(2, "b", "message.assistant", "", "", DateTime.MinValue, []);
        Assert.Null(MuseHistory.ToTurn(empty, null));
        var pic = MuseHistory.ToTurn(empty, new byte[] { 1, 2 })!;
        Assert.Equal(ChatRole.Assistant, pic.Role);
        Assert.Equal(new byte[] { 1, 2 }, pic.ImageBytes);
        Assert.Null(pic.ImageUrl);
    }

    [Fact]
    public void The_reply_is_the_first_empty_reply_to_assistant_message_above_the_baseline()
    {
        var m = MuseHistory.Parse(Result(
            Ev("message.assistant", 10, "old"),                          // before the send
            Ev("message.user", 11, "mine"),
            Ev("message.assistant", 12, "push", replyTo: "push"),        // a self-referential push lands first
            Ev("message.assistant", 13, "reply"),
            Ev("message.assistant", 14, "later")), out _);
        Assert.Equal("reply", MuseHistory.FindReply(m, 10)!.MessageId);
        // The push still renders as a turn.
        Assert.NotNull(MuseHistory.ToTurn(m.First(x => x.MessageId == "push"), null));
    }

    [Fact]
    public void There_is_no_reply_yet_when_only_the_user_message_a_push_or_old_messages_are_new()
    {
        var m = MuseHistory.Parse(Result(Ev("message.assistant", 10, "old"), Ev("message.user", 11, "mine"),
            Ev("message.assistant", 12, "push", replyTo: "other")), out _);
        Assert.Null(MuseHistory.FindReply(m, 10));
        Assert.Null(MuseHistory.FindReply([], 0));
    }

    [Fact]
    public void The_newest_seq_is_the_baseline_and_none_is_zero()
    {
        Assert.Equal(11, MuseHistory.NewestSeq(MuseHistory.Parse(Result(Ev("message.user", 11, "a"), Ev("message.user", 7, "b")), out _)));
        Assert.Equal(0, MuseHistory.NewestSeq([]));
    }

    // The two events cut from the real capture of the one send: structure and
    // enum words as received, ids and text replaced.
    [Fact]
    public void The_real_send_history_parses_as_a_user_message_then_an_empty_reply_to_assistant_message()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "MuseFixtures", "send-history.tsv");
        var events = File.ReadAllLines(path).Select(l => l.Split('\t', 2)[1]).ToList();
        var m = MuseHistory.Parse(J("{\"chat_events\":[" + string.Join(",", events) + "]}"), out _);
        Assert.Equal(["message.user", "message.assistant"], m.Select(x => x.EventName));
        Assert.Equal([30010L, 30011L], m.Select(x => x.Seq));
        Assert.All(m, x => Assert.Equal("", x.ReplyTo));
        Assert.Equal("id17", MuseHistory.FindReply(m, 29996)!.MessageId);
        Assert.Null(MuseHistory.FindReply(m, 30011));
    }

    [Fact]
    public void A_presentation_sharing_a_message_id_with_the_assistant_text_is_kept_as_its_own_message()
    {
        var m = MuseHistory.Parse(Result(
            Ev("message.assistant", 5, "x", "the words"),
            Ev("delta.presentation", 6, "x", "a card", extra: ",\"payload\":{\"fallback_text\":\"a card\"}")), out _);
        Assert.Equal(["message.assistant", "delta.presentation"], m.Select(x => x.EventName));
    }
}
