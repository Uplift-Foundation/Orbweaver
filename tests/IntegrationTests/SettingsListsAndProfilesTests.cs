using System.Text.RegularExpressions;
using Xunit;

namespace Orbweaver.Tests;

// The settings that are lists and dictionaries rather than single values, and
// the per-profile store.
//
// Same collection and the same repointing dance as SettingsRoundTripTests, and
// for the reason its header gives: OrbweaverSettings is a static class with one
// model for the whole process, so two of these running at once would stomp each
// other's environment variable.
//
// These are worth covering separately from the scalar settings because their
// failure modes are not "the value came back wrong". A list that accumulates
// duplicates runs a second relay for one account; a fallback chain that reads the
// wrong key silently resets a choice somebody already made; and a store that
// hands out its own instance lets a caller change a saved profile without saving
// it, so the change survives until the next restart and then vanishes.
[Collection("Settings")]
public class SettingsListsAndProfilesTests
{
    private static void FreshSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-settings-lists-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", dir);
        OrbweaverSettings.ReloadForTests();
    }

    // --- Remote Control accounts: a list that replaced a single value ---

    // The fallback chain, and the reason it exists: turning one account into a
    // list must not quietly reset someone who had already chosen one.
    [Fact]
    public void TheOldSingleAccountKeyIsStillHonouredWhenNoListExists()
    {
        FreshSettings();

        OrbweaverSettings.RemoteControlProfileDir = ".claude-work";

        Assert.Equal(new[] { ".claude-work" }, OrbweaverSettings.RemoteControlProfileDirs);
    }

    [Fact]
    public void WithNeitherKeySetTheDefaultAccountIsUsed()
    {
        FreshSettings();

        Assert.Equal(
            new[] { OrbweaverSettings.DefaultRemoteControlProfileDir },
            OrbweaverSettings.RemoteControlProfileDirs);
    }

    // A blank single value is not a choice, so it falls through to the default
    // rather than producing a list with one empty account in it.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankSingleAccountFallsThroughToTheDefault(string value)
    {
        FreshSettings();

        OrbweaverSettings.RemoteControlProfileDir = value;

        Assert.Equal(
            new[] { OrbweaverSettings.DefaultRemoteControlProfileDir },
            OrbweaverSettings.RemoteControlProfileDirs);
    }

    [Fact]
    public void AListWinsOverTheOldSingleKey()
    {
        FreshSettings();

        OrbweaverSettings.RemoteControlProfileDir = ".claude-old";
        OrbweaverSettings.SetRemoteControlProfileDirs(new[] { ".claude", ".claude-work" });

        Assert.Equal(new[] { ".claude", ".claude-work" }, OrbweaverSettings.RemoteControlProfileDirs);
    }

    // The single key is cleared when a list is written, so the two cannot
    // disagree. A leftover value would be a second source of truth that only
    // surfaces if the list is emptied again — which is the next test.
    [Fact]
    public void WritingAListClearsTheOldSingleKeyForGood()
    {
        FreshSettings();

        OrbweaverSettings.RemoteControlProfileDir = ".claude-old";
        OrbweaverSettings.SetRemoteControlProfileDirs(new[] { ".claude-work" });
        OrbweaverSettings.SetRemoteControlProfileDirs(Array.Empty<string>());

        // Back to the default, not back to ".claude-old" — the old choice is
        // gone rather than lying in wait.
        Assert.Equal(
            new[] { OrbweaverSettings.DefaultRemoteControlProfileDir },
            OrbweaverSettings.RemoteControlProfileDirs);
    }

    // Duplicates are dropped. Two entries for one account would start two relays
    // for it, and the relay name is a machine-wide mutex per account — so they
    // would fight over it, which is a failure the repo has already seen from
    // another direction (see LiveBridgeFactAttribute's comment).
    [Fact]
    public void DuplicateAccountsAreDropped()
    {
        FreshSettings();

        OrbweaverSettings.SetRemoteControlProfileDirs(
            new[] { ".claude", ".claude-work", ".claude" });

        Assert.Equal(new[] { ".claude", ".claude-work" }, OrbweaverSettings.RemoteControlProfileDirs);
    }

    // Ordinal, so two accounts differing only in case stay two accounts — they
    // are directory names, and on a case-sensitive filesystem they really are
    // different.
    [Fact]
    public void AccountsDifferingOnlyInCaseAreBothKept()
    {
        FreshSettings();

        OrbweaverSettings.SetRemoteControlProfileDirs(new[] { ".claude", ".Claude" });

        Assert.Equal(2, OrbweaverSettings.RemoteControlProfileDirs.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankAccountsAreSkippedRatherThanStored(string blank)
    {
        FreshSettings();

        OrbweaverSettings.SetRemoteControlProfileDirs(new[] { ".claude", blank });

        Assert.Equal(new[] { ".claude" }, OrbweaverSettings.RemoteControlProfileDirs);
    }

    [Fact]
    public void TheAccountListSurvivesARestart()
    {
        FreshSettings();
        var dir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR")!;

        OrbweaverSettings.SetRemoteControlProfileDirs(new[] { ".claude", ".claude-work" });

        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", dir);
        OrbweaverSettings.ReloadForTests();

        Assert.Equal(new[] { ".claude", ".claude-work" }, OrbweaverSettings.RemoteControlProfileDirs);
    }

    // --- extra CLI profile directories ---

    [Fact]
    public void AnExtraClaudeCodeProfileIsAddedAndPersisted()
    {
        FreshSettings();
        var dir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR")!;

        OrbweaverSettings.AddClaudeCodeProfileDir(".claude-work");

        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", dir);
        OrbweaverSettings.ReloadForTests();

        Assert.Contains(".claude-work", OrbweaverSettings.ClaudeCodeProfileDirs);
    }

    // Adding the same one twice is one entry. Every extra profile costs a
    // directory walk on each scan, and TranscriptReader searches them in order,
    // so a duplicate is wasted work on every poll.
    [Fact]
    public void AddingTheSameProfileTwiceKeepsOneEntry()
    {
        FreshSettings();

        OrbweaverSettings.AddClaudeCodeProfileDir(".claude-work");
        OrbweaverSettings.AddClaudeCodeProfileDir(".claude-work");

        Assert.Single(OrbweaverSettings.ClaudeCodeProfileDirs, d => d == ".claude-work");
    }

    [Fact]
    public void AProfileCanBeRemoved()
    {
        FreshSettings();

        OrbweaverSettings.AddClaudeCodeProfileDir(".claude-work");
        OrbweaverSettings.RemoveClaudeCodeProfileDir(".claude-work");

        Assert.DoesNotContain(".claude-work", OrbweaverSettings.ClaudeCodeProfileDirs);
    }

    [Fact]
    public void RemovingAProfileThatWasNeverAddedIsHarmless()
    {
        FreshSettings();

        OrbweaverSettings.RemoveClaudeCodeProfileDir(".never-added");

        Assert.Empty(OrbweaverSettings.ClaudeCodeProfileDirs);
    }

    // The list is handed out as a copy, so a caller cannot change the store
    // without going through Add/Remove — which is what would make a change
    // survive in memory and then vanish at the next restart.
    [Fact]
    public void TheProfileListIsACopy()
    {
        FreshSettings();

        OrbweaverSettings.AddClaudeCodeProfileDir(".claude-work");
        var first = OrbweaverSettings.ClaudeCodeProfileDirs;

        Assert.NotSame(first, OrbweaverSettings.ClaudeCodeProfileDirs);
    }

    // --- Codex homes: the same rules, a different list ---

    [Fact]
    public void ACodexHomeIsAddedDeduplicatedAndRemoved()
    {
        FreshSettings();

        OrbweaverSettings.AddCodexHome(".codex-work");
        OrbweaverSettings.AddCodexHome(".codex-work");

        Assert.Single(OrbweaverSettings.CodexHomes, h => h == ".codex-work");

        OrbweaverSettings.RemoveCodexHome(".codex-work");

        Assert.DoesNotContain(".codex-work", OrbweaverSettings.CodexHomes);
    }

    [Fact]
    public void CodexHomesAndClaudeProfilesAreSeparateLists()
    {
        FreshSettings();

        OrbweaverSettings.AddClaudeCodeProfileDir(".claude-work");
        OrbweaverSettings.AddCodexHome(".codex-work");

        Assert.DoesNotContain(".codex-work", OrbweaverSettings.ClaudeCodeProfileDirs);
        Assert.DoesNotContain(".claude-work", OrbweaverSettings.CodexHomes);
    }

    // --- per-profile settings ---

    [Fact]
    public void AnUnknownProfileGetsBlankSettingsRatherThanNull()
    {
        FreshSettings();

        var settings = OrbweaverSettings.For("Claude-Profile-9");

        Assert.NotNull(settings);
        Assert.True(string.IsNullOrEmpty(settings.Name));
    }

    [Fact]
    public void AProfilesNameAndColourRoundTripThroughDisk()
    {
        FreshSettings();
        var dir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR")!;

        OrbweaverSettings.Update("Claude-Profile-1", p =>
        {
            p.Name = "Work";
            p.Color = "green";
            p.ShowSwatch = true;
            p.TintDockIcon = true;
            p.TintWindow = false;
        });

        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", dir);
        OrbweaverSettings.ReloadForTests();

        var saved = OrbweaverSettings.For("Claude-Profile-1");

        Assert.Equal("Work", saved.Name);
        Assert.Equal("green", saved.Color);
        Assert.True(saved.ShowSwatch);
        Assert.True(saved.TintDockIcon);
        Assert.False(saved.TintWindow);
    }

    // CB-599: a settings.json written by the released build (1.0.26), whose
    // profile entries carry exactly name, color, showSwatch, tintDockIcon and
    // tintWindow (the key set read off a real 1.0.26 file, values invented).
    // Upgrading maps tintWindow onto the overlay mode with nobody's screen
    // changing: on becomes fallback, off becomes off. Every other setting and
    // an unknown top-level key survive the first save, and the file keeps
    // tintWindow beside the new key so a downgrade loses only "overlay".
    private const string ReleasedSettings = """
        {
          "tintActiveWindow": true,
          "someKeyFromTheFuture": { "kept": [1, 2] },
          "profiles": {
            "Claude": { "name": null, "color": null, "showSwatch": true, "tintDockIcon": true, "tintWindow": true },
            "Claude-Work": { "name": "Work", "color": "green", "showSwatch": false, "tintDockIcon": true, "tintWindow": false },
            "Claude-Old": { "name": "Old", "color": "blue", "showSwatch": true, "tintDockIcon": false }
          }
        }
        """;

    [Fact]
    public void AReleasedSettingsFileMigratesTheOverlaySwitchAndLosesNothing()
    {
        FreshSettings();
        var dir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR")!;
        var file = Path.Combine(dir, "settings.json");
        File.WriteAllText(file, ReleasedSettings);
        OrbweaverSettings.ReloadForTests();

        Assert.Equal(DesktopOverlayMode.Fallback, OrbweaverSettings.For("Claude").Overlay);
        Assert.Equal(DesktopOverlayMode.Off, OrbweaverSettings.For("Claude-Work").Overlay);
        // A released entry with no tintWindow at all read it as on.
        Assert.Equal(DesktopOverlayMode.Fallback, OrbweaverSettings.For("Claude-Old").Overlay);
        Assert.Equal("Work", OrbweaverSettings.For("Claude-Work").Name);
        Assert.False(OrbweaverSettings.For("Claude-Work").ShowSwatch);

        // The first save, and a reload of what it wrote.
        OrbweaverSettings.Update("Claude", p => p.Overlay = DesktopOverlayMode.Always);
        var written = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();

        Assert.Equal("""{"kept":[1,2]}""", written["someKeyFromTheFuture"]!.ToJsonString());
        Assert.True(written["tintActiveWindow"]!.GetValue<bool>());
        var profiles = written["profiles"]!.AsObject();
        Assert.Equal("always", profiles["Claude"]!["overlay"]!.GetValue<string>());
        Assert.True(profiles["Claude"]!["tintWindow"]!.GetValue<bool>());
        Assert.Equal("off", profiles["Claude-Work"]!["overlay"]!.GetValue<string>());
        Assert.False(profiles["Claude-Work"]!["tintWindow"]!.GetValue<bool>());
        Assert.Equal("fallback", profiles["Claude-Old"]!["overlay"]!.GetValue<string>());
        Assert.Equal("green", profiles["Claude-Work"]!["color"]!.GetValue<string>());

        OrbweaverSettings.ReloadForTests();
        Assert.Equal(DesktopOverlayMode.Always, OrbweaverSettings.For("Claude").Overlay);
        Assert.Equal(DesktopOverlayMode.Off, OrbweaverSettings.For("Claude-Work").Overlay);
    }

    // "overlay" is a key this build writes, so loading it must not also park it
    // among the profile's unknown keys: an unknown key is written back after the
    // known ones, so a parked copy would overwrite every later choice with the
    // value the file was loaded with, and the person's change would silently
    // revert on the next save. Fails with "overlay" removed from WrittenKeys.
    [Fact]
    public void AnOverlayLoadedFromTheFileIsWrittenOnceAndALaterChoiceSticks()
    {
        FreshSettings();
        var dir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR")!;
        var file = Path.Combine(dir, "settings.json");
        File.WriteAllText(file, """{"profiles":{"Claude-A":{"name":"A","tintWindow":true,"overlay":"always"}}}""");
        OrbweaverSettings.ReloadForTests();
        Assert.Equal(DesktopOverlayMode.Always, OrbweaverSettings.For("Claude-A").Overlay);

        OrbweaverSettings.Update("Claude-A", p => p.Overlay = DesktopOverlayMode.Off);

        var text = File.ReadAllText(file);
        Assert.Single(Regex.Matches(text, "\"overlay\""));
        var entry = System.Text.Json.Nodes.JsonNode.Parse(text)!["profiles"]!["Claude-A"]!;
        Assert.Equal("off", entry["overlay"]!.GetValue<string>());
        Assert.False(entry["tintWindow"]!.GetValue<bool>());

        OrbweaverSettings.ReloadForTests();
        Assert.Equal(DesktopOverlayMode.Off, OrbweaverSettings.For("Claude-A").Overlay);

        OrbweaverSettings.Update("Claude-A", p => p.Name = "Renamed");
        Assert.Equal(DesktopOverlayMode.Off, OrbweaverSettings.For("Claude-A").Overlay);
        Assert.Equal("off", System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!["profiles"]!["Claude-A"]!["overlay"]!.GetValue<string>());
    }

    // What a build from before CB-599 does with that file, by its own reading:
    // it reads tintWindow and nothing else, so dropping "overlay" from an entry
    // (as its save does) leaves each profile's overlay on or off as it was.
    [Fact]
    public void ADowngradeReadsTheOverlayAsTheOldSwitchAndAnUpgradeAgainKeepsIt()
    {
        FreshSettings();
        var dir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR")!;
        var file = Path.Combine(dir, "settings.json");
        OrbweaverSettings.Update("Claude-A", p => p.Overlay = DesktopOverlayMode.Always);
        OrbweaverSettings.Update("Claude-B", p => p.Overlay = DesktopOverlayMode.Off);

        // The old build's save drops the key it does not know.
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        foreach (var (_, entry) in root["profiles"]!.AsObject()) entry!.AsObject().Remove("overlay");
        Assert.True(root["profiles"]!["Claude-A"]!["tintWindow"]!.GetValue<bool>());
        Assert.False(root["profiles"]!["Claude-B"]!["tintWindow"]!.GetValue<bool>());
        File.WriteAllText(file, root.ToJsonString());

        OrbweaverSettings.ReloadForTests();
        Assert.Equal(DesktopOverlayMode.Fallback, OrbweaverSettings.For("Claude-A").Overlay);
        Assert.Equal(DesktopOverlayMode.Off, OrbweaverSettings.For("Claude-B").Overlay);
    }

    // For hands out a copy, per its own comment. Mutating what it returned must
    // not change the store — otherwise a caller that edited it without calling
    // Update would see its change until the next restart and then lose it, which
    // is the most confusing shape a settings bug can take.
    [Fact]
    public void ProfileSettingsAreHandedOutAsACopy()
    {
        FreshSettings();

        OrbweaverSettings.Update("Claude-Profile-1", p => p.Name = "Work");

        var borrowed = OrbweaverSettings.For("Claude-Profile-1");
        borrowed.Name = "Scribbled over";

        Assert.Equal("Work", OrbweaverSettings.For("Claude-Profile-1").Name);
    }

    // Forgotten when the profile itself is gone, because a leftover entry is
    // inherited by the next profile that reuses the folder name — not far-fetched
    // when new ones are numbered Claude-Profile-1, -2 and the numbering reuses a
    // gap.
    [Fact]
    public void RemovingAProfileForgetsItsNameAndColour()
    {
        FreshSettings();

        OrbweaverSettings.Update("Claude-Profile-2", p => { p.Name = "Old"; p.Color = "red"; });
        OrbweaverSettings.RemoveProfile("Claude-Profile-2");

        var reused = OrbweaverSettings.For("Claude-Profile-2");

        Assert.True(string.IsNullOrEmpty(reused.Name));
        Assert.True(string.IsNullOrEmpty(reused.Color));
    }

    [Fact]
    public void RemovingAProfileThatWasNeverStoredIsHarmless()
    {
        FreshSettings();

        OrbweaverSettings.RemoveProfile("Claude-Profile-never");

        Assert.True(string.IsNullOrEmpty(OrbweaverSettings.For("Claude-Profile-never").Name));
    }

    [Fact]
    public void TwoProfilesKeepTheirOwnSettings()
    {
        FreshSettings();

        OrbweaverSettings.Update("Claude-Profile-1", p => { p.Name = "Work"; p.Color = "green"; });
        OrbweaverSettings.Update("Claude-Profile-2", p => { p.Name = "Home"; p.Color = "blue"; });

        Assert.Equal("Work", OrbweaverSettings.For("Claude-Profile-1").Name);
        Assert.Equal("Home", OrbweaverSettings.For("Claude-Profile-2").Name);
        Assert.Equal("green", OrbweaverSettings.For("Claude-Profile-1").Color);
        Assert.Equal("blue", OrbweaverSettings.For("Claude-Profile-2").Color);
    }

    // Update on an existing profile changes only what the callback touches, so a
    // caller setting a colour does not blank the name beside it.
    [Fact]
    public void UpdateLeavesTheFieldsItDidNotTouch()
    {
        FreshSettings();

        OrbweaverSettings.Update("Claude-Profile-1", p => { p.Name = "Work"; p.Color = "green"; });
        OrbweaverSettings.Update("Claude-Profile-1", p => p.Color = "red");

        var saved = OrbweaverSettings.For("Claude-Profile-1");

        Assert.Equal("Work", saved.Name);
        Assert.Equal("red", saved.Color);
    }
}
