using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-508 round 2: on Claude Code 2.1.339 a multi-question AskUserQuestion form draws its footer as
// "↑/↓ to navigate · ←/→ to switch · Enter to select · Esc to cancel". The pipeline looked for a footer
// that starts "Enter to select", so a locked headless desk logged `no-prompt <id> no-dialog no-footer` and
// never offered the form. The pane and status file are the real capture (Fixtures/headless-ask-form-footer-cb508);
// the transcript is written here from the four questions the session was asked to put, because the capture holds
// no transcript file (only the pane and status are the unedited capture).
public class HeadlessAskFormFooterCaptureTests : IDisposable
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "HeadlessAskFormFooterFixtures");
    private readonly string _tmp = Directory.CreateTempSubdirectory("cb508footer").FullName;

    public void Dispose() { try { Directory.Delete(_tmp, true); } catch { } }

    private static string Read(string name)
    {
        var path = Path.Combine(Dir, name);
        Assert.True(File.Exists(path), $"CB-508 capture missing: {name}");
        return File.ReadAllText(path).Replace("\r\n", "\n");
    }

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

    private SessionStatus Captured()
    {
        var st = JsonSerializer.Deserialize<SessionStatus>(Read("status.json"))!;
        static object Q(string q, string h, params string[] labels) =>
            new { question = q, header = h, multiSelect = false, options = labels.Select(l => new { label = l, description = l }).ToArray() };
        var input = new { questions = new[] { Q("Which backend should be used?", "Backend", "Claude", "Codex", "Local"),
            Q("Allow NSFW?", "NSFW", "Yes", "No"), Q("Include a GIF?", "GIF", "Yes", "No"), Q("Which voice?", "Voice", "Warm", "Neutral", "Bright") } };
        var row = JsonSerializer.Serialize(new { message = new { content = new object[] { new { type = "tool_use", id = "t1", name = "AskUserQuestion", input } } } });
        st.TranscriptPath = Path.Combine(_tmp, "session.jsonl");
        File.WriteAllText(st.TranscriptPath, row + "\n");
        return st;
    }

    [Fact]
    public void The_captured_pane_ends_with_the_navigate_first_footer_and_has_it_in_reach()
    {
        var pane = Read("pane.txt");
        Assert.Contains("↑/↓ to navigate · ←/→ to switch · Enter to select · Esc to cancel", pane);
        Assert.True(AskFormTranscript.HasFormFooter(pane));
    }

    [Fact]
    public async Task The_captured_four_question_form_is_offered_to_the_phone_as_a_question()
    {
        var (p, sent, log) = Pipeline(Read("pane.txt"));

        await p.OnScannedAsync([("s1", Captured())]);

        var prompt = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement;
        Assert.Equal("prompt", prompt.GetProperty("t").GetString());
        Assert.DoesNotContain(log, l => l.StartsWith("no-prompt"));
    }

    [Fact]
    public async Task Negative_control_the_same_session_with_no_form_on_screen_mints_nothing()
    {
        var (p, sent, log) = Pipeline("⏺ Running…\n\n> \n");

        await p.OnScannedAsync([("s1", Captured())]);

        Assert.Empty(sent.Prompts);
        Assert.Equal("no-prompt s1 no-dialog no-footer", Assert.Single(log, l => l.StartsWith("no-prompt")));
    }

    [Theory]
    [InlineData("↑/↓ to navigate · ←/→ to switch · Enter to select · Esc to cancel")]
    [InlineData("←/→ to switch · Enter to select · Esc to cancel")]
    [InlineData("Enter to select · Tab/Arrow keys to navigate · Esc to cancel")]
    public void The_footer_is_found_with_or_without_the_navigation_hints_before_it(string footer) =>
        Assert.Equal(1, AskFormTranscript.FooterIndex(["text", footer]));

    [Fact]
    public void Navigation_hints_without_Enter_to_select_are_not_the_footer() =>
        Assert.Equal(-1, AskFormTranscript.FooterIndex(["text", "↑/↓ to navigate · Esc to cancel"]));
}
