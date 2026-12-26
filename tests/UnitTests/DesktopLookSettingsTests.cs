using Xunit;

namespace Orbweaver.Tests;

// CB-598: the layer switches' storage, the state line's words, and the
// platform rule. The storage is a real settings file in a scratch directory.
[Collection("Settings")]
public class DesktopLookSettingsTests
{
    [Fact]
    public void SwitchesStartAtTheContractsDefaults()
    {
        Assert.Equal(new DesktopLookLayers(), DesktopLookLayerStore.For("Claude-cb598-fresh"));
    }

    [Fact]
    public void SwitchesAreStoredPerProfileAndSurviveAReload()
    {
        var chosen = new DesktopLookLayers(Palette: false, Badge: true, Backdrop: false, Style: false, Sound: true);

        try
        {
            DesktopLookLayerStore.Set("Claude-cb598-a", chosen);
            OrbweaverSettings.FlushPendingSave();
            OrbweaverSettings.ReloadForTests();

            Assert.Equal(chosen, DesktopLookLayerStore.For("Claude-cb598-a"));
            Assert.Equal(new DesktopLookLayers(), DesktopLookLayerStore.For("Claude-cb598-b"));
        }
        finally
        {
            OrbweaverSettings.RemoveProfile("Claude-cb598-a");
        }
    }

    [Theory]
    [InlineData("palette")]
    [InlineData("badge")]
    [InlineData("backdrop")]
    [InlineData("style")]
    [InlineData("sound")]
    public void EachKeyReadsAndChangesItsOwnLayerOnly(string key)
    {
        var start = new DesktopLookLayers();
        var on = DesktopLookLayerStore.IsOn(start, key);
        var flipped = DesktopLookLayerStore.With(start, key, !on);

        Assert.Equal(!on, DesktopLookLayerStore.IsOn(flipped, key));
        foreach (var other in DesktopLookLayerStore.Layers.Select(l => l.Key).Where(k => k != key))
            Assert.Equal(DesktopLookLayerStore.IsOn(start, other), DesktopLookLayerStore.IsOn(flipped, other));
    }

