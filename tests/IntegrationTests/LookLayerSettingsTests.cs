using System.Text.Json.Nodes;
using Xunit;

namespace Orbweaver.Tests;

// CB-593: a profile's five look-layer switches through a real settings.json,
// and from there into its look file. A file from before CB-593 has no such keys
// and must give the contract's defaults and gain no key on save; a switch off
// its default must round-trip, beside a key this build does not know.
[Collection("Settings")]
public class LookLayerSettingsTests : IDisposable
{
    private readonly string? _before = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb593-layers-" + Guid.NewGuid().ToString("N"));

    public LookLayerSettingsTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _before);
        OrbweaverSettings.ReloadForTests();
    }

    private void Load(string json)
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), json);
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _dir);
        OrbweaverSettings.ReloadForTests();
    }

    private JsonObject Saved() => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "settings.json")))!;

    [Fact]
    public void AnOldFileGivesTheDefaultsAndGainsNoKeyOnSave()
    {
        Load("""
            { "profiles": { "Claude-work": { "name": "Work", "color": "red", "showSwatch": true, "tintDockIcon": true, "tintWindow": true } } }
            """);

        var p = OrbweaverSettings.For("Claude-work");
        Assert.Equal(new DesktopLookLayers(), DesktopLookLayers.From(p));
        Assert.True(p.LookPalette && p.LookBadge && p.LookBackdrop && p.LookStyle);
        Assert.False(p.LookSound);

        OrbweaverSettings.SetProfileShowSwatch("Claude-elsewhere", false); // a save forced by something else
        var entry = Saved()["profiles"]!["Claude-work"]!.AsObject();
        Assert.DoesNotContain(entry, kv => kv.Key.StartsWith("look", StringComparison.Ordinal));
    }

    [Fact]
    public void SwitchesOffTheirDefaultsRoundTripBesideAnUnknownKey()
    {
        Load("""
            {
              "cb593UnknownKey": { "kept": true },
              "profiles": {
                "Claude-work": { "name": null, "color": null, "showSwatch": true, "tintDockIcon": true, "tintWindow": true,
                                 "lookPalette": false, "lookBadge": false, "lookBackdrop": false, "lookStyle": false, "lookSound": true }
              }
            }
            """);

        Assert.Equal(new DesktopLookLayers(false, false, false, false, true), DesktopLookLayers.From(OrbweaverSettings.For("Claude-work")));

        OrbweaverSettings.SetProfileShowSwatch("Claude-elsewhere", false);
        var saved = Saved();
        Assert.True(saved["cb593UnknownKey"]!["kept"]!.GetValue<bool>());
        var entry = saved["profiles"]!["Claude-work"]!;
        Assert.False(entry["lookPalette"]!.GetValue<bool>());
        Assert.False(entry["lookBadge"]!.GetValue<bool>());
        Assert.False(entry["lookBackdrop"]!.GetValue<bool>());
        Assert.False(entry["lookStyle"]!.GetValue<bool>());
        Assert.True(entry["lookSound"]!.GetValue<bool>());

        // And read back after the save, through a fresh load.
        OrbweaverSettings.ReloadForTests();
        Assert.Equal(new DesktopLookLayers(false, false, false, false, true), DesktopLookLayers.From(OrbweaverSettings.For("Claude-work")));
    }

    // The tray's refresh writes each profile's own switches, so one profile's
    // choice never reaches another's file.
    [Fact]
    public void SyncProfilesWritesEachProfilesStoredSwitches()
    {
        Load("""
            { "profiles": { "Claude-cb593-off": { "showSwatch": true, "tintDockIcon": true, "tintWindow": true, "lookBackdrop": false, "lookSound": true } } }
            """);

        DesktopLookWriter.SyncProfiles(new[] { View("Claude-cb593-off"), View("Claude-cb593-on") });

        var off = JsonNode.Parse(File.ReadAllText(DesktopLookPaths.LookFile(_dir, "Claude-cb593-off")))!["layers"]!;
        var on = JsonNode.Parse(File.ReadAllText(DesktopLookPaths.LookFile(_dir, "Claude-cb593-on")))!["layers"]!;
        Assert.False(off["backdrop"]!.GetValue<bool>());
        Assert.True(off["sound"]!.GetValue<bool>());
        Assert.True(on["backdrop"]!.GetValue<bool>());
        Assert.False(on["sound"]!.GetValue<bool>());
    }

    private static ProfileView View(string folder) =>
        new(DisplayName: folder, Directory: "/tmp/profiles/" + folder, IsDefault: false, IsRunning: false,
            Pid: 0, Activity: ProfileActivity.None, Message: null, ThemeMode: "system");
}
