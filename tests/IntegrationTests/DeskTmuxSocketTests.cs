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

    public DeskTmuxSocketTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        if (Tmux() is { } tmux)
        {
            Run(tmux, "kill-server");
            Run(tmux, "-L", TerminalScripts.DesktopSocketName, "kill-server");
        }
        try { Directory.Delete(_tmp, recursive: true); } catch { }
    }

    private static string? Tmux() =>
        new[] { "/opt/homebrew/bin/tmux", "/usr/local/bin/tmux", "/usr/bin/tmux" }.FirstOrDefault(File.Exists);

    private (int Code, string Out) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.Environment["TMUX_TMPDIR"] = _tmp;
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

    public AttachedPlacementProbeTests() => Directory.CreateDirectory(_tmp);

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

    // A hung probe: run-shell waits for its command, so the caller's time box is what ends
    // it. Under the bound the verdict is the safe one. (The server's job is a short sleep.)
    [Fact]
    public void A_probe_that_hangs_is_ended_by_the_time_box_and_reads_as_no()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        Assert.True(Run(tmux, 10_000, "-f", "/dev/null", "new-session", "-d", "-s", "a", "sleep 60").Ok);

        var clock = Stopwatch.StartNew();
        var (ran, stdout) = Run(tmux, 600, "run-shell", "sleep 8; echo probe-rc=0");
        clock.Stop();

        Assert.False(ran);
        Assert.True(clock.ElapsedMilliseconds < 4000, "the time box did not end the probe: " + clock.ElapsedMilliseconds + " ms");
        Assert.Equal(AttachedPlacement.Keychain.Unreachable, AttachedPlacement.Read(ran, stdout));
    }
}
