using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-594's real-machine proof, run by itself against a REAL signed-in Claude
// Desktop profile on a Mac: nobody clicks, types or looks.
//
// Off unless CB_LOOK_LIVE_PROOF=1 (a developer's machine and CI skip it with the
// reason), and macOS only. It launches a real Claude Desktop and starts one real
// session on the account that profile is signed in to, so it is never run by
// accident and never in a suite:
//
//   CB_LOOK_LIVE_PROOF=1 dotnet test tests/IntegrationTests \
//     --filter "FullyQualifiedName~DesktopLookLiveProofTests" --logger "console;verbosity=detailed"
//
// The profile is the durable test profile, never a real one. CB_LOOK_TEST_ROOT
// names its folder; left out, it is ~/Library/Application Support/Orbweaver-LookTest,
// holding an unmodified app copy at bundles/A/Claude.app and the signed-in profile at
// profiles/A. The profile id is therefore `A`, and the look and state files are
// A.json and state/A.json under desktop-look in this assembly's scratch settings
// directory (TestBootstrap sets ORBWEAVER_SETTINGS_DIR), not under the real one.
//
// WHAT IT DRIVES. The composition LaunchMac uses: DesktopLookLaunch.LocateMod and
// EnvironmentFor for the look's variables, and ClaudeDesktopManager.LaunchArguments
// for the open(1) command line, run through /usr/bin/open. Not LaunchMac itself,
// because LaunchMac first resolves its bundle through ClaudeDesktopBundles.Ensure,
// which clones and tints a bundle into the bundle root, and the test profile's app
// copy must stay byte-identical to its source. The copy is handed to
// LaunchArguments as the clone instead, which is the argument Ensure's answer fills.
//
// TWO DIFFERENCES FROM A REAL LAUNCH, both deliberate. `-g` goes in front so the
// window does not take focus on a machine someone is using. And open(1) runs with a
// clean environment (HOME, USER, LOGNAME, PATH, TMPDIR) rather than this process's,
// because open hands its own environment to the app and a test host's would carry an
// agent shell's CLAUDE_CODE_* variables into the profile's sessions. So
// CLAUDE_CODE_PLUGIN_DIRS starts empty here; the keep-and-append rule is covered by
// DesktopLookLaunchTests.
//
// THE PAIR. The positive: launch with the look, open a claude://code/new link once
// the instance is up (a fresh instance starts no session by itself, so nothing runs
// the mod until one is opened, which QA measured), wait for the mod's state file to
// say the palette was set, then for one that says drawn, then for the badge drawn.
// The control: the same profile, relaunched with the same command line minus the
// look's variables and the same link opened, must show a session really started (a
// new per-chat record in the profile's claude-code-sessions) while writing no state
// file, over three times the positive's link-to-first-state time. Each instance is
// stopped by pid after its command line is checked for the test profile's
// --user-data-dir.
//
// WHAT IT CANNOT SHOW. Pixels. `drawn` is the engine's word that a client that draws
// looks is attached, not that it painted the palette, and no agent shell on that Mac
// can capture the screen (docs/claude-desktop-theming-findings.md).
public class DesktopLookLiveProofTests : IDisposable
{
    private const string Gate = "CB_LOOK_LIVE_PROOF";
    private const string Prompt = "Reply with the single word ok.";

    // QA's measured cadence on the MacBook: the first state 3 s after the link,
    // the attach with drawn about 50 s later. Generous multiples of each; the
    // settle is the wait between the process appearing and the link, so the
    // link reaches a window that can take it.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LinkChatWindow = TimeSpan.FromSeconds(10);
    private const int LinkAttempts = 2;
    private static readonly TimeSpan FirstStateWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DrawnWindow = TimeSpan.FromSeconds(180);

    private readonly string _root = Environment.GetEnvironmentVariable("CB_LOOK_TEST_ROOT") is { Length: > 0 } root
        ? root
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Orbweaver-LookTest");

    private readonly List<string> _transcript = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly HashSet<string> _sparesBefore = new(StringComparer.Ordinal);

