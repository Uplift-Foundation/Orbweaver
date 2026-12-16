using System.Text.Json;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-562: what the app makes of the notes OrbweaverHook.sh writes for a teammate's question. The
// transcript rows and notes are built here in the shapes measured on Claude Code 2.1.348; the real
// capture is TeammateQuestionCaptureTests.
public sealed class TeammateQuestionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tq-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1797372478);
    private readonly Dictionary<string, SessionStatus> _sessions = new();
    private readonly Dictionary<string, string[]> _transcripts = new();
    private string Notes => Path.Combine(_root, "ask", "teammate");

    public TeammateQuestionsTests() => Directory.CreateDirectory(Notes);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private TeammateQuestions Store() => new(_root, () => _now, id => _sessions.GetValueOrDefault(id),
        p => _transcripts.TryGetValue(p, out var rows) ? rows : null);

    private static object Input(string question = "Which venue?") => new
    {
        questions = new object[] { new { question, header = "Venue", multiSelect = false, options = new object[] { new { label = "Lakeside" }, new { label = "Downtown" } } } },
    };

    private static string Use(string id, object input) =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { content = new object[] { new { type = "tool_use", id, name = "AskUserQuestion", input } } } });

    private static string Result(string id) =>
        JsonSerializer.Serialize(new { type = "user", message = new { content = new object[] { new { type = "tool_result", tool_use_id = id } } } });

    // A teammate session of `lead`, with its note and the transcript row its form leaves while open.
    private string Teammate(string session, string lead, string toolUseId, string? name = "researcher", bool open = true, string? question = null)
    {
        _sessions[session] = new SessionStatus { SessionId = session, Lead = lead };
        var path = $"/t/{session}.jsonl";
        _transcripts[path] = open ? [Use(toolUseId, Input(question ?? "Which venue?"))] : [Use(toolUseId, Input()), Result(toolUseId)];
        var payload = new Dictionary<string, object?>
        {
            ["session_id"] = session, ["transcript_path"] = path, ["hook_event_name"] = "PreToolUse",
            ["tool_name"] = "AskUserQuestion", ["tool_input"] = Input(question ?? "Which venue?"), ["tool_use_id"] = toolUseId,
        };
        if (name is not null) payload["agent_name"] = name;
        var file = Path.Combine(Notes, toolUseId + ".note.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { v = 1, at = _now.ToUnixTimeSeconds(), payload }));
        return file;
    }

    [Fact]
    public void A_pending_teammate_question_is_offered_to_its_lead_with_the_teammates_name()
    {
        Teammate("mate-1", "lead-1", "toolu_a");
        var call = Store().PendingFor("lead-1")!;
        Assert.Equal("toolu_a", call.ToolUseId);
        Assert.Equal("researcher", call.From);
        Assert.Equal("Which venue?", call.Questions[0].Question);
        Assert.Equal(["Lakeside", "Downtown"], call.Questions[0].Options);
    }

    [Fact]
    public void Without_a_teammate_question_nothing_is_offered()
    {
        Assert.Null(Store().PendingFor("lead-1"));
        Assert.Null(Store().PendingFor(""));
        Directory.Delete(Notes, true);
        Assert.Null(Store().PendingFor("lead-1"));
    }

    [Fact]
    public void A_question_the_teammate_has_since_answered_is_not_offered()
    {
        Teammate("mate-1", "lead-1", "toolu_a", open: false);
        Assert.Null(Store().PendingFor("lead-1"));
    }

    [Fact]
    public void A_question_of_another_leads_teammate_or_of_no_known_session_is_not_offered()
    {
        Teammate("mate-1", "lead-2", "toolu_a");
        Assert.Null(Store().PendingFor("lead-1"));
        _sessions.Remove("mate-1");
        Assert.Null(Store().PendingFor("lead-2"));
    }

    [Fact]
    public void The_leads_own_note_is_never_a_teammates()
    {
        Teammate("lead-1", "lead-1", "toolu_a");
        Assert.Null(Store().PendingFor("lead-1"));
    }

    [Fact]
    public void Two_teammates_asking_at_once_offer_neither()
    {
        Teammate("mate-1", "lead-1", "toolu_a");
        Teammate("mate-2", "lead-1", "toolu_b", name: "writer");
        Assert.Null(Store().PendingFor("lead-1"));
        // Once one is answered, the other is the only one.
        _transcripts["/t/mate-1.jsonl"] = [Use("toolu_a", Input()), Result("toolu_a")];
        Assert.Equal("writer", Store().PendingFor("lead-1")!.From);
    }

    [Fact]
    public void A_transcript_that_cannot_be_read_is_believed_only_for_a_while()
    {
        Teammate("mate-1", "lead-1", "toolu_a");
        _transcripts.Clear();
        Assert.NotNull(Store().PendingFor("lead-1"));
        _now += TeammateQuestions.UnverifiedFor + TimeSpan.FromSeconds(1);
        Assert.Null(Store().PendingFor("lead-1"));
    }

    [Fact]
    public void A_transcript_that_throws_is_unreadable_not_fatal()
    {
        Teammate("mate-1", "lead-1", "toolu_a");
        var store = new TeammateQuestions(_root, () => _now, id => _sessions.GetValueOrDefault(id), _ => throw new IOException());
        Assert.NotNull(store.PendingFor("lead-1"));
    }

    [Fact]
    public void A_note_without_a_name_is_offered_unnamed()
    {
        Teammate("mate-1", "lead-1", "toolu_a", name: null);
        Assert.Null(Store().PendingFor("lead-1")!.From);
    }

    [Fact]
    public void A_note_older_than_a_day_is_deleted_and_never_offered()
    {
        var file = Teammate("mate-1", "lead-1", "toolu_a");
        File.SetLastWriteTimeUtc(file, (_now - TeammateQuestions.KeptFor - TimeSpan.FromMinutes(1)).UtcDateTime);
        Assert.Null(Store().PendingFor("lead-1"));
        Assert.False(File.Exists(file));
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"v\":2,\"at\":1,\"payload\":{}}")]
    [InlineData("{\"v\":1,\"at\":1,\"payload\":{\"tool_name\":\"Bash\",\"tool_use_id\":\"toolu_a\",\"session_id\":\"s\",\"tool_input\":{}}}")]
    [InlineData("{\"v\":1,\"at\":1,\"payload\":{\"tool_name\":\"AskUserQuestion\",\"tool_use_id\":\"toolu_other\",\"session_id\":\"s\",\"tool_input\":{\"questions\":[{\"question\":\"Q\",\"options\":[{\"label\":\"A\"}]}]}}}")]
    [InlineData("{\"v\":1,\"at\":1,\"payload\":{\"tool_name\":\"AskUserQuestion\",\"tool_use_id\":\"toolu_a\",\"session_id\":\"../s\",\"tool_input\":{\"questions\":[{\"question\":\"Q\",\"options\":[{\"label\":\"A\"}]}]}}}")]
    [InlineData("{\"v\":1,\"at\":1,\"payload\":{\"tool_name\":\"AskUserQuestion\",\"tool_use_id\":\"toolu_a\",\"session_id\":\"s\",\"tool_input\":{\"questions\":[]}}}")]
    [InlineData("[]")]
    public void A_note_the_hook_would_not_have_written_is_not_read(string json) =>
        Assert.Null(TeammateQuestions.Parse(json, "toolu_a"));

    [Fact]
    public void An_oversized_or_linked_note_is_skipped()
    {
        Teammate("mate-1", "lead-1", "toolu_a");
        var file = Path.Combine(Notes, "toolu_a.note.json");
        File.AppendAllText(file, new string(' ', (int)TeammateQuestions.MaxBytes));
        Assert.Null(Store().PendingFor("lead-1"));
        File.Delete(file);
        if (OperatingSystem.IsWindows()) return;
        var real = Path.Combine(_root, "real.json");
        Teammate("mate-1", "lead-1", "toolu_a");
        File.Move(file, real);
        File.CreateSymbolicLink(file, real);
        Assert.Null(Store().PendingFor("lead-1"));
    }
}
