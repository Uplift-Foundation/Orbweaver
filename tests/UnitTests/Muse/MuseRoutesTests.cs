using System.Text.Json;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

public class MuseRoutesTests
{
    private static JsonElement Body(MuseRequest r) => JsonDocument.Parse(r.Body!).RootElement;

    [Fact]
    public void History_of_the_main_chat_is_a_get_with_only_a_limit()
    {
        var r = MuseRoutes.ChatHistory(null, 40);
        Assert.Equal(("GET", "/chat/history?limit=40"), (r.Verb, r.Path));
        Assert.Null(r.Body);
        Assert.Equal(MuseService.Daemon, r.Service);
    }

    [Fact]
    public void History_of_a_side_chat_escapes_the_session_id()
    {
        var r = MuseRoutes.ChatHistory("a b&c=d", 50);
        Assert.Equal("/chat/history?limit=50&session_id=a%20b%26c%3Dd", r.Path);
    }

    [Fact]
    public void Subscribe_posts_the_web_clients_capabilities()
    {
        var r = MuseRoutes.ChatSubscribe(null);
        Assert.Equal(("POST", "/chat/subscribe"), (r.Verb, r.Path));
        var b = Body(r);
        Assert.Equal(["chat_cancel", "delta_stream"], b.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()));
        Assert.False(b.TryGetProperty("session_id", out _));

        Assert.Equal("s1", Body(MuseRoutes.ChatSubscribe("s1")).GetProperty("session_id").GetString());
    }

    [Fact]
    public void Stream_carries_one_text_item_the_node_id_and_empty_capabilities()
    {
        var r = MuseRoutes.ChatStream(null, "hi \"there\"", "0123456789abcdef");
        Assert.Equal(("POST", "/chat/stream"), (r.Verb, r.Path));
        var b = Body(r);
        var item = Assert.Single(b.GetProperty("items").EnumerateArray());
        Assert.Equal("text", item.GetProperty("type").GetString());
        Assert.Equal("hi \"there\"", item.GetProperty("text").GetString());
        Assert.Equal("0123456789abcdef", b.GetProperty("node_id").GetString());
        Assert.Equal(JsonValueKind.Object, b.GetProperty("capabilities").ValueKind);
        Assert.Empty(b.GetProperty("capabilities").EnumerateObject());
        Assert.False(b.TryGetProperty("session_id", out _));

        Assert.Equal("s2", Body(MuseRoutes.ChatStream("s2", "x", "n")).GetProperty("session_id").GetString());
    }

    [Fact]
    public void Sessions_and_tasks_are_plain_gets()
    {
        Assert.Equal(("GET", "/api/session/list"), (MuseRoutes.SessionsList().Verb, MuseRoutes.SessionsList().Path));
        Assert.Equal(("GET", "/tasks"), (MuseRoutes.TasksList().Verb, MuseRoutes.TasksList().Path));
    }

    [Fact]
    public void Task_runs_take_a_limit_and_an_optional_job()
    {
        Assert.Equal("/tasks/runs?limit=40", MuseRoutes.TasksRuns(40, null).Path);
        Assert.Equal("/tasks/runs?limit=20&job_id=j%2F1", MuseRoutes.TasksRuns(20, "j/1").Path);
    }

    [Fact]
    public void A_list_param_goes_in_as_repeated_keys_and_nulls_are_left_out()
    {
        var r = MuseRoutes.Get("/x", ("k", "1"), ("gone", null), ("k", "2"), ("k y", "é"));
        Assert.Equal("/x?k=1&k=2&k%20y=%C3%A9", r.Path);
        Assert.Equal("/x", MuseRoutes.Get("/x", ("only", null)).Path);
    }

    [Theory]
    [InlineData("sandbox://workspace/out/cat.png", "/media/raw/workspace/out/cat.png")]
    [InlineData("https://vm1.metaaivm.com/media/raw/workspace/a%20b.png", "/media/raw/workspace/a%20b.png")]
    [InlineData("HTTP://vm1.metaaivm.com/media/raw/workspace/x.png", "/media/raw/workspace/x.png")]
    [InlineData("/media/raw/workspace/x.png", "/media/raw/workspace/x.png")]
    [InlineData("workspace/q?.png", "/media/raw/workspace/q%3F.png")]
    [InlineData("workspace/100%25 done.txt", "/media/raw/workspace/100%25%20done.txt")]
    public void Media_references_map_to_one_escaped_raw_path(string reference, string path)
    {
        var r = MuseRoutes.MediaRaw(reference);
        Assert.Equal(("GET", path), (r.Verb, r.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("sandbox://")]
    [InlineData("/media/raw/")]
    [InlineData("workspace/../../etc/passwd")]
    [InlineData("sandbox://workspace/%2E%2E/secret")]
    [InlineData("https://vm1.metaaivm.com/media/raw/..%2Fx")]
    [InlineData("..")]
    public void Media_references_that_are_empty_or_climb_out_are_refused(string reference) =>
        Assert.Throws<ArgumentException>(() => MuseRoutes.MediaRaw(reference));

    [Fact]
    public void A_malformed_media_url_is_refused() =>
        Assert.Throws<ArgumentException>(() => MuseRoutes.MediaRaw("https://[bad/media/raw/x"));
}
