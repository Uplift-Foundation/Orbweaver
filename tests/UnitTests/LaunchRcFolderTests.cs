using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-550: a launch whose shell reads .zshrc/.bashrc must start outside the project folder
/// and enter it afterwards, or oh-my-zsh's dotenv plugin stops the pane on a "Source it?"
/// question; and a pane that never becomes a session says why instead of timing out mute.
/// </summary>
public class LaunchRcFolderTests
{
    [Fact]
    public void Zsh_enters_the_folder_inside_the_command_with_builtin_cd_q()
    {
        var line = NewChatCommand.LaunchLine("/bin/zsh", "/bin/claude", ["--model", "opus"], null, "/Users/u/proj");
        Assert.StartsWith("'/bin/zsh' -lic ", line);
        Assert.Contains("builtin cd -q -- '/Users/u/proj' || exit 1; exec", Inner(line));
    }

    [Fact]
    public void Bash_enters_the_folder_with_plain_cd()
    {
        var line = NewChatCommand.LaunchLine("/usr/bin/bash", "/bin/claude", [], null, "/Users/u/proj");
        Assert.Contains("cd -- '/Users/u/proj' || exit 1; exec", Inner(line));
        Assert.DoesNotContain("builtin", line);
        Assert.DoesNotContain(" -q", line);
    }

    [Fact]
    public void A_shell_that_reads_no_rc_gets_no_inner_cd_and_keeps_the_folder_as_its_start()
    {
        var line = NewChatCommand.LaunchLine("/usr/bin/fish", "/bin/claude", [], null, "/Users/u/proj");
        Assert.Equal(NewChatCommand.LaunchLine("/usr/bin/fish", "/bin/claude", []), line);
        Assert.DoesNotContain("cd ", line);
        Assert.Equal("/Users/u/proj", NewChatCommand.StartFolder("/usr/bin/fish", "/Users/u/proj", "/Users/u"));
        Assert.Equal("/Users/u", NewChatCommand.StartFolder("/bin/zsh", "/Users/u/proj", "/Users/u"));
        Assert.Equal("/Users/u", NewChatCommand.StartFolder("/bin/bash", "/Users/u/proj", "/Users/u"));
    }

    [Fact]
    public void A_folder_with_quotes_spaces_and_a_leading_dash_is_quoted_once()
    {
        var line = NewChatCommand.LaunchLine("/bin/zsh", "/bin/claude", [], null, "-it's here");
        // The inner command is itself quoted for -c, so read it back as the shell would.
        Assert.Contains("builtin cd -q -- ", line);
        Assert.DoesNotContain("-it's here", line);
        var inner = Inner(line);
        Assert.StartsWith("builtin cd -q -- " + TerminalScripts.ShellQuote("-it's here") + " || exit 1; exec ", inner);
    }

    private static string Inner(string line) => Unquote(line.Substring(line.IndexOf(" -lic ") + " -lic ".Length));

    // Reads a ShellQuote'd word back the way sh does.
    private static string Unquote(string quoted) => quoted.Substring(1, quoted.Length - 2).Replace("'\\''", "'");

    [Fact]
    public void Without_a_folder_the_line_is_what_it_was()
    {
        Assert.DoesNotContain("cd ", NewChatCommand.LaunchLine("/bin/zsh", "/bin/claude", []));
    }

