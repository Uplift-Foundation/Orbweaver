using System.Text.Json;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-562: a teammate's question reaches the screen reader as the call its form is rebuilt from.
// The screen is the real 23x30 pane of a form taller than it (CB-327's capture of a lead's own form,
// which draws the same as a teammate's), and the call comes from a note the hook would have
// written. The capture of a real teammate's form is TeammateQuestionCaptureTests.
[Collection("TeammateShared")]
public sealed class TeammateQuestionFormTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tqf-" + Guid.NewGuid().ToString("N"));
    private readonly TeammateQuestions? _before = TeammateQuestions.Shared;
    private readonly SessionStatus _lead = new() { SessionId = "1ef8dd00-407f-4ba6-87ba-b090124d9f26" };
    private static readonly string Venue = Cb327Captures.PathOf("ask-venue-pending.jsonl");
    private static readonly AskFormTranscript.Call VenueCall = AskFormTranscript.PendingCall(File.ReadAllLines(Venue))!;
    private static string Tall => Cb327Captures.Load("ask-venue-tall-w23h30");

    public TeammateQuestionFormTests() => Directory.CreateDirectory(Path.Combine(_root, "ask", "teammate"));
    public void Dispose()
    {
        TeammateQuestions.Shared = _before;
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void RecordTeammateQuestion(string? name = "researcher", string team = "session-1ef8dd00")
    {
        var input = new
        {
            questions = VenueCall.Questions.Select(q => new
            {
                question = q.Question, header = q.Header, multiSelect = q.MultiSelect,
                options = q.Options.Select(o => new { label = o }).ToArray(),
            }).ToArray(),
        };
        var payload = new Dictionary<string, object?>
        {
            ["session_id"] = "mate-1", ["tool_name"] = "AskUserQuestion", ["tool_input"] = input,
            ["tool_use_id"] = VenueCall.ToolUseId, ["transcript_path"] = "/cfg/projects/p/mate-1.jsonl",
        };
        // The teammate's own transcript: the open call, on rows that carry its team and name.
        var row = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "assistant", ["teamName"] = team, ["agentName"] = name,
            ["message"] = new { content = new object[] { new { type = "tool_use", id = VenueCall.ToolUseId, name = "AskUserQuestion", input } } },
        }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value));
        File.WriteAllText(Path.Combine(_root, "ask", "teammate", VenueCall.ToolUseId + ".note.json"),
            JsonSerializer.Serialize(new { v = 1, at = 1797372478, payload }));
        TeammateQuestions.Shared = new TeammateQuestions(_root, () => DateTimeOffset.FromUnixTimeSeconds(1797372480),
            _ => [row], (_, _) => null);
    }

    [Fact]
    public void A_form_too_tall_for_the_pane_is_rebuilt_from_the_teammates_question_and_named_for_it()
    {
        RecordTeammateQuestion();
        var (call, why) = AskFormTranscript.CallForSessionWhy(Tall, _lead);
        Assert.Equal(AskFormTranscript.TeammateCallFound, why);
        Assert.Equal("researcher", call!.From);
        var form = AskFormTranscript.ReadForm(Tall, call)!;
        Assert.Equal("researcher asks: Which venue style should we book for the team offsite?", form.Prompt.Title);
        Assert.Equal("Rustic mountain lodge with large meeting room and hiking trails", form.Prompt.Options[0].Label);
        Assert.NotNull(PromptFingerprint.Of(Tall, call));
    }

    // CB-568 F5: the card with no buttons ("a teammate is waiting") is never put over a teammate's question form
    // the phone can offer. The control is the same pane with no teammate question, where it may show.
    [Fact]
    public async Task The_waiting_card_never_hides_a_teammates_question_form()
    {
        TeammateQuestions.Shared = new TeammateQuestions(_root, () => DateTimeOffset.UnixEpoch, _ => null, (_, _) => null);
        Assert.Equal(TeammateWaitCards.Screen.MayShow, await TeammateSessions.LookAt(_lead, _ => false, _ => Task.FromResult<string?>(Tall)));

        RecordTeammateQuestion();
        Assert.Equal(TeammateWaitCards.Screen.NoCard, await TeammateSessions.LookAt(_lead, _ => false, _ => Task.FromResult<string?>(Tall)));
    }

    // The negative control: the same lead and the same pane with no teammate question has no form.
    [Fact]
    public void The_same_pane_with_no_teammate_question_has_no_form()
    {
        TeammateQuestions.Shared = new TeammateQuestions(_root, () => DateTimeOffset.UnixEpoch, _ => null, (_, _) => null);
        var (call, why) = AskFormTranscript.CallForSessionWhy(Tall, _lead);
        Assert.Null(call);
        Assert.Equal(AskFormTranscript.NoTranscriptPath, why);
        Assert.Null(AskFormTranscript.ReadForm(Tall, call));
        TeammateQuestions.Shared = null;
        Assert.Null(AskFormTranscript.CallForSession(Tall, _lead));
    }

    [Fact]
    public void A_teammate_row_without_a_name_is_no_teammate_so_no_form()
    {
        RecordTeammateQuestion(name: null);
        Assert.Null(AskFormTranscript.CallForSession(Tall, _lead));
    }

    [Fact]
    public void The_leads_own_pending_question_wins_over_a_teammates()
    {
        RecordTeammateQuestion();
        var own = new SessionStatus { SessionId = _lead.SessionId, TranscriptPath = Venue };
        var call = AskFormTranscript.CallForSession(Tall, own)!;
        Assert.Null(call.From);
        Assert.Equal(VenueCall.ToolUseId, call.ToolUseId);
    }

    [Fact]
    public void A_screen_with_no_form_is_never_matched_to_a_teammate_question()
    {
        RecordTeammateQuestion();
        var (call, why) = AskFormTranscript.CallForSessionWhy(PaneFixtures.MiniExitDialog, _lead);
        Assert.Null(call);
        Assert.Equal(AskFormTranscript.NoTranscriptPath, why);
        Assert.Null(AskFormTranscript.CallForSession(null, _lead));
    }
}
