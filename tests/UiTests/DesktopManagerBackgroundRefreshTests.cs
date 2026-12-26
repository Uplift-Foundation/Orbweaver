using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.UiTests;

// CB-610: ClaudeDesktopManager's background refresh, which building a profile
// row used to kick. Traced and forced before the fix: the scan ran on a pool
// thread, published over the snapshot a test had adopted, and wrote look files
// into the test's settings folder. Every case runs against a scratch profile
// root and a scratch settings folder of its own; none reads a real profile.
[Collection("Settings")]
public sealed class DesktopManagerBackgroundRefreshTests : IDisposable
{
    private static readonly object PublishGate = typeof(ClaudeDesktopManager)
        .GetField("PublishGate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private readonly string? _wasRoot = Environment.GetEnvironmentVariable("ORBWEAVER_PROFILE_ROOT");
    private readonly string? _wasSettings = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
    private readonly bool _wasOff = ClaudeDesktopManager.BackgroundRefreshOff;
    private readonly DesktopSnapshotHolder _wasSnapshot = new(ClaudeDesktopManager.Snapshot);
    private readonly string _root = Directory.CreateTempSubdirectory("cb610-profiles-").FullName;
    private readonly string _settings = Directory.CreateTempSubdirectory("cb610-settings-").FullName;

    private sealed record DesktopSnapshotHolder(DesktopSnapshot Snapshot);

    public DesktopManagerBackgroundRefreshTests()
    {
        // Nothing from an earlier test still running into this one.
        ClaudeDesktopManager.WaitForIdle(TimeSpan.FromSeconds(30));
        // Folders a scan would find, and never the ones a test adopts.
        Directory.CreateDirectory(Path.Combine(_root, "Claude"));
        Directory.CreateDirectory(Path.Combine(_root, "Claude-scanA"));
        Environment.SetEnvironmentVariable("ORBWEAVER_PROFILE_ROOT", _root);
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _settings);
        OrbweaverSettings.ReloadForTests();
    }

