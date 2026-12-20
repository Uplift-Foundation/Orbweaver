using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-557: Claude Code 2.1.346 redrew the AskUserQuestion footer. A multi-select tab says
// "space to toggle · esc to cancel", the commit row "enter to confirm · esc to cancel", and every word is
// lowercase. The relay logged `no-prompt <id> no-dialog no-footer` and the phone got a bare "AskUserQuestion".
// The panes and transcript rows are real captures (Captures/cb557) at widths 100, 64 and 32.
public class AskForm2_1_346CaptureTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("cb557").FullName;
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch { } }

    private sealed class Sender : IPromptSender
    {
        public readonly List<string> Prompts = new();
        bool IPromptSender.Prompt(string r, string s, string p, string? push) { Prompts.Add(p); return true; }
        bool IPromptSender.PromptQuiet(string r, string s, string p) { Prompts.Add(p); return true; }
        void IPromptSender.ResolvedQuiet(string r, string s, string by) { }
        void IPromptSender.Resolved(string r, string s, string by, string? push) { }
        void IPromptSender.Refusal(string ph, string r, string s, string code) { }
        bool IPromptSender.PromptTo(string ph, string r, string s, string p) { Prompts.Add(p); return true; }
    }

    private static (PromptPipeline Pipeline, Sender Sent, List<string> Log) Pipeline(string? screen)
    {
        var sent = new Sender();
        var log = new List<string>();
        var p = new PromptPipeline(new PromptPipeline.Seams(_ => Task.FromResult(screen), (_, _) => Task.FromResult(true),
            (_, _) => Task.FromResult(true), () => DateTimeOffset.UtcNow, _ => Task.CompletedTask, log.Add), sent, "Test Mac");
        return (p, sent, log);
    }

    // A waiting local Claude session; its status file is the CB-508 capture's, pointed at this ticket's transcript.
    private static SessionStatus Waiting(string transcript)
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "HeadlessAskFormFooterFixtures", "status.json"));
        var st = JsonSerializer.Deserialize<SessionStatus>(json)!;
        st.TranscriptPath = Cb557Captures.PathOf(transcript);
        return st;
    }

    [Theory]
    [InlineData("↑/↓ to navigate · enter to select · esc to cancel")]
    [InlineData("↑/↓ to navigate · space to toggle · esc to cancel")]
    [InlineData("↑/↓ to navigate · ←/→ to switch · space to toggle · esc to cancel")]
    [InlineData("↑/↓ to navigate · ←/→ to switch · enter to select · esc to cancel")]
    [InlineData("↑/↓ to navigate · enter to confirm · esc to cancel")]
    [InlineData("←/→ to switch · space to toggle · esc to cancel")]
    [InlineData("space to toggle · esc to cancel")]
    [InlineData("↑/↓ to navigate · ←/→ to switch · Enter to select · Esc to cancel")]
    public void The_footers_2_1_346_draws_are_found(string footer) =>
        Assert.Equal(1, AskFormTranscript.FooterIndex(["text", footer]));

    [Fact]
    public void A_footer_wrapped_at_thirty_two_columns_is_found() =>
        Assert.Equal(1, AskFormTranscript.FooterIndex(["text", "space to toggle · esc to", "cancel"]));

    [Theory]
    [InlineData("↑/↓ to navigate · enter to select · esc to go back")]            // the MCP overlay, lowercase
    [InlineData("↑/↓ to navigate · ←/→ to switch · enter to select · Esc to go back")]
    [InlineData("space to toggle")]                                                // no esc to cancel behind it
    [InlineData("space to toggle · enter to go somewhere")]
    [InlineData("enter to confirm")]
    [InlineData("Enter to confirm · Esc to cancel")]                              // the trust-folder prompt
    [InlineData("↑/↓ to navigate · esc to cancel")]
    [InlineData("esc to cancel")]
    public void Negative_controls_are_not_the_footer(string footer) =>
        Assert.Equal(-1, AskFormTranscript.FooterIndex(["text", footer]));

    [Theory]
    [InlineData("↑/↓ to navigate · ←/→ to switch · space to toggle · esc to cancel", false)]
    [InlineData("←/→ to switch · ENTER TO CONFIRM · esc to cancel", false)]
    [InlineData("←/→ to switch · enter to select · esc to cancel", false)]
    [InlineData("←/→ to switch · Esc to cancel", true)]                            // a list's footer
    [InlineData("←/→ to switch · space to go", true)]
    public void A_switch_hint_is_a_list_unless_a_form_action_follows_it(string line, bool list) =>
        Assert.Equal(list, ChatTranscript.IsNavigatedList(new[] { line }));

    public static IEnumerable<object[]> Panes()
    {
        foreach (var w in new[] { 100, 64, 32 })
        {
            yield return new object[] { $"a-single-tab1-w{w}", 4 };
            yield return new object[] { $"b-multi-tab1-w{w}", 5 };
            yield return new object[] { $"c-two-tab1-w{w}", 5 };
            yield return new object[] { $"c-two-tab1-oncommit-w{w}", 5 };
            yield return new object[] { $"c-two-tab2-w{w}", 4 };
        }
    }

    [Theory]
    [MemberData(nameof(Panes))]
    public void Every_captured_form_tab_reads_as_a_form_with_its_options(string pane, int options)
    {
        var form = ChatTranscript.ParseAskForm(Cb557Captures.Screen(pane));
        Assert.NotNull(form);
        Assert.Equal(options, form!.Prompt.Options.Count);
    }

    // The single-select tab at 32 columns collapses its footer to "esc to cancel" alone, which every
    // dialog draws; it is not claimed as a form's footer (named in the PR as not covered).
    [Fact]
    public void The_thirty_two_column_single_select_footer_is_esc_to_cancel_alone() =>
        Assert.False(AskFormTranscript.HasFormFooter(Cb557Captures.Screen("a-single-tab1-w32")));

    [Theory]
    [InlineData("a-single-tab1", 100)]
    [InlineData("a-single-tab1", 64)]
    [InlineData("b-multi-tab1", 100)]
    [InlineData("b-multi-tab1", 64)]
    [InlineData("b-multi-tab1", 32)]
    [InlineData("c-two-tab1", 100)]
    [InlineData("c-two-tab1", 64)]
    [InlineData("c-two-tab1", 32)]
    [InlineData("c-two-tab1-oncommit", 100)]
    [InlineData("c-two-tab1-oncommit", 64)]
    [InlineData("c-two-tab2", 100)]
    [InlineData("c-two-tab2", 64)]
    [InlineData("c-two-tab3-submit", 100)]
    [InlineData("c-two-tab3-submit", 64)]
    public void The_captured_footer_is_in_reach(string form, int width) =>
        Assert.True(AskFormTranscript.HasFormFooter(Cb557Captures.Screen($"{form}-w{width}")));

    [Theory]
    [InlineData("c-two-tab1", 100)]
    [InlineData("c-two-tab1", 64)]
    [InlineData("c-two-tab1", 32)]
    [InlineData("c-two-tab1-oncommit", 64)]
    public async Task The_two_question_form_is_offered_to_the_phone_as_the_first_question(string form, int width)
    {
        var (p, sent, log) = Pipeline(Cb557Captures.Screen($"{form}-w{width}"));

        await p.OnScannedAsync([("s1", Waiting("c-two-tab1.jsonl"))]);

        var prompt = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement;
        Assert.Equal("prompt", prompt.GetProperty("t").GetString());
        Assert.Contains("Send what?", prompt.GetRawText());
        Assert.Equal(["1", "2", "3", "4"], prompt.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("key").GetString()));
        Assert.True(prompt.TryGetProperty("multi", out var multi) && multi.GetBoolean());
        Assert.False(prompt.TryGetProperty("text", out var text) && text.GetBoolean());
        Assert.DoesNotContain(log, l => l.StartsWith("no-prompt"));
    }

    [Fact]
    public async Task The_second_tab_of_the_two_question_form_is_offered_as_the_second_question()
    {
        var (p, sent, _) = Pipeline(Cb557Captures.Screen("c-two-tab2-w64"));

        await p.OnScannedAsync([("s1", Waiting("c-two-tab2.jsonl"))]);

        var raw = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement.GetRawText();
        Assert.Contains("Mail class?", raw);
        Assert.Contains("Express", raw);
    }

    [Fact]
    public async Task Negative_control_the_same_session_with_no_form_on_screen_mints_nothing()
    {
        var (p, sent, log) = Pipeline("⏺ Running…\n\n> \n");

        await p.OnScannedAsync([("s1", Waiting("c-two-tab1.jsonl"))]);

        Assert.Empty(sent.Prompts);
        Assert.Equal("no-prompt s1 no-dialog no-footer", Assert.Single(log, l => l.StartsWith("no-prompt")));
    }

    [Fact]
    public async Task Negative_control_the_mcp_overlay_is_still_not_a_form_even_with_a_pending_ask_call()
    {
        const string overlay = "  MCP servers\n\n  ❯ 1. alpha\n    2. beta\n\n  ↑/↓ to navigate · enter to select · esc to go back\n";
        var (p, sent, log) = Pipeline(overlay);

        await p.OnScannedAsync([("s1", Waiting("c-two-tab1.jsonl"))]);

        Assert.DoesNotContain(sent.Prompts, x => x.Contains("Send what?"));
        Assert.DoesNotContain(log, l => l.Contains("found"));
        Assert.False(AskFormTranscript.HasFormFooter(overlay));
    }

    // ---- the review tab (no "Review your answers" heading) ----

    [Theory]
    [InlineData(100)]
    [InlineData(64)]
    public void The_review_tab_reads_as_the_review_with_its_answers(int width)
    {
        var form = ChatTranscript.ParseAskForm(Cb557Captures.Screen($"c-two-tab3-submit-w{width}"));

        Assert.True(form!.IsReview);
        Assert.Equal("1", form.SubmitAnswersKey);
        Assert.Equal("2", form.CancelKey);
        Assert.Equal([("Send what", "Invoice, Report"), ("Mail class", "First")],
            form.Review!.Select(r => (r.Question, r.Answer)));
    }

    [Fact]
    public async Task The_review_tab_offers_only_Submit_answers_to_the_phone()
    {
        var (p, sent, _) = Pipeline(Cb557Captures.Screen("c-two-tab3-submit-w100"));

        await p.OnScannedAsync([("s1", Waiting("c-two-tab3-submit.jsonl"))]);

        var prompt = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement;
        Assert.Equal(["1"], prompt.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("key").GetString()));
        Assert.Contains("Submit answers", prompt.GetRawText());
        Assert.DoesNotContain("Cancel", prompt.GetRawText());
    }

    [Fact]
    public void Negative_control_two_options_of_another_name_are_not_a_review() =>
        Assert.Null(ChatTranscript.ParseAskForm("  Do it?\n  ❯ 1. Yes\n    2. No\n\n  esc to cancel\n"));

    // ---- QA batch 1 ----

    private static string[] KeyOptions(JsonElement prompt) =>
        prompt.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("key").GetString()!).ToArray();

    [Theory]
    [InlineData("b-multi-tab1", 100, true)]
    [InlineData("b-multi-tab1", 64, true)]
    [InlineData("b-multi-tab1", 32, true)]
    [InlineData("a-single-tab1", 100, false)]
    [InlineData("a-single-tab1", 64, false)]
    public async Task A_single_question_form_is_offered_as_a_question_with_its_option_keys(string form, int width, bool multi)
    {
        var (p, sent, log) = Pipeline(Cb557Captures.Screen($"{form}-w{width}"));

        await p.OnScannedAsync([("s1", Waiting(form + ".jsonl"))]);

        var prompt = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement;
        Assert.Equal("question", prompt.GetProperty("kind").GetString());
        Assert.Equal(multi ? ["1", "2", "3", "4"] : ["1", "2", "3"], KeyOptions(prompt));   // never "Type something else"
        Assert.Equal(multi, prompt.TryGetProperty("multi", out var m) && m.GetBoolean());
        Assert.DoesNotContain(log, l => l.StartsWith("no-prompt"));
    }

    [Fact]
    public async Task The_review_tab_is_never_a_bare_tool_name()
    {
        var (p, sent, _) = Pipeline(Cb557Captures.Screen("c-two-tab3-submit-w64"));

        await p.OnScannedAsync([("s1", Waiting("c-two-tab3-submit.jsonl"))]);

        var prompt = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement;
        Assert.Equal("question", prompt.GetProperty("kind").GetString());
        Assert.Equal(["1"], KeyOptions(prompt));
    }

    // The commit row glued onto "Type something else" at 32 columns, where the row has no line of its own.
    [Theory]
    [InlineData("b-multi-tab1-w32", "Submit")]
    [InlineData("c-two-tab1-w32", "Next")]
    public void A_commit_row_glued_to_the_free_text_label_is_the_commit_row_and_not_its_label(string pane, string row)
    {
        var screen = Cb557Captures.Screen(pane);
        var form = ChatTranscript.ParseAskForm(screen)!;

        Assert.True(form.HasSubmitRow);
        Assert.Equal("Type something else", form.Prompt.Options[^1].Label);
        // The pane really draws it as one label, so the arm is reached by a capture.
        Assert.EndsWith($"Type something else {row}", ChatTranscript.ParseDialog(screen)!.Options[^1].Label, StringComparison.Ordinal);
    }

    [Fact]
    public void A_free_text_label_that_merely_ends_in_Next_on_a_single_select_is_left_alone()
    {
        var screen = Cb557Captures.Screen("a-single-tab1-w100").Replace("Type something else", "Type something else Next");
        var form = ChatTranscript.ParseAskForm(screen)!;

        Assert.False(form.HasSubmitRow);
        Assert.Equal("Type something else Next", form.Prompt.Options[^1].Label);
    }

    [Fact]
    public void The_row_under_the_last_option_is_the_commit_row_only_when_it_is_Submit_or_Next()
    {
        var screen = Cb557Captures.Screen("b-multi-tab1-w100");

        Assert.True(ChatTranscript.ParseAskForm(screen)!.HasSubmitRow);
        Assert.False(ChatTranscript.ParseAskForm(screen.Replace("       Submit", "       Something"))!.HasSubmitRow);
        Assert.False(ChatTranscript.ParseAskForm(screen.Replace("       Submit\n", ""))!.HasSubmitRow);
    }

    // IsBottomBorder: a pane too narrow for the session's name leaves the last row a pure rule, under the
    // lowercase footer. It is the border, not an input box, so the form still reads.
    [Theory]
    [InlineData("c-two-tab1-w100")]
    [InlineData("c-two-tab1-oncommit-w100")]
    [InlineData("b-multi-tab1-w100")]
    public void A_pure_rule_last_under_a_lowercase_footer_is_the_border(string pane)
    {
        var lines = Cb557Captures.Screen(pane).TrimEnd().Split('\n');
        lines[^1] = new string('─', 100);

        Assert.NotNull(ChatTranscript.ParseAskForm(string.Join("\n", lines)));
    }

    [Fact]
    public void Negative_control_a_pure_rule_last_with_no_footer_above_it_is_not_a_border()
    {
        var lines = Cb557Captures.Screen("c-two-tab1-w100").TrimEnd().Split('\n').ToList();
        lines.RemoveAt(lines.Count - 2);                    // the footer
        lines[^1] = new string('─', 100);

        Assert.Null(ChatTranscript.ParseAskForm(string.Join("\n", lines)));
    }

    // A row between the tab bar and the options that is not an answer (wrapped text) is not a review row.
    [Fact]
    public void A_row_above_the_review_options_that_is_not_an_answer_is_skipped()
    {
        var lines = Cb557Captures.Screen("c-two-tab3-submit-w100").Split('\n').ToList();
        var bar = lines.FindIndex(l => l.TrimStart().StartsWith("Ask  Send what"));
        lines.Insert(bar + 1, "  Review before you send");
        var form = ChatTranscript.ParseAskForm(string.Join("\n", lines))!;

        Assert.True(form.IsReview);
        Assert.Equal(2, form.Review!.Count);
    }

    // CB-558: the headingless review's preview carries the answers, not a raw screen row.
    [Theory]
    [InlineData(100)]
    [InlineData(64)]
    [InlineData(32)]
    public async Task The_review_preview_holds_the_answers_and_no_raw_row(int width)
    {
        var (p, sent, _) = Pipeline(Cb557Captures.Screen($"c-two-tab3-submit-w{width}"));

        await p.OnScannedAsync([("s1", Waiting("c-two-tab3-submit.jsonl"))]);

        var prompt = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement;
        var preview = prompt.GetProperty("preview").GetString()!;
        Assert.Contains("\u25cf Send what \u2192 Invoice, Report", preview);
        Assert.Contains("\u25cf Mail class \u2192 First", preview);
        Assert.DoesNotContain("Mail class:", preview);
        Assert.DoesNotContain("Send what:", preview);
        Assert.True(preview.IndexOf("Send what") < preview.IndexOf("Mail class"));
    }

    // Negative control: a review that has its heading is untouched by the CB-558 fix. The screen is the
    // unedited Claude Code 2.1.319 capture in TranscriptTests/AskFormFixtures.SubmitTab, not a hand-written one;
    // there the heading is followed by "Ready to submit your answers?", which leads the title, then the rows.
    [Fact]
    public void A_review_with_its_heading_keeps_its_preview()
    {
        var form = ChatTranscript.ParseAskForm(AskFormFixtures.SubmitTab)!;
        var title = AskFormView.TitleOf(form);

        Assert.True(form.IsReview);
        Assert.StartsWith("Ready to submit your answers?", title);
        Assert.Contains("\u25cf Pick a color \u2192 my own answer", title);
        Assert.Contains("\u25cf Pick toppings \u2192 Cheese, Ham, Olives", title);
    }
}
