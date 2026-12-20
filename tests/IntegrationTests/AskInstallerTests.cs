using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: the Claude Code installers wire OrbweaverAsk next to OrbweaverHook, and
// nothing else ever does. Real installers as subprocesses against scratch homes,
// the way HookInstallerMigrationTests drives them.
//
// The macOS installer needs osascript, so those cases run on a Mac only; the
// Windows ones run under Windows PowerShell 5.1 on Windows only. Not covered, and
// named: the WSL arm of install-windows-hooks.ps1 (it needs a real distro), and
// whether Claude Code reads the entries (measured in the ticket, not re-measured).
public class AskInstallerTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OrbweaverAsk.sh")) &&
                File.Exists(Path.Combine(dir.FullName, "tools", "install-macos-hooks.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repo root from " + AppContext.BaseDirectory);
    }

    // The answer helper's one pair of numbers: its deadline and the hook timeout
    // 30 s above it. Every writer of them is held to this pair, so changing one
    // place and forgetting another fails here, not in somebody's session.
    private const int AskSeconds = 86400;
    private const int AskTimeout = AskSeconds + 30;

    private sealed record Handler(string Event, string? Matcher, string Command, int? Timeout, bool Async = false);

    private static List<Handler> Handlers(string settingsPath)
    {
        var list = new List<Handler>();
        var hooks = JsonNode.Parse(File.ReadAllText(settingsPath))!["hooks"] as JsonObject;
        if (hooks is null) return list;
        foreach (var (name, groups) in hooks)
            foreach (var group in groups!.AsArray())
                foreach (var h in group!["hooks"]!.AsArray())
                    list.Add(new Handler(name, group["matcher"]?.GetValue<string>(),
                        h!["command"]!.GetValue<string>(), h["timeout"]?.GetValue<int>(),
                        h["async"]?.GetValue<bool>() ?? false));
        return list;
    }

    private static (int Exit, string Out, string Err) Run(
        string exe, IEnumerable<string> args, Dictionary<string, string?> env)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env)
        {
            if (v is null) psi.Environment.Remove(k); else psi.Environment[k] = v;
        }

        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(120_000)) { p.Kill(entireProcessTree: true); Assert.Fail(exe + " did not exit"); }
        p.WaitForExit();
        return (p.ExitCode, o.Result, e.Result);
    }

    private sealed class Home : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("orbweaver-ask-install-").FullName;
        public string Path_(string name) => Path.Combine(Root, name);
        public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch { } }
    }

    private static Dictionary<string, string?> MacEnv(Home h) => new()
    {
        ["HOME"] = h.Root,
        ["CODEX_HOME"] = null,
        ["GROK_HOME"] = null,
        ["CLAUDE_CONFIG_DIR"] = null,
        [BrandEnv.Name(BrandEnv.SettingsDir)] = null,
        [BrandEnv.LegacyPrefix + BrandEnv.SettingsDir] = null,
    };

    private static string Settings(Home h, string account = ".claude") =>
        Path.Combine(h.Root, account, "settings.json");

    private const string HelperSh = "\"$HOME/.claude/orbweaver/OrbweaverAsk.sh\"";

    private static void AssertAskWiredOnMac(string settingsPath)
    {
        var all = Handlers(settingsPath);
        var ask = all.Where(h => h.Command.Contains("OrbweaverAsk.")).ToList();
        Assert.Equal(3, ask.Count);

        var permission = Assert.Single(ask, h => h.Event == "PermissionRequest");
        Assert.Equal($"bash {HelperSh} ask {AskSeconds}", permission.Command);
        // 30 s above the helper's own deadline, so the helper always ends first.
        Assert.Equal(AskTimeout, permission.Timeout);
        Assert.Equal("*", permission.Matcher);

        foreach (var ev in new[] { "SessionStart", "UserPromptSubmit" })
        {
            var hello = Assert.Single(ask, h => h.Event == ev);
            Assert.Equal($"bash {HelperSh} hello", hello.Command);
            Assert.Equal(10, hello.Timeout);
            // Async, so it never slows a prompt; the permission hook is not.
            Assert.True(hello.Async);
        }
        Assert.False(permission.Async);

        // The state hook is still there, untouched in shape.
        Assert.Equal(8, all.Count(h => h.Command.Contains("OrbweaverHook.sh")));
    }

    [MacInstallerFact]
    public void Mac_Install_WiresTheHelperForEveryAccount_AndIsIdempotent()
    {
        using var h = new Home();
        var support = Path.Combine(h.Root, "Library", "Application Support", "Orbweaver");
        Directory.CreateDirectory(support);
        File.WriteAllText(Path.Combine(support, "settings.json"),
            new JsonObject { ["claudeCodeProfileDirs"] = new JsonArray(".claude-work") }.ToJsonString());

        var first = Run("/bin/bash", new[] { Path.Combine(RepoRoot, "tools", "install-macos-hooks.sh") }, MacEnv(h));
        Assert.True(first.Exit == 0, first.Out + first.Err);

        foreach (var account in new[] { ".claude", ".claude-work" })
            AssertAskWiredOnMac(Settings(h, account));

        var installed = Path.Combine(h.Root, ".claude", "orbweaver", "OrbweaverAsk.sh");
        Assert.Equal(File.ReadAllBytes(Path.Combine(RepoRoot, "OrbweaverAsk.sh")), File.ReadAllBytes(installed));
        Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(installed) & UnixFileMode.UserExecute);

        var second = Run("/bin/bash", new[] { Path.Combine(RepoRoot, "tools", "install-macos-hooks.sh") }, MacEnv(h));
        Assert.True(second.Exit == 0, second.Out + second.Err);
        foreach (var account in new[] { ".claude", ".claude-work" })
            AssertAskWiredOnMac(Settings(h, account));
    }

    [MacInstallerFact]
    public void Mac_Install_KeepsAForeignPermissionRequestHook_AndUninstallRemovesOnlyOurs()
    {
        using var h = new Home();
        Directory.CreateDirectory(Path.GetDirectoryName(Settings(h))!);
        File.WriteAllText(Settings(h),
            "{\"hooks\":{\"PermissionRequest\":[{\"hooks\":[{\"type\":\"command\",\"command\":\"/usr/local/bin/their-hook\"}]}]}}");
        var script = Path.Combine(RepoRoot, "tools", "install-macos-hooks.sh");

        Assert.Equal(0, Run("/bin/bash", new[] { script }, MacEnv(h)).Exit);
        var wired = Handlers(Settings(h));
        Assert.Contains(wired, x => x.Event == "PermissionRequest" && x.Command == "/usr/local/bin/their-hook");
        Assert.Contains(wired, x => x.Event == "PermissionRequest" && x.Command.Contains("OrbweaverAsk.sh"));

        Assert.Equal(0, Run("/bin/bash", new[] { script, "--uninstall" }, MacEnv(h)).Exit);
        var left = Handlers(Settings(h));
        Assert.Equal(new[] { "/usr/local/bin/their-hook" }, left.Select(x => x.Command).ToArray());
    }

    [MacInstallerFact]
    public void Mac_Install_WithoutAHelperNextToIt_WiresNoPermissionRequestEntry()
    {
        using var h = new Home();
        // An installer laid out like a bundle that has the hook but not the helper:
        // wiring a command at a file that is not there would make Claude Code log
        // an error on every permission prompt.
        var bundle = h.Path_("bundle");
        Directory.CreateDirectory(bundle);
        File.Copy(Path.Combine(RepoRoot, "tools", "install-macos-hooks.sh"), Path.Combine(bundle, "install-macos-hooks.sh"));
        File.Copy(Path.Combine(RepoRoot, "OrbweaverHook.sh"), Path.Combine(bundle, "OrbweaverHook.sh"));

        var r = Run("/bin/bash", new[] { Path.Combine(bundle, "install-macos-hooks.sh") }, MacEnv(h));
        Assert.True(r.Exit == 0, r.Out + r.Err);
        Assert.Contains("OrbweaverAsk.sh", r.Err);
        var wired = Handlers(Settings(h));
        Assert.DoesNotContain(wired, x => x.Command.Contains("OrbweaverAsk."));
        Assert.Equal(8, wired.Count(x => x.Command.Contains("OrbweaverHook.sh")));
        Assert.False(File.Exists(Path.Combine(h.Root, ".claude", "orbweaver", "OrbweaverAsk.sh")));

        // Control: the same bundle with the helper added wires it.
        File.Copy(Path.Combine(RepoRoot, "OrbweaverAsk.sh"), Path.Combine(bundle, "OrbweaverAsk.sh"));
        var again = Run("/bin/bash", new[] { Path.Combine(bundle, "install-macos-hooks.sh") }, MacEnv(h));
        Assert.True(again.Exit == 0, again.Out + again.Err);
        AssertAskWiredOnMac(Settings(h));
    }

    // ---- Windows ------------------------------------------------------------

    [WindowsPowerShellFact]
    public void Windows_Install_WiresTheHelper_AndIsIdempotent_AndUninstallRemovesIt()
    {
        using var h = new Home();
        var env = new Dictionary<string, string?>
        {
            ["USERPROFILE"] = h.Root,
            ["LOCALAPPDATA"] = h.Path_("local"),
            ["APPDATA"] = h.Path_("roaming"),
            ["CODEX_HOME"] = null,
            ["GROK_HOME"] = null,
            ["CLAUDE_CONFIG_DIR"] = null,
            [BrandEnv.Name(BrandEnv.SettingsDir)] = null,
            [BrandEnv.LegacyPrefix + BrandEnv.SettingsDir] = null,
        };
        string[] Args(params string[] more) => new[]
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(RepoRoot, "tools", "install-windows-hooks.ps1"),
        }.Concat(more).ToArray();

        for (var round = 0; round < 2; round++)
        {
            var r = Run("powershell", Args(), env);
            Assert.True(r.Exit == 0, r.Out + r.Err);
            var all = Handlers(Settings(h));
            var ask = all.Where(x => x.Command.Contains("OrbweaverAsk.ps1")).ToList();
            Assert.Equal(3, ask.Count);
            var permission = Assert.Single(ask, x => x.Event == "PermissionRequest");
            Assert.Contains($"-Mode ask -Seconds {AskSeconds}", permission.Command);
            Assert.Equal(AskTimeout, permission.Timeout);
            Assert.Equal("*", permission.Matcher);
            Assert.All(ask.Where(x => x.Event is "SessionStart" or "UserPromptSubmit"), x =>
            {
                Assert.Contains("-Mode hello", x.Command);
                Assert.Equal(10, x.Timeout);
                Assert.True(x.Async);
            });
            Assert.False(permission.Async);
            Assert.DoesNotContain("-NoParentCheck", permission.Command);
            Assert.Equal(8, all.Count(x => x.Command.Contains("OrbweaverHook.ps1")));
            Assert.True(File.Exists(Path.Combine(h.Path_("local"), "Orbweaver", "OrbweaverAsk.ps1")));
        }

        var gone = Run("powershell", Args("-Uninstall", "-WslDistro", "orbweaver-test-no-such-distro"), env);
        Assert.True(gone.Exit == 0, gone.Out + gone.Err);
        Assert.DoesNotContain(Handlers(Settings(h)), x => x.Command.Contains("OrbweaverAsk."));
    }

    // ---- everywhere ---------------------------------------------------------

    [Fact]
    public void TheClaudeSnippets_WireTheHelper_WithATimeoutThirtySecondsAboveItsDeadline()
    {
        foreach (var name in new[] { "macos", "wsl", "windows" })
        {
            var path = Path.Combine(RepoRoot, $"claude-hooks-snippet-{name}.json");
            var all = Handlers(path);
            var permission = Assert.Single(all, x => x.Event == "PermissionRequest");
            Assert.Contains("OrbweaverAsk.", permission.Command);
            Assert.Equal(AskTimeout, permission.Timeout);
            Assert.Equal("*", permission.Matcher);
            Assert.Contains(name == "macos" ? $" ask {AskSeconds}" : $"-Mode ask -Seconds {AskSeconds}", permission.Command);

            // Only the WSL snippet turns the parent check off; the others keep it.
            Assert.Equal(name == "wsl", permission.Command.Contains("-NoParentCheck"));
            Assert.DoesNotContain(all, x => x.Event == "Interrupt");

            foreach (var ev in new[] { "SessionStart", "UserPromptSubmit" })
            {
                var hello = Assert.Single(all, x => x.Event == ev && x.Command.Contains("OrbweaverAsk."));
                Assert.Contains(name == "macos" ? " hello" : "-Mode hello", hello.Command);
            }

            // The state hook is still all there.
            Assert.Equal(8, all.Count(x => x.Command.Contains("OrbweaverHook.")));
        }
    }

    [Fact]
    public void EveryPlaceThatWritesTheDeadlineAndTimeoutAgrees()
    {
        var mac = File.ReadAllText(Path.Combine(RepoRoot, "tools", "install-macos-hooks.sh"));
        Assert.Contains($"ASK_SECONDS={AskSeconds}", mac);
        Assert.Contains("ASK_TIMEOUT=$((ASK_SECONDS + 30))", mac);

        var win = File.ReadAllText(Path.Combine(RepoRoot, "tools", "install-windows-hooks.ps1"));
        Assert.Contains($"$script:AskSeconds = {AskSeconds}", win);
        Assert.Contains("$script:AskTimeout = $script:AskSeconds + 30", win);

        // No second copy of either number hiding in an installer's JXA or command
        // builder: they read the variables above.
        Assert.DoesNotContain("86430", mac);
        Assert.DoesNotContain("86430", win);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(mac, "86400"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(win, "86400"));
    }

    [Fact]
    public void CodexAndGrokNeverGetTheHelper()
    {
        var files = new[]
        {
            "tools/install-codex-hooks.sh", "tools/install-codex-hooks.ps1",
            "tools/install-grok-hooks.sh", "tools/install-grok-hooks.ps1",
            "codex-hooks-snippet-macos.json",
            "OrbweaverHook.sh", "OrbweaverHook.ps1",
        };
        foreach (var f in files)
        {
            var path = Path.Combine(RepoRoot, f);
            Assert.True(File.Exists(path), f);
            Assert.DoesNotContain("OrbweaverAsk", File.ReadAllText(path));
        }

        // Control: the check can fail, on the file that does name it.
        Assert.Contains("OrbweaverAsk", File.ReadAllText(Path.Combine(RepoRoot, "tools", "install-macos-hooks.sh")));
    }

    [Fact]
    public void EveryPackagingPathShipsTheHelper()
    {
        Assert.Contains("OrbweaverAsk.sh \\", File.ReadAllText(Path.Combine(RepoRoot, "tools", "build-macos-app.sh")));
        Assert.Contains("Resources/OrbweaverAsk.sh", File.ReadAllText(Path.Combine(RepoRoot, "tools", "build-macos-app.sh")));
        Assert.Contains("..\\OrbweaverAsk.ps1", File.ReadAllText(Path.Combine(RepoRoot, "tools", "Orbweaver.iss")));
    }
}
