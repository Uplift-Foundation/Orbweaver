using Xunit;

namespace Orbweaver.Tests
{
    // The shell command and Windows launch description for CB-168's "start a
    // new chat" — pure, so quoting edge cases (a space, an apostrophe, a
    // Windows .cmd shim) can be checked without opening a real terminal.
    public class NewChatCommandTests
    {
        // --- For: the macOS/Linux shell command --------------------------

        [Fact]
        public void AnOrdinaryPathIsQuotedButUnchanged()
        {
            Assert.Equal("'/usr/local/bin/claude'", NewChatCommand.For(NewChatCli.ClaudeCode, "/usr/local/bin/claude"));
        }

        // A directory or install path with a space in it has to survive as one
        // shell word — the same failure mode AgentTeamViewer's ClaudeCommand
        // guards against for `claude attach`.
        [Fact]
        public void ASpaceInThePathStaysOneWord()
        {
            var command = NewChatCommand.For(NewChatCli.Codex, "/Applications/My Codex/codex");

            Assert.Equal("'/Applications/My Codex/codex'", command);
        }

        // A single quote in the path has to be closed and reopened the shell
        // way (TerminalScripts.ShellQuote's own rule), not merely escaped —
        // otherwise the command breaks out of its quoting.
        [Fact]
        public void AnApostropheInThePathIsEscapedTheShellWay()
        {
            var command = NewChatCommand.For(NewChatCli.Grok, "/Users/o'brien/.grok/bin/grok");

            Assert.Equal("'/Users/o'\\''brien/.grok/bin/grok'", command);
        }

        // No verb: a new chat names no session to rejoin, unlike
        // AgentTeamViewer.ClaudeCommand("attach", jobId).
        [Fact]
        public void TheCommandCarriesNoVerb()
        {
            var command = NewChatCommand.For(NewChatCli.ClaudeCode, "/usr/local/bin/claude");

            Assert.DoesNotContain("attach", command);
            Assert.DoesNotContain(" ", command.Trim('\''));
        }

        // --- For: CB-201's account picker prefix -------------------------

        [Fact]
        public void ANullConfigDirLeavesTheCommandUnchanged()
        {
            Assert.Equal(
                "'/usr/local/bin/claude'",
                NewChatCommand.For(NewChatCli.ClaudeCode, "/usr/local/bin/claude", configDir: null));
        }

        [Fact]
        public void AConfigDirPrefixesTheCommandWithTheAssignment()
        {
            var command = NewChatCommand.For(
                NewChatCli.ClaudeCode, "/usr/local/bin/claude", configDir: "/Users/me/.claude-work");

            Assert.Equal("env CLAUDE_CONFIG_DIR='/Users/me/.claude-work' '/usr/local/bin/claude'", command);
        }

        // A space in the config dir has to survive as one shell word, same
        // guarantee ASpaceInThePathStaysOneWord already gives the binary
        // path itself.
        [Fact]
        public void ASpaceInTheConfigDirStaysOneWord()
        {
            var command = NewChatCommand.For(
                NewChatCli.ClaudeCode, "/usr/local/bin/claude", configDir: "/Users/me/My Claude Work");

            Assert.Equal("env CLAUDE_CONFIG_DIR='/Users/me/My Claude Work' '/usr/local/bin/claude'", command);
        }

        // An apostrophe in the config dir needs the same shell-safe escaping
        // AnApostropheInThePathIsEscapedTheShellWay already proves for the
        // binary path.
        [Fact]
        public void AnApostropheInTheConfigDirIsEscapedTheShellWay()
        {
            var command = NewChatCommand.For(
                NewChatCli.ClaudeCode, "/usr/local/bin/claude", configDir: "/Users/o'brien/.claude-work");

            Assert.Equal(
                "env CLAUDE_CONFIG_DIR='/Users/o'\\''brien/.claude-work' '/usr/local/bin/claude'", command);
        }

        // --- ExecLine: the one place a new chat's `exec` is written (CB-232) --

        [Fact]
        public void ExecLineForTheDefaultAccountExecsTheBinary()
        {
            Assert.Equal(
                "exec '/usr/local/bin/claude'",
                NewChatCommand.ExecLine(NewChatCli.ClaudeCode, "/usr/local/bin/claude", configDir: null));
        }

