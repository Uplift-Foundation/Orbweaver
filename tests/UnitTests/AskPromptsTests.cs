using System.Linq;
using System.Text.Json;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: the payload-to-prompt and answer-to-verdict rules, one case per outcome.
public class AskPromptsTests
{
    private static AskRequestFile File(string fixture, string id = "00000000000000000000000000000001", System.Func<string, string>? edit = null)
    {
        var payload = AskHarness.Fixture(fixture).Trim();
        if (edit is not null) payload = edit(payload);
        var f = AskRequestFile.Parse($"{{\"v\":1,\"id\":\"{id}\",\"pid\":1,\"at\":1,\"deadline\":9,\"payload\":{payload}}}", id);
        Assert.NotNull(f);
        return f!;
    }

    private const string Colour = "in-1797372478-41197", Two = "in-1797372452-40565", Bash = "in-1797372600-47491";

    // ---- the file

    [Fact]
    public void A_request_file_is_read_from_a_real_payload()
    {
        var f = File(Colour);
        Assert.Equal(AskHarness.Session1, f.SessionId);
        Assert.Equal("AskUserQuestion", f.Tool);
        Assert.True(f.IsQuestion); Assert.False(f.IsPlan);
        Assert.Null(f.Suggestions);
        Assert.Equal(1, f.Pid); Assert.Equal(9, f.Deadline);
        Assert.EndsWith(".jsonl", f.TranscriptPath);
    }

    [Fact]
    public void Permission_suggestions_are_kept_when_present()
    {
        var f = File(Bash);
        Assert.Equal(JsonValueKind.Array, f.Suggestions!.Value.ValueKind);
        Assert.False(f.IsQuestion);
    }

    [Theory]
    [InlineData("{\"v\":2,\"id\":\"A\",\"pid\":1,\"at\":1,\"deadline\":9,\"payload\":{}}")]
    [InlineData("{\"v\":\"1\",\"id\":\"A\",\"pid\":1,\"at\":1,\"deadline\":9,\"payload\":{}}")]
    [InlineData("{\"v\":1,\"id\":\"B\",\"pid\":1,\"at\":1,\"deadline\":9,\"payload\":{\"session_id\":\"s\",\"tool_name\":\"Bash\",\"tool_input\":{}}}")]
    [InlineData("{\"v\":1,\"id\":\"A\",\"at\":1,\"deadline\":9,\"payload\":{\"session_id\":\"s\",\"tool_name\":\"Bash\",\"tool_input\":{}}}")]
    [InlineData("{\"v\":1,\"id\":\"A\",\"pid\":1,\"at\":1,\"deadline\":9}")]
    [InlineData("{\"v\":1,\"id\":\"A\",\"pid\":1,\"at\":1,\"deadline\":9,\"payload\":{\"tool_name\":\"Bash\",\"tool_input\":{}}}")]
    [InlineData("{\"v\":1,\"id\":\"A\",\"pid\":1,\"at\":1,\"deadline\":9,\"payload\":{\"session_id\":\"../x\",\"tool_name\":\"Bash\",\"tool_input\":{}}}")]
    [InlineData("{\"v\":1,\"id\":\"A\",\"pid\":1,\"at\":1,\"deadline\":9,\"payload\":{\"session_id\":\"s\",\"tool_name\":\"\",\"tool_input\":{}}}")]
    [InlineData("{\"v\":1,\"id\":\"A\",\"pid\":1,\"at\":1,\"deadline\":9,\"payload\":{\"session_id\":\"s\",\"tool_name\":\"Bash\",\"tool_input\":[]}}")]
    [InlineData("[1]")]
    [InlineData("{not json")]
    public void A_file_that_is_not_a_whole_version_1_request_is_never_adopted(string json) =>
        Assert.Null(AskRequestFile.Parse(json, "A"));

    [Theory]
    [InlineData("00000000000000000000000000000001.req.json", "00000000000000000000000000000001")]
    [InlineData("0000000000000000000000000000000G.req.json", null)]
    [InlineData("0000000000000000000000000000000A.req.json", null)]
    [InlineData("000000000000000000000000000000011.req.json", null)]
    [InlineData(".00000000000000000000000000000001.req.json.tmp", null)]
    [InlineData("00000000000000000000000000000001.ans", null)]
    public void Only_a_32_hex_name_is_a_request(string name, string? id) => Assert.Equal(id, AskRequestFile.IdOfName(name));

