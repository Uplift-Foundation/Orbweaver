using System.Text.Json.Nodes;
using Xunit;

namespace Orbweaver.Tests;

// CB-592: the profile's account link and the account's colour through a real
// settings.json. The point of the first case is the acceptance criterion
// "existing profiles keep the colour they have with no user action": a file
// written before CB-592 loads, saves, and keeps every entry exactly as it was,
// with no new key appearing in either.
[Collection("Settings")]
public class AccountLookSettingsTests
{
    private static string NewDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "cb592-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static void PointAt(string dir)
    {
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", dir);
        OrbweaverSettings.ReloadForTests();
    }

    private static JsonObject Read(string dir) =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "settings.json")))!;

    private const string OldFile = """
        {
          "profiles": {
            "Claude-work": { "name": "Work", "color": "red", "showSwatch": true, "tintDockIcon": true, "tintWindow": false },
            "Claude-home": { "name": null, "color": null, "showSwatch": false, "tintDockIcon": true, "tintWindow": true }
          },
          "accountOrbOverrides": {
            "account:~": { "initials": "AC", "name": "Acme", "iconFile": null, "updatedAt": 1700000000 }
          }
        }
        """;

    [Fact]
    public void AFileFromBeforeCB592_KeepsEveryProfileAndOverrideAsItWas()
    {
        var dir = NewDir();
        File.WriteAllText(Path.Combine(dir, "settings.json"), OldFile);
        var before = (JsonObject)JsonNode.Parse(OldFile)!;
        PointAt(dir);

        // Colours as they were, with nothing linked.
        Assert.Equal("red", ClaudeDesktopColors.NameFor("Claude-work", isDefault: false));
        Assert.Equal("yellow", ClaudeDesktopColors.NameFor("Claude-personal", isDefault: false));
        Assert.Null(OrbweaverSettings.For("Claude-work").Account);
        Assert.Null(OrbweaverSettings.AccountOrbOverrideFor("account:~")!.Color);

        // A save forced by an unrelated setting.
        OrbweaverSettings.SetProfileShowSwatch("Claude-elsewhere", false);

        var after = Read(dir);
        foreach (var folder in new[] { "Claude-work", "Claude-home" })
            Assert.True(JsonNode.DeepEquals(before["profiles"]![folder], after["profiles"]![folder]), folder);
        Assert.True(JsonNode.DeepEquals(before["accountOrbOverrides"], after["accountOrbOverrides"]));
    }

    [Fact]
    public void TheLinkAndTheAccountColourRoundTrip()
    {
        var dir = NewDir();
        PointAt(dir);
        OrbweaverSettings.SetProfileAccount("Claude-work", "account:/tmp/cb592-acct");
        OrbweaverSettings.SetAccountOrbOverride("account:/tmp/cb592-acct", new AccountOrbOverride(null, "Acme", null, Color: "Purple"));

        var root = Read(dir);
        Assert.Equal("account:/tmp/cb592-acct", root["profiles"]!["Claude-work"]!["account"]!.GetValue<string>());
        Assert.Equal("purple", root["accountOrbOverrides"]!["account:/tmp/cb592-acct"]!["color"]!.GetValue<string>());

        PointAt(dir);
        Assert.Equal("account:/tmp/cb592-acct", OrbweaverSettings.For("Claude-work").Account);
        Assert.Equal("purple", ClaudeDesktopColors.NameFor("Claude-work", isDefault: false));
        Assert.Equal("Acme", AccountLooks.ForProfile("Claude-work", isDefault: false).Name);
    }

    // A hand-edited colour nothing can draw is no colour, and an override that
    // held only that is dropped on load like any other empty one.
    [Fact]
    public void AnUnknownColourInTheFileIsNoChoice()
    {
        var dir = NewDir();
        File.WriteAllText(Path.Combine(dir, "settings.json"),
            "{ \"accountOrbOverrides\": { \"a\": { \"color\": \"chartreuse\" }, \"b\": { \"name\": \"Bee\", \"color\": \"BLUE\" } } }");
        PointAt(dir);

        Assert.Null(OrbweaverSettings.AccountOrbOverrideFor("a"));
        Assert.Equal("blue", OrbweaverSettings.AccountOrbOverrideFor("b")!.Color);
    }
}