    private string App => Path.Combine(_root, "bundles", "A", "Claude.app");
    private string Profile => Path.Combine(_root, "profiles", "A");
    private string Work => Path.Combine(_root, "work-cb594");
    private static string Spares => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "spares");

    private void Log(string line)
    {
        var stamped = $"{DateTime.UtcNow:O} +{_clock.Elapsed.TotalSeconds,7:F1}s  {line}";
        _transcript.Add(stamped);
        Console.WriteLine(stamped);
    }

    [LiveLookFact]
    public void TheLookIsSetAndDrawnWithTheModAndNothingIsWrittenWithout()
    {
        Assert.True(Directory.Exists(App), $"no app copy at {App}");
        Assert.True(Directory.Exists(Profile), $"no test profile at {Profile}");
        Assert.Empty(MainPids());
        if (Directory.Exists(Spares)) _sparesBefore.UnionWith(Directory.GetDirectories(Spares));
        Directory.CreateDirectory(Work);

        var mod = DesktopLookLaunch.LocateMod();
        Assert.NotNull(mod);
        var lookFile = DesktopLookPaths.LookFile("A");
        var stateFile = DesktopLookPaths.StateFile("A");
        Directory.CreateDirectory(Path.GetDirectoryName(lookFile)!);
        File.WriteAllText(lookFile, LookJson());
        Log($"mod {mod}");
        Log($"look file {lookFile}");

        // ---- positive ----
        var environment = DesktopLookLaunch.EnvironmentFor(Profile, mod, OrbweaverSettings.Directory, existingPluginDirs: null);
        Assert.Equal(2, environment.Count);
        var arguments = ClaudeDesktopManager.LaunchArguments(App, installedApp: null, isDefault: false, Profile, environment);
        Log("open " + string.Join(' ', arguments));
        Assert.True(Open(new[] { "-g" }.Concat(arguments)), "open refused the launch");
        WaitForProcess(TimeSpan.FromSeconds(30));
        Thread.Sleep(Settle);

        var link = "claude://code/new?q=" + Uri.EscapeDataString(Prompt) + "&folder=" + Uri.EscapeDataString(Work);
        var (_, linkedAt) = OpenLinkUntilChat(link, "positive");

        var first = WaitForState(stateFile, s => s.Palette == "set", FirstStateWindow);
        Assert.NotNull(first);
        var firstAfter = _clock.Elapsed - linkedAt;
        Log($"first state {firstAfter.TotalSeconds:F1}s after the link: {first!.Raw}");
        Assert.Equal("A", first.Profile);
        Assert.Equal("set", first.Backdrop);
        Assert.Equal("set", first.Style);
        Assert.Equal("set", first.Sound);
        Assert.Empty(first.Problems);

        var drawn = WaitForState(stateFile, s => s.Drawn, DrawnWindow);
        Log(drawn is null ? "no drawn state in the window" : "drawn state: " + drawn.Raw);
        Assert.NotNull(drawn);
        Assert.Equal("set", drawn!.Palette);
        // CB-595: the scene was taken. Whether Desktop asked to draw it is read
        // after the badge, past the mod's 10 s "not asked" timer.
        Assert.Equal("set", drawn.Backdrop);
        Assert.Empty(drawn.Problems);
        Assert.Contains("desktop", drawn.Surfaces);

        // The badge's own rewrite, the first time Desktop asks for AbovePrompt.
        var badge = WaitForState(stateFile, s => s.Badge == "drawn", DrawnWindow);
        Log(badge is null ? "badge never reported drawn in the window" : "badge drawn state: " + badge.Raw);
        Assert.NotNull(badge);

        // The mod adds a line 10 s after the attach if Desktop never asked to draw
        // the scene, and the first draw takes it out: past that, no line means
        // the scene was asked for.
        Thread.Sleep(TimeSpan.FromSeconds(12));
        var settled = ReadState(stateFile);
        Log("settled state: " + settled?.Raw);
        Assert.NotNull(settled);
        Assert.Empty(settled!.Problems);
        Stop();

        // ---- control ----
        File.Delete(stateFile);
        var controlWindow = TimeSpan.FromTicks(Math.Max(firstAfter.Ticks * 3, TimeSpan.FromSeconds(30).Ticks));
        var bare = ClaudeDesktopManager.LaunchArguments(App, installedApp: null, isDefault: false, Profile);
        Assert.DoesNotContain(bare, a => a.StartsWith(DesktopLookLaunch.LookVariable, StringComparison.Ordinal));
        Log("control: open " + string.Join(' ', bare));
        Assert.True(Open(new[] { "-g" }.Concat(bare)), "open refused the control launch");
        WaitForProcess(TimeSpan.FromSeconds(30));
        Thread.Sleep(Settle);

        // The control has to run a session, or "no state file" says nothing:
        // the same link, and a per-chat record that was not there before it.
        var (newChat, controlLinkedAt) = OpenLinkUntilChat(link, "control");
        while (_clock.Elapsed - controlLinkedAt < controlWindow) Thread.Sleep(500);
        Log($"control: new chat record {Path.GetFileName(newChat)}; " +
            $"state file after {controlWindow.TotalSeconds:F0}s: {(File.Exists(stateFile) ? "PRESENT" : "absent")}");
        Assert.False(File.Exists(stateFile), "a launch without the mod's variables wrote a state file");
    }

    private string LookJson() => JsonSerializer.Serialize(new
    {
        version = 1,
        profile = "A",
        name = "CB-594 live proof",
        initials = "LP",
        logo = (string?)null,
        accent = "#2E7D32",
        neutral = false,
        // The contract's measured-safe derivation for this accent; zero won't-paint
        // lines under the vendored generator.
        anchors = new Dictionary<string, Dictionary<string, string>>
        {
            ["light"] = new()
            {
                ["surface-0"] = "#ecf3ed", ["surface-1"] = "#f3f7f3", ["surface-2"] = "#f9fbf9",
                ["text-primary"] = "#182118", ["text-secondary"] = "#364a37", ["text-muted"] = "#3c533d",
            },
            ["dark"] = new()
            {
                ["surface-0"] = "#121712", ["surface-1"] = "#182019", ["surface-2"] = "#1d261d", ["surface-3"] = "#1f291f",
                ["text-primary"] = "#eaf0eb", ["text-secondary"] = "#c4d4c5", ["text-muted"] = "#acc3ad",
            },
        },
        // CB-596: sound on, so the engine taking the layer is part of the proof;
        // that it is audible is not something this test can see.
        layers = new { palette = true, badge = true, backdrop = true, style = true, sound = true },
    });

    private sealed record State(string Raw, string? Profile, string? Palette, string? Badge, string? Backdrop, string? Style, string? Sound, bool Drawn, string[] Surfaces, string[] Problems);

    private static State? ReadState(string path)
    {
        try
        {
            var raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            return new State(
                raw.ReplaceLineEndings(" "),
                root.GetProperty("profile").GetString(),
                root.GetProperty("layers").GetProperty("palette").GetString(),
                root.GetProperty("layers").GetProperty("badge").GetString(),
                root.GetProperty("layers").GetProperty("backdrop").GetString(),
                root.GetProperty("layers").GetProperty("style").GetString(),
                root.GetProperty("layers").GetProperty("sound").GetString(),
                root.GetProperty("drawn").GetBoolean(),
                root.GetProperty("surfaces").EnumerateArray().Select(e => e.GetString() ?? "").ToArray(),
                root.GetProperty("problems").EnumerateArray().Select(e => e.GetString() ?? "").ToArray());
        }
        catch (Exception) when (!File.Exists(path))
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Opens the session link until it starts a chat, at most twice. Measured on
    // 20.3155.1 (CB-597): the link started no chat in 4 of 8 launches, opening
    // a draft instead, so one more try is part of the procedure; two misses fail
    // with a message that says so, never as if the mod had failed. Returns the
    // new chat record and when the open that made it happened.
    private (string Chat, TimeSpan OpenedAt) OpenLinkUntilChat(string link, string label)
    {
        var before = ChatRecords();
        for (var attempt = 1; attempt <= LinkAttempts; attempt++)
        {
            Log($"{label}: open {link} (try {attempt}, {before.Count} chat records before)");
            var openedAt = _clock.Elapsed;
            Assert.True(Open(new[] { "-g", "-a", App, link }), $"open refused the {label} link");
            while (_clock.Elapsed - openedAt < LinkChatWindow)
            {
                var chat = ChatRecords().Except(before, StringComparer.Ordinal).FirstOrDefault();
                if (chat is not null)
                {
                    Log($"{label}: chat record {Path.GetFileName(chat)} after {(_clock.Elapsed - openedAt).TotalSeconds:F1}s");
                    return (chat, openedAt);
                }
                Thread.Sleep(500);
            }
        }
        Assert.Fail($"{label}: the claude://code/new link opened no chat in {LinkAttempts} tries; this is the link, not the mod");
        throw new InvalidOperationException("unreachable");
    }

    // Desktop's record of each chat in this profile, one local_<id>.json under
    // claude-code-sessions/<account>/<org>/; names only, never contents.
    private HashSet<string> ChatRecords()
    {
        var sessions = Path.Combine(Profile, "claude-code-sessions");
        return Directory.Exists(sessions)
            ? new HashSet<string>(Directory.EnumerateFiles(sessions, "local_*.json", SearchOption.AllDirectories), StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    private State? WaitForState(string path, Func<State, bool> done, TimeSpan window)
    {
        var deadline = _clock.Elapsed + window;
        while (_clock.Elapsed < deadline)
        {
            if (ReadState(path) is { } state && done(state)) return state;
            Thread.Sleep(500);
        }

        return null;
    }

    private bool Open(IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, RedirectStandardError = true };
        start.Environment.Clear();
        foreach (var name in new[] { "HOME", "USER", "LOGNAME", "TMPDIR" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        }
        start.Environment["PATH"] = "/usr/bin:/bin";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var open = Process.Start(start)!;
        var stderr = open.StandardError.ReadToEnd();
        open.WaitForExit(30_000);
        if (stderr.Length > 0) Log("open stderr: " + stderr.Trim());
        return open.ExitCode == 0;
    }

    // Main processes of the test copy on the test profile, read from the process
    // table, each one checked for both before it can be signalled.
    private IReadOnlyList<int> MainPids()
    {
        var executable = Path.Combine(App, "Contents", "MacOS", "Claude");
        var selector = "--user-data-dir=" + Profile;
        var ps = new ProcessStartInfo("/bin/ps") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-axww", "-o", "pid=,command=" }) ps.ArgumentList.Add(a);
        using var run = Process.Start(ps)!;
        var lines = run.StandardOutput.ReadToEnd().Split('\n');
        run.WaitForExit();

        return lines
            .Select(l => l.Trim())
            .Where(l => l.Contains(executable + " ", StringComparison.Ordinal)
                        && (l.EndsWith(selector, StringComparison.Ordinal) || l.Contains(selector + " ", StringComparison.Ordinal)))
            .Select(l => int.Parse(l[..l.IndexOf(' ')]))
            .ToArray();
    }

    private void WaitForProcess(TimeSpan window)
    {
        var deadline = _clock.Elapsed + window;
        while (_clock.Elapsed < deadline && MainPids().Count == 0) Thread.Sleep(500);
        Log($"main pids: {string.Join(',', MainPids())}");
    }

    private void Stop()
    {
        foreach (var pid in MainPids())
        {
            Log($"stopping pid {pid}");
            try { Process.GetProcessById(pid).Kill(); } catch (ArgumentException) { /* already gone */ }
        }

        var deadline = _clock.Elapsed + TimeSpan.FromSeconds(30);
        while (_clock.Elapsed < deadline && MainPids().Count > 0) Thread.Sleep(500);
        Assert.Empty(MainPids());
    }

    public void Dispose()
    {
        if (Environment.GetEnvironmentVariable(Gate) != "1" || !OperatingSystem.IsMacOS()) return;

        try { Stop(); } catch (Exception e) { Log("stop at cleanup: " + e.Message); }

        // What a run leaves on the account's shared config directory: the
        // transcripts of the link's session, and any spare it warmed and left empty.
        var projects = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        if (Directory.Exists(projects))
        {
            foreach (var dir in Directory.GetDirectories(projects, "*LookTest*"))
            {
                Log("removing " + dir);
                Directory.Delete(dir, recursive: true);
            }
        }

        if (Directory.Exists(Spares))
        {
            foreach (var dir in Directory.GetDirectories(Spares, "spare-*"))
            {
                if (_sparesBefore.Contains(dir) || Directory.EnumerateFileSystemEntries(dir).Any()) continue;
                Log("removing empty spare " + dir);
                Directory.Delete(dir);
            }
        }

        var transcript = Path.Combine(Path.GetTempPath(), "cb594-live-transcript.txt");
        File.WriteAllLines(transcript, _transcript);
        Console.WriteLine("transcript: " + transcript);
    }
}

// Skipped unless CB_LOOK_LIVE_PROOF=1 on macOS. A Fact rather than a runtime skip
// so a skipped run says why in the test list.
public sealed class LiveLookFactAttribute : FactAttribute
{
    public LiveLookFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "a live proof on a Mac with the signed-in look test profile";
        }
        else if (Environment.GetEnvironmentVariable("CB_LOOK_LIVE_PROOF") != "1")
        {
            Skip = "a live proof against a real signed-in Claude Desktop profile; set CB_LOOK_LIVE_PROOF=1 (see the comment at the top of DesktopLookLiveProofTests)";
        }
    }
}