    [Fact]
    public void AnUnknownKeyIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DesktopLookLayerStore.IsOn(new DesktopLookLayers(), "glow"));
        Assert.Throws<ArgumentOutOfRangeException>(() => DesktopLookLayerStore.With(new DesktopLookLayers(), "glow", true));
    }

    [Fact]
    public void TheFiveLayersAreListedInTheContractsOrderWithSoundOffByDefault()
    {
        Assert.Equal(new[] { "palette", "badge", "backdrop", "style", "sound" }, DesktopLookLayerStore.Layers.Select(l => l.Key));
        Assert.False(DesktopLookLayerStore.IsOn(new DesktopLookLayers(), "sound"));
    }

    // CB-598: a palette reset the app refused or did not draw. The person
    // turned the colours off and the app is still painting them, so the line
    // says so in the warning tone, with the mod's line as the detail.
    [Fact]
    public void ARefusedPaletteResetSaysTheColoursAreStillShowing()
    {
        const string refused = "palette reset refused: Error: no";
        var line = DesktopLookStateText.For(Reading(DesktopLookStatus.LayerDropped, refused, problems: [refused]));

        Assert.Equal(("Claude Desktop is still showing this account's colours. Orbweaver asks again at the next session.", DesktopLookTone.Warning, refused),
            (line.Text, line.Tone, line.Detail));
        Assert.DoesNotContain("Applied", line.Text);

        var withDropped = DesktopLookStateText.For(Reading(DesktopLookStatus.LayerDropped, refused, dropped: ["sound"], problems: [refused]));
        Assert.Equal("Claude Desktop is still showing this account's colours. Orbweaver asks again at the next session. Dropped: sound.", withDropped.Text);

        // A LayerDropped with no reset reason keeps its own line.
        Assert.StartsWith("Applied, but this version dropped: badge.",
            DesktopLookStateText.For(Reading(DesktopLookStatus.LayerDropped, dropped: ["badge"])).Text);
    }

    private static DesktopLookReading Reading(
        DesktopLookStatus status, string? reason = null, string[]? dropped = null, string[]? problems = null) =>
        new("Claude-A", status, reason, null, null, false, [], new Dictionary<string, string>(),
            dropped ?? [], problems ?? [], [], null);

    [Fact]
    public void EveryStatusHasItsOwnLine()
    {
        var applied = DesktopLookStateText.For(Reading(DesktopLookStatus.Applied));
        var waiting = DesktopLookStateText.For(Reading(DesktopLookStatus.WaitingForSession, "no state file yet"));
        var rechecking = DesktopLookStateText.For(Reading(DesktopLookStatus.Rechecking, "the app was updated"));
        var unsupported = DesktopLookStateText.For(Reading(DesktopLookStatus.NotSupported, problems: ["palette refused"]));
        var tooOld = DesktopLookStateText.For(Reading(DesktopLookStatus.AppPredatesMods, "reader's reason"), "19.39161.4");
        var unknownVersion = DesktopLookStateText.For(Reading(DesktopLookStatus.AppPredatesMods), null);
        var dropped = DesktopLookStateText.For(Reading(DesktopLookStatus.LayerDropped, dropped: ["badge", "sound"], problems: ["badge refused"]));

        Assert.Equal(("Applied. Claude Desktop is showing this look.", DesktopLookTone.Good, null),
            (applied.Text, applied.Tone, applied.Detail));
        Assert.StartsWith("Waiting for a session.", waiting.Text);
        Assert.Equal((DesktopLookTone.Waiting, "no state file yet"), (waiting.Tone, waiting.Detail));
        Assert.StartsWith("App updated, re-checking.", rechecking.Text);
        Assert.Equal("the app was updated", rechecking.Detail);
        Assert.StartsWith("Not supported on this version", unsupported.Text);
        Assert.Equal((DesktopLookTone.Warning, "palette refused"), (unsupported.Tone, unsupported.Detail));
        Assert.Equal("Not seen working on Claude 19.39161.4 yet. First seen on " + DesktopLookState.FirstAppVersionWithMods + ".", tooOld.Text);
        Assert.Equal((DesktopLookTone.Waiting, "The look is still sent. This clears at the first Code session that draws it."),
            (tooOld.Tone, tooOld.Detail));
        Assert.StartsWith("Not seen working on this version of Claude yet.", unknownVersion.Text);
        Assert.DoesNotContain("old", tooOld.Text + tooOld.Detail);
        Assert.DoesNotContain("pdate", tooOld.Text + tooOld.Detail);
        Assert.Equal("Applied, but this version dropped: badge, sound.", dropped.Text);
        Assert.Equal((DesktopLookTone.Warning, "badge refused"), (dropped.Tone, dropped.Detail));
    }

    [Fact]
    public void AnUnusableLookFileSaysSoAndNamesTheReason()
    {
        var withReason = DesktopLookStateText.For(Reading(DesktopLookStatus.LookFileUnusable, "the look file is not readable JSON"));
        var noReason = DesktopLookStateText.For(Reading(DesktopLookStatus.LookFileUnusable, ""));

        Assert.Equal("Orbweaver's look file for this profile could not be read (the look file is not readable JSON). Re-apply writes it again; this line updates at the next session.",
            withReason.Text);
        Assert.Equal((DesktopLookTone.Warning, (string?)null), (withReason.Tone, withReason.Detail));
        Assert.Equal("Orbweaver's look file for this profile could not be read. Re-apply writes it again; this line updates at the next session.", noReason.Text);
    }

    [Fact]
    public void AnUnusableLookFileWithNoReasonAtAllSaysSoToo()
    {
        var line = DesktopLookStateText.For(Reading(DesktopLookStatus.LookFileUnusable, null));

        Assert.StartsWith("Orbweaver's look file for this profile could not be read.", line.Text);
    }

    [Fact]
    public void ADroppedLayerIsNamedAsThePageNamesIt()
    {
        var line = DesktopLookStateText.For(Reading(DesktopLookStatus.LayerDropped, dropped: ["style", "palette", "glow"]));

        Assert.Equal("Applied, but this version dropped: message style, colours, glow.", line.Text);
    }

    [Fact]
    public void AReadingThatIsRecheckingStillListsWhatWasDropped()
    {
        var line = DesktopLookStateText.For(Reading(DesktopLookStatus.Rechecking, "the app was updated", dropped: ["badge"]));

        Assert.StartsWith("App updated, re-checking.", line.Text);
        Assert.EndsWith(" Dropped: badge.", line.Text);
        Assert.Equal("the app was updated", line.Detail);
    }

    [Fact]
    public void AStatusNoOneDefinedIsRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => DesktopLookStateText.For(Reading((DesktopLookStatus)99)));

    [Fact]
    public void TheLookExistsWhereClaudeDesktopDoes() =>
        Assert.Equal(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), DesktopLookPlatform.Supported);

    // The card's real colours, read from SettingsWindow.CardBackground over the
    // window's own fill: light is white at 97% over #F2F2F5 at 85% (#FDFDFE over a
    // black wallpaper, #FFFFFF over a white one); dark is white at 12% over #1E1E20
    // at 85% (#363637 over a black wallpaper). #F0F0F0 and #FAFAFA are QA's
    // stand-ins and are held too.
    [Theory]
    [InlineData("Good")]
    [InlineData("Warning")]
    [InlineData("Waiting")]
    public void EveryToneReadsAtFourAndAHalfToOneOnItsCard(string toneName)
    {
        static double Lum(string hex)
        {
            double Ch(int i) { var c = Convert.ToInt32(hex.Substring(1 + 2 * i, 2), 16) / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
            return 0.2126 * Ch(0) + 0.7152 * Ch(1) + 0.0722 * Ch(2);
        }
        static double Ratio(string a, string b) { var (x, y) = (Lum(a), Lum(b)); return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05); }

        var tone = Enum.Parse<DesktopLookTone>(toneName);

        foreach (var card in new[] { "#F0F0F0", "#FAFAFA", "#FDFDFE", "#FFFFFF" })
            Assert.True(Ratio(DesktopLookTones.Colour(tone, dark: false), card) >= 4.5, toneName + " on " + card);
        Assert.True(Ratio(DesktopLookTones.Colour(tone, dark: true), "#363637") >= 4.5, toneName + " on the dark card");
    }
}
