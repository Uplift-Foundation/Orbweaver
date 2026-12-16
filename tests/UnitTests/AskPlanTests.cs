using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-563: a plan approval (ExitPlanMode) is answered through the PermissionRequest hook. The plan is
// tool_input.plan, so no screen is read and a 24x23 pane changes nothing. The mode before plan mode is not in the
// payload; it is read from the transcript's permission-mode rows, and a plan whose prior mode is not known
// stays on the screen reader's path. Fixtures here are built, not captured: the real capture is pending (draft PR).
[Collection("AskShared")]
public sealed class AskPlanTests : IDisposable
{
    private readonly AskHarness _h = new();
    public void Dispose() => _h.Dispose();

    private const string Colour = "in-1797372478-41197", Transcript = "/tmp/plan-session.jsonl";

    private static string Row(string mode) => "{\"type\":\"permission-mode\",\"permissionMode\":\"" + mode + "\",\"sessionId\":\"s\"}";

    private static string LongPlan() => string.Join("\n", Enumerable.Range(1, 120).Select(i => $"{i}. Step {i} of the plan, written out in full"));

    private static string MakePlan(string payload)
    {
        var n = System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject();
        n["tool_name"] = "ExitPlanMode";
        n["tool_input"] = new System.Text.Json.Nodes.JsonObject { ["plan"] = LongPlan() };
        return n.ToJsonString();
    }

    private AskRequests StoreWith(params string[] modes)
    {
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(false, false, false, Transcript);
        _h.Transcripts[Transcript] = modes.Select(Row).ToList();
        var s = _h.Store();
        _h.Request(Colour, out _, edit: MakePlan);
        s.Scan();
        return s;
    }

    private async Task<string> Answer(AskRequests s, string label)
    {
        var open = s.OpenFor(AskHarness.Session1)!;
        var id = Directory.GetFiles(_h.AskDir, "*.req.json").Select(f => Path.GetFileName(f)[..32]).Single();
        var key = open.Prompt.Options.Single(o => o.Label.StartsWith(label, StringComparison.Ordinal)).Key;
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, open.StepHash, new AskAnswer(Key: key)));
        return File.ReadAllText(_h.AnsPath(id));
    }

    [Fact]
    public void The_full_plan_and_its_choices_reach_the_panel_model_with_no_screen_read()
    {
        using var s = StoreWith("default", "plan");
        var r = s.OpenFor(AskHarness.Session1)!;
        Assert.Equal(LongPlan(), r.Prompt.Plan);
        Assert.Equal(LongPlan(), r.Plan);
        Assert.True(r.Prompt.PlanApproval);
        Assert.Equal(new[] { "Yes, and auto-accept edits for the rest of this session", "Yes, and approve each edit myself", "No, keep planning",
            "No, and tell Claude what to do differently" }, r.Prompt.Options.Select(o => o.Label));
        Assert.Null(r.Prompt.CursorKey);
    }

    [Theory]
    [InlineData("Yes, and auto-accept edits", "acceptEdits")]
    [InlineData("Yes, and approve each edit", "default")]
    public async Task A_yes_choice_allows_with_the_input_and_sets_its_own_mode(string label, string mode)
    {
        using var s = StoreWith("default", "plan");
        var decision = JsonDocument.Parse((await Answer(s, label)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Last())
            .RootElement.GetProperty("hookSpecificOutput").GetProperty("decision");
        Assert.Equal("allow", decision.GetProperty("behavior").GetString());
        Assert.Equal(LongPlan(), decision.GetProperty("updatedInput").GetProperty("plan").GetString());
        var set = decision.GetProperty("updatedPermissions")[0];
        Assert.Equal("setMode", set.GetProperty("type").GetString());
        Assert.Equal(mode, set.GetProperty("mode").GetString());
        Assert.Equal("session", set.GetProperty("destination").GetString());
    }

    [Fact]
    public async Task No_keep_planning_denies_with_the_fixed_words_and_sets_no_mode()
    {
        using var s = StoreWith("default", "plan");
        var text = await Answer(s, "No, keep planning");
        Assert.Contains("\"behavior\":\"deny\"", text);
        Assert.Contains(AskPrompts.DeclinedText, text);
        Assert.DoesNotContain("setMode", text);
    }

    [Fact]
    public void The_choice_that_turns_off_prompts_is_spelled_out_never_first_and_never_preselected()
    {
        using var s = StoreWith("bypassPermissions", "plan");
        var r = s.OpenFor(AskHarness.Session1)!;
        var bypass = r.Prompt.Options.Single(o => o.Label == AskPrompts.BypassLabel);
        Assert.Contains("turn off permission prompts", bypass.Label);
        Assert.Contains("without asking you", bypass.Label);
        Assert.NotEqual(r.Prompt.Options[0].Key, bypass.Key);
        Assert.Null(r.Prompt.CursorKey);
    }

    [Fact]
    public async Task The_prompt_disabling_choice_sets_bypassPermissions()
    {
        using var s = StoreWith("bypassPermissions", "plan");
        var text = await Answer(s, "Yes, and turn off permission prompts");
        Assert.Contains("\"mode\":\"bypassPermissions\"", text);
    }

    [Fact]
    public void The_prompt_disabling_choice_is_not_offered_when_the_session_was_not_in_bypass()
    {
        using var s = StoreWith("acceptEdits", "plan");
        Assert.DoesNotContain(s.OpenFor(AskHarness.Session1)!.Prompt.Options, o => o.Label == AskPrompts.BypassLabel);
    }

    [Theory]
    [InlineData("plan")]                   // started in plan mode: nothing says what came before
    [InlineData("default")]                // the newest row is not plan
    [InlineData("default", "plan", "acceptEdits")]
    public void An_unknown_prior_mode_falls_back_to_the_screen_readers_path(params string[] modes)
    {
        using var s = StoreWith(modes);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.Contains(_h.Log, l => l.StartsWith("ask-withdrawn-on-read"));
    }

    [Fact]
    public void A_plan_with_no_transcript_known_falls_back()
    {
        using var s = _h.Store();
        _h.Request(Colour, out _, edit: MakePlan);
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public void The_prior_mode_is_the_last_mode_before_the_plan_rows()
    {
        Assert.Equal("acceptEdits", AskPrompts.PriorModeOf(new[] { Row("default"), "not json", Row("acceptEdits"), Row("plan"), Row("plan") }));
        Assert.Null(AskPrompts.PriorModeOf(Array.Empty<string>()));
    }
}
