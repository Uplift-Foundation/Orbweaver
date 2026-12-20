using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

// CB-554: a send to an idle session whose tmux pane is too short for Claude Code to draw its
// prompt box, against a real tmux server. The pane runs a stand-in for Claude Code that draws
// the captured prompt screen (ShortPaneFixtures.Rows9) when it is at least 8 rows tall and the
// captured one-line status (Rows3) when it is not, redrawing on SIGWINCH as the real one does.
// Eight panes tiled into a 12-row window leave the first 3 rows tall, the shape of the
// ssky-org window that started this; a 9-row window leaves it 2 (measured, tmux 3.7c).
// TMUX_TMPDIR and HOME point at scratch directories so no real server is touched. Skipped
// where tmux is missing; CI's macOS leg must have it.
//
// CB-554 reopened: a short pane is typed into without a zoom whenever Claude Code's record is
// there (`record` below), attached or not, and zoomed only in JudgeBlind's one corner: no
// record, 1-2 rows, other panes in the window.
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
    private SessionStatus ShortPane(string tmux, bool tiled = true, int rows = 12, string? shortScreen = null, int width = 80)
    {
        File.WriteAllText(Path.Combine(_tmp, "tall.txt"), ShortPaneFixtures.Rows9 + "\n");
        File.WriteAllText(Path.Combine(_tmp, "short.txt"), (shortScreen ?? ShortPaneFixtures.Rows3) + "\n");
        var script = Path.Combine(_tmp, "fake-claude.sh");
        File.WriteAllText(script,
            "#!/bin/bash\n"
            + "draw() { clear; if [ \"$(tput lines)\" -ge 8 ]; then cat \"$1\"; else cat \"$2\"; fi; }\n"
            + "trap 'draw \"$1\" \"$2\"' WINCH\n"
            + "draw \"$1\" \"$2\"\n"
            + "while :; do sleep 0.1; done\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = $"{script} {_tmp}/tall.txt {_tmp}/short.txt";

        Assert.Equal(0, Run(tmux, "-f", "/dev/null", "new-session", "-d", "-s", "s", "-x", width.ToString(), "-y", rows.ToString(), command).Code);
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
        SessionStatus status, Func<SessionStatus, string, Task<bool>> type, string? record = "idle") =>
        TypingGate.GuardedTypeAsync(status, "hello", type, _ => record,
            s => TmuxScreenReader.Instance.ReadAsync(s), null, probe: PaneProbe.Real);

    private static Task<bool> Typed(SessionStatus _, string __) => Task.FromResult(true);

    // The headline case: Warren's. An attached 3-row pane in a tiled window, at its prompt, with
    // Claude Code's record there. Typed, never zoomed, and the pane is exactly as it was.
    [Fact]
    public async Task An_attached_three_row_pane_is_typed_into_and_never_zoomed_or_resized()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);
        AttachAClient(tmux, status);
        var before = await Geometry(status);
        Assert.Equal((3, 1, 8), (before.Height, before.Attached, before.Panes));

        PaneGeometry? whileTyping = null;
        var (typed, refusal, _) = await Send(status, async (s, _) => { whileTyping = await Geometry(s); return true; });

        Assert.True(typed, refusal);
        Assert.Equal(before, whileTyping);
        Assert.Equal(before, await Geometry(status));
    }

    // Its paired negative: the same pane, the record says `waiting`. Nothing is typed.
    [Fact]
    public async Task The_same_attached_pane_with_a_waiting_record_is_refused_and_nothing_is_typed()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);
        AttachAClient(tmux, status);
        var typedCalls = 0;

        var (typed, refusal, _) = await Send(status, (_, _) => { typedCalls++; return Task.FromResult(true); }, record: "waiting");

        Assert.False(typed);
        Assert.Equal(TypingGate.WaitingWhy, refusal);
        Assert.Equal(0, typedCalls);
        Assert.False((await Geometry(status)).Zoomed);
    }

    // No record (a teammate): a stand-in showing a real 3-row `/permissions` screen, or a real
    // permission prompt, is refused by its mark; the same pane at the idle prompt is typed into.
    // One 100x3 pane, the width the screens were captured at: Claude Code lays out at the pane's
    // width, so a 100-column capture shown in a narrower tile would wrap as no real screen does.
    [Theory]
    [InlineData("dlg-permissions-h3", false)]
    [InlineData("dlg-permission-h3", false)]
    [InlineData("idle-h3", true)]
    public async Task With_no_record_a_short_pane_is_judged_by_its_dialog_marks(string screen, bool types)
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux, tiled: false, rows: 3, width: 100, shortScreen: ShortScreenFixtures.Screens[screen]);
        AttachAClient(tmux, status);
        // Attaching resizes the window, and the stand-in clears and redraws on SIGWINCH: wait for
        // the redrawn screen, or the gate reads the blank moment in between.
        var last = ShortScreenFixtures.Screens[screen].Split('\n').Last(l => l.Trim().Length > 0).Trim();
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until && !Run(tmux, "capture-pane", "-p", "-t", status.TmuxPane).Out.Contains(last, StringComparison.Ordinal))
            Thread.Sleep(50);
        await Task.Delay(300);
        Assert.Contains(last, Run(tmux, "capture-pane", "-p", "-t", status.TmuxPane).Out);
        var typedCalls = 0;

        var (typed, refusal, _) = await Send(status, (_, _) => { typedCalls++; return Task.FromResult(true); }, record: null);

        Assert.Equal(types, typed);
        Assert.Equal(types ? null : TypingGate.ShortDialogWhy, refusal);
        Assert.Equal(types ? 1 : 0, typedCalls);
        Assert.False((await Geometry(status)).Zoomed);
    }

    // JudgeBlind's one corner: no record, 2 rows, other panes. Zoomed to read, typed, put back,
    // with a client attached (#564 never zoomed an attached pane; nobody is asked to act now).
    [Fact]
    public async Task A_two_row_pane_with_no_record_is_typed_into_while_zoomed_and_is_unzoomed_afterwards_even_attached()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux, rows: 9);
        AttachAClient(tmux, status);

        var before = await Geometry(status);
        Assert.True(before.TooShort, before.Describe());
        Assert.Equal((2, 1), (before.Height, before.Attached));

        PaneGeometry? whileTyping = null;
        var (typed, refusal, _) = await Send(status, async (s, _) =>
        {
            whileTyping = await Geometry(s);
            return true;
        }, record: null);

        Assert.True(typed, refusal);
        Assert.True(whileTyping!.Value.Zoomed);
        Assert.False(whileTyping.Value.TooShort, whileTyping.Value.Describe());
        var after = await Geometry(status);
        Assert.False(after.Zoomed);
        Assert.Equal(before.Height, after.Height);
    }

    [Fact]
    public async Task A_zoomed_two_row_pane_is_unzoomed_when_typing_throws()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux, rows: 9);

        await Assert.ThrowsAsync<IOException>(() => Send(status, (_, _) => throw new IOException("send-keys died"), record: null));

        Assert.False((await Geometry(status)).Zoomed);
    }

    // QA F1: two sends at once to one short pane. Each types while the pane is zoomed, they never
    // overlap, and the pane ends unzoomed (a double toggle would leave it zoomed for good).
    [Fact]
    public async Task Two_concurrent_sends_to_one_short_pane_zoom_it_one_at_a_time_and_leave_it_unzoomed()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux, rows: 9);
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

        var results = await Task.WhenAll(Send(status, Type, record: null), Send(status, Type, record: null));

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

    // A one-pane window, 1 and 3 rows, record or not: typed at once, with no two-second wait on
    // a pane that cannot change and nothing zoomed (there is nothing to zoom over).
    [Theory]
    [InlineData(1, "idle")]
    [InlineData(1, null)]
    [InlineData(3, null)]
    public async Task A_one_pane_short_window_is_typed_into_at_once(int rows, string? record)
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux, tiled: false, rows: rows);
        Assert.Equal(rows, (await Geometry(status)).Height);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var (typed, refusal, _) = await Send(status, Typed, record);

        Assert.True(typed, refusal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
        Assert.False((await Geometry(status)).Zoomed);
    }

    // CB-554 QA batch: a fresh session's transcript does not exist until its first message. A
    // first blind send that creates it is confirmed; one that never arrives is reported, not
    // counted as taken because there was no file to watch.
    [Fact]
    public async Task A_first_blind_send_to_a_fresh_session_with_no_transcript_file_yet_is_still_checked()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);
        status.Source = SessionSource.ClaudeCode;
        status.TranscriptPath = Path.Combine(_tmp, "fresh.jsonl");
        Assert.False(File.Exists(status.TranscriptPath));

        var (lost, lostWhy, _) = await Send(status, Typed);
        Assert.False(lost);
        Assert.Equal(TypingGate.UnconfirmedWhy, lostWhy);

        BlindSendReceipt.Clear(status);
        var (arrived, why, _) = await Send(status, (_, text) =>
        {
            File.WriteAllText(status.TranscriptPath,
                System.Text.Json.JsonSerializer.Serialize(new { type = "user", origin = new { kind = "human" }, message = new { content = text } }) + "\n");
            return Task.FromResult(true);
        });
        Assert.True(arrived, why);
    }

    // The receipt against a real transcript file: a blind send whose message is written to the
    // transcript is confirmed; one that never arrives is reported as not taken, and the pane is
    // latched until the transcript moves.
    [Fact]
    public async Task A_blind_send_is_confirmed_from_the_real_transcript_or_reported_as_not_taken()
    {
        if (OperatingSystem.IsWindows() || Tmux() is not { } tmux) return;
        using var _ = Scope();
        var status = ShortPane(tmux);
        status.Source = SessionSource.ClaudeCode;
        status.TranscriptPath = Path.Combine(_tmp, "t.jsonl");
        File.WriteAllText(status.TranscriptPath, "{\"type\":\"summary\"}\n");

        var (arrived, why, _) = await Send(status, (_, text) =>
        {
            File.AppendAllText(status.TranscriptPath,
                System.Text.Json.JsonSerializer.Serialize(new { type = "user", origin = new { kind = "human" }, message = new { content = text } }) + "\n");
            return Task.FromResult(true);
        });
        Assert.True(arrived, why);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (lost, lostWhy, _) = await Send(status, Typed);
        Assert.False(lost);
        Assert.Equal(TypingGate.UnconfirmedWhy, lostWhy);
        Assert.True(clock.Elapsed >= BlindSendReceipt.Window, clock.Elapsed.ToString());

        var typedCalls = 0;
        var (latched, latchedWhy, _) = await Send(status, (_, _) => { typedCalls++; return Task.FromResult(true); });
        Assert.False(latched);
        Assert.Equal(TypingGate.LatchedWhy, latchedWhy);
        Assert.Equal(0, typedCalls);

        File.AppendAllText(status.TranscriptPath, "{\"type\":\"assistant\"}\n");
        Assert.False(BlindSendReceipt.IsLatched(status, BlindSendReceipt.Seams.Real));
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
