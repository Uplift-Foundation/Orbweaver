using System.Linq;
using System.Text.Json;
using Orbweaver;
using Xunit;
using T = Orbweaver.AskOverRule.Transcript;

namespace Orbweaver.Tests;

// CB-560: when a request is over, and what the transcript can and cannot say about it.
public class AskOverRuleTests
{
    private static JsonElement Input(string json) { using var d = JsonDocument.Parse(json); return d.RootElement.Clone(); }

    private static string Use(string id, string tool, string input) =>
        $"{{\"message\":{{\"content\":[{{\"type\":\"tool_use\",\"id\":\"{id}\",\"name\":\"{tool}\",\"input\":{input}}}]}}}}";
    private static string Result(string id) =>
        $"{{\"message\":{{\"content\":[{{\"type\":\"tool_result\",\"tool_use_id\":\"{id}\",\"content\":\"ok\"}}]}}}}";

    private const string Q = "{\"questions\":[{\"question\":\"Which?\"}]}";

    [Fact]
    public void A_transcript_with_no_matching_call_is_unknown_never_over()
    {
        Assert.Equal(T.Unknown, AskOverRule.Read(new string[0], "AskUserQuestion", Input(Q)));
        Assert.Equal(T.Unknown, AskOverRule.Read(new[] { Use("a", "Bash", "{\"command\":\"ls\"}") }, "AskUserQuestion", Input(Q)));
        Assert.Equal(T.Unknown, AskOverRule.Read(new[] { Use("a", "AskUserQuestion", "{\"questions\":[]}") }, "AskUserQuestion", Input(Q)));
    }

    [Fact]
    public void A_call_with_no_result_is_pending_and_with_one_is_resulted()
    {
        var use = Use("a", "AskUserQuestion", Q);
        Assert.Equal(T.Pending, AskOverRule.Read(new[] { use }, "AskUserQuestion", Input(Q)));
        Assert.Equal(T.Resulted, AskOverRule.Read(new[] { use, Result("a") }, "AskUserQuestion", Input(Q)));
    }

    [Fact]
    public void A_result_for_another_call_does_not_end_this_one()
    {
        Assert.Equal(T.Pending, AskOverRule.Read(new[] { Use("a", "AskUserQuestion", Q), Result("zzz") }, "AskUserQuestion", Input(Q)));
    }

    [Fact]
    public void Property_order_in_the_input_does_not_matter()
    {
        var use = Use("a", "Bash", "{\"description\":\"d\",\"command\":\"c\",\"n\":[1,{\"y\":1,\"x\":2}]}");
        Assert.Equal(T.Pending, AskOverRule.Read(new[] { use }, "Bash", Input("{\"command\":\"c\",\"n\":[1,{\"x\":2,\"y\":1}],\"description\":\"d\"}")));
    }

    [Fact]
    public void Torn_foreign_and_malformed_rows_are_skipped()
    {
        var rows = new[]
        {
            "{torn", "[1]", "{\"message\":1}", "{\"message\":{\"content\":\"text\"}}", "{\"x\":1}",
            "{\"message\":{\"content\":[1,{\"type\":\"text\"}]}}",
            Use("a", "AskUserQuestion", Q), Result("a"),
        };
        Assert.Equal(T.Resulted, AskOverRule.Read(rows, "AskUserQuestion", Input(Q)));
    }

    [Fact]
    public void Two_identical_questions_are_told_apart_by_order()
    {
        // Two requests, same tool and input. The transcript has both calls; the first was answered at the terminal.
        var rows = new[] { Use("a", "AskUserQuestion", Q), Use("b", "AskUserQuestion", Q), Result("a") };
        Assert.Equal(T.Resulted, AskOverRule.Read(rows, "AskUserQuestion", Input(Q), rank: 0, of: 2));
        Assert.Equal(T.Pending, AskOverRule.Read(rows, "AskUserQuestion", Input(Q), rank: 1, of: 2));
    }

    [Fact]
    public void Older_answered_calls_before_the_open_ones_do_not_count_against_them()
    {
        var rows = new[] { Use("old", "AskUserQuestion", Q), Result("old"), Use("b", "AskUserQuestion", Q) };
        Assert.Equal(T.Pending, AskOverRule.Read(rows, "AskUserQuestion", Input(Q), rank: 0, of: 1));
    }

    [Fact]
    public void More_open_requests_than_calls_in_the_transcript_leaves_the_extra_unknown()
    {
        var rows = new[] { Use("a", "AskUserQuestion", Q) };
        Assert.Equal(T.Unknown, AskOverRule.Read(rows, "AskUserQuestion", Input(Q), rank: 0, of: 2));
        Assert.Equal(T.Pending, AskOverRule.Read(rows, "AskUserQuestion", Input(Q), rank: 1, of: 2));
        Assert.Equal(T.Unknown, AskOverRule.Read(rows, "AskUserQuestion", Input(Q), rank: 2, of: 1));
    }

    private static AskOverRule.Facts F(bool gone = false, bool idle = false, bool dead = false) => new(gone, idle, dead, null);

    [Fact]
    public void A_request_is_over_when_its_call_resulted_its_status_is_gone_or_its_process_is_dead()
    {
        Assert.True(AskOverRule.IsOver(T.Resulted, F()));
        Assert.True(AskOverRule.IsOver(T.Pending, F(gone: true)));
        Assert.True(AskOverRule.IsOver(T.Unknown, F(dead: true)));
    }

    [Fact]
    public void An_idle_session_or_an_unreadable_transcript_alone_is_not_over()
    {
        Assert.False(AskOverRule.IsOver(T.Pending, F(idle: true)));
        Assert.False(AskOverRule.IsOver(T.Unknown, F(idle: true)));
        Assert.False(AskOverRule.IsOver(T.Unknown, F()));
        Assert.False(AskOverRule.IsOver(T.Pending, F()));
        Assert.False(AskOverRule.IdleEndsRequest);
    }

    [Fact]
    public void An_interrupt_ends_a_main_sessions_request_asked_before_it_and_nothing_else()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1000);
        Assert.True(AskOverRule.Interrupts(1000, null, at.AddSeconds(1)));
        Assert.True(AskOverRule.Interrupts(1000, null, at.AddMilliseconds(1)));
        Assert.False(AskOverRule.Interrupts(1000, null, at));                 // the same instant is not after
        Assert.False(AskOverRule.Interrupts(1000, null, at.AddSeconds(-1)));
        Assert.False(AskOverRule.Interrupts(1000, "sub", at.AddSeconds(1)));  // a subagent's request is not the main turn's
        Assert.False(AskOverRule.Interrupts(1000, null, null));               // no marker
        Assert.True(AskOverRule.IsOver(T.Unknown, F(), interrupted: true));
        Assert.False(AskOverRule.IsOver(T.Unknown, F(), interrupted: false));
    }
}
