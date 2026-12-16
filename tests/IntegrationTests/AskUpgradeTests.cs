using Xunit;

namespace Orbweaver.Tests;

// CB-560: how a machine that already has OrbweaverHook gets OrbweaverAsk without
// anyone re-running an installer. HookFreshness.UpgradeAsk refreshes the helper
// copies that exist and, when the current-name hook is installed but the helper
// is not, re-wires Claude Code through the installer's bounded --upgrade / -Upgrade. The installer itself is a parameter here, so each case can say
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

    private string Missing(string relative) => Path.Combine(_root, relative);

    private static HookInstallResult Ok() => new(HookInstallOutcome.Ok, "install-macos-hooks.sh");

    [Fact]
    public void InstalledHook_RunsTheUpgrade_AtEveryStart_BecauseTheInstallerKeepsTheRecord()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Missing("home/.claude/orbweaver/OrbweaverAsk.sh");
        var calls = 0;
        var log = new List<string>();

        Assert.True(HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); }, log.Add));
        Assert.Equal(1, calls);
        Assert.Contains(log, l => l.Contains("wired the answer helper"));

        // A restart still asks it: the per-file record, not the helper being
        // present, is what keeps the installer from touching a file twice.
        File.WriteAllText(ask, "new helper");
        Assert.True(HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); }, log.Add));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void AMachineStillOnThePreRenameHook_IsUpgradedToo()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var current = Missing("home/.claude/orbweaver/OrbweaverHook.sh");
        var legacy = Write("home/.claude/claude-buddy/ClaudeBuddyHook.sh", "old hook");
        var ask = Missing("home/.claude/orbweaver/OrbweaverAsk.sh");
        var calls = 0;

        Assert.True(HookFreshness.UpgradeAsk(bundled, new[] { current, legacy }, new[] { ask }, () => { calls++; return Ok(); }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ATestInstancePointedAtAScratchSettingsFolder_NeverRunsTheUpgrade()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Missing("home/.claude/orbweaver/OrbweaverAsk.sh");
        var calls = 0;

        Assert.False(HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); },
            settingsDirOverridden: true));
        Assert.Equal(0, calls);

        // Control: the same machine without the override does run it.
        Assert.True(HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); }));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("ORBWEAVER_SETTINGS_DIR", true)]
    [InlineData("CLAUDE_BUDDY_SETTINGS_DIR", true)]
    [InlineData("ORBWEAVER_STATUS_ROOT", false)]
    public void TheSettingsFolderOverride_IsRecognisedUnderBothSpellings(string name, bool expected) =>
        Assert.Equal(expected, HookFreshness.SettingsDirOverridden(n => n == name ? "/scratch" : null));

    [Fact]
    public void AnEmptySettingsFolderOverride_IsNotAnOverride() =>
        Assert.False(HookFreshness.SettingsDirOverridden(_ => ""));

    [Fact]
    public void AnInstalledHelperThatDiffers_IsRefreshed_AndTheUpgradeStillRuns()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Write("home/.claude/orbweaver/OrbweaverAsk.sh", "old helper");
        var calls = 0;

        Assert.True(HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); }));

        Assert.Equal("new helper", File.ReadAllText(ask));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void NoInstalledHook_MeansNothingIsWired_AndNoHelperIsCreated()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Missing("home/.claude/orbweaver/OrbweaverHook.sh");
        var ask = Missing("home/.claude/orbweaver/OrbweaverAsk.sh");
        var calls = 0;

        Assert.False(HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); }));

        Assert.Equal(0, calls);
        Assert.False(File.Exists(ask));
    }

    [Fact]
    public void ABuildWithNoBundledHelper_UpgradesNothing()
    {
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Missing("home/.claude/orbweaver/OrbweaverAsk.sh");
        var calls = 0;

        Assert.False(HookFreshness.UpgradeAsk(null, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void AnInstallerThatThrows_IsLoggedAndSwallowed()
    {
        var bundled = Write("bundle/OrbweaverAsk.sh", "new helper");
        var hook = Write("home/.claude/orbweaver/OrbweaverHook.sh", "hook");
        var ask = Missing("home/.claude/orbweaver/OrbweaverAsk.sh");
        var log = new List<string>();

        var done = HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask },
            () => throw new InvalidOperationException("boom"), log.Add);

        Assert.False(done);
        Assert.Contains(log, l => l.Contains("boom"));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, true, false)]
    public void NeedsAskWiring_NeedsAHook_AHelperToGive_AndNotATestInstance(bool hook, bool bundled, bool overridden, bool expected) =>
        Assert.Equal(expected, HookFreshness.NeedsAskWiring(hook, bundled, overridden));

    [Fact]
    public void OnWindows_TheUpgradeIsNeverRun_ButTheHelperScriptIsStillRefreshed()
    {
        var bundled = Write("bundle/OrbweaverAsk.ps1", "new helper");
        var hook = Write("home/Orbweaver/OrbweaverHook.ps1", "hook");
        var ask = Write("home/Orbweaver/OrbweaverAsk.ps1", "old helper");
        var calls = 0;

        Assert.False(HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); }, onWindows: true));
        Assert.Equal(0, calls);
        Assert.Equal("new helper", File.ReadAllText(ask));

        // Control: the same machine as a Mac does run it.
        Assert.True(HookFreshness.UpgradeAsk(bundled, new[] { hook }, new[] { ask }, () => { calls++; return Ok(); }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void TheHelperCandidates_AreClaudeCodesOnly_BesideTheHookScript()
    {
        var mac = HookFreshness.AskInstalledCandidates(false, "/home/me", "/unused");
        // The app normalises the path to the platform's separators ("/home/me" is
        // "\home\me" on Windows), so compare with one separator.
        Assert.Equal(new[] { "/home/me/.claude/orbweaver/OrbweaverAsk.sh" }, mac.Select(p => p.Replace('\\', '/')));

        var win = HookFreshness.AskInstalledCandidates(true, @"C:\Users\me", @"C:\Users\me\AppData\Local");
        Assert.Single(win);
        Assert.EndsWith("OrbweaverAsk.ps1", win[0]);
        Assert.Contains("Orbweaver", win[0]);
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
}
