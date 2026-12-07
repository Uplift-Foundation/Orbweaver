using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-508 round 2: reads the captures of the three scenarios that could drop a waiting four-question form on a
// locked headless desk (Fixtures/headless-ask-form-cb508, recipes in the PR body). Each capture folder is pushed
// through PromptPipeline.OnScannedAsync with its own status file. A scenario that drops the form fails here on the
// exit the log names; the negative control (the same status, a screen with no form) must mint nothing.
public class HeadlessAskFormScenarioCaptureTests
{
    private static string Root => Path.Combine(AppContext.BaseDirectory, "HeadlessAskFormCb508Fixtures");

    public static TheoryData<string> Scenarios => new() { "a-answer-55s", "b-busy-desk", "c-default-socket" };

    private static string Read(string scenario, string name)
    {
        var path = Path.Combine(Root, scenario, name);
        Assert.True(File.Exists(path), $"CB-508 capture missing: {scenario}/{name} (awaiting capture, see the PR body)");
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

    private static SessionStatus Status(string scenario)
    {
        var st = JsonSerializer.Deserialize<SessionStatus>(Read(scenario, "status.json"))!;
        st.Source = SessionManager.SourceOf(st);
        return st;
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task The_captured_waiting_form_is_offered_to_the_phone_as_a_question(string scenario)
    {
        var st = Status(scenario);
        Assert.True(st.State == "waiting", $"{scenario}: the status file said '{st.State}' while the form was up, so the pipeline never looks at it (it logs nothing for a non-waiting session)");
        var (p, sent, log) = Pipeline(Read(scenario, "pane.txt"));

        await p.OnScannedAsync([("s1", st)]);

        var prompt = JsonDocument.Parse(Assert.Single(sent.Prompts)).RootElement;
        Assert.Equal("prompt", prompt.GetProperty("t").GetString());
        Assert.DoesNotContain(log, l => l.StartsWith("no-prompt"));
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Negative_control_the_same_session_with_no_form_on_screen_mints_nothing(string scenario)
    {
        var (p, sent, log) = Pipeline("⏺ Running…\n\n> \n");

        await p.OnScannedAsync([("s1", Status(scenario))]);

        Assert.Empty(sent.Prompts);
        Assert.StartsWith("no-prompt s1 no-dialog", Assert.Single(log, l => l.StartsWith("no-prompt")));
    }
}