    // ---- questions

    [Fact]
    public void A_single_select_question_has_its_options_numbered_from_1_and_a_typed_row()
    {
        var r = AskPrompts.Build(File(Colour), 0)!;
        Assert.Equal(AskRequest.QuestionKind, r.Kind);
        Assert.Equal("Which colour?", r.Prompt.Title);
        Assert.Equal(new[] { "1", "2", "3" }, r.Prompt.Options.Select(o => o.Key));
        Assert.Equal(new[] { "Red", "Blue", AskPrompts.FreeTextLabel }, r.Prompt.Options.Select(o => o.Label));
        Assert.True(r.Prompt.Options[2].FreeText);
        Assert.Equal("3", r.Form!.FreeTextKey);
        Assert.False(r.Form.MultiSelect);
        Assert.Null(r.Prompt.Progress);
        Assert.Null(r.Plan);
        Assert.Equal(AskHarness.Session1, r.SessionId);
    }

    [Fact]
    public void The_preview_carries_each_options_description()
    {
        var r = AskPrompts.Build(File(Colour), 0)!;
        Assert.Equal("Which colour?", r.Preview[0]);
        Assert.Contains("• Blue — A cool, calm blue that reads as steady and dependable.", r.Preview);
    }

    [Fact]
    public void A_multi_question_form_moves_through_its_steps_with_tabs_and_progress()
    {
        var f = File(Two);
        var first = AskPrompts.Build(f, 0)!;
        var second = AskPrompts.Build(f, 1)!;
        Assert.Equal("Question 1 of 2", first.Prompt.Progress);
        Assert.Equal("Question 2 of 2", second.Prompt.Progress);
        Assert.Equal("Question 1 of 2", first.Preview[0]);
        Assert.Equal(new[] { AskTabState.Open, AskTabState.Open }, first.Form!.Tabs.Select(t => t.State));
        Assert.Equal(new[] { AskTabState.Answered, AskTabState.Open }, second.Form!.Tabs.Select(t => t.State));
        Assert.Equal(1, second.Form.CurrentTab);
        Assert.Equal(new[] { "Fruit", "Tools" }, second.Form.Tabs.Select(t => t.Name));
        Assert.NotEqual(first.StepHash, second.StepHash);
    }

    [Fact]
    public void A_multi_select_step_has_a_submit_row_and_no_typed_row()
    {
        var r = AskPrompts.Build(File(Two), 1)!;
        Assert.True(r.Form!.MultiSelect); Assert.True(r.Form.HasSubmitRow);
        Assert.Null(r.Form.FreeTextKey);
        Assert.Equal(new[] { "Saw", "Drill", "Tape" }, r.Prompt.Options.Select(o => o.Label));
    }

    [Fact]
    public void A_step_that_does_not_exist_builds_nothing()
    {
        Assert.Null(AskPrompts.Build(File(Colour), 1));
        Assert.Null(AskPrompts.Build(File(Colour), -1));
    }

    [Fact]
    public void The_step_hash_is_stable_and_changes_with_the_request_the_step_and_the_wording()
    {
        var a = AskPrompts.Build(File(Colour), 0)!.StepHash;
        Assert.Equal(a, AskPrompts.Build(File(Colour), 0)!.StepHash);
        Assert.NotEqual(a, AskPrompts.Build(File(Colour, "00000000000000000000000000000002"), 0)!.StepHash);
        Assert.NotEqual(a, AskPrompts.Build(File(Colour, edit: p => p.Replace("Which colour?", "Which colour now?")), 0)!.StepHash);
        Assert.NotEqual(a, AskPrompts.Build(File(Colour, edit: p => p.Replace("\"Blue\"", "\"Navy\"")), 0)!.StepHash);
        Assert.DoesNotContain("=", a); Assert.DoesNotContain("+", a); Assert.DoesNotContain("/", a);
    }