        // The CB-232 shape: whatever follows `exec` is a program — env — and
        // never the variable assignment, which exec would take as the program
        // name. NewChatExecLineShellTests runs this line in real shells.
        [Fact]
        public void ExecLineForANamedAccountNeverPutsTheAssignmentAfterExec()
        {
            var line = NewChatCommand.ExecLine(
                NewChatCli.ClaudeCode, "/usr/local/bin/claude", configDir: "/Users/me/.claude-work");

            Assert.Equal("exec env CLAUDE_CONFIG_DIR='/Users/me/.claude-work' '/usr/local/bin/claude'", line);
            Assert.DoesNotMatch(@"^exec [A-Z_]+=", line);
        }

        // CB-203: the macOS prefix names the CLI's own variable.
        [Theory]
        [InlineData("Codex", "/opt/bin/codex", "CODEX_HOME")]
        [InlineData("Grok", "/opt/bin/grok", "GROK_HOME")]
        public void AConfigDirPrefixesCodexAndGrokWithTheirOwnVariable(string cliName, string binary, string variable)
        {
            var cli = Enum.Parse<NewChatCli>(cliName);
            var command = NewChatCommand.For(cli, binary, configDir: "/Users/me/.work home");

            Assert.Equal("env " + variable + "='/Users/me/.work home' '" + binary + "'", command);
        }

        [Theory]
        [InlineData("Codex")]
        [InlineData("Grok")]
        public void NoConfigDirLeavesCodexAndGrokUnprefixed(string cliName)
        {
            var cli = Enum.Parse<NewChatCli>(cliName);
            Assert.Equal("'/opt/bin/cli'", NewChatCommand.For(cli, "/opt/bin/cli", configDir: null));
        }

        // --- GeneralWindowsStartInfo / WindowsProcessStartInfo ------------

        [Fact]
        public void WindowsTerminalLaunchOpensAndRunsTheBareCliWithNoVerb()
        {
            var start = NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.ClaudeCode, @"C:\Program Files\Claude\claude.exe", @"C:\work\with spaces",
                useWindowsTerminal: true);

            Assert.NotNull(start);
            Assert.Equal("wt.exe", start.FileName);
            Assert.False(start.UseShellExecute); // CB-525
            Assert.Equal(@"C:\work\with spaces", start.WorkingDirectory);
            Assert.Equal(new[]
            {
                "-d", @"C:\work\with spaces", "cmd.exe", "/k",
                @"C:\Program Files\Claude\claude.exe"
            }, start.ArgumentList);
        }

        [Fact]
        public void CmdFallbackAlsoCarriesNoVerb()
        {
            var start = NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.Codex, @"C:\Users\me\.local\bin\codex.cmd", @"C:\work",
                useWindowsTerminal: false);

