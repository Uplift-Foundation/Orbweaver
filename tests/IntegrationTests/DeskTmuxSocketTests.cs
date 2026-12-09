using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

// CB-514: a phone's launch with no attached client goes onto the desk's OWN tmux server
// (`-L orbweaver`), never into whichever default server already exists. Real tmux, with
// TMUX_TMPDIR pointed at a scratch directory so the user's own servers (and a real
// `orbweaver` session) are never touched: both the default socket and `-L orbweaver` live
// under it. Skipped where tmux is not installed (the Windows leg, a Mac without it): named
// in the PR body.
public class DeskTmuxSocketTests : IDisposable
{

    // Short on purpose: a unix socket path is capped at 104 bytes.
    private readonly string _tmp = Path.Combine("/tmp", "cb514-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _home = Path.Combine(Path.GetTempPath(), "cb514h-" + Guid.NewGuid().ToString("N")[..8]);

    // The launch seams under test (LaunchRunner.ReadPane / PressKey / ClosePane, and
    // TerminalLauncher.PlaceForPhone) start tmux themselves, so the scratch TMUX_TMPDIR and HOME
    // reach them through TmuxChildEnv, an AsyncLocal scope each such test opens: it flows into
    // that test's awaited code and nowhere else, so no other test class that starts tmux in
    // parallel can inherit it and the process environment is never touched.
    private IDisposable Scope() => TmuxChildEnv.Use(new Dictionary<string, string?>
    {
        ["TMUX_TMPDIR"] = _tmp,
        ["HOME"] = _home,
        ["TMUX"] = null,
    });

    public DeskTmuxSocketTests()
    {
        Directory.CreateDirectory(_tmp);
        Directory.CreateDirectory(_home);
    }

    public void Dispose()
    {
        if (Tmux() is { } tmux)
        {
            Run(tmux, "kill-server");
            Run(tmux, "-L", TerminalScripts.DesktopSocketName, "kill-server");
        }
        try { Directory.Delete(_tmp, recursive: true); } catch { }
        try { Directory.Delete(_home, recursive: true); } catch { }
    }

    // A real-tmux test that returns early where tmux is missing reads as a pass. On a Mac in
    // CI that must be red, not silent: the macOS legs have tmux, and this proves it.
    [Fact]
    public void Where_these_tests_must_run_tmux_is_installed()
    {
        if (OperatingSystem.IsWindows()) return;
        if (Environment.GetEnvironmentVariable("CI") == "true" && OperatingSystem.IsMacOS())
            Assert.NotNull(Tmux());
    }

    private static string? Tmux() =>
        new[] { "/opt/homebrew/bin/tmux", "/usr/local/bin/tmux", "/usr/bin/tmux" }.FirstOrDefault(File.Exists);

    private (int Code, string Out) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.Environment["TMUX_TMPDIR"] = _tmp;
        psi.Environment["HOME"] = _home;   // a developer's own ~/.tmux.conf (plugins and all) is never read by these servers
        psi.Environment.Remove("TMUX");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);
        return (p.ExitCode, output);
    }

    [Fact]
    public void The_launch_lands_on_the_desks_server_even_when_a_default_server_exists()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;

        // A default server that is not the desk's, as the ssh-started one on the MacBook was.
        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "anchor", "sleep 60").Code);

        // No desk server yet: has-session says so by exit status, and does not look at the default.
        Assert.NotEqual(0, Run(tmux, TerminalScripts.TmuxDetachedHasSessionArgs()).Code);

        var (code, output) = Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "sleep 60"));
        Assert.Equal(0, code);
        var pane = DeskTmuxPane.FromTmuxOutput(output);
        Assert.NotNull(pane);
        var (socket, id) = DeskTmuxPane.Split(pane!);
        Assert.Contains(Path.GetFileName(_tmp), socket);   // /tmp is /private/tmp on a Mac
        Assert.Equal(TerminalScripts.DesktopSocketName, Path.GetFileName(socket));

        // The default server never saw it; the desk's server holds it.
        Assert.Equal("anchor", Run(tmux, "list-sessions", "-F", "#{session_name}").Out.Trim());
        Assert.Equal("orbweaver", Run(tmux, "-L", "orbweaver", "list-sessions", "-F", "#{session_name}").Out.Trim());
        Assert.Equal(0, Run(tmux, TerminalScripts.TmuxDetachedHasSessionArgs()).Code);

        // A second launch adds a window to the same session on the same server.
        var (code2, output2) = Run(tmux, TerminalScripts.TmuxDetachedArgs(true, _tmp, "sleep 60"));
        Assert.Equal(0, code2);
        var second = DeskTmuxPane.FromTmuxOutput(output2);
        Assert.NotNull(second);
        Assert.Equal(socket, DeskTmuxPane.Split(second!).Socket);
        Assert.NotEqual(pane, second);

        // The launch seams' own addressing reaches it: a look through the pane's status, and a
        // close that takes only that pane (the other window and the anchor stay).
        var status = LaunchRunner.PaneStatus(pane!);
        Assert.Equal(0, Run(tmux, TerminalFocuser.TmuxArgs(status, "display-message", "-p", "-t", status.TmuxPane, "#{pane_id}")).Code);
        Assert.Equal(0, Run(tmux, TerminalScripts.TmuxKillPaneArgs(id, socket)).Code);
        Assert.Equal(1, Run(tmux, "-L", "orbweaver", "list-panes", "-a").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal("anchor", Run(tmux, "list-sessions", "-F", "#{session_name}").Out.Trim());
    }

    // CB-529: `-f /dev/null` leaves stock tmux's `mouse off`, so clicks and the wheel did
    // nothing in the desk's sessions. The server is created through the real launch args and
    // must come up with the mouse on, without reading the user's config.
    [Fact]
    public void The_desks_server_has_the_mouse_on_and_reads_no_user_config()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;

        // Control: a user config that sets a marker option (and mouse off) is not loaded.
        File.WriteAllText(Path.Combine(_home, ".tmux.conf"), "set -g @cb529-marker user-config\nset -g mouse off\n");

        var (code, output) = Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "sleep 60"));
        Assert.Equal(0, code);
        Assert.NotNull(DeskTmuxPane.FromTmuxOutput(output));   // the -P -F line is still the caller's answer

        Assert.Equal("on", Run(tmux, "-L", "orbweaver", "show", "-gv", "mouse").Out.Trim());
        Assert.Equal("", Run(tmux, "-L", "orbweaver", "show", "-gqv", "@cb529-marker").Out.Trim());
    }

    // CB-521: the command a terminal runs to show a new chat on the desk's server. The attach
    // itself needs a tty, so the select-window half is run for real and the whole is
    // syntax-checked; what the attach targets is pinned in the unit tests.
    [Fact]
    public void The_desk_attach_command_selects_the_new_chat_window_on_the_desks_server_only()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;

        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "anchor", "sleep 60").Code);
        var first = DeskTmuxPane.FromTmuxOutput(Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "sleep 60")).Out)!;
        var second = DeskTmuxPane.FromTmuxOutput(Run(tmux, TerminalScripts.TmuxDetachedArgs(true, _tmp, "sleep 60")).Out)!;
        Assert.NotNull(first);
        Assert.NotNull(second);

        string Active() => Run(tmux, "-L", "orbweaver", "list-windows", "-t", "=orbweaver", "-f", "#{window_active}", "-F", "#{pane_id}").Out.Trim();
        Assert.Equal(DeskTmuxPane.Split(second).Pane, Active());   // new-window leaves the newest current

        var command = TerminalScripts.DeskAttachCommand(tmux, first);
        Assert.Equal(0, Run("/bin/sh", "-n", "-c", command).Code);

        var select = command[..command.IndexOf("; unset TMUX", StringComparison.Ordinal)];
        Assert.Equal(0, Run("/bin/sh", "-c", select).Code);
        Assert.Equal(DeskTmuxPane.Split(first).Pane, Active());
        // The default server's session was never touched.
        Assert.Equal("anchor", Run(tmux, "list-sessions", "-F", "#{session_name}").Out.Trim());
    }

    // CB-521 QA: the attach line run by a real sh with a tmux binary and a working directory
    // whose names hold a space and an apostrophe. A stand-in tmux records what it was handed, so
    // the test sees each argument arrive intact and the cd guard land in the right directory.
    [Fact]
    public void The_desk_attach_command_survives_spaces_and_apostrophes_in_the_tmux_path_and_cwd()
    {
        if (OperatingSystem.IsWindows()) return;

        var bin = Path.Combine(_tmp, "o'b bin");
        var cwd = Path.Combine(_tmp, "o'b proj dir");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(cwd);
        var record = Path.Combine(_tmp, "rec.txt");
        var fake = Path.Combine(bin, "tmux");
        File.WriteAllText(fake, "#!/bin/sh\n{ echo \"PWD=$(pwd -P)\"; echo \"TMUX=${TMUX-unset}\"; for a in \"$@\"; do echo \"ARG=$a\"; done; echo --; } >> \"" + record + "\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var line = TerminalScripts.ShellCommandLine(cwd, TerminalScripts.DeskAttachCommand(fake, "%4"));
        Assert.Equal(0, Run("/bin/sh", "-n", "-c", line).Code);
        Assert.Equal(0, Run("/bin/sh", "-c", line).Code);

        var calls = File.ReadAllText(record).Split("--\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, calls.Length);
        var realCwd = new DirectoryInfo(cwd).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(cwd);
        foreach (var call in calls) Assert.Contains("PWD=", call);
        Assert.Contains("ARG=-L\nARG=orbweaver\nARG=select-window\nARG=-t\nARG=%4", calls[0]);
        Assert.Contains("ARG=-L\nARG=orbweaver\nARG=attach\nARG=-t\nARG==orbweaver", calls[1]);
        Assert.Contains("TMUX=unset", calls[1]);
        Assert.EndsWith(Path.GetFileName(realCwd), calls[1].Split('\n')[0]);
    }

    // CB-521 QA: a desk socket left behind by a server that died (kill -9, no cleanup) is not
    // "the desk's session exists"; the has-session probe says no and a fresh start still works.
    [Fact]
    public void A_stale_desk_socket_reads_as_no_session_and_a_fresh_start_still_works()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;

        Assert.Equal(0, Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "sleep 60")).Code);
        var pid = Run(tmux, "-L", "orbweaver", "display-message", "-p", "#{pid}").Out.Trim();
        Assert.True(int.TryParse(pid, out var server), pid);
        Assert.Equal(0, Run("/bin/kill", "-9", server.ToString()).Code);
        Thread.Sleep(300);

        Assert.NotEqual(0, Run(tmux, TerminalScripts.TmuxDetachedHasSessionArgs()).Code);
        var fresh = Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "sleep 60"));
        Assert.Equal(0, fresh.Code);
        Assert.NotNull(DeskTmuxPane.FromTmuxOutput(fresh.Out));
        Assert.Equal(0, Run(tmux, TerminalScripts.TmuxDetachedHasSessionArgs()).Code);
    }

    private string PaneIds(string tmux, params string[] server) =>
        string.Join(",", Run(tmux, [.. server, "list-panes", "-a", "-F", "#{pane_id}"]).Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));

    // Rafaela's #1: the same %N on both servers, with different text on each. A pane id is only
    // unique within one server, so a read, a key or a close that aimed at the wrong one would
    // still "succeed"; only different text and a surviving pane can tell.
    [Fact]
    public async Task The_same_pane_id_on_both_servers_is_read_pressed_and_closed_on_the_right_one()
    {
        using var scope = Scope();
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;

        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "anchor", "echo DEFAULT-TEXT; exec cat").Code);
        var (_, deskOut) = Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "echo DESK-TEXT; exec cat"));
        var desk = DeskTmuxPane.FromTmuxOutput(deskOut)!;
        Assert.NotNull(desk);
        // A second desk window, so closing the first leaves the desk server alive to inspect.
        Assert.Equal(0, Run(tmux, TerminalScripts.TmuxDetachedArgs(true, _tmp, "echo DESK-TWO; exec cat")).Code);

        // The premise: both servers hand out %0.
        Assert.Equal("%0", DeskTmuxPane.Split(desk).Pane);
        Assert.Equal("%0", PaneIds(tmux));

        string Contains(string? screen, string needle) => (screen ?? "").Contains(needle) ? needle : "-";
        // Poll until the pane holds the text the test wrote, so the assert never sees an earlier
        // screen (a loaded runner shows the shell's blank or "-" screen before the echo lands).
        async Task<string?> Read(string pane, string needle)
        {
            // One deadline for the whole wait, not a count of reads: a read is a process spawn of unknown
            // length, and callers nest this in loops of their own (CB-542: 30 x 300 reads is a 30-minute hang).
            string? screen = null;
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                screen = await LaunchRunner.ReadPane(pane);
                if ((screen ?? "").Contains(needle) || DateTime.UtcNow > deadline) return screen;
                await Task.Delay(100);
            }
        }

        // Read: each pane answers with its own text.
        var deskScreen = await Read(desk, "DESK-TEXT");
        var defaultScreen = await Read("%0", "DEFAULT-TEXT");
        Assert.Equal("DESK-TEXT", Contains(deskScreen, "DESK-TEXT"));
        Assert.Equal("-", Contains(deskScreen, "DEFAULT-TEXT"));
        Assert.Equal("DEFAULT-TEXT", Contains(defaultScreen, "DEFAULT-TEXT"));
        Assert.Equal("-", Contains(defaultScreen, "DESK-TEXT"));

        // Press: a key through the real seam reaches only the desk pane (cat echoes it; a digit is a key the seam presses).
        var pressed = await LaunchRunner.PressKey(desk, "7", _ => true);
        Assert.True(pressed.Pressed);
        var after = await Read(desk, "7") ?? "";
        Assert.Contains("7", after);
        Assert.DoesNotContain("7", await Read("%0", "DEFAULT-TEXT") ?? "");

        // Close: the real seam kills the desk pane only. The default server's %0 survives, and
        // the desk server keeps its other window.
        await LaunchRunner.ClosePane(desk);
        for (var i = 0; i < 30 && PaneIds(tmux, "-L", "orbweaver").Split(',', StringSplitOptions.RemoveEmptyEntries).Length > 1; i++) await Task.Delay(100);
        Assert.Equal("%0", PaneIds(tmux));
        Assert.Single(PaneIds(tmux, "-L", "orbweaver").Split(',', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("DEFAULT-TEXT", await Read("%0", "DEFAULT-TEXT") ?? "");
    }

    // Rafaela's #2, through the real PlaceForPhone: a session literally named `orbweaver` on the
    // DEFAULT server and no desk server. has-session must be asked on the desk socket, so the
    // launch creates the session there and does not add a window to the default one.
    [Fact]
    public void A_default_session_named_orbweaver_does_not_make_the_launch_join_it()
    {
        using var scope = Scope();
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "orbweaver", "sleep 60").Code);

        var (pane, why) = TerminalLauncher.PlaceForPhone("sleep 60", _tmp);
        Assert.Null(why);
        Assert.StartsWith(DeskTmuxPane.Prefix, pane);

        Assert.Equal("orbweaver", Run(tmux, "-L", "orbweaver", "list-sessions", "-F", "#{session_name}").Out.Trim());
        Assert.Single(Run(tmux, "-L", "orbweaver", "list-panes", "-a").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        // The default server's own `orbweaver` still has its one window and nothing else came.
        Assert.Single(Run(tmux, "list-windows", "-t", "orbweaver:").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Single(Run(tmux, "list-panes", "-a").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    // The reverse: a desk session that exists is found by has-session (exit 0) and the next launch
    // is a new-window on the desk socket; the default server is untouched.
    [Fact]
    public void An_existing_desk_session_gets_a_window_and_the_default_server_is_untouched()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "orbweaver", "sleep 60").Code);
        Assert.Equal(0, Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "sleep 60")).Code);

        Assert.Equal(0, Run(tmux, TerminalScripts.TmuxDetachedHasSessionArgs()).Code);
        Assert.Equal(0, Run(tmux, TerminalScripts.TmuxDetachedArgs(true, _tmp, "sleep 60")).Code);

        Assert.Equal(2, Run(tmux, "-L", "orbweaver", "list-windows", "-t", "orbweaver:").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Single(Run(tmux, "list-windows", "-t", "orbweaver:").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    // Rafaela's #3: with no server anywhere, a launch starts the desk's and no default one.
    [Fact]
    public void A_launch_with_no_server_anywhere_starts_no_default_server()
    {
        using var scope = Scope();
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        Assert.NotEqual(0, Run(tmux, "list-sessions").Code);   // none to begin with

        var (pane, why) = TerminalLauncher.PlaceForPhone("sleep 60", _tmp);
        Assert.Null(why);
        Assert.NotNull(pane);

        Assert.Equal("orbweaver", Run(tmux, "-L", "orbweaver", "list-sessions", "-F", "#{session_name}").Out.Trim());
        Assert.NotEqual(0, Run(tmux, "list-sessions").Code);    // still no default server
    }

    // Rafaela's #6 / the lead's #6: PlaceForPhone's own glue, with a client ATTACHED to a default
    // server. Whether the attached path or the desk's server is right depends on whether that
    // server can reach the keychain, which here depends on how the test's server was started
    // (a developer's ssh shell cannot, a GUI session or a CI runner may), so the claim is that
    // the launch agrees with the same probe run directly: unreachable means a pane on
    // `-L orbweaver` and NO new window on the default server; reachable means the attached
    // client's own session gets the window.
    [Fact]
    public void A_launch_with_a_client_attached_follows_the_probe_of_that_server()
    {
        using var scope = Scope();
        if (!OperatingSystem.IsMacOS() || Tmux() is not { } tmux || !File.Exists("/usr/bin/script")) return;
        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "anchor", "sleep 60").Code);

        var psi = new ProcessStartInfo("/usr/bin/script") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (string.IsNullOrEmpty(psi.Environment.TryGetValue("TERM", out var term) ? term : null)) psi.Environment["TERM"] = "xterm-256color";   // a headless runner may have none
        psi.Environment["TMUX_TMPDIR"] = _tmp;   // the client is a child of the test process, so it is told here, not by the process environment
        psi.Environment["HOME"] = _home;
        psi.Environment.Remove("TMUX");
        foreach (var a in new[] { "-q", "/dev/null", tmux, "attach", "-t", "anchor" }) psi.ArgumentList.Add(a);
        using var client = Process.Start(psi)!;
        client.OutputDataReceived += (_, _) => { };
        client.BeginOutputReadLine();
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Run(tmux, "list-clients", "-F", "#{client_session}").Out.Trim() != "anchor")
            {
                Assert.True(DateTime.UtcNow < deadline, "the tmux client never attached");
                Thread.Sleep(100);
            }

            var served = Run(tmux, "run-shell", AttachedPlacement.ProbeScript).Out;
            var canReach = AttachedPlacement.Read(true, served) == AttachedPlacement.Keychain.Reachable;

            var (pane, why) = TerminalLauncher.PlaceForPhone("sleep 60", _tmp);
            Assert.Null(why);
            Assert.NotNull(pane);

            var defaultWindows = Run(tmux, "list-windows", "-t", "anchor:").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            if (canReach)
            {
                Assert.False(pane!.StartsWith(DeskTmuxPane.Prefix));   // the attached client's session
                Assert.Equal(2, defaultWindows);
            }
            else
            {
                Assert.StartsWith(DeskTmuxPane.Prefix, pane);          // the desk's own server
                Assert.Equal(1, defaultWindows);                      // no new window on the default server
                Assert.Equal("orbweaver", Run(tmux, "-L", "orbweaver", "list-sessions", "-F", "#{session_name}").Out.Trim());
            }
        }
        finally
        {
            try { client.Kill(true); } catch { }
        }
    }

    // CB-514: a user's tmux config must not run in the desk's server. Measured on the MacBook:
    // ~/.tmux.conf loads tmux-resurrect and continuum with restore on, and a new server
    // started with it recreated the user's saved sessions. Here a scratch HOME carries a config
    // whose run-shell leaves a marker: a default server (the control) runs it, the desk's does not.
    [Fact]
    public void The_desks_server_runs_no_user_config_while_a_default_server_does()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        var marker = Path.Combine(_home, "config-ran");
        File.WriteAllText(Path.Combine(_home, ".tmux.conf"), "run-shell \"touch '" + marker + "'\"\n");

        bool WaitForMarker(int ms)
        {
            for (var waited = 0; waited < ms; waited += 100)
            {
                if (File.Exists(marker)) return true;
                Thread.Sleep(100);
            }
            return File.Exists(marker);
        }

        // Control: a server started with the user's config runs it.
        Assert.Equal(0, Run(tmux, "new-session", "-d", "-s", "ctl", "sleep 60").Code);
        Assert.True(WaitForMarker(5000), "the control server never ran the config, so the test proves nothing");
        File.Delete(marker);
        Run(tmux, "kill-server");

        // The desk's server: up and holding the session, and the config never ran.
        var (code, output) = Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "sleep 60"));
        Assert.Equal(0, code);
        Assert.NotNull(DeskTmuxPane.FromTmuxOutput(output));
        Assert.False(WaitForMarker(2500), "the user's config ran in the desk's server");
        Assert.Single(Run(tmux, "-L", "orbweaver", "list-sessions", "-F", "#{session_name}").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    // The negative control: the arguments this replaced put the session on the default server,
    // which is the bug. If this stopped holding the test above would prove nothing about the
    // default server being avoided.
    [Fact]
    public void Control_the_old_arguments_joined_the_default_server()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "anchor", "sleep 60").Code);

        var old = new[] { "new-session", "-d", "-s", "orbweaver", "-c", _tmp, "-P", "-F", "#{pane_id}", "sleep 60" };
        Assert.Equal(0, Run(tmux, old).Code);

        var onDefault = Run(tmux, "list-sessions", "-F", "#{session_name}").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("orbweaver", onDefault);
        Assert.Contains("anchor", onDefault);
    }
}