    [Theory]
    [InlineData("\"questions\":[]")]
    [InlineData("\"nothing\":1")]
    [InlineData("\"questions\":[1]")]
    [InlineData("\"questions\":[{\"question\":\"\",\"options\":[{\"label\":\"A\"}]}]")]
    [InlineData("\"questions\":[{\"question\":\"Q\"}]")]
    [InlineData("\"questions\":[{\"question\":\"Q\",\"options\":[]}]")]
    [InlineData("\"questions\":[{\"question\":\"Q\",\"options\":[1]}]")]
    [InlineData("\"questions\":[{\"question\":\"Q\",\"options\":[{\"label\":\"\"}]}]")]
    public void A_question_that_cannot_be_shown_whole_builds_nothing(string input)
    {
        var f = File(Colour, edit: p => System.Text.RegularExpressions.Regex.Replace(p, "\"tool_input\":\\{.*\\}\\}$", "\"tool_input\":{" + input + "}}"));
        Assert.Null(AskPrompts.Build(f, 0));
    }

    [Fact]
    public void Control_characters_in_a_payload_never_reach_a_prompt()
    {
        var f = File(Colour, edit: p => p.Replace("Which colour?", "Which\\u001b[31m colour?"));
        var r = AskPrompts.Build(f, 0)!;
        Assert.DoesNotContain('\u001b', r.Prompt.Title);
        Assert.Equal("Which [31m colour?", r.Prompt.Title);
    }

    // ---- approvals

    [Fact]
    public void An_approval_names_the_tool_and_shows_its_input()
    {
        var r = AskPrompts.Build(File(Bash), 0)!;
        Assert.Equal(AskRequest.PermissionKind, r.Kind);
        Assert.Equal("Bash", r.Tool);
        Assert.Equal("Allow Bash?", r.Prompt.Title);
        Assert.Equal("Bash", r.Preview[0]);
        Assert.Contains("command: touch spike-allowed.txt", r.Preview);
        Assert.Contains("description: Create empty file spike-allowed.txt in working directory", r.Preview);
        Assert.Null(r.Form);
    }

    [Fact]
    public void A_long_value_is_cut_and_says_so_and_a_long_input_is_cut_by_line()
    {
        var big = new string('x', 2000);
        var r = AskPrompts.Build(File(Bash, edit: p => p.Replace("touch spike-allowed.txt", big)), 0)!;
        var line = r.Preview.First(l => l.StartsWith("command: "));
        Assert.Contains("(cut, 2000 characters in all)", line);
        Assert.True(line.Length < 1700);

        var many = string.Join(",", Enumerable.Range(0, 30).Select(i => $"\"k{i}\":\"v\""));
        var r2 = AskPrompts.Build(File(Bash, edit: p => System.Text.RegularExpressions.Regex.Replace(p, "\"tool_input\":\\{[^}]*\\}", "\"tool_input\":{" + many + "}")), 0)!;
        Assert.Equal("…", r2.Preview[^1]);
        Assert.Equal(AskPrompts.MaxPreviewLines + 1, r2.Preview.Count);
    }

    [Fact]
    public void A_non_text_input_value_is_shown_as_its_json()
    {
        var f = File(Bash, edit: p => p.Replace("\"command\":\"touch spike-allowed.txt\"", "\"command\":\"x\",\"timeout\":5000"));
        Assert.Contains("timeout: 5000", AskPrompts.Build(f, 0)!.Preview);
    }

    [Fact]
    public void An_approval_offers_allow_dont_ask_again_deny_and_tell_in_that_order()
    {
        var f = File(Bash);
        var o = AskPrompts.PermissionOptions(f);
        Assert.Equal(new[] { "1", "2", "3", "4" }, o.Select(x => x.Key));
        Assert.Equal(new[] { OptionKinds.Approve, OptionKinds.Always, OptionKinds.Deny, OptionKinds.Tell }, o.Select(x => x.Kind));
        Assert.Equal("access to /tmp/scratch/spike/proj", o[1].Scope);
        Assert.Contains("don't ask again", o[1].Label);
        Assert.Contains("access to /tmp/scratch/spike/proj", o[1].Label);
    }

