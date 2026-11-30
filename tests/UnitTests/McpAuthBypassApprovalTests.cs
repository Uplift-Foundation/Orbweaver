using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-359 round 1. Observation: a CLI session in bypass mode
// (--dangerously-skip-permissions) waiting on the complete_authentication approval
// reaches `waiting`, and Orbweaver raises a prompt with Yes and No for it.
//
// The Yes tests read the committed default-mode capture (Fixtures/mcp-auth-approval,
// PR 437) and fail until Yes is offered. The bypass tests read Fixtures/mcp-auth-bypass-approval,
// which QA makes with `MODE=bypass tests/fixtures/mcp-auth/capture.sh` (pane.txt,
// notifications.jsonl, hook.log) and which is not committed yet, so they fail until it is.
public class McpAuthBypassApprovalTests
{
    private static string Read(string dir, string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, dir, name);
        Assert.True(File.Exists(path), $"CB-359 capture missing: {dir}/{name} (see tests/fixtures/mcp-auth/capture.sh, MODE=bypass)");
        return File.ReadAllText(path);
    }

    private const string Default = "McpAuthApprovalFixtures", Bypass = "McpAuthBypassFixtures";

    [Theory]
    [InlineData(Default)]
    [InlineData(Bypass)]
    public void The_confirm_dialog_offers_Yes_as_well_as_No(string dir)
    {
        var fp = PromptFingerprint.Of(Read(dir, "pane.txt"));
        Assert.NotNull(fp);
        Assert.Equal(["No", "Yes"], fp!.Prompt.Options.Select(o => o.Label).OrderBy(l => l).ToArray());
        Assert.Equal("Escape", fp.Prompt.Options.Single(o => o.Label == "No").Key);
    }

    [Fact]
    public void The_bypass_session_reached_waiting_through_a_hook_the_installers_map()
    {
        var types = Read(Bypass, "notifications.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("notification_type").GetString()!).ToList();
        Assert.NotEmpty(types);
        var log = Read(Bypass, "hook.log").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("state=waiting", log.Last(l => l.Contains(" start ")));
    }

    // Negative control: an ordinary MCP tool line with no approval is no prompt.
    [Fact]
    public void Control_a_tool_line_with_no_approval_raises_no_prompt()
    {
        Assert.Null(PromptFingerprint.Of("⏺ cb359cap - authenticate (MCP)\n  ⎿  Called cb359cap\n\n❯ \n"));
    }
}
