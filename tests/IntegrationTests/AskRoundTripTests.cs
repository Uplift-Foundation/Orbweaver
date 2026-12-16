using System.Diagnostics;
using System.Text;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: the real OrbweaverAsk.sh against the real AskRequests, in one scratch status folder.
// The two halves are written by different hands and meet only in bytes: the helper reads the
// verdict's first line as an envelope and prints the second only when it begins with a fixed
// opening. If the app's writer and the helper's reader ever drift apart, every answer silently
// prints nothing and nothing in either half's own tests would show it. So each shape the app
// can answer with is run through the helper and its stdout compared exactly.
//
// The helper's own cases (silence, timing, cleanup) are AskHelperTests; this is only the join.
// bash only: the .ps1 twin has the same opening check but is driven by its own tests, and Windows
// has no bash to run here.
public sealed class AskRoundTripTests : IDisposable
{
    private const string Session = "4a9c4185-5f5d-4718-bdac-fdefe3f177cc";
    private readonly string _root = Directory.CreateTempSubdirectory("orbweaver-ask-rt-").FullName;
    private AskRequests? _store;

    public void Dispose()
    {
        _store?.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OrbweaverAsk.sh"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("OrbweaverAsk.sh not found above " + AppContext.BaseDirectory);
    }

    private AskRequests Store()
    {
        var seams = new AskSeams(() => DateTimeOffset.UtcNow, ClaudeDesktopManager.ProcessAlive, Task.Delay,
            _ => new AskOverRule.Facts(false, false, false, null), _ => Array.Empty<string>(), Environment.ProcessId, _ => { });
        _store = new AskRequests(Path.Combine(_root, "orbweaver"), seams);
        Assert.True(_store.Start());   // the real timer: it scans and beats as the app does
        return _store;
    }

    private Process StartHelper(string payload)
    {
        var psi = new ProcessStartInfo("bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(Path.Combine(RepoRoot(), "OrbweaverAsk.sh"));
        psi.ArgumentList.Add("ask");
        psi.ArgumentList.Add("60");
        psi.Environment["ORBWEAVER_STATUS_ROOT"] = _root;
        psi.Environment["ORBWEAVER_ASK_CHECK_SECONDS"] = "1";
        var p = Process.Start(psi)!;
        p.StandardInput.BaseStream.Write(new UTF8Encoding(false).GetBytes(payload));
        p.StandardInput.Close();
        return p;
    }

    private static AskRequest WaitForRequest(AskRequests store)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < until)
        {
            if (store.OpenFor(Session) is { } r) return r;
            Thread.Sleep(50);
        }
        Assert.Fail("the store never adopted the helper's request");
        return null!;
    }

    // Helper in, request adopted, answered through the store, helper's stdout out.
    private async Task<string> RoundTrip(string payload, AskAnswer answer, Func<AskRequest, string>? step = null)
    {
        // The app is up first, as it is for a real session: a helper that finds no live .app
        // exits and leaves the terminal's own form.
        var store = _store ?? Store();
        using var helper = StartHelper(payload);
        var stdout = helper.StandardOutput.ReadToEndAsync();
        var stderr = helper.StandardError.ReadToEndAsync();
        try
        {
            var request = WaitForRequest(store);
            Assert.Equal(AskOutcome.Took, await store.AnswerAsync(request.Id, request.StepHash, answer));
            Assert.True(helper.WaitForExit(20000), "the helper did not end after its verdict");
            Assert.Equal(0, helper.ExitCode);
            Assert.Equal("", await stderr);
            return await stdout;
        }
        finally { if (!helper.HasExited) helper.Kill(true); }
    }

    private static string Payload(string tool, string input, string extra = "") =>
        $"{{\"session_id\":\"{Session}\",\"hook_event_name\":\"PermissionRequest\",\"tool_name\":\"{tool}\",\"tool_input\":{input}{extra}}}";

    private const string Open = "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"";

    [UnixFact]
    public void The_real_helper_given_a_subagents_payload_exits_zero_at_once_with_empty_output_and_the_store_keeps_the_card()
    {
        var store = Store();
        using var helper = StartHelper(Payload("Bash", "{\"command\":\"ls\"}", ",\"agent_id\":\"a1b2c3d4e5f6a7b8c\""));
        var stdout = helper.StandardOutput.ReadToEndAsync();
        var stderr = helper.StandardError.ReadToEndAsync();
        try
        {
            // Not "once the store lets it go": the helper never waits, so the terminal dialog is never held.
            Assert.True(helper.WaitForExit(3000), "the helper waited for a subagent's request");
            Assert.Equal(0, helper.ExitCode);
            Assert.Equal("", stdout.Result);
            Assert.Equal("", stderr.Result);
            var card = WaitForRequest(store);
            Assert.True(card.Detached);
        }
        finally { if (!helper.HasExited) helper.Kill(true); }
    }

    [UnixFact]
    public async Task A_plain_allow_prints_exactly_the_bare_allow()
    {
        var output = await RoundTrip(Payload("Bash", "{\"command\":\"ls\"}"), new AskAnswer(Key: "1"));
        Assert.Equal(Open + "allow\"}}}", output.TrimEnd());
    }

    [UnixFact]
    public async Task A_deny_with_a_note_prints_a_deny_carrying_the_note_word_for_word()
    {
        var output = await RoundTrip(Payload("Bash", "{\"command\":\"ls\"}"), new AskAnswer(Key: "3", Note: "use rg instead"));
        Assert.Equal(Open + "deny\",\"message\":\"use rg instead\"}}}", output.TrimEnd());
    }

    [UnixFact]
    public async Task A_plain_deny_prints_a_deny_with_the_fixed_message()
    {
        var output = await RoundTrip(Payload("Bash", "{\"command\":\"ls\"}"), new AskAnswer(Key: "2"));
        // A plain No from the main session stops the turn, like the terminal's.
        Assert.Equal(Open + "deny\",\"message\":\"Declined from Orbweaver.\",\"interrupt\":true}}}", output.TrimEnd());
    }

    [UnixFact]
    public async Task Dont_ask_again_prints_the_allow_with_only_the_picked_suggestion()
    {
        const string Suggestions = ",\"permission_suggestions\":[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"Bash\",\"ruleContent\":\"ls\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]";
        var output = await RoundTrip(Payload("Bash", "{\"command\":\"ls\"}", Suggestions), new AskAnswer(Key: "2"));
        Assert.StartsWith(Open + "allow\",\"updatedPermissions\":[{\"type\":\"addRules\"", output);
        Assert.Contains("\"ruleContent\":\"ls\"", output);
        Assert.Contains("\"destination\":\"localSettings\"", output);
    }

    [UnixFact]
    public async Task A_question_prints_an_allow_with_the_answers_in_updatedInput()
    {
        const string Input = "{\"questions\":[{\"question\":\"Which colour?\",\"header\":\"Colour\",\"multiSelect\":false,\"options\":[{\"label\":\"Red\",\"description\":\"warm\"},{\"label\":\"Blue\",\"description\":\"cool\"}]}]}";
        var output = await RoundTrip(Payload("AskUserQuestion", Input), new AskAnswer(Key: "2"));
        Assert.StartsWith(Open + "allow\",\"updatedInput\":{\"questions\":", output);
        Assert.Contains("\"answers\":{\"Which colour?\":\"Blue\"}", output);
    }
}