    // The control: the inner line really does work in a real zsh/bash, from a different
    // start folder, and a missing folder exits non-zero without running the command.
    [Theory]
    [InlineData("/bin/zsh")]
    [InlineData("/bin/bash")]
    public void The_inner_line_lands_in_the_folder_and_a_missing_one_stops_it(string shell)
    {
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) || !File.Exists(shell)) return;
        var dir = Directory.CreateTempSubdirectory("cb550 it's ").FullName;
        try
        {
            var (landed, _) = Run(shell, NewChatCommand.EnterFolder(shell, dir) + "pwd -P");
            Assert.EndsWith(Path.GetFileName(dir), landed.Trim());

            var (output, code) = Run(shell, NewChatCommand.EnterFolder(shell, dir + "-missing") + "echo ran");
            Assert.NotEqual(0, code);
            Assert.DoesNotContain("ran", output);
        }
        finally { Directory.Delete(dir); }
    }

    private static (string Output, int Code) Run(string shell, string script)
    {
        var psi = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = "/" };
        psi.ArgumentList.Add("-fc");
        psi.ArgumentList.Add(script);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (output, p.ExitCode);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("\n  \n\t\n", null)]
    [InlineData("a\nb\n\n", "b")]
    [InlineData("dotenv: found '.env' file. Source it? ([y]es/[N]o/[a]lways/n[e]ver)\n", "dotenv: found '.env' file. Source it? ([y]es/[N]o/[a]lways/n[e]ver)")]
    [InlineData("x\n  last \u001b[0m line \r\n \n", "last [0m line")]
    public void The_last_non_empty_line_is_what_a_failure_quotes(string? screen, string? expected) =>
        Assert.Equal(expected, LaunchRunner.LastLine(screen));

    [Fact]
    public void A_very_long_last_line_is_cut()
    {
        Assert.Equal(160, LaunchRunner.LastLine(new string('z', 500))!.Length);
    }

    private static LaunchFields F() => new("/w", "claude", "", "", "", "", "n", 0);

    [Fact]
    public async Task A_pane_that_never_registered_is_reported_with_its_last_line_and_logged()
    {
        var d = new LaunchRunnerTests.Desk { TrustOn = true, Screen = _ => "welcome\ndotenv: found '.env' file. Source it? ([y]es/[N]o/[a]lways/n[e]ver)\n\n" };
        var outcome = await d.Runner().RunAsync(F());
        Assert.Equal(RelayReplies.LaunchFailed, outcome.Code);
        Assert.Equal("Claude Code never started; its terminal says: dotenv: found '.env' file. Source it? ([y]es/[N]o/[a]lways/n[e]ver)", outcome.Why);
        Assert.Null(outcome.SessionId);
    }

    [Fact]
    public async Task A_pane_that_cannot_be_read_or_is_blank_stays_no_session()
    {
        var blank = new LaunchRunnerTests.Desk { TrustOn = true, Screen = _ => "  \n" };
        Assert.Equal(RelayReplies.NoSession, (await blank.Runner().RunAsync(F())).Code);

        var noSeam = new LaunchRunnerTests.Desk();
        Assert.Equal(RelayReplies.NoSession, (await noSeam.Runner().RunAsync(F())).Code);
    }

    // Start never hands RunAsync a null pane (a failed placement returns first), so the guard's
    // pane arm is reached directly: with no pane there is nothing to read, even with a seam.
    [Fact]
    public async Task No_pane_means_no_session_without_reading_anything()
    {
        var d = new LaunchRunnerTests.Desk { TrustOn = true, Screen = _ => "$ " };
        Assert.Equal(RelayReplies.NoSession, (await d.Runner().NeverCheckedInAsync(F(), null)).Code);
        Assert.Equal(0, d.Reads);
    }

    [Fact]
    public async Task A_pane_read_that_throws_stays_no_session()
    {
        var d = new LaunchRunnerTests.Desk { TrustOn = true, Screen = _ => throw new IOException("tmux gone") };
        Assert.Equal(RelayReplies.NoSession, (await d.Runner().RunAsync(F())).Code);
    }

    [Fact]
    public async Task A_session_that_checks_in_is_never_failed_on_its_pane()
    {
        var d = new LaunchRunnerTests.Desk { TrustOn = true, Screen = _ => "$ " };
        d.ChecksIn("new", LaunchRunnerTests.Status(cwd: "/w"));
        Assert.Equal(RelayReplies.Launched, (await d.Runner().RunAsync(F())).Code);
    }
}
