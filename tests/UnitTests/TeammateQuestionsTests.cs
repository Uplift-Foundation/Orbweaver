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
    private readonly Dictionary<string, string[]> _transcripts = new();
    private readonly Dictionary<string, string> _configLeads = new();
    private string Notes => Path.Combine(_root, "ask", "teammate");

    public TeammateQuestionsTests() => Directory.CreateDirectory(Notes);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private TeammateQuestions Store() => new(_root, () => _now,
        p => _transcripts.TryGetValue(p, out var rows) ? rows : null,
        (configDir, team) => Path.GetFileName(configDir) == "cfg" ? _configLeads.GetValueOrDefault(team) : null);

    // The lead of the recording: its team is named "session-" and the first eight characters of its id.
    private const string Lead = "1ef8dd00-407f-4ba6-87ba-b090124d9f26";
    private const string Team = "session-1ef8dd00";

    private static object Input(string question = "Which venue?") => new
    {
        questions = new object[] { new { question, header = "Venue", multiSelect = false, options = new object[] { new { label = "Lakeside" }, new { label = "Downtown" } } } },
    };

    // A teammate's transcript rows carry its team and name (agentName, teamName), as recorded on 2.1.348.
    private static string Use(string id, object input, string? team, string? name) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "assistant", ["teamName"] = team, ["agentName"] = name,
            ["message"] = new { content = new object[] { new { type = "tool_use", id, name = "AskUserQuestion", input } } },
        }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value));

    private static string Result(string id, string? team, string? name) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "user", ["teamName"] = team, ["agentName"] = name,
            ["message"] = new { content = new object[] { new { type = "tool_result", tool_use_id = id } } },
        }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value));

    // A teammate session's note, as the hook records the recorded payload: no agent_name, nothing about a lead.
    private string Teammate(string session, string toolUseId, string? team = Team, string? name = "tina", bool open = true,
        string? question = null)
    {
        var path = $"/cfg/projects/p/{session}.jsonl";
        _transcripts[path] = open
            ? [Use(toolUseId, Input(question ?? "Which venue?"), team, name)]
            : [Use(toolUseId, Input(), team, name), Result(toolUseId, team, name)];
        var payload = new Dictionary<string, object?>
        {
            ["session_id"] = session, ["transcript_path"] = path, ["cwd"] = "/proj", ["permission_mode"] = "default",
            ["agent_type"] = "general-purpose", ["hook_event_name"] = "PreToolUse",
            ["tool_name"] = "AskUserQuestion", ["tool_input"] = Input(question ?? "Which venue?"), ["tool_use_id"] = toolUseId,
        };
        var file = Path.Combine(Notes, toolUseId + ".note.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { v = 1, at = _now.ToUnixTimeSeconds(), payload }));
        return file;
    }

    [Fact]
    public void A_pending_teammate_question_is_offered_to_its_lead_with_the_name_its_transcript_gives()
    {
        Teammate("mate-1", "toolu_a");
        var call = Store().PendingFor(Lead)!;
        Assert.Equal("toolu_a", call.ToolUseId);
        Assert.Equal("tina", call.From);
        Assert.Equal("Which venue?", call.Questions[0].Question);
        Assert.Equal(["Lakeside", "Downtown"], call.Questions[0].Options);
    }

    [Fact]
    public void Without_a_teammate_question_nothing_is_offered()
    {
        Assert.Null(Store().PendingFor(Lead));
        Assert.Null(Store().PendingFor(""));
        Directory.Delete(Notes, true);
        Assert.Null(Store().PendingFor(Lead));
    }

    [Fact]
    public void A_question_the_teammate_has_since_answered_is_not_offered()
    {
        Teammate("mate-1", "toolu_a", open: false);
        Assert.Null(Store().PendingFor(Lead));
    }

    [Fact]
    public void A_session_that_is_nobodys_teammate_is_not_offered()
    {
        // Its transcript rows carry no teamName or agentName, as the lead's own do not.
        Teammate("solo-1", "toolu_a", team: null, name: null);
        Assert.Null(Store().PendingFor(Lead));
    }

    [Fact]
    public void A_question_of_another_leads_team_is_not_offered()
    {
        Teammate("mate-1", "toolu_a", team: "session-99999999");
        Assert.Null(Store().PendingFor(Lead));
        Assert.NotNull(Store().PendingFor("99999999-aaaa-bbbb-cccc-000000000000"));
    }

    [Fact]
    public void The_team_config_may_name_the_lead_when_the_team_is_not_named_for_it()
    {
        Teammate("mate-1", "toolu_a", team: "launch-crew");
        Assert.Null(Store().PendingFor(Lead));
        _configLeads["launch-crew"] = Lead;
        Assert.Equal("tina", Store().PendingFor(Lead)!.From);
    }

    [Fact]
    public void A_team_name_that_is_a_path_is_never_looked_up_or_offered()
    {
        Teammate("mate-1", "toolu_a", team: "../x");
        _configLeads["../x"] = Lead;
        Assert.Null(Store().PendingFor(Lead));
    }

    [Fact]
    public void A_row_with_a_team_but_no_name_is_not_a_teammate()
    {
        Teammate("mate-1", "toolu_a", name: null);
        Assert.Null(Store().PendingFor(Lead));
    }

    [Fact]
    public void The_leads_own_note_is_never_a_teammates()
    {
        Teammate(Lead, "toolu_a");
        Assert.Null(Store().PendingFor(Lead));
    }

    [Fact]
    public void Two_teammates_asking_at_once_offer_neither()
    {
        Teammate("mate-1", "toolu_a");
        Teammate("mate-2", "toolu_b", name: "ines");
        Assert.Null(Store().PendingFor(Lead));
        // Once one is answered, the other is the only one.
        _transcripts["/cfg/projects/p/mate-1.jsonl"] = [Use("toolu_a", Input(), Team, "tina"), Result("toolu_a", Team, "tina")];
        Assert.Equal("ines", Store().PendingFor(Lead)!.From);
    }

    [Fact]
    public void A_transcript_that_cannot_be_read_is_no_evidence_so_nothing_is_offered()
    {
        Teammate("mate-1", "toolu_a");
        _transcripts.Clear();
        Assert.Null(Store().PendingFor(Lead));
    }

    [Fact]
    public void A_transcript_that_throws_is_unreadable_not_fatal()
    {
        Teammate("mate-1", "toolu_a");
        var store = new TeammateQuestions(_root, () => _now, _ => throw new IOException(), (_, _) => null);
        Assert.Null(store.PendingFor(Lead));
    }

    [Fact]
    public void A_note_older_than_a_day_is_deleted_and_never_offered()
    {
        var file = Teammate("mate-1", "toolu_a");
        File.SetLastWriteTimeUtc(file, (_now - TeammateQuestions.KeptFor - TimeSpan.FromMinutes(1)).UtcDateTime);
        Assert.Null(Store().PendingFor(Lead));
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
        Teammate("mate-1", "toolu_a");
        var file = Path.Combine(Notes, "toolu_a.note.json");
        File.AppendAllText(file, new string(' ', (int)TeammateQuestions.MaxBytes));
        Assert.Null(Store().PendingFor(Lead));
        File.Delete(file);
        if (OperatingSystem.IsWindows()) return;
        var real = Path.Combine(_root, "real.json");
        Teammate("mate-1", "toolu_a");
        File.Move(file, real);
        File.CreateSymbolicLink(file, real);
        Assert.Null(Store().PendingFor(Lead));
    }
}
