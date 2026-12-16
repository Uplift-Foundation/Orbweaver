using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-566: the captured request of a background subagent's Bash approval (real CLI 2.1.348 on the mini, real
// permission dialog, installed helper and hook payload; only the model's replies came from a local stub).
// The request files are the helper's own, unedited; the subagent rows are the transcript as printed by the
// capture, whose one long assistant row was cut at 1500 characters by that print, so the tool_use block
// (complete in the print) is lifted out of it.
public sealed class AskDetachedCaptureTests : IDisposable
{
    private readonly AskHarness _h = new();
    public void Dispose() => _h.Dispose();

    private static string Cap(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cb566", name)).Trim();

    private AskRequests Shipped()
    {
        var s = new AskRequests(_h.Root, _h.Seams() with { HoldSubagentRequests = false });
        Assert.True(s.Start(timer: false));
        return s;
    }

    // The helper's file, byte for byte, under the id it was written with; the helper has since exited.
    private (string Id, System.Text.Json.JsonElement Payload) Load(string name, Func<string, string>? edit = null)
    {
        var json = Cap(name);
        if (edit is not null) json = edit(json);
        var root = System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();
        var id = root.GetProperty("id").GetString()!;
        Directory.CreateDirectory(_h.AskDir);
        File.WriteAllText(_h.ReqPath(id), json);
        _h.Now = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("at").GetInt64() + 5);
        return (id, root.GetProperty("payload"));
    }

    private static string SubPath(System.Text.Json.JsonElement p)
    {
        var t = p.GetProperty("transcript_path").GetString()!;
        return t[..^".jsonl".Length] + "/subagents/agent-" + p.GetProperty("agent_id").GetString() + ".jsonl";
    }

    // The captured rows: the subagent's task, then the assistant's Bash call (still pending in the capture).
    private static List<string> Rows(string name)
    {
        var lines = Cap(name).Split('\n');
        var call = Regex.Match(lines[1], "\"content\":\\[(\\{\"type\":\"tool_use\".*?\\})\\],\"stop_reason\"").Groups[1].Value;
        return [lines[0], "{\"message\":{\"content\":[" + call + "]}}"];
    }

    private string ResultRow(string callId) =>
        $"{{\"timestamp\":\"{_h.Now.AddSeconds(10):o}\",\"message\":{{\"content\":[{{\"type\":\"tool_result\",\"tool_use_id\":\"{callId}\"}}]}}}}";

    [Theory]
    [InlineData("pane24-request.req.json")]
    [InlineData("pane80-request.req.json")]
    public void The_captured_background_approval_is_kept_as_a_detached_card_naming_the_Bash_command(string file)
    {
        using var s = Shipped();
        var (id, p) = Load(file);
        s.Scan();
        var card = Assert.Single(s.AllOpenFor(p.GetProperty("session_id").GetString()!));
        Assert.Equal(id, card.Id);
        Assert.True(card.Detached);
        var command = p.GetProperty("tool_input").GetProperty("command").GetString()!;
        Assert.Contains(command, card.Prompt.Title + "\n" + string.Join("\n", card.Preview));
    }

    [Fact]
    public async Task A_verdict_on_the_captured_card_is_refused_and_writes_no_answer_file()
    {
        using var s = Shipped();
        var (id, p) = Load("pane24-request.req.json");
        s.Scan();
        var card = s.OpenFor(p.GetProperty("session_id").GetString()!)!;
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, card.StepHash, new AskAnswer(Key: "1")));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    [Theory]
    [InlineData("pane24-request.req.json", "subagent-rows-24.jsonl")]
    [InlineData("pane80-request.req.json", "subagent-rows-80.jsonl")]
    public void The_captured_card_stays_while_the_call_is_pending_and_closes_when_the_result_is_in_the_subagents_transcript(string file, string rows)
    {
        using var s = Shipped();
        var (id, p) = Load(file);
        var session = p.GetProperty("session_id").GetString()!;
        s.Scan();
        var captured = Rows(rows);
        _h.Transcripts[SubPath(p)] = captured;                   // the capture as it was: the call has no result yet
        s.CheckOver(); s.CheckOver();
        Assert.Single(s.AllOpenFor(session));
        var call = Regex.Match(captured[1], "\"id\":\"([^\"]+)\"").Groups[1].Value;
        _h.Transcripts[SubPath(p)] = [.. captured, ResultRow(call)];   // the result row is not in the capture: the stub never finished the call
        s.CheckOver(); s.CheckOver();
        Assert.Empty(s.AllOpenFor(session));
        Assert.False(File.Exists(_h.ReqPath(id)));
    }

    [Fact]
    public void Negative_control_the_captured_payload_without_agent_id_is_not_detached_and_goes_with_its_helper()
    {
        using var s = Shipped();
        var (_, p) = Load("pane24-request.req.json", j => Regex.Replace(j, "\"agent_id\":\"[^\"]*\",", ""));
        Assert.False(p.TryGetProperty("agent_id", out _));
        s.Scan();
        Assert.Empty(s.AllOpenFor(p.GetProperty("session_id").GetString()!));
    }
}
