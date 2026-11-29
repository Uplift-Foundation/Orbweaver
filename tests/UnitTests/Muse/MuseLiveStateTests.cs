using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

public class MuseLiveStateTests
{
    private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    private static JsonElement Rec(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Ev(string name, string payload = "{}") =>
        $"{{\"type\":\"event\",\"event\":\"{name}\",\"seq\":1,\"ts_ms\":1,\"payload\":{payload}}}";

    [Fact]
    public void A_message_start_or_text_append_starts_the_session_and_message_done_ends_it()
    {
        var s = new MuseLiveState();
        Assert.True(s.Apply(Rec(Ev("delta.message_start", "{\"session_id\":\"a\"}")), T0, "main"));
        Assert.True(s.IsGenerating("a", T0));
        Assert.False(s.Apply(Rec(Ev("delta.text_append", "{\"session_id\":\"a\"}")), T0.AddSeconds(1), "main"));
        Assert.True(s.Apply(Rec(Ev("delta.message_done", "{\"session_id\":\"a\"}")), T0.AddSeconds(2), "main"));
        Assert.False(s.IsGenerating("a", T0.AddSeconds(2)));
        Assert.False(s.Apply(Rec(Ev("delta.message_done", "{\"session_id\":\"a\"}")), T0.AddSeconds(3), "main"));
    }

    [Fact]
    public void A_delta_with_no_session_in_it_belongs_to_the_main_chat_and_with_neither_changes_nothing()
    {
        var s = new MuseLiveState();
        Assert.True(s.Apply(Rec(Ev("delta.text_append")), T0, "main"));
        Assert.True(s.IsGenerating("main", T0));
        Assert.False(new MuseLiveState().Apply(Rec(Ev("delta.text_append")), T0, null));
        Assert.False(new MuseLiveState().Apply(Rec(Ev("delta.message_done")), T0, null));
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
    public void The_idle_values_seen_live_mean_idle_and_so_does_an_unknown_one()
    {
        var s = new MuseLiveState();
        foreach (var code in new[] { "online", "never-seen" })
            Assert.False(s.Apply(Rec(Ev("agent.status", $"{{\"activity_code\":\"{code}\",\"session_id\":\"a\"}}")), T0, "m"));
        foreach (var status in new[] { "pending_init", "completed", "never-seen" })
            Assert.False(s.Apply(Rec(Ev("task.status", $"{{\"status\":\"{status}\",\"session_id\":\"a\"}}")), T0, "m"));
        Assert.False(s.IsGenerating("a", T0));
    }

    [Theory]
    [InlineData("agent.status", "activity_code", "working")]
    [InlineData("agent.status", "activity_code", "responding")]
    [InlineData("task.status", "status", "running")]
    public void The_working_words_seen_live_mark_the_session_generating_until_it_goes_idle(string ev, string key, string word)
    {
        var s = new MuseLiveState();
        Assert.True(s.Apply(Rec(Ev(ev, $"{{\"{key}\":\"{word}\",\"session_id\":\"a\"}}")), T0, "m"));
        Assert.True(s.IsGenerating("a", T0));
        Assert.False(s.IsGenerating("b", T0));
        Assert.True(s.Apply(Rec(Ev(ev, $"{{\"{key}\":\"online\",\"session_id\":\"a\"}}")), T0.AddSeconds(5), "m"));
        Assert.False(s.IsGenerating("a", T0.AddSeconds(5)));
    }

    [Fact]
    public void A_session_stays_generating_while_any_one_source_says_so()
    {
        var s = new MuseLiveState();
        s.Apply(Rec(Ev("task.status", "{\"status\":\"running\",\"session_id\":\"a\"}")), T0, "m");
        s.Apply(Rec(Ev("agent.status", "{\"activity_code\":\"working\",\"session_id\":\"a\"}")), T0, "m");
        s.Apply(Rec(Ev("agent.status", "{\"activity_code\":\"online\",\"session_id\":\"a\"}")), T0.AddSeconds(1), "m");
        Assert.True(s.IsGenerating("a", T0.AddSeconds(1)));   // the task has not completed yet
        s.Apply(Rec(Ev("task.status", "{\"status\":\"completed\",\"session_id\":\"a\"}")), T0.AddSeconds(2), "m");
        Assert.False(s.IsGenerating("a", T0.AddSeconds(2)));
    }

    // The scrubbed chat.subscribe records of the one real send (2026-11-28):
    // structure and enum words as the server sent them, ids and text replaced.
    [Fact]
    public void The_real_send_sequence_goes_generating_at_the_first_status_and_idle_at_the_last()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "MuseFixtures", "send-sequence.tsv");
        var rows = File.ReadAllLines(path).Select(l => l.Split('\t', 2)).ToList();
        var s = new MuseLiveState();
        var t0 = T0;
        var states = new List<(int Ms, bool Generating)>();
        foreach (var r in rows)
        {
            var ms = int.Parse(r[0]);
            s.Apply(Rec(r[1]), t0.AddMilliseconds(ms), null);
            states.Add((ms, s.IsGenerating("id2", t0.AddMilliseconds(ms))));
        }

        Assert.False(states.First(x => x.Ms == 196).Generating);       // the idle snapshot
        Assert.True(states.First(x => x.Ms == 5244).Generating);       // task.status running
        Assert.True(states.First(x => x.Ms == 11516).Generating);      // agent online, task still running
        Assert.True(states.First(x => x.Ms == 11556).Generating);      // message done, task still running
        Assert.False(states.Last().Generating);                        // task.status completed
        Assert.Equal(11561, states.Last().Ms);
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
        var s = new MuseLiveState();
        Assert.False(s.Apply(Rec(json), T0, "m"));
        Assert.False(s.IsGenerating("a", T0));
    }
}
