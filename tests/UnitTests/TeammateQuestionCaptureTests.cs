using System.Text.Json;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-562: the real recording this fix is proved on (class 4 of the cb-bugfix skill). Claude Code 2.1.348 in tmux
// agent-team mode on the mini: lead 1ef8dd00 and its teammate "tina" (a8071faf), who asked an AskUserQuestion.
// The recording is committed unedited (see the pull request for the one scrub) under
// tests/TranscriptTests/Captures/cb562/ and until it is there these tests fail on purpose, so the draft cannot
// leave draft with the proof missing. It needs exactly two files from the recording's log folder:
//   hooks.jsonl                                              (rows: the teammate's PreToolUse AskUserQuestion,
//                                                             its PreToolUse Bash, the lead's Notification)
//   transcripts/a8071faf-5b42-41a5-b31b-b58599613857.jsonl   (the teammate's own transcript)
//
// The observation: a lead whose teammate asks an AskUserQuestion is offered that question, with its options,
// from the teammate's recorded payload and transcript, without the lead's pane being read.
public sealed class TeammateQuestionCaptureTests : IDisposable
{
    private const string Lead = "1ef8dd00-407f-4ba6-87ba-b090124d9f26";
    private const string Mate = "a8071faf-5b42-41a5-b31b-b58599613857";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tqc-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    // The fixture folder in the repository, found from the test's output folder.
    internal static string Dir
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, "tests", "TranscriptTests")))
                    return Path.Combine(d.FullName, "tests", "TranscriptTests", "Captures", "cb562");
            return Path.Combine(AppContext.BaseDirectory, "cb562-not-found");
        }
    }

    private static string HooksFile => Path.Combine(Dir, "hooks.jsonl");
    private static string MateFile => Path.Combine(Dir, "transcripts", Mate + ".jsonl");

    [Fact]
    public void The_recording_is_committed_as_the_fixture()
    {
        Assert.True(File.Exists(HooksFile) && File.Exists(MateFile),
            "capture pending: tests/TranscriptTests/Captures/cb562/ needs hooks.jsonl and transcripts/" + Mate + ".jsonl (CB-562)");
    }

    // The payload of every hook row of the recording that has the event and tool.
    private static List<JsonElement> Payloads(string @event, string tool)
    {
        var found = new List<JsonElement>();
        foreach (var line in File.ReadLines(HooksFile))
        {
            using var row = JsonDocument.Parse(line);
            var d = row.RootElement.GetProperty("d");
            var payload = d.ValueKind == JsonValueKind.String ? JsonDocument.Parse(d.GetString()!).RootElement.Clone() : d.Clone();
            if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("hook_event_name", out var e) && e.GetString() == @event
                && payload.TryGetProperty("tool_name", out var t) && t.GetString() == tool && payload.GetProperty("session_id").GetString() == Mate)
                found.Add(payload);
        }
        return found;
    }

    // The note the hook writes for a recorded payload, the store reading the recorded teammate transcript up to `rows` rows
    // (all of it is the answered state, the rows before the answer the open one).
    private TeammateQuestions StoreWith(JsonElement payload, Func<string[], string[]> rowsOf)
    {
        var notes = Path.Combine(_root, "ask", "teammate");
        Directory.CreateDirectory(notes);
        var id = payload.GetProperty("tool_use_id").GetString()!;
        File.WriteAllText(Path.Combine(notes, id + ".note.json"),
            JsonSerializer.Serialize(new { v = 1, at = 1797401444, payload }));
        var all = File.ReadAllLines(MateFile);
        return new TeammateQuestions(_root, () => DateTimeOffset.FromUnixTimeSeconds(1797401445), _ => rowsOf(all), (_, _) => null);
    }

    // The transcript up to and including the row that asked, as it stood while the form was open.
    private static string[] Open(string[] all) => all.Take(Array.FindIndex(all, l => l.Contains("\"type\":\"tool_use\"") && l.Contains("AskUserQuestion")) + 1).ToArray();

    [Fact]
    public void A_teammates_recorded_question_is_offered_to_its_lead_with_its_options_and_its_name()
    {
        var ask = Assert.Single(Payloads("PreToolUse", "AskUserQuestion"));
        Assert.False(ask.TryGetProperty("agent_name", out _));
        var call = StoreWith(ask, Open).PendingFor(Lead)!;
        Assert.Equal("tina", call.From);
        Assert.Equal("Which color should the button be?", call.Questions[0].Question);
        Assert.Equal(["Blue", "Red"], call.Questions[0].Options);
    }

    [Fact]
    public void The_same_question_after_the_teammate_answered_it_is_not_offered()
    {
        var ask = Assert.Single(Payloads("PreToolUse", "AskUserQuestion"));
        Assert.Null(StoreWith(ask, all => all).PendingFor(Lead));
    }

    [Fact]
    public void The_question_is_not_offered_to_a_lead_the_teammate_does_not_belong_to()
    {
        var ask = Assert.Single(Payloads("PreToolUse", "AskUserQuestion"));
        Assert.Null(StoreWith(ask, Open).PendingFor("99999999-aaaa-bbbb-cccc-000000000000"));
    }

    [Fact]
    public void The_teammates_other_tool_payload_is_not_a_question()
    {
        var bash = Payloads("PreToolUse", "Bash");
        Assert.NotEmpty(bash);
        foreach (var payload in bash)
            Assert.Null(TeammateQuestions.Parse(JsonSerializer.Serialize(new { v = 1, at = 1, payload }), payload.GetProperty("tool_use_id").GetString()!));
    }
}
