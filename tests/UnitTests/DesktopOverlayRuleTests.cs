using System;
using System.Collections.Generic;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-599: whether the Claude Desktop overlay is drawn, per profile mode and per
// state-reader outcome, and how the mode is stored and migrated.
public class DesktopOverlayRuleTests
{
    public static TheoryData<string> Outcomes()
    {
        var data = new TheoryData<string> { "none" };
        foreach (var status in Enum.GetNames<DesktopLookStatus>()) data.Add(status);
        return data;
    }

    private static DesktopLookStatus? Parse(string status) =>
        status == "none" ? null : Enum.Parse<DesktopLookStatus>(status);

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void FallbackShowsTheOverlayForEveryOutcomeButApplied(string status)
    {
        Assert.Equal(status != nameof(DesktopLookStatus.Applied), DesktopOverlayRule.Shows(DesktopOverlayMode.Fallback, Parse(status)));
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void AlwaysShowsItWhateverTheOutcome(string status)
    {
        Assert.True(DesktopOverlayRule.Shows(DesktopOverlayMode.Always, Parse(status)));
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void OffNeverShowsIt(string status)
    {
        Assert.False(DesktopOverlayRule.Shows(DesktopOverlayMode.Off, Parse(status)));
    }

    [Fact]
    public void ThereAreSevenOutcomesAndEachIsCovered()
    {
        // A new outcome must be decided here on purpose, not by default.
        Assert.Equal(7, Enum.GetValues<DesktopLookStatus>().Length);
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
        var cache = new ClaudeDesktopOverlay.LookStatusCache(
            folder => { reads.Add(folder); return DesktopLookStatus.Applied; },
            () => now,
            TimeSpan.FromSeconds(2));

        Assert.Equal(DesktopLookStatus.Applied, cache.StatusFor("A"));
        Assert.Equal(DesktopLookStatus.Applied, cache.StatusFor("A"));
        Assert.Equal(DesktopLookStatus.Applied, cache.StatusFor("B"));
        Assert.Equal(new[] { "A", "B" }, reads);

        now = now.AddSeconds(1.9);
        cache.StatusFor("A");
        Assert.Equal(2, reads.Count);

        now = now.AddSeconds(0.2);
        cache.StatusFor("A");
        Assert.Equal(new[] { "A", "B", "A" }, reads);
    }
}
