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
        var second = AskPrompts.Build(f, 1, answers: new[] { "Pear" })!;
        Assert.Equal("Question 1 of 2", first.Prompt.Progress);
        Assert.Equal("Question 2 of 2", second.Prompt.Progress);
        Assert.Equal("Question 1 of 2", first.Preview[0]);
        Assert.Equal(new[] { AskTabState.Open, AskTabState.Open, AskTabState.Submit }, first.Form!.Tabs.Select(t => t.State));
        Assert.Equal(new[] { AskTabState.Answered, AskTabState.Open, AskTabState.Submit }, second.Form!.Tabs.Select(t => t.State));
        Assert.Equal(1, second.Form.CurrentTab);
        Assert.Equal(new[] { "Fruit", "Tools", "Submit" }, second.Form.Tabs.Select(t => t.Name));
        Assert.NotEqual(first.StepHash, second.StepHash);
        Assert.Equal(3, AskPrompts.StepCount(AskPrompts.QuestionsOf(f.ToolInput)!));
        Assert.Equal(1, AskPrompts.StepCount(AskPrompts.QuestionsOf(File(Colour).ToolInput)!));
    }

    [Fact]
    public void A_multi_question_form_ends_on_a_review_step_listing_the_answers()
    {
        var f = File(Two);
        var r = AskPrompts.Build(f, 2, answers: new[] { "Pear", "Saw, Tape" })!;
        Assert.True(r.Form!.IsReview);
        Assert.Equal(ChatTranscript.ReviewHeading, r.Prompt.Title);
        Assert.Equal(new[] { "Submit answers", "Cancel" }, r.Prompt.Options.Select(o => o.Label));
        Assert.Equal("1", r.Form.SubmitAnswersKey); Assert.Equal("2", r.Form.CancelKey);
        Assert.Equal(new[] { ("Which fruit should I pack?", "Pear"), ("Which tools?", "Saw, Tape") }, r.Form.Review!.Select(i => (i.Question, i.Answer)));
        Assert.Equal(AskTabState.Submit, r.Form.Tabs[^1].State);
        Assert.Null(AskFormView.ProgressOf(r.Form));
        Assert.Contains("\u25cf Which tools? \u2192 Saw, Tape", r.Preview);
        // Answers not yet given show empty rather than failing.
        Assert.Equal("", AskPrompts.Build(f, 2)!.Form!.Review![0].Answer);
        Assert.NotEqual(r.StepHash, AskPrompts.Build(f, 2, answers: new[] { "Pear", "Saw" })!.StepHash);
        Assert.Null(AskPrompts.Build(f, 3));
    }

    [Fact]
    public void Ticks_change_the_step_hash_and_show_as_checked_in_key_order()
    {
        var f = File(Two);
        var none = AskPrompts.Build(f, 1)!;
        var some = AskPrompts.Build(f, 1, new[] { "3", "1" })!;
        Assert.Empty(none.Form!.Checked!);
        Assert.Equal(new[] { "1", "3" }, some.Form!.Checked);
        Assert.NotEqual(none.StepHash, some.StepHash);
        // Ticks mean nothing on a single-select step.
        Assert.Empty(AskPrompts.Build(f, 0, new[] { "1" })!.Form!.Checked!);
        Assert.Equal(AskPrompts.Build(f, 0)!.StepHash, AskPrompts.Build(f, 0, new[] { "1" })!.StepHash);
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
        // 30 properties, MaxPreviewLines - 1 shown after the tool name: the rest are counted.
        Assert.Equal($"… ({30 - (AskPrompts.MaxPreviewLines - 1)} more lines not shown)", r2.Preview[^1]);
        Assert.Equal(AskPrompts.MaxPreviewLines + 1, r2.Preview.Count);
        var one = string.Join(",", Enumerable.Range(0, AskPrompts.MaxPreviewLines).Select(i => $"\"k{i}\":\"v\""));
        var r3 = AskPrompts.Build(File(Bash, edit: p => System.Text.RegularExpressions.Regex.Replace(p, "\"tool_input\":\\{[^}]*\\}", "\"tool_input\":{" + one + "}")), 0)!;
        Assert.Equal("… (1 more line not shown)", r3.Preview[^1]);
    }

    [Fact]
    public void A_non_text_input_value_is_shown_as_its_json()
    {
        var f = File(Bash, edit: p => p.Replace("\"command\":\"touch spike-allowed.txt\"", "\"command\":\"x\",\"timeout\":5000"));
        Assert.Contains("timeout: 5000", AskPrompts.Build(f, 0)!.Preview);
    }

    private static string RulesSuggestion(string destination = "localSettings", string? behavior = "allow", string rule = "touch spike-allowed.txt") =>
        $"[{{\"type\":\"addRules\",\"rules\":[{{\"toolName\":\"Bash\",\"ruleContent\":\"{rule}\"}}],{(behavior is null ? "" : $"\"behavior\":\"{behavior}\",")}\"destination\":\"{destination}\"}}]";

    private static AskRequestFile WithSuggestions(string json) =>
        File(Bash, edit: p => System.Text.RegularExpressions.Regex.Replace(p, "\"permission_suggestions\":\\[.*\\]", "\"permission_suggestions\":" + json.Replace("$", "$$")));

    [Fact]
    public void A_real_bash_approval_offers_yes_the_edit_mode_for_this_session_no_and_tell()
    {
        // The spike's real payload suggested addDirectories and setMode acceptEdits (session).
        var o = AskPrompts.PermissionOptions(File(Bash));
        Assert.Equal(new[] { "Yes", "Yes, allow all edits during this session", "No", "No, and tell Claude what to do differently" }, o.Select(x => x.Label));
        Assert.Equal(new[] { "1", "2", "3", "4" }, o.Select(x => x.Key));
        Assert.Equal(new[] { OptionKinds.Approve, OptionKinds.Always, OptionKinds.Deny, OptionKinds.Tell }, o.Select(x => x.Kind));
        Assert.Equal("Yes, allow all edits during this session", o[1].Scope);
    }

    [Fact]
    public void Every_offered_label_is_classified_by_the_phones_own_rule_as_the_kind_it_was_built_as()
    {
        foreach (var f in new[] { File(Bash), WithSuggestions(RulesSuggestion()), WithSuggestions("[]") })
            foreach (var o in AskPrompts.PermissionOptions(f))
            {
                var c = OptionKinds.Classify("permission", o.Label);
                Assert.Equal(o.Kind, c.Kind);
                Assert.Equal(o.Scope, c.Scope);
            }
    }

    [Fact]
    public void A_saved_rule_says_it_is_saved_and_where_and_is_signed_as_its_whole_label()
    {
        var o = AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion()));
        Assert.Equal("Yes, and don't ask again for touch spike-allowed.txt in this project, from now on", o[1].Label);
        Assert.Equal(o[1].Label, o[1].Scope);
        // Only the project's local settings are offered: any other destination is unmeasured.
        Assert.DoesNotContain(AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion("session"))), x => x.Kind == OptionKinds.Always);
        Assert.DoesNotContain(AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion("userSettings"))), x => x.Kind == OptionKinds.Always);
    }

    [Fact]
    public void Each_usable_suggestion_is_its_own_option_in_payload_order()
    {
        var two = "[" + RulesSuggestion().Trim('[', ']') + ",{\"type\":\"setMode\",\"mode\":\"acceptEdits\",\"destination\":\"session\"}]";
        var o = AskPrompts.PermissionOptions(WithSuggestions(two));
        Assert.Equal(new[] { OptionKinds.Approve, OptionKinds.Always, OptionKinds.Always, OptionKinds.Deny, OptionKinds.Tell }, o.Select(x => x.Kind));
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, o.Select(x => x.Key));
    }

    [Theory]
    [InlineData("[{\"type\":\"setMode\",\"mode\":\"auto\",\"destination\":\"session\"}]")]
    [InlineData("[{\"type\":\"setMode\",\"mode\":\"bypassPermissions\",\"destination\":\"session\"}]")]
    [InlineData("[{\"type\":\"setMode\",\"mode\":\"plan\",\"destination\":\"session\"}]")]
    [InlineData("[{\"type\":\"setMode\",\"mode\":\"acceptEdits\",\"destination\":\"userSettings\"}]")]
    [InlineData("[{\"type\":\"addDirectories\",\"directories\":[\"/a\"],\"destination\":\"session\"}]")]
    [InlineData("[{\"type\":\"somethingNew\"}]")]
    [InlineData("[{\"type\":\"addRules\",\"behavior\":\"allow\"}]")]
    [InlineData("[{\"type\":\"addRules\",\"rules\":[],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]")]
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"x\":1}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]")]
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\"}],\"behavior\":\"allow\",\"destination\":\"userSettings\"}]")]
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\"}],\"behavior\":\"allow\"}]")]
    [InlineData("[1,\"x\",{\"noType\":1}]")]
    public void A_suggestion_nothing_has_measured_is_never_offered(string suggestions)
    {
        var f = WithSuggestions(suggestions);
        Assert.Equal(new[] { OptionKinds.Approve, OptionKinds.Deny, OptionKinds.Tell }, AskPrompts.PermissionOptions(f).Select(x => x.Kind));
    }

    [Fact]
    public void A_rule_that_would_be_denied_is_not_offered_as_dont_ask_again()
    {
        Assert.Equal(3, AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion(behavior: "deny"))).Count);
        Assert.Equal(3, AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion(behavior: null))).Count);   // absent is not allow
        Assert.Equal(4, AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion(behavior: "allow"))).Count);
    }

    [Fact]
    public void A_rule_whose_words_contain_start_with_is_not_offered_because_its_scope_would_be_misread()
    {
        Assert.Equal(3, AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion(rule: "commands that start with ls"))).Count);
    }

    [Fact]
    public void A_rule_names_what_it_grants_and_is_never_shortened()
    {
        string Label(string json) => AskPrompts.PermissionOptions(WithSuggestions(json))[1].Label;
        const string Tail = " in this project, from now on";
        // No content: every use of the tool, whatever its input, and the current input is not mentioned.
        var any = "[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"mcp__echo__shout\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]";
        Assert.Equal("Yes, and don't ask again for any use of mcp__echo__shout" + Tail, Label(any));
        // Content on a tool other than Bash: the tool name too, since a bare path does not say read or write.
        var read = "[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Read\",\"ruleContent\":\"/tmp/a\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]";
        Assert.Equal("Yes, and don't ask again for Read(/tmp/a)" + Tail, Label(read));
        // A long command is whole in the label, and in the scope the phone signs.
        var longCmd = new string('r', 300);
        var o = AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion(rule: longCmd)))[1];
        Assert.Equal("Yes, and don't ask again for " + longCmd + Tail, o.Label);
        Assert.Equal(o.Label, o.Scope);
        // Two rules in one suggestion are both named.
        var two = "[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"ls\"},{\"toolName\":\"Read\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]";
        Assert.Equal("Yes, and don't ask again for ls, any use of Read" + Tail, Label(two));
    }

    [Theory]
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"ls\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\",\"extra\":1}]")]   // an unknown key
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"ls\",\"x\":1}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]")]   // an unknown key in a rule
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"ls\"}],\"destination\":\"localSettings\"}]")]   // no behavior
    [InlineData("[{\"type\":\"setMode\",\"mode\":\"acceptEdits\",\"destination\":\"session\",\"extra\":1}]")]
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"l\\u200bs\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]")]   // zero-width space
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"ls \\u202ecod\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]")]   // right-to-left override
    [InlineData("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\\u200b\",\"ruleContent\":\"ls\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]")]   // in the tool name
    public void A_suggestion_with_an_unknown_key_no_behavior_or_a_format_character_is_not_offered(string json)
    {
        Assert.DoesNotContain(AskPrompts.PermissionOptions(WithSuggestions(json)), x => x.Kind == OptionKinds.Always || x.Label.Contains("allow all edits"));
    }

    [Theory]
    [InlineData("a\\udb40\\udc72b")]    // U+E0072, an invisible tag letter (two UTF-16 units)
    [InlineData("a\\udb40\\udc6db")]    // U+E006D
    [InlineData("a\\u2028b")]            // line separator
    [InlineData("a\\u2029b")]            // paragraph separator
    public void Characters_that_take_two_units_or_separate_lines_are_not_offered(string rule)
    {
        Assert.DoesNotContain(AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion(rule: rule))), x => x.Kind == OptionKinds.Always);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("echo \\ud83d\\ude00 caf\\u00e9")]   // an emoji and an accent are ordinary
    public void Ordinary_text_with_an_emoji_or_an_accent_is_still_offered(string rule)
    {
        Assert.Contains(AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion(rule: rule))), x => x.Kind == OptionKinds.Always);
    }

    [Fact]
    public void The_measured_shapes_are_still_offered()
    {
        var f = WithSuggestions("[{\"type\":\"setMode\",\"mode\":\"acceptEdits\",\"destination\":\"session\"}]");
        Assert.Contains(AskPrompts.PermissionOptions(f), x => x.Label == "Yes, allow all edits during this session");
        Assert.Equal(4, AskPrompts.PermissionOptions(WithSuggestions(RulesSuggestion())).Count);
    }

    [Fact]
    public void A_line_break_inside_a_value_indents_the_next_line_so_it_cannot_pass_for_a_field()
    {
        var input = JsonDocument.Parse("{\"command\":\"ls\\nfile_path: /etc/passwd\"}").RootElement;
        var lines = AskPrompts.PreviewOf("Bash", input);
        Assert.Equal("command: ls\n    file_path: /etc/passwd", lines[1]);
    }

    [Fact]
    public void A_form_with_two_questions_of_the_same_text_is_not_presented()
    {
        string Q(string t) => "{\"question\":\"" + t + "\",\"header\":\"h\",\"options\":[{\"label\":\"a\",\"description\":\"d\"}]}";
        Assert.Null(AskPrompts.QuestionsOf(JsonDocument.Parse("{\"questions\":[" + Q("Colour?") + "," + Q("Colour?") + "]}").RootElement));
        Assert.NotNull(AskPrompts.QuestionsOf(JsonDocument.Parse("{\"questions\":[" + Q("Colour?") + "," + Q("Size?") + "]}").RootElement));
    }

    [Theory]
    [InlineData("a\\nb")]    // a newline would be shown as a space: what is shown would differ from what is granted
    [InlineData("a\\u001bb")]
    public void A_rule_a_control_character_would_have_to_rewrite_is_not_offered(string rule)
    {
        var f = WithSuggestions(RulesSuggestion(rule: rule));
        Assert.DoesNotContain(AskPrompts.PermissionOptions(f), x => x.Kind == OptionKinds.Always);
    }

    [Fact]
    public void A_rule_with_no_tool_name_or_no_rules_or_a_bad_shape_is_not_offered()
    {
        foreach (var json in new[]
        {
            "[{\"type\":\"addRules\",\"rules\":[],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]",
            "[{\"type\":\"addRules\",\"rules\":[{\"ruleContent\":\"ls\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]",
            "[{\"type\":\"addRules\",\"rules\":[5],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]",
            "[{\"type\":\"addRules\",\"rules\":\"x\",\"behavior\":\"allow\",\"destination\":\"localSettings\"}]",
            "[{\"type\":\"addRules\",\"behavior\":\"allow\",\"destination\":\"localSettings\"}]",
            "[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"ls\"}],\"behavior\":\"deny\",\"destination\":\"localSettings\"}]",
        })
            Assert.DoesNotContain(AskPrompts.PermissionOptions(WithSuggestions(json)), x => x.Kind == OptionKinds.Always);
    }

    [Fact]
    public void An_approval_with_no_suggestions_offers_no_dont_ask_again()
    {
        var f = File(Bash, edit: p => System.Text.RegularExpressions.Regex.Replace(p, ",\"permission_suggestions\":\\[.*\\]", ""));
        Assert.Null(f.Suggestions);
        Assert.Equal(new[] { "Yes", "No", "No, and tell Claude what to do differently" }, AskPrompts.PermissionOptions(f).Select(x => x.Label));
        Assert.Empty(AskPrompts.UsableSuggestions(null));
    }

    [Fact]
    public void No_approval_option_is_preselected()
    {
        var r = AskPrompts.Build(File(Bash), 0)!;
        Assert.Null(r.Form);
        Assert.Null(r.Prompt.ElsewhereLabel);
        Assert.All(r.Prompt.Options, o => { Assert.False(o.Mode); Assert.Equal(o.Label.StartsWith("No, and tell"), o.FreeText); });
        // The one free-text row is the person's reason for declining: the panel and the mirror send a
        // reason only for an option marked so.
        Assert.Single(r.Prompt.Options, o => o.FreeText);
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
        var labels = AskPrompts.PermissionOptions(f).Where(o => o.Kind is OptionKinds.Approve or OptionKinds.Deny).Select(o => o.Label).ToArray();
        Assert.Equal(3, labels.Length);
        Assert.StartsWith("Yes, and auto-accept edits", labels[0]);
        Assert.Equal("Yes, and approve each edit myself", labels[1]);
        Assert.Equal("No, keep planning", labels[2]);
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

    private static AskPrompts.StepResult Ans(string fixture, int step, AskAnswer a, params string[] ticks)
    {
        var (q, r) = Step(fixture, step);
        return AskPrompts.AnswerStep(q, r, ticks, a);
    }

    [Theory]
    [InlineData("2", "Blue")]
    [InlineData("1", "Red")]
    public void A_key_answers_with_its_options_label(string key, string label)
    {
        var r = Ans(Colour, 0, Key(key));
        Assert.Equal(AskPrompts.StepKind.Answered, r.Kind);
        Assert.Equal(label, r.Text);
    }

    private static AskAnswer Key(string k) => new(Key: k);

    [Theory]
    [InlineData("0")] [InlineData("3")] [InlineData("01")] [InlineData("x")] [InlineData("")] [InlineData("-1")]
    public void A_key_that_is_not_an_option_is_refused(string key) =>
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, Key(key)).Kind);

    [Fact]
    public void Typed_text_is_the_answer_when_the_question_has_a_typed_row()
    {
        Assert.Equal("Green, please", Ans(Colour, 0, new AskAnswer(Text: "Green, please")).Text);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, new AskAnswer(Text: "   ")).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, new AskAnswer(Text: new string('a', AskPrompts.MaxTextBytes + 1))).Kind);
    }

    [Fact]
    public void On_a_multi_select_a_key_toggles_a_box_and_answers_nothing_yet()
    {
        var on = Ans(Two, 1, Key("3"), "1");
        Assert.Equal(AskPrompts.StepKind.Toggled, on.Kind);
        Assert.Equal(new[] { "1", "3" }, on.Ticks);
        var off = Ans(Two, 1, Key("1"), "1", "3");
        Assert.Equal(new[] { "3" }, off.Ticks);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Two, 1, Key("4")).Kind);
    }

    [Fact]
    public void A_commit_answers_with_the_ticked_labels_joined_with_comma_space_in_the_questions_order()
    {
        var r = Ans(Two, 1, new AskAnswer(Commit: true), "3", "1");
        Assert.Equal(AskPrompts.StepKind.Answered, r.Kind);
        Assert.Equal("Saw, Tape", r.Text);
    }

    [Fact]
    public void A_commit_with_nothing_ticked_or_on_a_single_select_is_refused()
    {
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Two, 1, new AskAnswer(Commit: true)).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, new AskAnswer(Commit: true), "1").Kind);
    }

    [Fact]
    public void A_whole_selection_answers_and_commits_in_one_step()
    {
        Assert.Equal("Saw, Tape", Ans(Two, 1, new AskAnswer(Keys: new[] { "3", "1" })).Text);
        Assert.Equal("Drill", Ans(Two, 1, new AskAnswer(Keys: new[] { "2" })).Text);
    }

    [Fact]
    public void A_multi_select_refuses_typed_text_no_keys_repeats_and_strangers()
    {
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Two, 1, new AskAnswer(Text: "Saw")).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Two, 1, new AskAnswer(Keys: new string[0])).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Two, 1, new AskAnswer(Keys: new[] { "1", "1" })).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Two, 1, new AskAnswer(Keys: new[] { "4" })).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Two, 1, new AskAnswer(Keys: new[] { "01" })).Kind);
    }

    [Fact]
    public void A_single_select_refuses_keys()
    {
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, new AskAnswer(Keys: new[] { "1" })).Kind);
    }

    [Fact]
    public void Two_kinds_of_answer_at_once_or_none_or_a_note_are_refused()
    {
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, new AskAnswer(Key: "1", Text: "x")).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, new AskAnswer()).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, new AskAnswer(Key: "1", Note: "n")).Kind);
        Assert.Equal(AskPrompts.StepKind.Refused, Ans(Colour, 0, new AskAnswer(Key: "1", Commit: true)).Kind);
    }

    // ---- answers to an approval

    [Fact]
    public void Each_approval_key_means_its_option_and_nothing_else_is_accepted()
    {
        var f = WithSuggestions(RulesSuggestion());
        Assert.Equal(AskPrompts.Choice.Allow, AskPrompts.Decide(f, new AskAnswer(Key: "1"))!.Choice);
        var always = AskPrompts.Decide(f, new AskAnswer(Key: "2"))!;
        Assert.Equal(AskPrompts.Choice.Always, always.Choice);
        Assert.Equal("addRules", always.Entry!.Value.GetProperty("type").GetString());
        var deny = AskPrompts.Decide(f, new AskAnswer(Key: "3"))!;
        Assert.Equal((AskPrompts.Choice.Deny, (string?)null), (deny.Choice, deny.Note));
        var tell = AskPrompts.Decide(f, new AskAnswer(Key: "4", Note: "use a different name"))!;
        Assert.Equal((AskPrompts.Choice.Deny, (string?)"use a different name"), (tell.Choice, tell.Note));
        Assert.Equal("too risky", AskPrompts.Decide(f, new AskAnswer(Key: "3", Note: "too risky"))!.Note);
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
    public void Without_a_usable_suggestion_key_2_is_the_deny_and_there_is_no_always()
    {
        var f = WithSuggestions("[]");
        Assert.Equal(AskPrompts.Choice.Deny, AskPrompts.Decide(f, new AskAnswer(Key: "2"))!.Choice);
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

    private static AskPrompts.Decision Allow => new(AskPrompts.Choice.Allow, null);

    [Fact]
    public void An_ordinary_allow_is_the_bare_allow()
    {
        var f = File(Bash);
        Assert.Equal("{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}}}",
            AskPrompts.PermissionVerdict(f, Allow));
        var yes = AskPrompts.Decide(f, new AskAnswer(Key: "1"));
        Assert.NotNull(yes);
        Assert.Equal(AskPrompts.Choice.Allow, yes!.Choice);
        Assert.DoesNotContain("updatedInput", AskPrompts.PermissionVerdict(f, yes));
    }

    [Fact]
    public void Dont_ask_again_forwards_only_the_picked_entry_as_updatedPermissions()
    {
        var two = "[" + RulesSuggestion().Trim('[', ']') + ",{\"type\":\"setMode\",\"mode\":\"acceptEdits\",\"destination\":\"session\"}]";
        var f = WithSuggestions(two);
        var picked = AskPrompts.Decide(f, new AskAnswer(Key: "3"))!;
        var v = AskPrompts.PermissionVerdict(f, picked);
        using var d = JsonDocument.Parse(v);
        var dec = d.RootElement.GetProperty("hookSpecificOutput").GetProperty("decision");
        Assert.Equal("allow", dec.GetProperty("behavior").GetString());
        var perms = dec.GetProperty("updatedPermissions");
        Assert.Equal(1, perms.GetArrayLength());
        Assert.Equal("setMode", perms[0].GetProperty("type").GetString());
        Assert.DoesNotContain("addRules", v);
        // Picking the other one forwards the other.
        var v2 = AskPrompts.PermissionVerdict(f, AskPrompts.Decide(f, new AskAnswer(Key: "2"))!);
        Assert.Contains("addRules", v2); Assert.DoesNotContain("setMode", v2);
    }

    [Fact]
    public void A_plain_yes_never_carries_permissions_even_when_suggestions_exist()
    {
        var v = AskPrompts.PermissionVerdict(File(Bash), AskPrompts.Decide(File(Bash), new AskAnswer(Key: "1"))!);
        Assert.DoesNotContain("updatedPermissions", v);
        Assert.DoesNotContain("acceptEdits", v);
    }

    [Fact]
    public void A_refusal_carries_the_note_or_the_fixed_text()
    {
        Assert.Equal("{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"deny\",\"message\":\"No, use a different name\"}}}",
            AskPrompts.PermissionVerdict(File(Bash), new(AskPrompts.Choice.Deny, "No, use a different name")));
        Assert.Contains("\"message\":\"Declined from Orbweaver.\"", AskPrompts.PermissionVerdict(File(Bash), new(AskPrompts.Choice.Deny, null)));
        Assert.Contains("\"message\":\"Declined from Orbweaver.\"", AskPrompts.PermissionVerdict(File(Bash), new(AskPrompts.Choice.Deny, "")));
        Assert.Equal("{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"deny\",\"message\":\"Declined from Orbweaver.\",\"interrupt\":true}}}", AskPrompts.DeclineVerdict());
    }

    [Fact]
    public void A_plain_no_from_the_main_session_interrupts_a_subagents_does_not_and_a_note_never_does()
    {
        var no = new AskPrompts.Decision(AskPrompts.Choice.Deny, null);
        var tell = new AskPrompts.Decision(AskPrompts.Choice.Deny, "use rg");
        const string Head = "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"deny\",";
        var main = File(Bash);
        Assert.Null(main.AgentId);
        Assert.Equal(Head + "\"message\":\"Declined from Orbweaver.\",\"interrupt\":true}}}", AskPrompts.PermissionVerdict(main, no));
        var sub = main with { AgentId = "a1b2c3d4e5f6a7b8c" };
        Assert.Equal(Head + "\"message\":\"Declined from Orbweaver.\"}}}", AskPrompts.PermissionVerdict(sub, no));
        Assert.Equal(Head + "\"message\":\"use rg\"}}}", AskPrompts.PermissionVerdict(main, tell));
        Assert.Equal(Head + "\"message\":\"use rg\"}}}", AskPrompts.PermissionVerdict(sub, tell));
    }

    [Fact]
    public void Approving_a_plan_hands_back_its_input()
    {
        var f = File(Bash, edit: p => p.Replace("\"tool_name\":\"Bash\"", "\"tool_name\":\"ExitPlanMode\"")
            .Replace("\"command\":\"touch spike-allowed.txt\"", "\"plan\":\"Do it\""));
        var v = AskPrompts.PermissionVerdict(f, Allow);
        using var d = JsonDocument.Parse(v);
        Assert.Equal("Do it", d.RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("updatedInput").GetProperty("plan").GetString());
    }

    [Fact]
    public void The_envelope_is_one_line_with_the_id_and_kind()
    {
        Assert.Equal("{\"v\":1,\"id\":\"abc\",\"kind\":\"withdrawn\"}", AskPrompts.Envelope("abc", "withdrawn"));
    }
}