// CB-514: the probe the desk runs inside an attached client's server, on real tmux.
public class AttachedPlacementProbeTests : IDisposable
{
    private readonly string _tmp = Path.Combine("/tmp", "cb514p-" + Guid.NewGuid().ToString("N")[..8]);


    // TerminalFocuser.TryRun starts tmux as this process's child, so the scratch directory is
    // this process's environment too (serialised by the collection, restored in Dispose).
    public AttachedPlacementProbeTests()
    {
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        if (Tmux() is { } tmux) Run(tmux, 10_000, "kill-server");
        try { Directory.Delete(_tmp, recursive: true); } catch { }
    }

    private static string? Tmux() =>
        new[] { "/opt/homebrew/bin/tmux", "/usr/local/bin/tmux", "/usr/bin/tmux" }.FirstOrDefault(File.Exists);

    private (bool Ok, string Out) Run(string exe, int timeoutMs, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.Environment["TMUX_TMPDIR"] = _tmp;
        psi.Environment.Remove("TMUX");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (false, ""); }
        return (p.ExitCode == 0, outTask.GetAwaiter().GetResult());
    }

    // The server runs the probe and the desk reads it: the verdict equals what the same
    // command says when this process runs it (here: the CI runner's / developer's own
    // keychain situation, either answer), so the plumbing is what is proved. The split
    // between an ssh-started and a GUI-started server was measured on the MacBook and
    // is in the PR; a headless runner cannot reproduce it.
    [Fact]
    public void The_servers_own_answer_is_what_the_desk_reads()
    {
        if (!OperatingSystem.IsMacOS() || Tmux() is not { } tmux) return;
        Assert.True(Run(tmux, 10_000, "-f", "/dev/null", "new-session", "-d", "-s", "a", "sleep 60").Ok);

        var direct = Run("/bin/sh", 10_000, "-c", "security show-keychain-info \"$HOME/Library/Keychains/login.keychain-db\" >/dev/null 2>&1; echo $?");
        var expected = direct.Out.Trim() == "0" ? AttachedPlacement.Keychain.Reachable : AttachedPlacement.Keychain.Unreachable;

        var (ran, stdout) = Run(tmux, 10_000, AttachedPlacement.ProbeArgs());
        Assert.True(ran);
        Assert.Contains("probe-rc=", stdout);
        Assert.Equal(expected, AttachedPlacement.Read(ran, stdout));
    }

    // A hung probe, through production code: TerminalFocuser.TryRun is what the launch calls,
    // with AttachedPlacement.ProbeTimeoutMs. run-shell waits for its command, so the time box
    // is what ends it; under the bound the verdict is the safe one. Killing the tmux CLIENT
    // does not kill the server's own run-shell job (named in the PR): a truly hung
    // `security` would linger in the server; here the job is a short sleep.
    [Fact]
    public void A_probe_that_hangs_is_ended_by_the_production_time_box_and_reads_as_no()
    {
        using var scope = TmuxChildEnv.Use(new Dictionary<string, string?> { ["TMUX_TMPDIR"] = _tmp, ["TMUX"] = null });
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        Assert.True(Run(tmux, 10_000, "-f", "/dev/null", "new-session", "-d", "-s", "a", "sleep 60").Ok);

        var clock = Stopwatch.StartNew();
        var ran = TerminalFocuser.TryRun(tmux, 600, out var stdout, "run-shell", "sleep 8; echo probe-rc=0");
        clock.Stop();

        Assert.False(ran);
        Assert.True(clock.ElapsedMilliseconds < 4000, "the time box did not end the probe: " + clock.ElapsedMilliseconds + " ms");
        Assert.Equal(AttachedPlacement.Keychain.Unreachable, AttachedPlacement.Read(ran, stdout));
    }
}
