using Xunit;

namespace Orbweaver.Tests;

// CB-594: what a Claude Desktop that Orbweaver launches is given so its sessions
// load the orbweaver-account-look mod and find the profile's look file. Every
// case is one way for the look to go missing or for a user's own plugin folders
// to stop loading.
public class DesktopLookLaunchTests
{
    private const string Mod = "/Applications/Orbweaver.app/Contents/Resources/mods/orbweaver-account-look";
    private const string LookFile = "/data/desktop-look/Claude-Work.json";

    private static Dictionary<string, string> AsMap(IReadOnlyList<KeyValuePair<string, string>> pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value);

    [Fact]
    public void NoModMeansNoVariablesAtAll()
    {
        Assert.Empty(DesktopLookLaunch.Environment(null, LookFile, "/mine", ':'));
        Assert.Empty(DesktopLookLaunch.Environment("", LookFile, null, ':'));
    }

    [Fact]
    public void TheLookFileAndTheModAreSetWhenNothingWasThere()
    {
        var env = DesktopLookLaunch.Environment(Mod, LookFile, null, ':');

        Assert.Equal(new[] { "ORBWEAVER_DESKTOP_LOOK", "CLAUDE_CODE_PLUGIN_DIRS" }, env.Select(p => p.Key));
        Assert.Equal(LookFile, AsMap(env)["ORBWEAVER_DESKTOP_LOOK"]);
        Assert.Equal(Mod, AsMap(env)["CLAUDE_CODE_PLUGIN_DIRS"]);
    }

    [Fact]
    public void ABlankExistingValueCountsAsNothing()
    {
        Assert.Equal(Mod, AsMap(DesktopLookLaunch.Environment(Mod, LookFile, "  ", ':'))["CLAUDE_CODE_PLUGIN_DIRS"]);
    }

    [Fact]
    public void AnExistingValueIsKeptAndTheModAppendedWithTheSeparator()
    {
        var unix = DesktopLookLaunch.Environment(Mod, LookFile, "/a:/b", ':');
        var windows = DesktopLookLaunch.Environment(@"C:\app\mods\m", LookFile, @"C:\mine", ';');

        Assert.Equal("/a:/b:" + Mod, AsMap(unix)["CLAUDE_CODE_PLUGIN_DIRS"]);
        Assert.Equal(@"C:\mine;C:\app\mods\m", AsMap(windows)["CLAUDE_CODE_PLUGIN_DIRS"]);
    }

    [Fact]
    public void ATrailingSeparatorDoesNotLeaveAnEmptyEntry()
    {
        Assert.Equal("/a:" + Mod, AsMap(DesktopLookLaunch.Environment(Mod, LookFile, "/a:", ':'))["CLAUDE_CODE_PLUGIN_DIRS"]);
    }

    [Fact]
    public void TheModIsNotAppendedTwice()
    {
        var already = "/a:" + Mod;

        Assert.Equal(already, AsMap(DesktopLookLaunch.Environment(Mod, LookFile, already, ':'))["CLAUDE_CODE_PLUGIN_DIRS"]);
    }

