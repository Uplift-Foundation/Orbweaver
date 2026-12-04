using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-508: an AskUserQuestion form waiting in a Claude session on a locked,
// headless desk (the Mac mini) never reached Orbweaver mobile as a question.
// These tests read a REAL capture of that form (Fixtures/headless-ask-form, see
// the README there) and push it through PromptPipeline.OnScannedAsync with the
// headless snapshot's own fields. They fail until the capture is committed;
// the negative control runs now.
public class HeadlessAskFormCaptureTests
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "HeadlessAskFormFixtures");

    private static string Read(string name)
    {
        var path = Path.Combine(Dir, name);
        Assert.True(File.Exists(path), $"CB-508 capture missing: {name} (see Fixtures/headless-ask-form/README.md)");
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

    // The fields a headless snapshot carries for a session the phone started on
    // the desk's own tmux server: pane and socket set, no transcript scanned.
    private static SessionStatus Headless() => new()
    {
        State = "waiting", Source = SessionSource.ClaudeCode, Title = "profile-gen",
        TmuxSocket = "orbweaver", TmuxPane = "%0", TranscriptPath = "",
    };

    [Fact]
    public async Task The_captured_waiting_four_question_form_is_offered_to_the_phone_as_a_question()
    {
        var screen = Read("pane.txt");
        var (p, sent, log) = Pipeline(screen);

        await p.OnScannedAsync([("s1", Headless())]);

        var prompt = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement;
        Assert.Equal("prompt", prompt.GetProperty("t").GetString());
        Assert.DoesNotContain(log, l => l.StartsWith("no-prompt"));
    }

    [Fact]
    public async Task The_same_session_with_no_dialog_on_screen_gives_the_no_dialog_exit()
    {
        var (p, sent, log) = Pipeline("⏺ Running…\n\n> \n");

        await p.OnScannedAsync([("s1", Headless())]);

        Assert.Empty(sent.Prompts);
        Assert.Equal("no-prompt s1 no-dialog no-transcript-path", Assert.Single(log, l => l.StartsWith("no-prompt")));
    }
}
