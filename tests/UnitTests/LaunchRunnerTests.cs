using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-357: LaunchRunner, driven directly — what a launch does on this desk once
/// LaunchGate has passed it, shared by the phone path (RelayRemoteTests covers
/// it through RelayRemote, unchanged) and the peer path (PeerLaunchServerTests).
/// </summary>
public class LaunchRunnerTests
{
    internal sealed class Desk
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1794111792);
        public bool Windows;
        public string? Binary = "/bin/claude";
        public bool DirExists = true;
        public (string? Pane, string? Why) MacPlace = ("%1", null);
        public int? WindowsPid = 42;
        public readonly List<(string Command, string Cwd)> MacStarts = [];
        public readonly List<ProcessStartInfo> WindowsStarts = [];
        public readonly List<TimeSpan> Delays = [];
        public Action? OnDelay;
        public IReadOnlyList<(string SessionId, SessionStatus Status)> Sessions = [];
        public List<NewChatAccounts.Choice> Choices = [new("Default", null), new("~/.claude-b", ".claude-b"), new("~/.claude%x", ".claude%x")];
        public string? Designated;
        public bool HasAccounts = true;
        // Absolute on both rids, so the expected values are the same rule on each.
        public string Home = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cb397-home"));

        // CB-397: the pane the launch started, as a fake. Screen is what it shows now;
        // Reads, Presses and Closed record what the runner did to it.
        public bool TrustOn;
        public Func<int, string?> Screen = _ => null;
        public int Reads;
        public readonly List<string> Presses = [];
        public readonly List<string> Closed = [];
        public Action<string>? OnPress;
        public Func<string, string>? Resolve;
        public string? Current => Screen(Reads - 1);

        public LaunchRunner.TrustSeams? TrustOverride;

        public LaunchRunner.TrustSeams? Trust() => TrustOverride ?? (!TrustOn ? null : new(
            pane => { Reads++; return Task.FromResult(Screen(Reads - 1)); },
            (pane, key, approved) =>
            {
                Reads++;
                var look = Screen(Reads - 1);
                if (!approved(look)) return Task.FromResult((false, look));
                Presses.Add(key);
                OnPress?.Invoke(key);
                return Task.FromResult((true, (string?)Screen(Reads)));
            },
            pane => { Closed.Add(pane); return Task.CompletedTask; }));

        public RelayRemote.LaunchSeams Launch() => new(
            Windows,
            _ => Binary,
            _ => DirExists,
            () => "/bin/zsh",
            (command, cwd) => { MacStarts.Add((command, cwd)); return MacPlace; },
            psi => { WindowsStarts.Add(psi); return WindowsPid; },
            () => Home,
            Trust(),
            Resolve);

        public RelayRemote.AccountSeams Accounts() => new(_ => Choices, _ => Designated);

        public Task Delay(TimeSpan d)
        {
            Delays.Add(d);
            Now += d;
            OnDelay?.Invoke();
            return Task.CompletedTask;
        }

        public LaunchRunner Runner() => new(new LaunchRunner.Seams(
            Launch(), HasAccounts ? Accounts() : null, () => Sessions, () => Now, Delay));

        // The new session appears after the first poll.
        public void ChecksIn(string id, SessionStatus status) =>
            OnDelay = () => Sessions = [.. Sessions, (id, status)];
    }

    internal static SessionStatus Status(SessionSource source = SessionSource.ClaudeCode, string cwd = "/w") =>
        new() { State = "idle", Source = source, Cwd = cwd };

    private static LaunchFields F(string cli = "claude", string cwd = "/w", string account = "", string message = "", string model = "") =>
        new(cwd, cli, "", model, "", message, "n", 0, account);

    [Fact]
    public async Task A_mac_launch_starts_in_tmux_and_names_the_session_that_checks_in()
    {
        var d = new Desk { Sessions = [("old", Status())] };
        d.ChecksIn("new", Status(cwd: "/w/"));

        var outcome = await d.Runner().RunAsync(F(model: "opus"));

        Assert.Equal(new LaunchRunner.Outcome(RelayReplies.Launched, null, "new"), outcome);
        Assert.Equal(d.Home, d.MacStarts.Single().Cwd);
        Assert.Equal(NewChatCommand.LaunchLine("/bin/zsh", "/bin/claude", ["--model", "opus"], null, "/w"), d.MacStarts.Single().Command);
        Assert.Equal([RelayRemote.LaunchPoll], d.Delays);
    }

    // A session already in that folder before the start is not the new one.
    [Fact]
    public async Task A_session_that_was_already_there_never_counts_and_the_wait_ends_at_30_seconds()
    {
        var d = new Desk { Sessions = [("old", Status())] };
        d.OnDelay = () => d.Sessions = [("old", Status()), ("codex", Status(SessionSource.Codex)), ("elsewhere", Status(cwd: "/x"))];
        var start = d.Now;

        var outcome = await d.Runner().RunAsync(F());

        Assert.Equal(new LaunchRunner.Outcome(RelayReplies.NoSession, null, null), outcome);
        Assert.Equal(RelayRemote.LaunchCheckIn, d.Now - start);
    }

    [Fact]
    public async Task Accounts_resolve_to_the_profile_or_refuse()
    {
        var named = new Desk();
        named.ChecksIn("new", Status());
        Assert.Equal("new", (await named.Runner().RunAsync(F(account: ".claude-b"))).SessionId);
        // CB-397: the exact absolute folder, not a spelling that merely contains the name.
        var expected = Path.Combine(named.Home, ".claude-b");
        Assert.True(Path.IsPathRooted(expected));
        Assert.Equal(NewChatCommand.LaunchLine("/bin/zsh", "/bin/claude", [], (NewChatCli.ClaudeCode, expected), "/w"), named.MacStarts.Single().Command);
        // Independent of the builder: the literal folder sits in the command.
        Assert.Contains("env CLAUDE_CONFIG_DIR=", named.MacStarts.Single().Command);
        Assert.Contains(expected, named.MacStarts.Single().Command);

        var dflt = new Desk();
        dflt.ChecksIn("new", Status());
        Assert.Equal("new", (await dflt.Runner().RunAsync(F(account: "default"))).SessionId);
        Assert.DoesNotContain(".claude-b", dflt.MacStarts.Single().Command);

        var unknown = new Desk();
        Assert.Equal(RelayReplies.UnknownAccount, (await unknown.Runner().RunAsync(F(account: "gone"))).Code);
        Assert.Empty(unknown.MacStarts);
    }

    // With no account seams only a launch that names none may proceed.
    [Fact]
    public async Task Without_accounts_a_named_account_is_unknown_and_none_is_fine()
    {
        var none = new Desk { HasAccounts = false };
        Assert.Equal(RelayReplies.UnknownAccount, (await none.Runner().RunAsync(F(account: "default"))).Code);
        Assert.Empty(none.MacStarts);

        none.ChecksIn("new", Status());
        Assert.Equal(RelayReplies.Launched, (await none.Runner().RunAsync(F())).Code);
    }

    public static TheoryData<string?, string, string> MacFailures() => new()
    {
        { TerminalScripts.NoTmuxWhy, RelayReplies.NoTerminal, TerminalScripts.NoTmuxWhy },
        { "tmux could not start a session", RelayReplies.LaunchFailed, "tmux could not start a session" },
        { null, RelayReplies.LaunchFailed, "Couldn't open a terminal for Claude Code." },
    };

    [Theory]
    [MemberData(nameof(MacFailures))]
    public async Task A_mac_launch_that_cannot_place_says_why(string? why, string code, string expected)
    {
        var d = new Desk { MacPlace = (null, why) };
        Assert.Equal(new LaunchRunner.Outcome(code, expected, null), await d.Runner().RunAsync(F()));
        Assert.Empty(d.Delays);
    }

    [Fact]
    public async Task A_windows_launch_is_conhost_with_or_without_an_account()
    {
        var plain = new Desk { Windows = true, Binary = "C:\\c\\claude.exe" };
        plain.ChecksIn("new", Status(cwd: "c:\\W"));
        Assert.Equal("new", (await plain.Runner().RunAsync(F(cwd: "C:\\w"))).SessionId);
        Assert.Equal("conhost.exe", plain.WindowsStarts.Single().FileName);
        Assert.Empty(plain.MacStarts);

        var account = new Desk { Windows = true, Binary = "C:\\c\\claude.exe" };
        account.ChecksIn("new", Status(cwd: "C:\\w"));
        Assert.Equal("new", (await account.Runner().RunAsync(F(cwd: "C:\\w", account: ".claude-b"))).SessionId);
        var expected = Path.Combine(account.Home, ".claude-b");
        var started = account.WindowsStarts.Single();
        Assert.Equal(["cmd.exe", "/k", "C:\\c\\claude.exe"], started.ArgumentList);
        Assert.Equal(expected, started.Environment["CLAUDE_CONFIG_DIR"]);
        Assert.DoesNotContain(expected, RelayAccountsTests.FinalCommandLine(started));
    }

    // CB-397: every CLI's variable carries the absolute folder, a settings entry
    // that is already absolute passes through, and naming the CLI's own default
    // folder sets no variable at all.
    public static TheoryData<string, string, string, string> HomeVariables() => new()
    {
        { "claude", ".claude-b", ".claude-b", "CLAUDE_CONFIG_DIR" },
        { "codex", ".codex-b", ".codex-b", "CODEX_HOME" },
        { "grok", ".grok-b", ".grok-b", "GROK_HOME" },
    };

    [Theory]
    [MemberData(nameof(HomeVariables))]
    public async Task A_relative_account_reaches_each_clis_variable_as_an_absolute_folder(string cli, string entry, string rel, string variable)
    {
        var d = new Desk { Choices = [new("Default", null), new("named", entry)] };
        d.ChecksIn("new", Status(cli == "codex" ? SessionSource.Codex : cli == "grok" ? SessionSource.Grok : SessionSource.ClaudeCode, "/w"));
        Assert.Equal("new", (await d.Runner().RunAsync(F(cli: cli, account: entry))).SessionId);

        var command = d.MacStarts.Single().Command;
        Assert.Contains("env " + variable + "=", command);
        Assert.Equal(NewChatCommand.LaunchLine("/bin/zsh", "/bin/claude", NewChatCommand.LaunchArgs(LaunchGate.CliFor(cli), "", "", ""), (LaunchGate.CliFor(cli), Path.Combine(d.Home, rel)), "/w"), command);
    }

    [Theory]
    [InlineData("claude", ".claude")]
    [InlineData("codex", ".codex")]
    [InlineData("grok", ".grok")]
    public async Task A_named_account_that_is_the_clis_default_folder_sets_no_variable(string cli, string entry)
    {
        var d = new Desk { Choices = [new("Default", null), new("named", entry)] };
        d.ChecksIn("new", Status(cwd: "/w"));
        await d.Runner().RunAsync(F(cli: cli, account: entry));
        Assert.DoesNotContain("env ", d.MacStarts.Single().Command);
        Assert.DoesNotContain("_CONFIG_DIR", d.MacStarts.Single().Command);
        Assert.DoesNotContain("_HOME=", d.MacStarts.Single().Command);
    }

    [Fact]
    public async Task An_absolute_settings_entry_passes_through_unchanged()
    {
        var d = new Desk();
        var abs = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "elsewhere", ".claude-z"));
        d.Choices = [new("Default", null), new("abs", abs)];
        d.ChecksIn("new", Status(cwd: "/w"));
        await d.Runner().RunAsync(F(account: abs));
        Assert.Equal(NewChatCommand.LaunchLine("/bin/zsh", "/bin/claude", [], (NewChatCli.ClaudeCode, abs), "/w"), d.MacStarts.Single().Command);
    }

    // Without a Home seam the real user profile is what a relative entry resolves against.
    [Fact]
    public async Task Without_a_home_seam_the_user_profile_folder_is_used()
    {
        var d = new Desk();
        var seams = d.Launch() with { Home = null };
        d.ChecksIn("new", Status(cwd: "/w"));
        var runner = new LaunchRunner(new LaunchRunner.Seams(seams, d.Accounts(), () => d.Sessions, () => d.Now, d.Delay));
        await runner.RunAsync(F(account: ".claude-b"));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(NewChatCommand.LaunchLine("/bin/zsh", "/bin/claude", [], (NewChatCli.ClaudeCode, Path.Combine(home, ".claude-b")), "/w"), d.MacStarts.Single().Command);
        Assert.Equal(home, LaunchRunner.DefaultLaunchSeams().Home!());
    }

    [Fact]
    public async Task Windows_refusals_name_why()
    {
        // An exe cmd would re-parse, under a named account (CB-474: the folder
        // itself no longer meets cmd, so only the exe and args are held to CmdSafe).
        var unsafeExe = new Desk { Windows = true, Binary = "C:\\c%x\\claude.exe" };
        var why = await unsafeExe.Runner().RunAsync(F(cwd: "C:\\w", account: ".claude-b"));
        Assert.Equal(RelayReplies.LaunchFailed, why.Code);
        Assert.Equal("That launch's program path or arguments can't be carried safely into a console for Claude Code.", why.Why);
        Assert.Empty(unsafeExe.WindowsStarts);

        // A script shim handed a message.
        var shim = new Desk { Windows = true, Binary = "C:\\npm\\codex.cmd" };
        var refused = await shim.Runner().RunAsync(F(cli: "codex", cwd: "C:\\w", message: "hi"));
        Assert.Equal("Codex here is a script, which cannot be handed a message safely.", refused.Why);
        Assert.Empty(shim.WindowsStarts);

        // A console that would not open.
        var noPid = new Desk { Windows = true, Binary = "C:\\c\\claude.exe", WindowsPid = null };
        Assert.Equal(new LaunchRunner.Outcome(RelayReplies.LaunchFailed, "Couldn't open a console for Claude Code.", null),
            await noPid.Runner().RunAsync(F(cwd: "C:\\w")));
    }

    // The gate's view of this desk: a parent must be one of its own local
    // CLI sessions, never an OpenClaw conversation.
    [Fact]
    public void The_environment_reflects_the_desk()
    {
        var d = new Desk { Windows = true, DirExists = false, Binary = null,
            Sessions = [("lead", Status()), ("oc", new SessionStatus { Source = SessionSource.OpenClaw })] };
        var env = d.Runner().Environment();

        Assert.True(env.IsWindows);
        Assert.False(env.CliInstalled("claude"));
        Assert.False(env.DirectoryExists("C:\\w"));
        Assert.True(env.InRoster("lead"));
        Assert.False(env.InRoster("oc"));
        Assert.False(env.InRoster("gone"));
    }

    [Fact]
    public void Same_folder_rule()
    {
        Assert.True(LaunchRunner.SameFolder("/w/", "/w", false));
        Assert.False(LaunchRunner.SameFolder("/W", "/w", false));
        Assert.True(LaunchRunner.SameFolder("C:\\W\\", "c:\\w", true));
        Assert.False(LaunchRunner.SameFolder(null, "/w", false));
    }

    // The override that keeps the loopback suites from opening a terminal. It
    // is read at call time, so seams built before it was set (PeerLaunchServer.
    // Shared builds its once per process) still honour it, and nothing built
    // after it is cleared keeps a stale fake.
    [Fact]
    public void TheStartOverrideIsOffByDefaultAndIsReadWhenTheStartIsCalled()
    {
        Assert.Null(LaunchRunner.StartForTests);

        // Built while the override is null, as Shared's is.
        var seams = LaunchRunner.DefaultLaunchSeams();
        var placed = new List<(string, string)>();
        var started = 0;

        LaunchRunner.StartForTests = new LaunchRunner.StartOverride(
            (command, cwd) => { placed.Add((command, cwd)); return ("%9", null); },
            _ => { started++; return 77; });
        try
        {
            Assert.Equal(("%9", (string?)null), seams.PlaceMac("claude", "/w"));
            Assert.Equal(77, seams.StartWindows(new ProcessStartInfo("claude")));
            Assert.Equal([("claude", "/w")], placed);
            Assert.Equal(1, started);
        }
        finally
        {
            LaunchRunner.StartForTests = null;
        }
    }

    // ---- CB-525 ----

    // The start override's failure text reaches the log the seams were built with, and a fake
    // that fails silently, or a seam built with no log, adds nothing and throws nothing.
    [Fact]
    public void AFailedStartSaysWhyInTheLogItWasBuiltWith()
    {
        var lines = new List<string>();
        var seams = LaunchRunner.DefaultLaunchSeams(lines.Add);
        var silent = LaunchRunner.DefaultLaunchSeams();

        LaunchRunner.StartForTests = new LaunchRunner.StartOverride((_, _) => (null, null), _ => null)
        {
            StartError = "Win32Exception: The directory name is invalid.",
        };
        try
        {
            Assert.Null(seams.StartWindows(new ProcessStartInfo("claude")));
            Assert.Equal(["launch start failed: Win32Exception: The directory name is invalid."], lines);
            Assert.Null(silent.StartWindows(new ProcessStartInfo("claude")));

            // A start that worked says nothing, and neither does a failure with no text.
            lines.Clear();
            LaunchRunner.StartForTests = new LaunchRunner.StartOverride((_, _) => (null, null), _ => 5) { StartError = "ignored" };
            Assert.Equal(5, seams.StartWindows(new ProcessStartInfo("claude")));
            LaunchRunner.StartForTests = new LaunchRunner.StartOverride((_, _) => (null, null), _ => null);
            Assert.Null(seams.StartWindows(new ProcessStartInfo("claude")));
            Assert.Empty(lines);
        }
        finally
        {
            LaunchRunner.StartForTests = null;
        }
    }

    // The real start path, without starting anything: a shell-execute info is refused by the
    // CB-525 guard, StartConsole returns null and hands the reason to the note.
    [Fact]
    public void StartConsoleReturnsNullAndNamesTheReasonWhenTheStartThrows()
    {
        var notes = new List<string>();
        Assert.Null(TerminalLauncher.StartConsole(new ProcessStartInfo("conhost.exe") { UseShellExecute = true }, notes.Add));
        Assert.Equal(["InvalidOperationException: CB-525: a scrubbed start must not shell-execute"], notes);
        Assert.Null(TerminalLauncher.StartConsole(new ProcessStartInfo("conhost.exe") { UseShellExecute = true }));
    }

    [Fact]
    public void StartWindowsProcessNamesBothAttemptsWhenBothThrow()
    {
        var notes = new List<string>();
        var asked = new List<bool>();
        Assert.False(TerminalLauncher.StartWindowsProcess(wt =>
        {
            asked.Add(wt);
            return new ProcessStartInfo("x") { UseShellExecute = true };
        }, notes.Add));
        Assert.Equal([true, false], asked);
        Assert.Equal([
            "wt.exe: InvalidOperationException: CB-525: a scrubbed start must not shell-execute",
            "cmd.exe: InvalidOperationException: CB-525: a scrubbed start must not shell-execute"], notes);

        // No note given, and a builder that has nothing to start, are both quiet false.
        Assert.False(TerminalLauncher.StartWindowsProcess(_ => new ProcessStartInfo("x") { UseShellExecute = true }));
        Assert.False(TerminalLauncher.StartWindowsProcess(_ => null, notes.Add));
    }

    // The runner's own answer for a console that will not open, for the default account and a
    // named one, and the start info it handed over: never shell-execute, so the scrub can run.
    [Theory]
    [InlineData(null)]
    [InlineData(".claude-b")]
    public async Task AConsoleThatWillNotOpenIsLaunchFailedForBothAccountKinds(string? account)
    {
        var desk = new Desk { Windows = true, Binary = @"C:\bin\claude.exe", WindowsPid = null };
        var outcome = await desk.Runner().RunAsync(new LaunchFields(@"C:\w", "claude", "", "", "", "", "n", 0, account ?? ""));

        Assert.Equal(new LaunchRunner.Outcome(RelayReplies.LaunchFailed, "Couldn't open a console for Claude Code.", null), outcome);
        var start = desk.WindowsStarts.Single();
        Assert.False(start.UseShellExecute);
        Assert.Same(start, AgentEnvironment.Scrubbed(start));
    }

    // .NET puts the working directory in a Win32Exception's message; the log must not carry it.
    [Fact]
    public void AStartFailureNeverCarriesTheFolder()
    {
        const string folder = @"C:\Secret\Folder-cb525";
        var start = new ProcessStartInfo("conhost.exe") { WorkingDirectory = folder };
        var win32 = new System.ComponentModel.Win32Exception(267,
            "An error occurred trying to start process 'conhost.exe' with working directory '" + folder + "'. The directory name is invalid.");

        var text = TerminalLauncher.StartFailure(win32, start);
        Assert.StartsWith("Win32Exception: 267 ", text);
        Assert.DoesNotContain("Secret", text);

        // Any other exception keeps its message, with the folder (any case) taken out of it.
        var other = TerminalLauncher.StartFailure(new IOException("cannot open " + folder.ToUpperInvariant() + " now"), start);
        Assert.Equal("IOException: cannot open <folder> now", other);

        // No start info, or no folder on it: the message is as it was.
        Assert.Equal("IOException: x", TerminalLauncher.StartFailure(new IOException("x"), null));
        Assert.Equal("IOException: x", TerminalLauncher.StartFailure(new IOException("x"), new ProcessStartInfo("a")));
    }
}