    [Theory]
    [InlineData("/Users/x/Library/Application Support/Claude", "Claude")]
    [InlineData("/Users/x/Library/Application Support/Claude-Profile-2/", "Claude-Profile-2")]
    [InlineData(@"C:\Users\x\AppData\Roaming\Claude-Work\", "Claude-Work")]
    public void TheProfileIdIsTheFolderName(string directory, string id)
    {
        // Path.GetFileName only splits on '\' on Windows, so the Windows case
        // is asserted on the platform where that path can occur.
        if (directory.Contains('\\') && !OperatingSystem.IsWindows()) return;

        Assert.Equal(id, DesktopLookLaunch.ProfileId(directory));
    }

    [Fact]
    public void EnvironmentForNamesTheProfilesLookFileUnderTheSettingsDirectory()
    {
        var settings = Path.Combine(Path.GetTempPath(), "cb594-s");
        var env = AsMap(DesktopLookLaunch.EnvironmentFor(
            Path.Combine(Path.GetTempPath(), "profiles", "Claude-Work"), Mod, settings, existingPluginDirs: null));

        Assert.Equal(DesktopLookPaths.LookFile(settings, "Claude-Work"), env["ORBWEAVER_DESKTOP_LOOK"]);
        Assert.Equal(Mod, env["CLAUDE_CODE_PLUGIN_DIRS"]);
    }

    [Fact]
    public void EnvironmentForAnEmptyDirectoryOrNoModIsNothing()
    {
        Assert.Empty(DesktopLookLaunch.EnvironmentFor("", Mod, "/s", null));
        Assert.Empty(DesktopLookLaunch.EnvironmentFor("/p/Claude", null, "/s", null));
    }

    [Theory]
    [InlineData("/p/..")]
    [InlineData("/p/a\u0001b")]
    [InlineData("/p/.")]
    public void EnvironmentForAFolderNameTheContractRefusesIsNothingAndDoesNotThrow(string directory)
    {
        Assert.Empty(DesktopLookLaunch.EnvironmentFor(directory, Mod, "/s", null));
    }

    [Fact]
    public void EnvironmentForANormalFolderNameNextToThoseStillCarriesTheLook()
    {
        // The control for the case above: same mod and settings, a plain name.
        Assert.Equal(2, DesktopLookLaunch.EnvironmentFor("/p/A", Mod, "/s", null).Count);
    }

    [Fact]
    public void TheMachineOverloadFindsTheRepositoryModAndTheScratchSettings()
    {
        // From a test's bin folder the locator walks up to the repository's mods/.
        var env = AsMap(DesktopLookLaunch.EnvironmentFor("/p/Claude-Work"));

        Assert.Equal(DesktopLookPaths.LookFile("Claude-Work"), env["ORBWEAVER_DESKTOP_LOOK"]);
        Assert.EndsWith(Path.Combine("mods", "orbweaver-account-look"), env["CLAUDE_CODE_PLUGIN_DIRS"].Split(Path.PathSeparator).Last());
    }

    [Fact]
    public void TheWindowsAliasIsUnderWindowsAppsWhenItExists()
    {
        var expected = Path.Combine("L", "Microsoft", "WindowsApps", "claude-desktop.exe");

        Assert.Equal(expected, DesktopLookLaunch.WindowsAlias("L", p => p == expected));
        Assert.Null(DesktopLookLaunch.WindowsAlias("L", _ => false));
        Assert.Null(DesktopLookLaunch.WindowsAlias(null, _ => true));
        Assert.Null(DesktopLookLaunch.WindowsAlias("", _ => true));
    }

    [Fact]
    public void TheWindowsAliasDefaultsToTheRealFileSystem()
    {
        Assert.Null(DesktopLookLaunch.WindowsAlias(Path.Combine(Path.GetTempPath(), "cb594-no-such-" + Guid.NewGuid())));
    }

    [Fact]
    public void TheAliasStartsACreatedProfileWithItsUserDataDirAndTheLookVariables()
    {
        var env = DesktopLookLaunch.Environment(@"C:\app\mods\m", @"C:\d\Claude-Work.json", null, ';');
        var start = DesktopLookLaunch.WindowsStartInfo(@"C:\L\claude-desktop.exe", @"C:\Users\x y\Claude-Work", isDefault: false, env);

        Assert.Equal(@"C:\L\claude-desktop.exe", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.Equal(new[] { @"--user-data-dir=C:\Users\x y\Claude-Work" }, start.ArgumentList);
        Assert.Equal(@"C:\d\Claude-Work.json", start.Environment["ORBWEAVER_DESKTOP_LOOK"]);
        Assert.Equal(@"C:\app\mods\m", start.Environment["CLAUDE_CODE_PLUGIN_DIRS"]);
    }

    [Fact]
    public void TheAliasStartsTheDefaultProfileWithNoArguments()
    {
        var start = DesktopLookLaunch.WindowsStartInfo("a.exe", @"C:\Users\x\AppData\Roaming\Claude", isDefault: true,
            Array.Empty<KeyValuePair<string, string>>());

        Assert.Empty(start.ArgumentList);
        Assert.Empty(DesktopLookLaunch.WindowsStartInfo("a.exe", "", isDefault: false,
            Array.Empty<KeyValuePair<string, string>>()).ArgumentList);
    }

    [Fact]
    public void LocateModPrefersTheBundleThenBesideTheExeThenTheRepository()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cb594-locate"));
        var exeDir = Path.Combine(root, "Orbweaver.app", "Contents", "MacOS");
        var bundled = Path.GetFullPath(Path.Combine(exeDir, "..", "Resources", "mods", "orbweaver-account-look"));
        var alongside = Path.Combine(exeDir, "mods", "orbweaver-account-look");
        var repo = Path.Combine(root, "mods", "orbweaver-account-look");
        string Manifest(string folder) => Path.Combine(folder, ".claude-plugin", "plugin.json");

        var all = new HashSet<string> { Manifest(bundled), Manifest(alongside), Manifest(repo) };
        Assert.Equal(bundled, DesktopLookLaunch.LocateMod(exeDir, all.Contains));

        all.Remove(Manifest(bundled));
        Assert.Equal(alongside, DesktopLookLaunch.LocateMod(exeDir, all.Contains));

        all.Remove(Manifest(alongside));
        Assert.Equal(repo, DesktopLookLaunch.LocateMod(exeDir, all.Contains));

        all.Clear();
        Assert.Null(DesktopLookLaunch.LocateMod(exeDir, all.Contains));
    }

    [Fact]
    public void AFolderWithoutTheManifestIsNotTheMod()
    {
        var exeDir = Path.Combine(Path.GetTempPath(), "cb594-x", "bin");

        Assert.Null(DesktopLookLaunch.LocateMod(exeDir, p => !p.EndsWith("plugin.json")));
    }
}

// The open(1) command line with the look's variables on it. A separate class
// from ClaudeDesktopUrlRoutingTests so those cases, which pin the command line
// with no look, stay exactly as written.
public class DesktopLookLaunchArgumentsTests
{
    private const string Clone = "/b/Claude-Work/Claude.app";
    private const string Installed = "/Applications/Claude.app";
    private const string Work = "/Users/x/Library/Application Support/Claude-Work";
    private static readonly KeyValuePair<string, string>[] Look =
    {
        new("ORBWEAVER_DESKTOP_LOOK", "/d/Claude-Work.json"),
        new("CLAUDE_CODE_PLUGIN_DIRS", "/m"),
    };

    [Fact]
    public void ACreatedProfileCarriesTheLookBeforeArgs()
    {
        Assert.Equal(
            new[]
            {
                "-n", "-a", Clone,
                "--env", "CLAUDE_USER_DATA_DIR=" + Work,
                "--env", "ORBWEAVER_DESKTOP_LOOK=/d/Claude-Work.json",
                "--env", "CLAUDE_CODE_PLUGIN_DIRS=/m",
                "--args", "--user-data-dir=" + Work,
            },
            ClaudeDesktopManager.LaunchArguments(Clone, Installed, isDefault: false, Work, Look));
    }

    [Fact]
    public void DefaultCarriesTheLookAndStillNoSelector()
    {
        var arguments = ClaudeDesktopManager.LaunchArguments(null, Installed, isDefault: true, "/x/Claude", Look);

        Assert.Equal(
            new[]
            {
                "-n", "-a", Installed,
                "--env", "ORBWEAVER_DESKTOP_LOOK=/d/Claude-Work.json",
                "--env", "CLAUDE_CODE_PLUGIN_DIRS=/m",
            },
            arguments);
        Assert.DoesNotContain("--args", arguments);
    }

    [Fact]
    public void NoLookIsTodaysCommandLine()
    {
        Assert.Equal(
            ClaudeDesktopManager.LaunchArguments(Clone, Installed, isDefault: false, Work),
            ClaudeDesktopManager.LaunchArguments(Clone, Installed, isDefault: false, Work,
                Array.Empty<KeyValuePair<string, string>>()));
    }
}
