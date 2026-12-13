using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

// CB-554: a send to an idle session whose tmux pane is too short for Claude Code to draw its
// prompt box, against a real tmux server. The pane runs a stand-in for Claude Code that draws
// the captured prompt screen (ShortPaneFixtures.Rows9) when it is at least 8 rows tall and the
// captured one-line status (Rows3) when it is not, redrawing on SIGWINCH as the real one does.
// Eight panes tiled into a 12-row window leave each 3 rows tall, the shape of the
// ssky-org window that started this. TMUX_TMPDIR and HOME point at scratch directories so no
// real server is touched. Skipped where tmux is missing; CI's macOS leg must have it.
public class ShortPaneTypingGateTmuxTests : IDisposable
{
    private readonly string _tmp = Path.Combine("/tmp", "cb554-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _home = Path.Combine(Path.GetTempPath(), "cb554h-" + Guid.NewGuid().ToString("N")[..8]);
    private Process? _client;

    public ShortPaneTypingGateTmuxTests()
    {
        Directory.CreateDirectory(_tmp);
        Directory.CreateDirectory(_home);
    }

    public void Dispose()
    {
        try { _client?.Kill(); } catch { }
        if (Tmux() is { } tmux) Run(tmux, "kill-server");
        try { Directory.Delete(_tmp, recursive: true); } catch { }
        try { Directory.Delete(_home, recursive: true); } catch { }
    }

    private static string? Tmux() =>
        new[] { "/opt/homebrew/bin/tmux", "/usr/local/bin/tmux", "/usr/bin/tmux" }.FirstOrDefault(File.Exists);

    [Fact]
    public void Where_these_tests_must_run_tmux_is_installed()
    {
        if (OperatingSystem.IsWindows()) return;
        if (Environment.GetEnvironmentVariable("CI") == "true" && OperatingSystem.IsMacOS())
            Assert.NotNull(Tmux());
    }

    private (int Code, string Out) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.Environment["TMUX_TMPDIR"] = _tmp;
        psi.Environment["HOME"] = _home;
        psi.Environment.Remove("TMUX");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);
        return (p.ExitCode, output);
    }

    private IDisposable Scope() => TmuxChildEnv.Use(new Dictionary<string, string?>
    {
        ["TMUX_TMPDIR"] = _tmp,
        ["HOME"] = _home,
        ["TMUX"] = null,
    });

    // The stand-in, a pane in a tiled window of eight; returns the first pane as a session status.
    private SessionStatus ShortPane(string tmux, bool tiled = true, int rows = 12)
    {
        File.WriteAllText(Path.Combine(_tmp, "tall.txt"), ShortPaneFixtures.Rows9 + "\n");
        File.WriteAllText(Path.Combine(_tmp, "short.txt"), ShortPaneFixtures.Rows3 + "\n");
        var script = Path.Combine(_tmp, "fake-claude.sh");
        File.WriteAllText(script,
            "#!/bin/bash\n"
            + "draw() { clear; if [ \"$(tput lines)\" -ge 8 ]; then cat \"$1\"; else cat \"$2\"; fi; }\n"
            + "trap 'draw \"$1\" \"$2\"' WINCH\n"
            + "draw \"$1\" \"$2\"\n"
            + "while :; do sleep 0.1; done\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = $"{script} {_tmp}/tall.txt {_tmp}/short.txt";

        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "s", "-x", "80", "-y", rows.ToString(), command).Code);
        for (var i = 0; i < (tiled ? 7 : 0); i++)
        {
            Assert.Equal(0, Run(tmux, "split-window", "-t", "s", command).Code);
            Assert.Equal(0, Run(tmux, "select-layout", "-t", "s", "tiled").Code);
        }

        var line = Run(tmux, "list-panes", "-t", "s", "-F", "#{socket_path} #{pane_id}").Out.Split('\n')[0].Split(' ');
        return new SessionStatus { Title = "ssky-07-qa", TmuxSocket = line[0], TmuxPane = line[1], TmuxBin = tmux };
    }

    private static async Task<PaneGeometry> Geometry(SessionStatus status) =>
        (await PaneProbe.Real.Geometry(status))!.Value;

    private void AttachAClient(string tmux, SessionStatus status)
    {
        var psi = new ProcessStartInfo(tmux) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.Environment["TMUX_TMPDIR"] = _tmp;
        psi.Environment["HOME"] = _home;
        psi.Environment.Remove("TMUX");
        foreach (var a in new[] { "-C", "attach", "-t", "s" }) psi.ArgumentList.Add(a);
        _client = Process.Start(psi)!;
        _ = _client.StandardOutput.ReadToEndAsync();
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until
               && Run(tmux, "display-message", "-p", "-t", status.TmuxPane, "#{session_attached}").Out.Trim() != "1")
            Thread.Sleep(50);
    }

    private static Task<(bool Typed, string? Refusal, string? Diagnostic)> Send(
        SessionStatus status, Func<SessionStatus, string, Task<bool>> type) =>
        TypingGate.GuardedTypeAsync(status, "hello", type, _ => "idle",
            s => TmuxScreenReader.Instance.ReadAsync(s), null, probe: PaneProbe.Real);

    [Fact]
    public async Task A_detached_short_pane_is_typed_into_while_zoomed_and_is_unzoomed_afterwards()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);

        var before = await Geometry(status);
        Assert.True(before.TooShort, before.Describe());
        Assert.Equal(0, before.Attached);

        PaneGeometry? whileTyping = null;
        var (typed, refusal, _) = await Send(status, async (s, _) =>
        {
            whileTyping = await Geometry(s);
            return true;
        });

        Assert.True(typed, refusal);
        Assert.True(whileTyping!.Value.Zoomed);
        Assert.False(whileTyping.Value.TooShort, whileTyping.Value.Describe());
        var after = await Geometry(status);
        Assert.False(after.Zoomed);
        Assert.Equal(before.Height, after.Height);
    }

    [Fact]
    public async Task A_detached_short_pane_is_unzoomed_when_typing_throws()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);

        await Assert.ThrowsAsync<IOException>(() => Send(status, (_, _) => throw new IOException("send-keys died")));

        Assert.False((await Geometry(status)).Zoomed);
    }

    [Fact]
    public async Task An_attached_short_pane_is_refused_with_its_size_and_never_zoomed()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);
        AttachAClient(tmux, status);
        var typedCalls = 0;

        var (typed, refusal, diagnostic) = await Send(status, (_, _) => { typedCalls++; return Task.FromResult(true); });

        var after = await Geometry(status);
        Assert.False(typed);
        Assert.Equal(TypingGate.TooShortWhy(after.Height), refusal);
        Assert.Contains($"pane={after.Width}x{after.Height} attached=1", diagnostic);
        Assert.Equal(0, typedCalls);
        Assert.False(after.Zoomed);
        Assert.True(after.TooShort);
    }

    // QA F1: two sends at once to one short pane. Each types while the pane is zoomed, they never
    // overlap, and the pane ends unzoomed (a double toggle would leave it zoomed for good).
    [Fact]
    public async Task Two_concurrent_sends_to_one_short_pane_zoom_it_one_at_a_time_and_leave_it_unzoomed()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);
        var inside = 0;
        var maxInside = 0;
        var zoomedWhileTyping = new List<bool>();

        async Task<bool> Type(SessionStatus s, string text)
        {
            maxInside = Math.Max(maxInside, Interlocked.Increment(ref inside));
            zoomedWhileTyping.Add((await Geometry(s)).Zoomed);
            await Task.Delay(300);
            Interlocked.Decrement(ref inside);
            return true;
        }

        var results = await Task.WhenAll(Send(status, Type), Send(status, Type));

        Assert.All(results, r => Assert.True(r.Typed, r.Refusal));
        Assert.Equal(2, zoomedWhileTyping.Count);
        Assert.All(zoomedWhileTyping, z => Assert.True(z));
        Assert.Equal(1, maxInside);
        Assert.False((await Geometry(status)).Zoomed);
    }

    // QA F2: a pane someone zoomed before the send is read as it is, typed into, and left zoomed.
    [Fact]
    public async Task A_pane_zoomed_beforehand_is_typed_into_without_a_toggle_and_stays_zoomed()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);
        Assert.Equal(0, Run(tmux, TerminalFocuser.TmuxArgs(status, "resize-pane", "-Z", "-t", status.TmuxPane)).Code);
        await Task.Delay(500);

        PaneGeometry? whileTyping = null;
        var (typed, refusal, _) = await Send(status, async (s, _) => { whileTyping = await Geometry(s); return true; });

        Assert.True(typed, refusal);
        Assert.True(whileTyping!.Value.Zoomed);
        Assert.True((await Geometry(status)).Zoomed);
    }

    // QA F3: a one-pane window takes `resize-pane -Z` and does not zoom. Refused with its size,
    // nothing to undo, and no two-second wait on a pane that cannot change.
    [Fact]
    public async Task A_one_pane_short_window_is_refused_with_its_size_at_once()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux, tiled: false, rows: 3);
        Assert.True((await Geometry(status)).TooShort);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var (typed, refusal, _) = await Send(status, (_, _) => Task.FromResult(true));

        Assert.False(typed);
        Assert.Equal(TypingGate.TooShortWhy(3), refusal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
        Assert.False((await Geometry(status)).Zoomed);
    }

    // The control: the same stand-in alone in its window (80x12) reads as a prompt with no zoom
    // at all, so the short-pane result above is the pane's height and not the fake's behaviour.
    [Fact]
    public async Task A_pane_tall_enough_is_typed_into_without_a_zoom()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux, tiled: false);
        Assert.False((await Geometry(status)).TooShort);

        PaneGeometry? whileTyping = null;
        var (typed, refusal, _) = await Send(status, async (s, _) => { whileTyping = await Geometry(s); return true; });

        Assert.True(typed, refusal);
        Assert.False(whileTyping!.Value.Zoomed);
    }

    // Item 4: a desk server Orbweaver creates is no longer born 80x24, so tiling several sessions
    // into it cannot make a 3-row pane.
    [Fact]
    public void The_desks_own_server_is_created_at_an_explicit_size_that_tiles_into_readable_panes()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;

        var (code, _) = Run(tmux, TerminalScripts.TmuxDetachedArgs(false, _tmp, "sleep 60"));
        Assert.Equal(0, code);
        var desk = TerminalScripts.DesktopSocketName;
        for (var i = 0; i < 7; i++)
        {
            Assert.Equal(0, Run(tmux, ["-L", desk, "split-window", "-t", TerminalScripts.DetachedSession, "sleep 60"]).Code);
            Assert.Equal(0, Run(tmux, ["-L", desk, "select-layout", "-t", TerminalScripts.DetachedSession, "tiled"]).Code);
        }

        Assert.Equal("200x50", Run(tmux, "-L", desk, "display-message", "-p", "-t", TerminalScripts.DetachedSession, "#{window_width}x#{window_height}").Out.Trim());
        var heights = Run(tmux, "-L", desk, "list-panes", "-t", TerminalScripts.DetachedSession, "-F", "#{pane_height}").Out
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        Assert.Equal(8, heights.Length);
        Assert.All(heights, h => Assert.True(h >= PaneGeometry.MinPromptRows, $"pane is {h} rows"));
        Run(tmux, "-L", desk, "kill-server");
    }
}
