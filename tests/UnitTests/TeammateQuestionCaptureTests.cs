using System.Text.Json;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-562: the real recording this fix is proved on (class 4 of the cb-bugfix skill). Claude Code 2.1.348 in tmux
// agent-team mode on the mini: lead 1ef8dd00 and its teammate "tina" (a8071faf), who asked an AskUserQuestion.
// The recording is committed under tests/TranscriptTests/Captures/cb562/ (the pull request names the scrubs: private
// user instructions and system prompt text replaced in the transcript's attachment and api-request rows; every
// tool_use and tool_result row, and all of hooks.jsonl, are byte-for-byte as recorded). It is two files from the
// recording's log folder:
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

    // The moment the hook fired: the PreToolUse row's own time.
    private static double HookTime()
    {
        foreach (var line in File.ReadLines(HooksFile))
        {
            using var row = JsonDocument.Parse(line);
            var d = row.RootElement.GetProperty("d");
            var payload = d.ValueKind == JsonValueKind.String ? JsonDocument.Parse(d.GetString()!).RootElement : d;
            if (payload.TryGetProperty("hook_event_name", out var e) && e.GetString() == "PreToolUse"
                && payload.TryGetProperty("tool_name", out var t) && t.GetString() == "AskUserQuestion"
                && payload.GetProperty("session_id").GetString() == Mate)
                return double.Parse(row.RootElement.GetProperty("t").ToString(), System.Globalization.CultureInfo.InvariantCulture);
        }
        throw new InvalidOperationException("no AskUserQuestion PreToolUse in the recording");
    }

    // The recorded transcript as it stood at that moment: every row up to the last one stamped at or before it.
    // The recording goes on to the answer (the full file), which is the answered state.
    private static string[] AsOfHook(string[] all)
    {
        var cutoff = DateTimeOffset.FromUnixTimeMilliseconds((long)(HookTime() * 1000));
        var last = -1;
        for (var i = 0; i < all.Length; i++)
        {
            using var row = JsonDocument.Parse(all[i]);
            if (row.RootElement.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.String
                && DateTimeOffset.Parse(ts.GetString()!, System.Globalization.CultureInfo.InvariantCulture) <= cutoff)
                last = i;
        }
        return all.Take(last + 1).ToArray();
    }

    // The note the hook writes for a recorded payload, and the store reading the teammate transcript through `rowsOf`.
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

    [Fact]
    public void A_teammates_recorded_question_is_offered_to_its_lead_with_its_options_and_its_name()
    {
        var ask = Assert.Single(Payloads("PreToolUse", "AskUserQuestion"));
        Assert.False(ask.TryGetProperty("agent_name", out _));
        var call = StoreWith(ask, AsOfHook).PendingFor(Lead)!;
        Assert.Equal("tina", call.From);
        Assert.Equal("Which color should the button be?", call.Questions[0].Question);
        Assert.Equal(["Blue", "Red"], call.Questions[0].Options);
    }

    [Fact]
    public void The_whole_recording_has_the_question_answered_so_nothing_is_offered()
    {
        var ask = Assert.Single(Payloads("PreToolUse", "AskUserQuestion"));
        Assert.Null(StoreWith(ask, all => all).PendingFor(Lead));
    }

    [Fact]
    public void The_question_is_not_offered_to_a_lead_the_teammate_does_not_belong_to()
    {
        var ask = Assert.Single(Payloads("PreToolUse", "AskUserQuestion"));
        Assert.Null(StoreWith(ask, AsOfHook).PendingFor("99999999-aaaa-bbbb-cccc-000000000000"));
    }

    [Fact]
    public void Another_sessions_recorded_tool_payload_is_not_a_question()
    {
        var other = 0;
        foreach (var line in File.ReadLines(HooksFile))
        {
            using var row = JsonDocument.Parse(line);
            var d = row.RootElement.GetProperty("d");
            var payload = (d.ValueKind == JsonValueKind.String ? JsonDocument.Parse(d.GetString()!).RootElement : d).Clone();
            if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("tool_use_id", out var id)
                || payload.GetProperty("session_id").GetString() == Mate) continue;
            other++;
            Assert.Null(TeammateQuestions.Parse(JsonSerializer.Serialize(new { v = 1, at = 1, payload }), id.GetString()!));
        }
        Assert.True(other > 0);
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