    [Fact]
    public void A_set_mode_suggestion_is_never_offered_so_a_phone_cannot_change_the_sessions_mode()
    {
        var only = File(Bash, edit: p => System.Text.RegularExpressions.Regex.Replace(p, "\"permission_suggestions\":\\[.*\\]", "\"permission_suggestions\":[{\"type\":\"setMode\",\"mode\":\"acceptEdits\",\"destination\":\"session\"}]"));
        Assert.Equal(new[] { OptionKinds.Approve, OptionKinds.Deny, OptionKinds.Tell }, AskPrompts.PermissionOptions(only).Select(x => x.Kind));
        Assert.Equal(1, AskPrompts.OfferableSuggestions(File(Bash).Suggestions).Count);
    }

    [Fact]
    public void An_approval_with_no_suggestions_offers_no_dont_ask_again()
    {
        var f = File(Bash, edit: p => System.Text.RegularExpressions.Regex.Replace(p, ",\"permission_suggestions\":\\[.*\\]", ""));
        Assert.Null(f.Suggestions);
        Assert.Empty(AskPrompts.OfferableSuggestions(null));
        Assert.Equal(new[] { "Yes", "No", "No, and tell Claude what to do differently" }, AskPrompts.PermissionOptions(f).Select(x => x.Label));
    }

    [Fact]
    public void Suggestions_are_described_as_rules_directories_or_their_type()
    {
        using var d = JsonDocument.Parse("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"npm test:*\"},{\"toolName\":\"Read\"},{\"x\":1}]},{\"type\":\"addDirectories\",\"directories\":[\"/a\",5]},{\"type\":\"other\"},{\"type\":\"addRules\"}]");
        var list = AskPrompts.OfferableSuggestions(d.RootElement.Clone());
        Assert.Equal("Bash(npm test:*), Read, access to /a, other, addRules", AskPrompts.Describe(list));
        using var long_ = JsonDocument.Parse("[{\"type\":\"addDirectories\",\"directories\":[\"" + new string('d', 200) + "\"]}]");
        var cut = AskPrompts.Describe(AskPrompts.OfferableSuggestions(long_.RootElement.Clone()));
        Assert.Equal(120, cut.Length); Assert.EndsWith("…", cut);
    }

    [Fact]
    public void A_plan_carries_its_text_and_asks_to_proceed()
    {
        var plan = "Step one\\nStep two";
        var f = File(Bash, edit: p => p.Replace("\"tool_name\":\"Bash\"", "\"tool_name\":\"ExitPlanMode\"")
            .Replace("\"command\":\"touch spike-allowed.txt\"", "\"plan\":\"" + plan + "\""));
        Assert.True(f.IsPlan);
        var r = AskPrompts.Build(f, 0)!;
        Assert.True(r.Prompt.PlanApproval);
        Assert.Equal("Step one\nStep two", r.Plan);
        Assert.Equal("Step one\nStep two", r.Prompt.Plan);
        Assert.True(AskFormTranscript.IsPlanApproval(r.Prompt.Title));
        Assert.Equal(new[] { "Yes, proceed", "No, keep planning" }, AskPrompts.PermissionOptions(f).Where(o => o.Kind is OptionKinds.Approve or OptionKinds.Deny).Select(o => o.Label));
    }

    [Fact]
    public void A_plan_with_no_text_still_asks()
    {
        var f = File(Bash, edit: p => p.Replace("\"tool_name\":\"Bash\"", "\"tool_name\":\"ExitPlanMode\""));
        Assert.Null(AskPrompts.Build(f, 0)!.Plan);
    }

    // ---- answers to a question

    private static (AskPrompts.Question Q, AskRequest R) Step(string fixture, int step)
    {
        var f = File(fixture);
        return (AskPrompts.QuestionsOf(f.ToolInput)![step], AskPrompts.Build(f, step)!);
    }

    [Theory]
    [InlineData("2", "Blue")]
    [InlineData("1", "Red")]
    public void A_key_answers_with_its_options_label(string key, string label)
    {
        var (q, r) = Step(Colour, 0);
        Assert.Equal(label, AskPrompts.AnswerText(q, r, new AskAnswer(Key: key)));
    }

