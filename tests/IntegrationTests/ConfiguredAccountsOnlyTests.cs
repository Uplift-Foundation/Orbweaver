using Xunit;

namespace Orbweaver.Tests;

// CB-532: an account counts only when it is configured. A real temp HOME with
// an unlisted ~/.claude-x holding projects/ (what CB-307's discovery adopted)
// beside a listed ~/.claude-y, and the real settings file.
[Collection("Settings")]
public class ConfiguredAccountsOnlyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb532-" + Guid.NewGuid().ToString("N"));
    private readonly string? _previousSettingsDir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");

    private string Home => Path.Combine(_root, "home");

    public ConfiguredAccountsOnlyTests()
    {
        foreach (var dir in new[] { ".claude", ".claude-x", ".claude-y" })
            Directory.CreateDirectory(Path.Combine(Home, dir, "projects"));
        Directory.CreateDirectory(Path.Combine(_root, "settings"));
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", Path.Combine(_root, "settings"));
        File.WriteAllText(Path.Combine(_root, "settings", "settings.json"), "{\"claudeCodeProfileDirs\":[\".claude-y\"]}");
        OrbweaverSettings.ReloadForTests();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _previousSettingsDir);
        OrbweaverSettings.ReloadForTests();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void TheConfigRootsAreTheDefaultAndTheListedProfilesOnly()
    {
        var roots = ClaudeConfigRoots.All(Home);

        Assert.Equal(new[] { Path.Combine(Home, ".claude"), Path.Combine(Home, ".claude-y") }, roots);
        Assert.DoesNotContain(Path.Combine(Home, ".claude-x"), roots);
    }

    // The owner's rule counts the legacy remoteControlProfileDirs list too. An
    // account listed only there must be in All and read by the park scan; the
    // unlisted ~/.claude-x beside it still is not.
    [Fact]
    public void ALegacyOnlyAccountIsInTheRootsAndItsParkRecordIsRead()
    {
        File.WriteAllText(Path.Combine(_root, "settings", "settings.json"),
            "{\"claudeCodeProfileDirs\":[\".claude-y\"],\"remoteControlProfileDirs\":[\".claude-legacy\",\".claude-y\",\".claude\"]}");
        OrbweaverSettings.ReloadForTests();
        const string owner = "746496c9-d663-42fc-96bd-92a67b843f48";
        string Write(string account, int pid)
        {
            var dir = Path.Combine(Home, account, "sessions");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, pid + ".json"),
                $$"""{"pid":{{pid}},"sessionId":"{{owner}}","kind":"interactive","status":"idle","parkedJobId":"e4f5c5e4"}""");
            return dir;
        }
        Write(".claude-legacy", 70581);
        Write(".claude-x", 70582);

        var roots = ClaudeConfigRoots.All(Home);

        Assert.Equal(new[]
        {
            Path.Combine(Home, ".claude"), Path.Combine(Home, ".claude-y"), Path.Combine(Home, ".claude-legacy"),
        }, roots);
        SessionPark.ClearCacheForTests();
        Assert.True(SessionPark.IsParked(70581, owner, Home));
        SessionPark.ClearCacheForTests();
        Assert.False(SessionPark.IsParked(70582, owner, Home));
    }

    [Fact]
    public void ThePeerRosterServesTheListedProfileAndNotTheUnlistedOne()
    {
        var dirs = PeerRosterDirs.Configured(Home);

        Assert.Contains(".claude-y", dirs);
        Assert.DoesNotContain(".claude-x", dirs);
    }

    [Fact]
    public void ThePersonaUserDirsHoldTheListedProfileAndNotTheUnlistedOne()
    {
        var dirs = LocalPersona.UserConfigDirs(configDirEnv: "", home: Home);

        Assert.Contains(Path.Combine(Home, ".claude-y"), dirs);
        Assert.DoesNotContain(Path.Combine(Home, ".claude-x"), dirs);
    }

    // A hand-edited or damaged entry costs that entry, not every listed account.
    [Fact]
    public void ANonStringProfileEntryDoesNotDropTheListedAccounts()
    {
        File.WriteAllText(Path.Combine(_root, "settings", "settings.json"),
            "{\"claudeCodeProfileDirs\":[\".claude-y\", 5, \".claude-z\"]}");
        OrbweaverSettings.ReloadForTests();

        Assert.Equal(new[] { ".claude-y", ".claude-z" }, OrbweaverSettings.ClaudeCodeProfileDirs);
    }
}