            Assert.NotNull(start);
            Assert.Equal("cmd.exe", start.FileName);
            Assert.Equal(new[] { "/k", @"C:\Users\me\.local\bin\codex.cmd" }, start.ArgumentList);
        }

        // Grok, in Windows Terminal mode, with both an npm-style .cmd shim
        // (GrokBinary's own comment: a real install can hand back a .cmd
        // rather than a bare .exe) and a folder with a space in it at once —
        // the combination the plan asked to see checked on paper rather than
        // assumed from the other two CLIs' single-condition cases above.
        [Fact]
        public void WindowsTerminalLaunchWithACmdShimAndASpaceInTheFolder()
        {
            var start = NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.Grok, @"C:\Users\me\.grok\bin\grok.cmd", @"C:\Users\me\My Projects",
                useWindowsTerminal: true);

            Assert.NotNull(start);
            Assert.Equal("wt.exe", start.FileName);
            Assert.Equal(@"C:\Users\me\My Projects", start.WorkingDirectory);
            Assert.Equal(new[]
            {
                "-d", @"C:\Users\me\My Projects", "cmd.exe", "/k",
                @"C:\Users\me\.grok\bin\grok.cmd"
            }, start.ArgumentList);
        }

        // Claude Code's own .cmd shim, in Windows Terminal mode rather than
        // the cmd.exe fallback CmdFallbackAlsoCarriesNoVerb already covers for
        // Codex — the wt arm never actually reads whether the exe carries an
        // extension, but the plan asked for the case named rather than
        // inferred from a different CLI's cmd-fallback test.
        [Fact]
        public void WindowsTerminalLaunchWithClaudeCodesCmdShim()
        {
            var start = NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.ClaudeCode, @"C:\Users\me\.local\bin\claude.cmd", @"C:\work",
                useWindowsTerminal: true);

            Assert.NotNull(start);
            Assert.Equal(new[]
            {
                "-d", @"C:\work", "cmd.exe", "/k", @"C:\Users\me\.local\bin\claude.cmd"
            }, start.ArgumentList);
        }

        // The cmd.exe fallback (no Windows Terminal installed) with a space
        // in the folder — CmdFallbackAlsoCarriesNoVerb already covers a .cmd
        // shim in this mode but with no space in the path; a space is the one
        // condition that mode hadn't been checked against yet. ArgumentList
        // carries the folder as one element regardless — .NET's own argv
        // escaping is what keeps a space from splitting into two arguments,
        // not anything this builder does — but the plan asked for the
        // combination to be named as a case, not left to be true "by
        // construction" with nothing pinning it.
        [Fact]
        public void CmdFallbackWithASpaceInTheFolder()
        {
            var start = NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.Codex, @"C:\Users\me\.local\bin\codex.cmd", @"C:\Users\me\My Projects",
                useWindowsTerminal: false);

            Assert.NotNull(start);
            Assert.Equal(@"C:\Users\me\My Projects", start.WorkingDirectory);
            Assert.Equal(new[] { "/k", @"C:\Users\me\.local\bin\codex.cmd" }, start.ArgumentList);

            // The folder itself only reaches ArgumentList through -d in wt
            // mode; the cmd.exe fallback carries it solely via
            // WorkingDirectory; asserted above, kept here as the case's own
            // point rather than folded into a different-named test.
        }

        // --- WindowsProcessStartInfo: CB-201's account picker ----------------

        // No config dir: the start info is exactly what the general builder
        // would have produced — UseShellExecute false (CB-525: GeneralWindowsStartInfo
        // sets it for every launch, because the launcher scrubs the environment and .NET
        // refuses that on a shell-execute start) and the same ArgumentList
        // wt mode already proves elsewhere in this file. Not asserted on
        // Environment.ContainsKey here: ProcessStartInfo.Environment starts
        // out holding whatever this test process itself inherited, which on
        // this repo's own dev machines is routinely a real CLAUDE_CONFIG_DIR
        // (this very run's shell has one) — the interesting claim is that
        // WindowsProcessStartInfo never *writes* the key; the next test
        // reads the dictionary only where a config dir was given.
        [Fact]
        public void NoConfigDirLeavesTheStartInfoUnchanged()
        {
            var start = NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.ClaudeCode, @"C:\Program Files\Claude\claude.exe", @"C:\work",
                useWindowsTerminal: true, configDir: null);

            Assert.NotNull(start);
            Assert.False(start.UseShellExecute);
            Assert.Equal(new[] { "-d", @"C:\work", "cmd.exe", "/k", @"C:\Program Files\Claude\claude.exe" },
                start.ArgumentList);
        }

        // A config dir switches UseShellExecute to false — the only way
        // ProcessStartInfo.Environment is actually honoured — and carries
        // CLAUDE_CONFIG_DIR, in the wt.exe arm.
        [Fact]
        public void AConfigDirSetsTheEnvironmentEntryAndDisablesShellExecuteInWtMode()
        {
            var start = NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.ClaudeCode, @"C:\Program Files\Claude\claude.exe", @"C:\work",
                useWindowsTerminal: true, configDir: @"C:\Users\me\.claude-work");

            Assert.NotNull(start);
            Assert.Equal("wt.exe", start.FileName);
            Assert.False(start.UseShellExecute);
            Assert.Equal(@"C:\Users\me\.claude-work", start.Environment["CLAUDE_CONFIG_DIR"]);

            // The measured wt.exe passthrough (this file's own comment on
            // WindowsProcessStartInfo) means a profiled launch still routes
            // through wt.exe first, same as an unprofiled one — the
            // ArgumentList shape is untouched by configDir.
            Assert.Equal(new[] { "-d", @"C:\work", "cmd.exe", "/k", @"C:\Program Files\Claude\claude.exe" },
                start.ArgumentList);
        }

        // Same, in the cmd.exe arm (no Windows Terminal installed) — the
        // environment entry and UseShellExecute flip apply there too.
        [Fact]
        public void AConfigDirSetsTheEnvironmentEntryAndDisablesShellExecuteInCmdMode()
        {
            var start = NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.Codex, @"C:\Users\me\.local\bin\codex.cmd", @"C:\work",
                useWindowsTerminal: false, configDir: @"C:\Users\me\.codex-work");

            Assert.NotNull(start);
            Assert.Equal("cmd.exe", start.FileName);
            Assert.False(start.UseShellExecute);
            Assert.Equal(@"C:\Users\me\.codex-work", start.Environment["CODEX_HOME"]);
        }

        // CB-203: each CLI's start info carries its own variable, never
        // another CLI's. Checked by the value written rather than by the
        // others' absence — Environment starts out holding whatever this test
        // process inherited (see NoConfigDirLeavesTheStartInfoUnchanged), so
        // "not present" is not something a test here can honestly assert;
        // "not overwritten with this launch's dir" is.
        [Theory]
        [InlineData("ClaudeCode", "CLAUDE_CONFIG_DIR")]
        [InlineData("Codex", "CODEX_HOME")]
        [InlineData("Grok", "GROK_HOME")]
        public void EachCliStartInfoCarriesItsOwnAccountVariable(string cliName, string variable)
        {
            var cli = Enum.Parse<NewChatCli>(cliName);
            const string dir = @"C:\Users\me\.account-cb203";

            var start = NewChatCommand.WindowsProcessStartInfo(
                cli, @"C:\bin\cli.exe", @"C:\work", useWindowsTerminal: true, configDir: dir);

            Assert.NotNull(start);
            Assert.False(start.UseShellExecute);
            Assert.Equal(dir, start.Environment[variable]);

            foreach (var other in new[] { "CLAUDE_CONFIG_DIR", "CODEX_HOME", "GROK_HOME" }.Where(v => v != variable))
            {
                Assert.True(!start.Environment.TryGetValue(other, out var value) || value != dir,
                    other + " was set to this launch's dir for " + cli);
            }
        }

        // A config dir on a null binary is still no start info at all — the
        // "not found" case wins over anything the picker chose.
        [Fact]
        public void AConfigDirWithANullBinaryStillProducesNoStartInfo()
        {
            Assert.Null(NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.ClaudeCode, null, @"C:\work", useWindowsTerminal: true, configDir: @"C:\Users\me\.claude-work"));
        }

        [Fact]
        public void ANullBinaryProducesNoStartInfo()
        {
            Assert.Null(NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.Grok, null, @"C:\work", useWindowsTerminal: true));
        }

        [Fact]
        public void AnEmptyBinaryProducesNoStartInfo()
        {
            Assert.Null(NewChatCommand.WindowsProcessStartInfo(
                NewChatCli.Grok, "", @"C:\work", useWindowsTerminal: true));
        }

        // GeneralWindowsStartInfo itself, exercised directly with extra
        // arguments — this is what AgentTeamViewer.WindowsAttachStartInfo now
        // forwards to, and WindowsAttachLaunchTests pins that forwarding still
        // produces the exact original ArgumentList.
        [Fact]
        public void GeneralBuilderAppendsExtraArgumentsAfterTheExe()
        {
            var start = NewChatCommand.GeneralWindowsStartInfo(
                "claude.exe", @"C:\work", new[] { "attach", "b1425d42" }, useWindowsTerminal: false);

            Assert.NotNull(start);
            Assert.Equal(new[] { "/k", "claude.exe", "attach", "b1425d42" }, start.ArgumentList);
        }

        [Fact]
        public void GeneralBuilderWithNoExtraArgumentsAddsNone()
        {
            var start = NewChatCommand.GeneralWindowsStartInfo(
                "claude.exe", @"C:\work", null, useWindowsTerminal: false);

            Assert.Equal(new[] { "/k", "claude.exe" }, start!.ArgumentList);
        }

        // CB-518: zsh and bash read their rc files (-i); any other shell keeps today's line.
        [Theory]
        [InlineData("/bin/zsh", " -lic ")]
        [InlineData("/opt/homebrew/bin/bash", " -lic ")]
        [InlineData("/usr/local/bin/fish", " -lc ")]
        [InlineData("/bin/sh", " -lc ")]
        public void OnlyZshAndBashAreStartedInteractive(string shell, string flags)
        {
            Assert.Contains(flags, NewChatCommand.LaunchLine(shell, "/bin/claude", []));
        }
    }
}