    [Theory]
    [InlineData("0")] [InlineData("3")] [InlineData("01")] [InlineData("x")] [InlineData("")] [InlineData("-1")]
    public void A_key_that_is_not_an_option_is_refused(string key)
    {
        var (q, r) = Step(Colour, 0);
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Key: key)));
    }

    [Fact]
    public void Typed_text_is_the_answer_when_the_question_has_a_typed_row()
    {
        var (q, r) = Step(Colour, 0);
        Assert.Equal("Green, please", AskPrompts.AnswerText(q, r, new AskAnswer(Text: "Green, please")));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Text: "   ")));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Text: new string('a', AskPrompts.MaxTextBytes + 1))));
    }

    [Fact]
    public void A_multi_select_is_answered_by_its_labels_joined_with_comma_space_in_the_questions_order()
    {
        var (q, r) = Step(Two, 1);
        Assert.Equal("Saw, Tape", AskPrompts.AnswerText(q, r, new AskAnswer(Keys: new[] { "3", "1" })));
        Assert.Equal("Drill", AskPrompts.AnswerText(q, r, new AskAnswer(Keys: new[] { "2" })));
    }

    [Fact]
    public void A_multi_select_refuses_a_lone_key_typed_text_no_keys_repeats_and_strangers()
    {
        var (q, r) = Step(Two, 1);
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Key: "1")));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Text: "Saw")));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Keys: new string[0])));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Keys: new[] { "1", "1" })));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Keys: new[] { "4" })));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Keys: new[] { "01" })));
    }

    [Fact]
    public void A_single_select_refuses_keys_and_a_form_without_a_typed_row_refuses_text()
    {
        var (q, r) = Step(Colour, 0);
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Keys: new[] { "1" })));
        var (mq, mr) = Step(Two, 1);
        Assert.Null(AskPrompts.AnswerText(mq, mr, new AskAnswer(Text: "x")));
    }

    [Fact]
    public void Two_kinds_of_answer_at_once_or_none_or_a_note_are_refused()
    {
        var (q, r) = Step(Colour, 0);
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Key: "1", Text: "x")));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer()));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Commit: true)));
        Assert.Null(AskPrompts.AnswerText(q, r, new AskAnswer(Key: "1", Note: "n")));
    }

    // ---- answers to an approval

    [Fact]
    public void Each_approval_key_means_its_option_and_nothing_else_is_accepted()
    {
        var f = File(Bash);
        Assert.Equal((AskPrompts.Choice.Allow, (string?)null), AskPrompts.Decide(f, new AskAnswer(Key: "1")));
        Assert.Equal((AskPrompts.Choice.Always, (string?)null), AskPrompts.Decide(f, new AskAnswer(Key: "2")));
        Assert.Equal((AskPrompts.Choice.Deny, (string?)null), AskPrompts.Decide(f, new AskAnswer(Key: "3")));
        Assert.Equal((AskPrompts.Choice.Deny, (string?)"use a different name"), AskPrompts.Decide(f, new AskAnswer(Key: "4", Note: "use a different name")));
        Assert.Equal((AskPrompts.Choice.Deny, (string?)"too risky"), AskPrompts.Decide(f, new AskAnswer(Key: "3", Note: "too risky")));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "4")));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "5")));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer()));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "1", Note: "n")));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "2", Note: "n")));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "1", Text: "x")));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "1", Keys: new[] { "1" })));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "1", Commit: true)));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "3", Note: " ")));
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "3", Note: new string('n', AskPrompts.MaxNoteBytes + 1))));
    }

    [Fact]
    public void Without_suggestions_key_2_is_the_deny_and_there_is_no_always()
    {
        var f = File(Bash, edit: p => System.Text.RegularExpressions.Regex.Replace(p, ",\"permission_suggestions\":\\[.*\\]", ""));
        Assert.Equal(AskPrompts.Choice.Deny, AskPrompts.Decide(f, new AskAnswer(Key: "2"))!.Value.Choice);
        Assert.Null(AskPrompts.Decide(f, new AskAnswer(Key: "4")));
    }

    // ---- verdict lines

    private static string Compact(string json) => JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void A_question_verdict_is_the_input_plus_answers_keyed_by_the_question_text()
    {
        var f = File(Colour);
        var v = AskPrompts.QuestionVerdict(f, new[] { "Blue" });
        using var d = JsonDocument.Parse(v);
        var decision = d.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PermissionRequest", decision.GetProperty("hookEventName").GetString());
        var dec = decision.GetProperty("decision");
        Assert.Equal("allow", dec.GetProperty("behavior").GetString());
        var input = dec.GetProperty("updatedInput");
        Assert.Equal("Blue", input.GetProperty("answers").GetProperty("Which colour?").GetString());
        Assert.Equal(f.ToolInput.GetProperty("questions").GetRawText(), input.GetProperty("questions").GetRawText());
        Assert.DoesNotContain("\n", v);
    }

    [Fact]
    public void A_two_question_verdict_answers_both_and_replaces_an_answers_map_already_in_the_input()
    {
        var f = File(Two, edit: p => p.Replace("\"tool_input\":{", "\"tool_input\":{\"answers\":{\"stale\":\"x\"},"));
        var v = AskPrompts.QuestionVerdict(f, new[] { "Pear", "Saw, Drill" });
        using var d = JsonDocument.Parse(v);
        var answers = d.RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("updatedInput").GetProperty("answers");
        Assert.Equal(2, answers.EnumerateObject().Count());
        Assert.Equal("Pear", answers.GetProperty("Which fruit should I pack?").GetString());
        Assert.Equal("Saw, Drill", answers.GetProperty("Which tools?").GetString());
    }

    [Fact]
    public void Non_ascii_text_goes_out_as_itself()
    {
        var v = AskPrompts.QuestionVerdict(File(Colour), new[] { "Grün — 緑" });
        Assert.Contains("Grün — 緑", v);
    }

    [Fact]
    public void An_approval_verdict_allows_with_nothing_else()
    {
        Assert.Equal("{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}}}",
            AskPrompts.PermissionVerdict(File(Bash), AskPrompts.Choice.Allow, null));
    }

    [Fact]
    public void Dont_ask_again_hands_back_the_offerable_suggestions_as_updatedPermissions_and_not_the_mode_change()
    {
        var v = AskPrompts.PermissionVerdict(File(Bash), AskPrompts.Choice.Always, null);
        using var d = JsonDocument.Parse(v);
        var dec = d.RootElement.GetProperty("hookSpecificOutput").GetProperty("decision");
        Assert.Equal("allow", dec.GetProperty("behavior").GetString());
        var perms = dec.GetProperty("updatedPermissions");
        Assert.Equal(1, perms.GetArrayLength());
        Assert.Equal("addDirectories", perms[0].GetProperty("type").GetString());
        Assert.DoesNotContain("setMode", v);
        Assert.DoesNotContain("acceptEdits", v);
    }

    [Fact]
    public void A_refusal_carries_the_note_or_the_fixed_text()
    {
        Assert.Equal("{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"deny\",\"message\":\"No, use a different name\"}}}",
            AskPrompts.PermissionVerdict(File(Bash), AskPrompts.Choice.Deny, "No, use a different name"));
        Assert.Contains("\"message\":\"Declined from Orbweaver.\"", AskPrompts.PermissionVerdict(File(Bash), AskPrompts.Choice.Deny, null));
        Assert.Contains("\"message\":\"Declined from Orbweaver.\"", AskPrompts.PermissionVerdict(File(Bash), AskPrompts.Choice.Deny, ""));
    }

    [Fact]
    public void Approving_a_plan_hands_back_its_input()
    {
        var f = File(Bash, edit: p => p.Replace("\"tool_name\":\"Bash\"", "\"tool_name\":\"ExitPlanMode\"")
            .Replace("\"command\":\"touch spike-allowed.txt\"", "\"plan\":\"Do it\""));
        var v = AskPrompts.PermissionVerdict(f, AskPrompts.Choice.Allow, null);
        using var d = JsonDocument.Parse(v);
        Assert.Equal("Do it", d.RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("updatedInput").GetProperty("plan").GetString());
    }

    [Fact]
    public void The_envelope_is_one_line_with_the_id_and_kind()
    {
        Assert.Equal("{\"v\":1,\"id\":\"abc\",\"kind\":\"withdrawn\"}", AskPrompts.Envelope("abc", "withdrawn"));
    }
}
