using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-429: a plan-approval dialog on the far machine reaches the peer's chat session with
// the plan the far transcript's pending ExitPlanMode carries: the host's mirror server and
// the peer's RemoteControlChatSession in one process. The pane and the row are written to
// the shape the phone path's tests use; the captured pair from a real session replaces them
// (draft PR says what is to be captured).
public partial class MirrorRoundTripTests
{
    private const string PlanApprovalPane =
        "────────────────────────────────────────────────────────────────────\n" +
        " Claude has written up a plan and is ready to execute. Would you like to proceed?\n\n" +
        " ❯ 1. Yes, and use auto mode\n   2. Yes, manually approve edits\n   3. Tell Claude what to change\n\n" +
        " ctrl+g to edit in nano · ~/.claude/plans/x.md\n";

    private const string ThePlan = "1. Add the plan key\n2. Cover it with a test";

    private static string ToolUseRow(string id, string name, object input) =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { role = "assistant", content = new object[] { new { type = "tool_use", id, name, input } } } });

    private async Task<RemoteControlChatSession> PlanPanelOver(string screen, params string[] extraRows)
    {
        var harness = new Harness(_dir) { Screen = screen };
        var rows = Conversation(2).Concat(extraRows);
        harness.AddSession("evidence", WriteTranscript("plan.jsonl", rows));
        await harness.HandshakeAsync("evidence");

        var session = new RemoteControlChatSession("rc:.claude:evidence", ".claude", "evidence")
        {
            ClientSeam = () => harness.Client,
        };
        var wire = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;
        session.ApplyReply(new RemoteControlChatSession.PromptReply(
            RemoteControlChatSession.PromptReplyKind.Prompt, AskFormView.FromWire(wire), wire.Fingerprint));
        return session;
    }

    [Fact]
    public async Task APeerSessionCarriesThePlanOfAFarPlanApproval()
    {
        var session = await PlanPanelOver(PlanApprovalPane, ToolUseRow("tu1", "ExitPlanMode", new { plan = ThePlan }));

        Assert.True(session.Prompt!.PlanApproval);
        Assert.Equal(ThePlan, session.Prompt.Plan);
        Assert.Null(session.Prompt.PlanNote);
        Assert.Equal(3, session.Prompt.Options.Count);
    }

    // Negative control: another tool's input is not a plan.
    [Fact]
    public async Task AnotherToolsInputIsNotTakenAsThePlan()
    {
        var session = await PlanPanelOver(PlanApprovalPane, ToolUseRow("tu1", "Write", new { plan = "not a plan", file_path = "x.md" }));

        Assert.True(session.Prompt!.PlanApproval);
        Assert.Null(session.Prompt.Plan);
        Assert.Equal("Plan not available here; read it on " + session.Prompt.ElsewhereLabel!["Answer on ".Length..], session.Prompt.PlanNote);
    }

    // Negative control: a plan-approval dialog with no ExitPlanMode row says so.
    [Fact]
    public async Task APlanApprovalWithNoExitPlanModeRowSaysThePlanIsNotAvailable()
    {
        var session = await PlanPanelOver(PlanApprovalPane);

        Assert.Null(session.Prompt!.Plan);
        Assert.StartsWith("Plan not available here; read it on ", session.Prompt.PlanNote);
    }

    // A question that is not a plan approval gets neither a plan nor the note.
    [Fact]
    public async Task AnOrdinaryFormIsNotAPlanApproval()
    {
        var session = await PlanPanelOver(PaneFixtures.MiniAskForm, ToolUseRow("tu1", "ExitPlanMode", new { plan = ThePlan }));

        Assert.False(session.Prompt!.PlanApproval);
        Assert.Null(session.Prompt.Plan);
        Assert.Null(session.Prompt.PlanNote);
    }
}
