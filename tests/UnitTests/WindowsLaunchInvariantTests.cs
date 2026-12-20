using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-525: every ProcessStartInfo that reaches AgentEnvironment.Scrubbed has UseShellExecute=false.
/// CB-413 made the launchers scrub (which reads Environment) while the default-account Windows
/// builders still shell-executed, so every such launch threw before a process started and the
/// throw was swallowed. Nothing walked the builders against the scrub, so CI stayed green.
/// </summary>
public class WindowsLaunchInvariantTests
{
    private const string Exe = @"C:\bin\claude.exe";
    private const string Cwd = @"C:\w";

    // Every Windows launch builder, in every shape that can reach a Scrubbed call, plus the
    // team viewer's attach, which shares GeneralWindowsStartInfo.
    public static IEnumerable<object[]> Builders()
    {
        IReadOnlyList<string> args = ["--model", "opus"];
        yield return ["ConsoleStartInfo viaCmd", (Func<ProcessStartInfo?>)(() => NewChatCommand.ConsoleStartInfo(Exe, Cwd, args))];
        yield return ["ConsoleStartInfo direct", () => NewChatCommand.ConsoleStartInfo(Exe, Cwd, args, viaCmd: false)];
        yield return ["ConsoleStartInfoForAccount", () => NewChatCommand.ConsoleStartInfoForAccount(NewChatCli.ClaudeCode, Exe, Cwd, args, @"C:\u\.claude-b")];
        yield return ["GeneralWindowsStartInfo wt", () => NewChatCommand.GeneralWindowsStartInfo(Exe, Cwd, null, true)];
        yield return ["GeneralWindowsStartInfo cmd", () => NewChatCommand.GeneralWindowsStartInfo(Exe, Cwd, args, false)];
        yield return ["WindowsProcessStartInfo wt", () => NewChatCommand.WindowsProcessStartInfo(NewChatCli.ClaudeCode, Exe, Cwd, true)];
        yield return ["WindowsProcessStartInfo cmd", () => NewChatCommand.WindowsProcessStartInfo(NewChatCli.Codex, Exe, Cwd, false)];
        yield return ["WindowsProcessStartInfo wt account", () => NewChatCommand.WindowsProcessStartInfo(NewChatCli.ClaudeCode, Exe, Cwd, true, @"C:\u\.claude-b")];
        yield return ["WindowsProcessStartInfo cmd account", () => NewChatCommand.WindowsProcessStartInfo(NewChatCli.Grok, Exe, Cwd, false, @"C:\u\.grok-b", ["--resume", "abc"])];
        yield return ["WindowsAttachStartInfo wt", () => AgentTeamViewer.WindowsAttachStartInfo(Exe, Cwd, "b1425d42-3c45-4e9d-bf25-38194fae23c0", true)];
        yield return ["WindowsAttachStartInfo cmd", () => AgentTeamViewer.WindowsAttachStartInfo(Exe, Cwd, "b1425d42-3c45-4e9d-bf25-38194fae23c0", false)];
    }

    [Theory]
    [MemberData(nameof(Builders))]
    public void EveryWindowsLaunchBuilderIsScrubbableAndNeverShellExecutes(string name, Func<ProcessStartInfo?> build)
    {
        var start = build();
        Assert.True(start is not null, name + " built nothing");
        Assert.False(start!.UseShellExecute, name);
        // The very call TerminalLauncher makes: it must not throw.
        Assert.Same(start, AgentEnvironment.Scrubbed(start));
    }

    [Fact]
    public void AShellExecuteStartIsRefusedByNameBeforeItsEnvironmentIsTouched()
    {
        var psi = new ProcessStartInfo("conhost.exe") { UseShellExecute = true };
        var e = Assert.Throws<InvalidOperationException>(() => AgentEnvironment.Scrubbed(psi));
        // The guard's own sentence, not .NET's "must have the UseShellExecute property set to
        // false in order to use environment variables", which only Environment's getter throws.
        Assert.Equal("CB-525: a scrubbed start must not shell-execute", e.Message);
    }

    [Fact]
    public void AStartThatDoesNotShellExecuteIsScrubbedAsBefore()
    {
        var psi = new ProcessStartInfo("conhost.exe") { UseShellExecute = false };
        psi.Environment["CLAUDE_JOB_DIR"] = "p";
        AgentEnvironment.Scrubbed(psi);
        Assert.False(psi.Environment.ContainsKey("CLAUDE_JOB_DIR"));
    }

    [Fact]
    public void ANewChatStartFailureIsNamedInTheDiagnosticsLog()
    {
        var line = "Win32Exception: The directory name is invalid.";
        NewChatLauncher.WindowsStartNote(line);
        var log = File.ReadAllText(DiagnosticsLog.PathIn(CrashLog.Directory));
        Assert.Contains("new chat: windows start failed: " + line, log);
    }

    // ---- LogText ----

    [Fact]
    public void OneLineFoldsWhitespaceAndCutsOnAScalarBoundary()
    {
        Assert.Equal("a b c", LogText.OneLine("  a\r\n b\t c  "));
        Assert.Equal("", LogText.OneLine(null));
        var long200 = new string('x', LogText.Limit);
        Assert.Equal(long200, LogText.OneLine(long200));
        var cut = LogText.OneLine(new string('x', LogText.Limit + 5));
        Assert.Equal(LogText.Limit, cut.Length);
        Assert.EndsWith("…", cut);
        // A surrogate pair straddling the cut is dropped whole, not split.
        var pair = new string('x', LogText.Limit - 2) + "😀" + "tail";
        var cutPair = LogText.OneLine(pair);
        Assert.EndsWith("…", cutPair);
        Assert.DoesNotContain('\ud83d', cutPair);
    }

    [Fact]
    public void WhyIsQuotedAndEmptyWhenThereIsNone()
    {
        Assert.Equal("", LogText.Why(null));
        Assert.Equal("", LogText.Why("   "));
        Assert.Equal(" why=\"it said 'no'\"", LogText.Why("it said \"no\""));
    }

    [Theory]
    [InlineData("claude", "", "", "cli=claude account=default resume=no")]
    [InlineData("codex", "default", "", "cli=codex account=default resume=no")]
    [InlineData("grok", ".grok-b", "abc", "cli=grok account=named resume=yes")]
    [InlineData("evil\nlog line", "", "", "cli=other account=default resume=no")]
    public void ShapeNamesCliAccountKindAndResumeOnly(string cli, string account, string resume, string expected) =>
        Assert.Equal(expected, LogText.Shape(new LaunchFields(@"C:\Secret\Folder", cli, "", "", "", "secret message", "n", 0, account, resume)));
}