    public void Dispose()
    {
        ClaudeDesktopManager.WaitForIdle(TimeSpan.FromSeconds(30));
        ClaudeDesktopManager.BackgroundRefreshOff = _wasOff;
        ClaudeDesktopManager.Publish(_wasSnapshot.Snapshot);
        Environment.SetEnvironmentVariable("ORBWEAVER_PROFILE_ROOT", _wasRoot);
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _wasSettings);
        OrbweaverSettings.ReloadForTests();
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_settings, recursive: true);
    }

    private static void AdoptTwoFakes() =>
        ClaudeDesktopManager.Adopt(new ClaudeDesktopManager.ScanResult(true, "/fake/Claude",
            [("Test One", "/fake/Claude-testOne"), ("Test Two", "/fake/Claude-testTwo")],
            new Dictionary<string, ClaudeDesktopManager.InstanceGroup>()));

    private static string[] Published() =>
        ClaudeDesktopManager.Snapshot.Profiles.Select(p => Path.GetFileName(p.Directory)).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private string[] LookFiles()
    {
        var dir = Path.Combine(_settings, "desktop-look");
        return Directory.Exists(dir) ? Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()! : [];
    }

    // The forced order: a refresh kicked while the test holds the publish lock
    // can only publish after the test's own snapshot is in.
    private static void KickWhileAdopting()
    {
        Monitor.Enter(PublishGate);
        try
        {
            ClaudeDesktopManager.KickRefresh();
            AdoptTwoFakes();
        }
        finally { Monitor.Exit(PublishGate); }
        Assert.True(ClaudeDesktopManager.WaitForIdle(TimeSpan.FromSeconds(30)), "a background refresh was still running");
    }

    private static readonly string[] Fakes = ["Claude-testOne", "Claude-testTwo"];

    [AvaloniaFact]
    public void ALateScanCannotOverwriteAnAdoptedSnapshot()
    {
        KickWhileAdopting();

        Assert.Equal(Fakes, Published());
    }

    [AvaloniaFact]
    public void ALateScanWritesNoLookFilesIntoTheTestsSettingsFolder()
    {
        KickWhileAdopting();

        Assert.Empty(LookFiles());
    }

    private static SettingsWindow NewWindow() =>
        (SettingsWindow)typeof(SettingsWindow).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!.Invoke(null);

    // Each profile row's search text carries its folder name.
    private static string CardText(Control card) =>
        string.Join("\n", card.GetLogicalDescendants().OfType<SettingsWindow.SettingsRow>().Select(r => r.SearchText ?? ""));

    // The plain shape of the failure: publish two profiles, build the card,
    // let the dispatcher run (which raises each name box's TextChanged), and
    // the card built next still shows exactly those two.
    [AvaloniaFact]
    public void TheProfilesCardKeepsShowingTheAdoptedProfiles()
    {
        AdoptTwoFakes();
        var window = NewWindow();
        _ = window.ProfilesCard();
        Dispatcher.UIThread.RunJobs();
        Assert.True(ClaudeDesktopManager.WaitForIdle(TimeSpan.FromSeconds(30)));

        var text = CardText(window.ProfilesCard());
        Assert.Contains("Claude-testOne", text);
        Assert.Contains("Claude-testTwo", text);
        Assert.DoesNotContain("Claude-scanA", text);
        Assert.Equal(Fakes, Published());
    }

    // The root cause: building the rows and pumping the dispatcher asks for no
    // refresh and writes no settings; a real edit asks for exactly one of each.
    [AvaloniaFact]
    public void BuildingTheRowsAsksForNoRefreshAndWritesNoSettingsAndAnEditDoesOnce()
    {
        AdoptTwoFakes();
        OrbweaverSettings.Update("Claude-testOne", e => e.Name = "Kept");
        var file = Path.Combine(_settings, "settings.json");
        var old = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, old);
        var kicks = ClaudeDesktopManager.KickRequests;

        var card = NewWindow().ProfilesCard();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(kicks, ClaudeDesktopManager.KickRequests);
        Assert.Equal(old, File.GetLastWriteTimeUtc(file));

        var box = card.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Text == "Kept");
        box.Text = "Edited";
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(kicks + 1, ClaudeDesktopManager.KickRequests);
        Assert.NotEqual(old, File.GetLastWriteTimeUtc(file));
        Assert.Equal("Edited", OrbweaverSettings.For("Claude-testOne").Name);
    }

    [Fact]
    public void NameEditedIsFalseForTheShownTextAndRemembersAnEdit()
    {
        string? shown = "Kept";
        Assert.False(SettingsWindow.NameEdited(ref shown, "Kept"));
        Assert.True(SettingsWindow.NameEdited(ref shown, "Kept2"));
        Assert.Equal("Kept2", shown);
        Assert.False(SettingsWindow.NameEdited(ref shown, "Kept2"));
    }

    // The switched-on arm, so the path the app runs keeps a test: a kick scans
    // the scratch root, publishes it and syncs the look files. Claude Desktop
    // being installed decides whether a scan lists profiles at all (it does on
    // a developer's Mac, not on CI), so the expectation follows the scan's own
    // AppInstalled answer.
    [AvaloniaFact]
    public void SwitchedOnAKickScansPublishesAndWritesTheLookFiles()
    {
        AdoptTwoFakes();
        ClaudeDesktopManager.BackgroundRefreshOff = false;

        ClaudeDesktopManager.KickRefresh();
        Assert.True(ClaudeDesktopManager.WaitForIdle(TimeSpan.FromSeconds(30)));

        Assert.NotEqual(Fakes, Published());
        if (ClaudeDesktopManager.Snapshot.AppInstalled)
        {
            Assert.Equal(new[] { "Claude", "Claude-scanA" }, Published());
            Assert.Contains("Claude-scanA.json", LookFiles());
        }
        else
        {
            Assert.Empty(Published());
        }
    }
}
