using System;
using System.Collections.Generic;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-599: whether the Claude Desktop overlay is drawn, per profile mode and per
// state-reader outcome, and how the mode is stored and migrated.
public class DesktopOverlayRuleTests
{
    private const string App = "20.3155.1";

    private static string State(string palette = "set", string badge = "drawn", string backdrop = "set", string style = "set", string sound = "off", bool drawn = true) =>
        $$"""{"version":1,"profile":"A","appVersion":"{{App}}","drawn":{{(drawn ? "true" : "false")}},"layers":{"palette":"{{palette}}","badge":"{{badge}}","backdrop":"{{backdrop}}","style":"{{style}}","sound":"{{sound}}"},"problems":[]}""";

    private const string Unusable = """{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"palette":"unreadable","badge":"unreadable","backdrop":"unreadable","style":"unreadable","sound":"unreadable"},"problems":["look file unusable: the look file is not readable JSON"]}""";

    // Every row of the lead's table, as a real reading from the real reader:
    // name, the state file (null for none), the profile's current app version,
    // the outcome it must read as, and whether fallback hides the overlay.
    private static readonly Dictionary<string, (string? Json, string? Current, DesktopLookStatus? Status, bool Hidden)> Rows = new()
    {
        ["no reading"] = (null, App, DesktopLookStatus.WaitingForSession, false),
        ["applied, palette set"] = (State(), App, DesktopLookStatus.Applied, true),
        ["applied, palette off, badge drawn"] = (State(palette: "off", backdrop: "off", style: "off"), App, DesktopLookStatus.Applied, true),
        ["applied, palette off, backdrop set"] = (State(palette: "off", badge: "not-asked", style: "off"), App, DesktopLookStatus.Applied, true),
        ["applied, palette off, style set"] = (State(palette: "off", badge: "not-asked", backdrop: "off"), App, DesktopLookStatus.Applied, true),
        ["applied, only sound on"] = (State(palette: "off", badge: "not-asked", backdrop: "off", style: "off", sound: "set"), App, DesktopLookStatus.Applied, false),
        ["applied, every layer off"] = (State(palette: "off", badge: "off", backdrop: "off", style: "off"), App, DesktopLookStatus.Applied, false),
        ["applied, palette the only key"] = ("""{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"palette":"set"},"problems":[]}""", App, DesktopLookStatus.Applied, true),
        ["applied, palette not reported, badge drawn"] = ("""{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"badge":"drawn"},"problems":[]}""", App, DesktopLookStatus.Applied, true),
        ["applied, no visual layer reported"] = ("""{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"sound":"set"},"problems":[]}""", App, DesktopLookStatus.Applied, false),
        ["dropped sound, palette set"] = (State(sound: "refused"), App, DesktopLookStatus.LayerDropped, true),
        ["dropped backdrop, palette set"] = (State(backdrop: "refused"), App, DesktopLookStatus.LayerDropped, true),
        ["dropped backdrop, nothing visible left"] = (State(palette: "off", badge: "not-asked", backdrop: "refused", style: "off"), App, DesktopLookStatus.LayerDropped, false),
        // A palette reset the app refused leaves our palette painted, so the
        // look is drawn and fallback hides the overlay: drawing it would tint
        // over colours the app is already showing. A reset no client drew is
        // not drawn, so fallback shows it (CB-598).
        ["palette reset refused, still painted"] = (State(palette: "set", badge: "drawn", backdrop: "off", style: "off").Replace("\"problems\":[]", "\"problems\":[\"palette reset refused: Error: no\"]"), App, DesktopLookStatus.LayerDropped, true),
        ["palette reset not drawn"] = (State(palette: "set", badge: "drawn", backdrop: "off", style: "off", drawn: false).Replace("\"problems\":[]", "\"problems\":[\"palette reset not drawn: the engine took the empty palette but reported no client drawing it\"]"), App, DesktopLookStatus.LayerDropped, false),
        ["dropped layer, not drawn"] = (State(sound: "refused", drawn: false), App, DesktopLookStatus.LayerDropped, false),
        ["waiting, not drawn"] = (State(drawn: false), App, DesktopLookStatus.WaitingForSession, false),
        ["re-checking after an update"] = (State(), "20.3200.0", DesktopLookStatus.Rechecking, false),
        ["palette wont-paint"] = (State(palette: "wont-paint"), App, DesktopLookStatus.NotSupported, false),
        ["palette refused, backdrop set"] = (State(palette: "refused"), App, DesktopLookStatus.NotSupported, false),
        ["unusable look file"] = (Unusable, App, DesktopLookStatus.LookFileUnusable, false),
        ["app predates mods"] = (null, "20.3000.0", DesktopLookStatus.AppPredatesMods, false),
    };

