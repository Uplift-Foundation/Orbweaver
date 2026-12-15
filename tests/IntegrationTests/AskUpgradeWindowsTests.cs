using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: install-windows-hooks.ps1 -Upgrade, the Windows twin of the macOS
// --upgrade cases in AskUpgradeInstallerTests, with the same limits: only a native
// settings.json that already invokes the hook (either name), only the helper's
// three entries added, backup first, an unparseable file untouched, once per file,
// through a symlink to its target, and nothing written when the file changed since
// it was read. Real Windows PowerShell 5.1 as a real subprocess against a scratch
// profile; skipped where there is none (a developer's Mac), run by CI's Windows leg.
public class AskUpgradeWindowsTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OrbweaverAsk.ps1")) &&
                File.Exists(Path.Combine(dir.FullName, "tools", "install-windows-hooks.ps1")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repo root from " + AppContext.BaseDirectory);
    }

    private readonly string _root = Directory.CreateTempSubdirectory("orbweaver-ask-upw-").FullName;
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private string Data => Path.Combine(_root, "data");
    private string Record => Path.Combine(Data, "ask-upgraded.txt");
    private string Settings(string account) => Path.Combine(_root, account, "settings.json");
    private string Helper => Path.Combine(_root, "local", "Orbweaver", "OrbweaverAsk.ps1");

    private string Write(string account, string text)
    {
        var path = Settings(account);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private void SaveProfiles(params string[] names)
    {
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "settings.json"), new JsonObject
        {
            ["claudeCodeProfileDirs"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()),
        }.ToJsonString());
    }

    private string[] Recorded() =>
        File.Exists(Record) ? File.ReadAllLines(Record).Where(l => l.Length > 0).ToArray() : Array.Empty<string>();

    private (int Exit, string Out, string Err) Upgrade(string? hold = null)
    {
        var psi = new ProcessStartInfo(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                     Path.Combine(RepoRoot, "tools", "install-windows-hooks.ps1"), "-Upgrade" })
            psi.ArgumentList.Add(a);
        psi.Environment["USERPROFILE"] = _root;
        psi.Environment["LOCALAPPDATA"] = Path.Combine(_root, "local");
        psi.Environment["APPDATA"] = Path.Combine(_root, "roaming");
        psi.Environment[BrandEnv.Name(BrandEnv.SettingsDir)] = Data;
        psi.Environment.Remove(BrandEnv.LegacyPrefix + BrandEnv.SettingsDir);
        if (hold is not null) psi.Environment[BrandEnv.Name(BrandEnv.UpgradeHold)] = hold;
        else psi.Environment.Remove(BrandEnv.Name(BrandEnv.UpgradeHold));

        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(120_000)) { p.Kill(entireProcessTree: true); Assert.Fail("installer did not exit"); }
        p.WaitForExit();
        return (p.ExitCode, o.Result, e.Result);
    }

    private sealed record Entry(string Event, string? Matcher, string Command, int? Timeout, bool Async);

    private static List<Entry> Entries(string path)
    {
        var list = new List<Entry>();
        var hooks = (JsonNode.Parse(File.ReadAllText(path))!["hooks"] as JsonObject)!;
        foreach (var (name, groups) in hooks)
            foreach (var group in groups!.AsArray())
                foreach (var h in group!["hooks"]!.AsArray())
                    list.Add(new Entry(name, group["matcher"]?.GetValue<string>(), h!["command"]!.GetValue<string>(),
                        h["timeout"]?.GetValue<int>(), h["async"]?.GetValue<bool>() ?? false));
        return list;
    }

    private static void AssertUpgraded(string path, string original)
    {
        var after = Entries(path);
        var ask = after.Where(e => e.Command.Contains("OrbweaverAsk.ps1")).ToList();
        Assert.Equal(3, ask.Count);
        var permission = Assert.Single(ask, e => e.Event == "PermissionRequest");
        Assert.Contains("-Mode ask -Seconds 86400", permission.Command);
        Assert.Equal(86430, permission.Timeout);
        Assert.Equal("*", permission.Matcher);
        Assert.False(permission.Async);
        Assert.All(ask.Where(e => e.Event != "PermissionRequest"), e => { Assert.Contains("-Mode hello", e.Command); Assert.True(e.Async); });

        Assert.Equal(Entries(path + ".orbweaver-pre-ask-backup"), after.Where(e => !e.Command.Contains("OrbweaverAsk.")).ToList());
        Assert.Equal(original, File.ReadAllText(path + ".orbweaver-pre-ask-backup"));
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("opus", root["model"]!.GetValue<string>());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.orbweaver-upgrade.*"));
    }

    [WindowsPowerShellFact]
    public void Upgrade_AcrossSeveralAccounts_TouchesOnlyWiredFiles_AndAddsOnlyOurEntries()
    {
        SaveProfiles(".claude-work", ".claude-plain", ".claude-broken", ".claude-legacy", ".claude-has");
        var wired = AskUpgradeInstallerTests.Wired();
        Write(".claude", wired);
        Write(".claude-work", wired);
        var plain = Write(".claude-plain", "{\n  \"model\": \"sonnet\",\n  \"hooks\": { \"Stop\": [] }\n}\n");
        var broken = Write(".claude-broken", "{ \"hooks\": { oops ");
        var legacyText = AskUpgradeInstallerTests.Wired("ClaudeBuddyHook.ps1");
        var legacy = Write(".claude-legacy", legacyText);
        var has = Write(".claude-has", AskUpgradeInstallerTests.Wired(withAsk: true));
        var untouched = new[] { plain, broken, has }.ToDictionary(p => p, File.ReadAllBytes);

        var r = Upgrade();

        Assert.True(r.Exit == 0, r.Out + r.Err);
        AssertUpgraded(Settings(".claude"), wired);
        AssertUpgraded(Settings(".claude-work"), wired);
        AssertUpgraded(legacy, legacyText);
        Assert.All(Entries(legacy).Where(e => e.Command.Contains("Hook.") && !e.Command.Contains("Ask")),
            e => Assert.Contains("ClaudeBuddyHook", e.Command));
        foreach (var (path, bytes) in untouched)
        {
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".orbweaver-pre-ask-backup"), path);
        }
        Assert.True(File.Exists(Helper));
        Assert.Contains("not valid JSON", r.Err);
        // Nothing the upgrade is not for: no skill, no hook copy.
        Assert.False(Directory.Exists(Path.Combine(_root, ".claude", "skills")));
        Assert.False(File.Exists(Path.Combine(_root, "local", "Orbweaver", "OrbweaverHook.ps1")));
        Assert.Equal(
            new[] { Settings(".claude"), Settings(".claude-work"), legacy, has }.OrderBy(x => x, StringComparer.OrdinalIgnoreCase),
            Recorded().OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
    }

    [WindowsPowerShellFact]
    public void Upgrade_IsOncePerFile_ARemovedEntryIsNotPutBack()
    {
        var wired = AskUpgradeInstallerTests.Wired();
        var path = Write(".claude", wired);
        Assert.Equal(0, Upgrade().Exit);
        var stripped = AskUpgradeInstallerTests.Wired();
        File.WriteAllText(path, stripped);

        var again = Upgrade();

        Assert.True(again.Exit == 0, again.Out + again.Err);
        Assert.Equal(stripped, File.ReadAllText(path));
        Assert.Contains("already handled", again.Out);
    }

    [WindowsPowerShellFact]
    public void Upgrade_WithNothingWired_CreatesNothing()
    {
        var r = Upgrade();
        Assert.True(r.Exit == 0, r.Out + r.Err);
        Assert.False(File.Exists(Settings(".claude")));
        Assert.False(File.Exists(Helper));
        Assert.Empty(Recorded());
    }

    [WindowsPowerShellFact]
    public void Upgrade_AFileThatChangesWhileItIsBeingUpgraded_IsLeftAlone_NotRecorded_AndRetried()
    {
        var path = Write(".claude", AskUpgradeInstallerTests.Wired());
        var hold = Path.Combine(_root, "hold");
        File.WriteAllText(hold, "");

        var psi = Task.Run(() => Upgrade(hold));
        var reached = hold + ".reached";
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!File.Exists(reached) && DateTime.UtcNow < until) Thread.Sleep(50);
        Assert.True(File.Exists(reached), "the installer never reached the swap");
        // Another writer, mid-upgrade.
        File.AppendAllText(path, "\n");
        File.Delete(hold);
        var r = psi.Result;

        Assert.True(r.Exit == 0, r.Out + r.Err);
        Assert.Contains("changed while it was being upgraded", r.Err);
        Assert.Equal(AskUpgradeInstallerTests.Wired() + "\n", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".orbweaver-pre-ask-backup"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.orbweaver-upgrade.*"));
        Assert.Empty(Recorded());

        var again = Upgrade();
        Assert.True(again.Exit == 0, again.Out + again.Err);
        AssertUpgraded(path, AskUpgradeInstallerTests.Wired() + "\n");
        Assert.Contains(path, Recorded());
    }

    [WindowsPowerShellFact]
    public void Upgrade_AsymlinkedSettingsFile_IsWrittenThroughToItsTarget_AndStaysALink()
    {
        try
        {
            var real = Path.Combine(_root, "dotfiles", "claude-settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(real)!);
            var original = AskUpgradeInstallerTests.Wired();
            File.WriteAllText(real, original);
            var link = Settings(".claude");
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            try { File.CreateSymbolicLink(link, real); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;   // this account may not create links; the Mac twin covers the logic
            }

            var r = Upgrade();

            Assert.True(r.Exit == 0, r.Out + r.Err);
            Assert.NotNull(new FileInfo(link).LinkTarget);
            AssertUpgraded(real, original);
            Assert.False(File.Exists(link + ".orbweaver-pre-ask-backup"));
        }
        finally { }
    }

    [WindowsPowerShellFact]
    public void Upgrade_RefusesToBeCombinedWithUninstall()
    {
        var path = Write(".claude", AskUpgradeInstallerTests.Wired());
        var before = File.ReadAllBytes(path);
        var psi = new ProcessStartInfo(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")
        { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                     Path.Combine(RepoRoot, "tools", "install-windows-hooks.ps1"), "-Upgrade", "-Uninstall" })
            psi.ArgumentList.Add(a);
        psi.Environment["USERPROFILE"] = _root;
        psi.Environment["LOCALAPPDATA"] = Path.Combine(_root, "local");
        psi.Environment["APPDATA"] = Path.Combine(_root, "roaming");
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(2, p.ExitCode);
        Assert.Equal(before, File.ReadAllBytes(path));
    }
}
