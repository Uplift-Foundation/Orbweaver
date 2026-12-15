using Xunit;

namespace Orbweaver.Tests;

// CB-560: how a machine that already has OrbweaverHook gets OrbweaverAsk without
// anyone re-running an installer. HookFreshness.UpgradeAsk refreshes the helper
// copies that exist and, when the current-name hook is installed but the helper
// is not, re-wires Claude Code once through the same installer the Settings
// window runs. The installer itself is a parameter here, so each case can say
// whether and how often it was called; that it really rewrites settings.json is
// AskInstallerTests' job. Not covered, and named: HookFreshness.StartInBackground,
// which only binds these pieces to the real home and log (excluded from coverage
// in the source for that reason).
public class AskUpgradeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("orbweaver-ask-upgrade-").FullName;

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static HookInstallResult Ok() => new(HookInstallOutcome.Ok, "install-macos-hooks.sh");

    [Fact]
    public void InstalledHook_RunsTheUpgrade_AtEveryStart_BecauseTheInstallerKeepsTheRecord()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Path.Combine(_root, "home", ".claude", "orbweaver", "OrbweaverAsk.sh");
        var calls = 0;
        var log = new List<string>();

        Assert.True(HookFreshness.UpgradeAsk(bundled, hook, new[] { ask }, () => { calls++; return Ok(); }, log.Add));
        Assert.Equal(1, calls);
        Assert.Contains(log, l => l.Contains("wired the answer helper"));

        // What the installer does: put the helper beside the hook. A restart still
        // asks it, since the per-file record (not the helper's presence) is what
        // keeps it from touching a file twice.
        File.WriteAllText(ask, "new helper");
        Assert.True(HookFreshness.UpgradeAsk(bundled, hook, new[] { ask }, () => { calls++; return Ok(); }, log.Add));
        Assert.Equal(2, calls);

        // On Windows it is never run: its installer is wholesale.
        Assert.False(HookFreshness.UpgradeAsk(bundled, hook, new[] { ask }, () => { calls++; return Ok(); }, log.Add, onWindows: true));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void AnInstalledHelperThatDiffers_IsRefreshed_OnEveryPlatform()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Write("home/.claude/orbweaver/OrbweaverAsk.sh", "old helper");
        var calls = 0;

        Assert.False(HookFreshness.UpgradeAsk(bundled, hook, new[] { ask }, () => { calls++; return Ok(); }, onWindows: true));

        Assert.Equal("new helper", File.ReadAllText(ask));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void NoInstalledHook_MeansNothingIsWired_AndNoHelperIsCreated()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Path.Combine(_root, "home", ".claude", "orbweaver", "OrbweaverHook.sh");
        var ask = Path.Combine(_root, "home", ".claude", "orbweaver", "OrbweaverAsk.sh");
        var calls = 0;

        Assert.False(HookFreshness.UpgradeAsk(bundled, hook, new[] { ask }, () => { calls++; return Ok(); }));

        Assert.Equal(0, calls);
        Assert.False(File.Exists(ask));
    }

    [Fact]
    public void ABuildWithNoBundledHelper_RewiresNothing()
    {
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Path.Combine(_root, "home", ".claude", "orbweaver", "OrbweaverAsk.sh");
        var calls = 0;

        Assert.False(HookFreshness.UpgradeAsk(null, hook, new[] { ask }, () => { calls++; return Ok(); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void AnInstallerThatThrows_IsLoggedAndSwallowed()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Path.Combine(_root, "home", ".claude", "orbweaver", "OrbweaverAsk.sh");
        var log = new List<string>();

        var done = HookFreshness.UpgradeAsk(bundled, hook, new[] { ask },
            () => throw new InvalidOperationException("boom"), log.Add);

        Assert.False(done);
        Assert.Contains(log, l => l.Contains("boom"));
    }

    [Theory]
    // macOS: the installer's --upgrade keeps its own once-per-file record, so a
    // helper already being there does not stop it (another account may still need
    // it); it runs whenever the hook is installed and there is a helper to give.
    [InlineData(true, false, true, false, true)]
    [InlineData(true, true, true, false, true)]
    [InlineData(true, true, false, false, false)]
    [InlineData(false, true, true, false, false)]
    // Windows: never, whatever the state (its installer is wholesale).
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, true, true, false)]
    public void NeedsAskWiring_RunsOnlyForAnInstalledHookThatThisBuildCanGiveAHelperTo(
        bool hook, bool ask, bool bundled, bool onWindows, bool expected) =>
        Assert.Equal(expected, HookFreshness.NeedsAskWiring(hook, ask, bundled, onWindows));

    [Fact]
    public void OnAMac_TheUpgradeRunsEvenWhenTheHelperIsAlreadyInstalled_AndTheHelperIsRefreshed()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Write("home/.claude/orbweaver/OrbweaverAsk.sh", "old helper");
        var calls = 0;

        Assert.True(HookFreshness.UpgradeAsk(bundled, hook, new[] { ask }, () => { calls++; return Ok(); }, onWindows: false));

        Assert.Equal(1, calls);
        Assert.Equal("new helper", File.ReadAllText(ask));
    }

    [Fact]
    public void OnAMac_NoInstalledHookMeansNoUpgradeRun()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Path.Combine(_root, "home", ".claude", "orbweaver", "OrbweaverHook.sh");
        var ask = Path.Combine(_root, "home", ".claude", "orbweaver", "OrbweaverAsk.sh");
        var calls = 0;

        Assert.False(HookFreshness.UpgradeAsk(bundled, hook, new[] { ask }, () => { calls++; return Ok(); }, onWindows: false));
        Assert.Equal(0, calls);
    }

    [UnixFact]
    public void RunScript_PassesExtraArgumentsAfterTheScript_AndNoneByDefault()
    {
        var baseDir = Path.Combine(_root, "app");
        Write("app/tools/echo-args.sh", "#!/bin/bash\nprintf 'args=[%s]' \"$*\"\n");

        var plain = HookInstaller.RunScript("echo-args.sh", baseDir);
        var upgrade = HookInstaller.RunScript("echo-args.sh", baseDir, extraArguments: new[] { "--upgrade" });

        Assert.Contains("args=[]", plain.Output);
        Assert.Contains("args=[--upgrade]", upgrade.Output);
    }

    [Fact]
    public void TheHelperCandidates_AreClaudeCodesOnly_BesideTheHook()
    {
        var mac = HookFreshness.AskInstalledCandidates(false, "/Users/me", "/unused");
        Assert.Equal(new[] { Path.Combine("/Users/me", ".claude", "orbweaver", "OrbweaverAsk.sh") }, mac);

        var win = HookFreshness.AskInstalledCandidates(true, @"C:\Users\me", @"C:\Users\me\AppData\Local");
        Assert.Equal(new[] { Path.Combine(@"C:\Users\me\AppData\Local", "Orbweaver", "OrbweaverAsk.ps1") }, win);

        // Control: the hook script's own candidates include Codex's and the legacy
        // one; the helper's never do.
        var hooks = HookFreshness.InstalledCandidates(false, "/Users/me", "/unused", "/Users/me/.codex");
        Assert.True(hooks.Count > mac.Count);
        Assert.DoesNotContain(mac, p => p.Contains(".codex") || p.Contains("claude-buddy"));
    }
}