    public static TheoryData<string> RowNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in Rows.Keys) data.Add(name);
        return data;
    }

    private static DesktopLookReading? Reading(string name)
    {
        var row = Rows[name];
        return name == "no reading" ? null : DesktopLookState.Interpret("A", row.Json, null, row.Current, null);
    }

    [Theory]
    [MemberData(nameof(RowNames))]
    public void FallbackHidesTheOverlayOnlyWhereTheLookIsVisiblyDrawn(string name)
    {
        var row = Rows[name];
        var reading = Reading(name);

        if (reading is not null) Assert.Equal(row.Status, reading.Status);
        Assert.Equal(!row.Hidden, DesktopOverlayRule.Shows(DesktopOverlayMode.Fallback, reading));
        Assert.Equal(row.Hidden, DesktopOverlayRule.LookIsDrawn(reading));
    }

    [Theory]
    [MemberData(nameof(RowNames))]
    public void AlwaysShowsItWhateverTheReading(string name)
    {
        Assert.True(DesktopOverlayRule.Shows(DesktopOverlayMode.Always, Reading(name)));
    }

    [Theory]
    [MemberData(nameof(RowNames))]
    public void OffNeverShowsIt(string name)
    {
        Assert.False(DesktopOverlayRule.Shows(DesktopOverlayMode.Off, Reading(name)));
    }

    [Fact]
    public void EveryOutcomeHasARow()
    {
        // A new outcome must be placed in the table on purpose, not by default.
        Assert.Equal(7, Enum.GetValues<DesktopLookStatus>().Length);
        foreach (var status in Enum.GetValues<DesktopLookStatus>())
        {
            Assert.Contains(Rows.Values, row => row.Status == status);
        }
    }

    [Theory]
    [InlineData("fallback", true, "Fallback")]
    [InlineData("fallback", false, "Fallback")]
    [InlineData("always", false, "Always")]
    [InlineData("off", true, "Off")]
    // Migration from the switch that came before it.
    [InlineData(null, true, "Fallback")]
    [InlineData(null, false, "Off")]
    [InlineData("sometimes", true, "Fallback")]
    [InlineData("sometimes", false, "Off")]
    [InlineData("Always", true, "Fallback")]
    public void TheStoredModeWinsAndOtherwiseTheOldSwitchDecides(string? stored, bool tintWindow, string expected)
    {
        Assert.Equal(Enum.Parse<DesktopOverlayMode>(expected), DesktopOverlayModes.Read(stored, tintWindow));
    }

    [Theory]
    [InlineData("Fallback", "fallback")]
    [InlineData("Always", "always")]
    [InlineData("Off", "off")]
    public void EachModeReadsBackFromItsOwnName(string modeName, string name)
    {
        var mode = Enum.Parse<DesktopOverlayMode>(modeName);
        Assert.Equal(name, DesktopOverlayModes.Name(mode));
        Assert.Equal(mode, DesktopOverlayModes.Read(DesktopOverlayModes.Name(mode), tintWindow: mode == DesktopOverlayMode.Off));
    }

    [Fact]
    public void TheOldSwitchIsAViewOfTheMode()
    {
        var p = new OrbweaverSettings.ProfileSettings();
        Assert.Equal(DesktopOverlayMode.Fallback, p.Overlay);
        Assert.True(p.TintWindow);

        p.TintWindow = false;
        Assert.Equal(DesktopOverlayMode.Off, p.Overlay);

        p.TintWindow = true;
        Assert.Equal(DesktopOverlayMode.Fallback, p.Overlay);

        // Switching on keeps a mode that is already on.
        p.Overlay = DesktopOverlayMode.Always;
        p.TintWindow = true;
        Assert.Equal(DesktopOverlayMode.Always, p.Overlay);
        Assert.True(p.TintWindow);
    }

    [Fact]
    public void TheLookStatusCacheReadsOncePerLifetimePerProfile()
    {
        var reads = new List<string>();
        var now = DateTimeOffset.Parse("2026-12-25T00:00:00Z");
        var applied = DesktopLookState.Interpret("A", State(), null, App, null);
        var cache = new ClaudeDesktopOverlay.LookStatusCache(
            profile => { reads.Add(Path.GetFileName(profile.Directory)); return applied; },
            () => now,
            TimeSpan.FromSeconds(2));
        static ProfileView P(string folder) => new(folder, "/tmp/" + folder, false, true, 1, ProfileActivity.None, null, "system");

        Assert.Same(applied, cache.StatusFor(P("A")));
        Assert.Same(applied, cache.StatusFor(P("A")));
        Assert.Same(applied, cache.StatusFor(P("B")));
        Assert.Equal(new[] { "A", "B" }, reads);

        now = now.AddSeconds(1.9);
        cache.StatusFor(P("A"));
        Assert.Equal(2, reads.Count);

        now = now.AddSeconds(0.2);
        cache.StatusFor(P("A"));
        Assert.Equal(new[] { "A", "B", "A" }, reads);
    }
}
