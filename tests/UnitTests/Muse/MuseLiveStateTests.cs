using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

public class MuseLiveStateTests
{
    private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlySet<string> Working = new HashSet<string> { "working" };

    private static JsonElement Rec(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Ev(string name, string payload = "{}") =>
        $"{{\"type\":\"event\",\"event\":\"{name}\",\"seq\":1,\"ts_ms\":1,\"payload\":{payload}}}";

    [Fact]
    public void Text_append_starts_the_main_chat_and_message_done_ends_it()
    {
        var s = new MuseLiveState();
        Assert.True(s.Apply(Rec(Ev("delta.text_append")), T0, "main"));
        Assert.True(s.IsGenerating("main", T0));
        Assert.False(s.Apply(Rec(Ev("delta.text_append")), T0.AddSeconds(1), "main"));
        Assert.True(s.Apply(Rec(Ev("delta.message_done")), T0.AddSeconds(2), "main"));
        Assert.False(s.IsGenerating("main", T0.AddSeconds(2)));
        Assert.False(s.Apply(Rec(Ev("delta.message_done")), T0.AddSeconds(3), "main"));
    }

    [Fact]
    public void A_delta_with_no_known_main_chat_changes_nothing()
    {
        var s = new MuseLiveState();
        Assert.False(s.Apply(Rec(Ev("delta.text_append")), T0, null));
        Assert.False(s.Apply(Rec(Ev("delta.message_done")), T0, null));
    }

    [Fact]
    public void Sessions_updated_asks_for_a_refresh_once()
    {
        var s = new MuseLiveState();
        Assert.False(s.TakeRefreshWanted());
        Assert.True(s.Apply(Rec(Ev("sessions.updated")), T0, "m"));
        Assert.True(s.TakeRefreshWanted());
        Assert.False(s.TakeRefreshWanted());
    }

    [Fact]
    public void The_idle_values_seen_live_mean_idle_and_so_does_an_unknown_one_with_the_production_set()
    {
        var s = new MuseLiveState();
        Assert.False(s.Apply(Rec(Ev("agent.status", "{\"activity_code\":\"online\",\"session_id\":\"a\"}")), T0, "m"));
        Assert.False(s.Apply(Rec(Ev("task.status", "{\"status\":\"pending_init\",\"session_id\":\"a\"}")), T0, "m"));
        Assert.False(s.Apply(Rec(Ev("agent.status", "{\"activity_code\":\"never-seen\",\"session_id\":\"a\"}")), T0, "m"));
        Assert.False(s.IsGenerating("a", T0));
    }

    [Fact]
    public void A_working_agent_or_task_status_marks_that_session_generating_until_it_says_otherwise()
    {
        var s = new MuseLiveState(Working);
        Assert.True(s.Apply(Rec(Ev("agent.status", "{\"activity_code\":\"working\",\"session_id\":\"a\"}")), T0, "m"));
        Assert.True(s.IsGenerating("a", T0));
        Assert.True(s.Apply(Rec(Ev("task.status", "{\"status\":\"online\",\"session_id\":\"a\"}")), T0.AddSeconds(5), "m"));
        Assert.False(s.IsGenerating("a", T0.AddSeconds(5)));
        Assert.True(s.Apply(Rec(Ev("task.status", "{\"status\":\"working\",\"session_id\":\"b\"}")), T0, "m"));
        Assert.True(s.IsGenerating("b", T0));
    }

    [Fact]
    public void A_generating_state_with_no_record_for_120_seconds_falls_back_to_idle()
    {
        var s = new MuseLiveState();
        s.Apply(Rec(Ev("delta.text_append")), T0, "main");
        Assert.True(s.IsGenerating("main", T0 + MuseLiveState.GeneratingTimeout));
        Assert.False(s.IsGenerating("main", T0 + MuseLiveState.GeneratingTimeout + TimeSpan.FromSeconds(1)));
        Assert.False(s.IsGenerating("main", T0));   // and it stays dropped
    }

    [Fact]
    public void A_fresh_record_extends_the_timeout()
    {
        var s = new MuseLiveState();
        s.Apply(Rec(Ev("delta.text_append")), T0, "main");
        s.Apply(Rec(Ev("delta.text_append")), T0.AddSeconds(100), "main");
        Assert.True(s.IsGenerating("main", T0.AddSeconds(200)));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"type\":\"event\"}")]
    [InlineData("{\"event\":5}")]
    [InlineData("{\"event\":\"something.else\",\"payload\":{}}")]
    [InlineData("{\"event\":\"agent.status\"}")]
    [InlineData("{\"event\":\"agent.status\",\"payload\":{\"activity_code\":\"working\"}}")]
    [InlineData("{\"event\":\"agent.status\",\"payload\":{\"activity_code\":\"working\",\"session_id\":\"\"}}")]
    [InlineData("{\"event\":\"agent.status\",\"payload\":{\"session_id\":\"a\"}}")]
    [InlineData("{\"event\":\"agent.status\",\"payload\":{\"activity_code\":3,\"session_id\":\"a\"}}")]
    public void Records_that_are_not_understood_change_nothing(string json)
    {
        var s = new MuseLiveState(Working);
        Assert.False(s.Apply(Rec(json), T0, "m"));
        Assert.False(s.IsGenerating("a", T0));
    }
}
