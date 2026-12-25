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
        var tooOld = DesktopLookStateText.For(Reading(DesktopLookStatus.AppPredatesMods, "app 20.1 is older than 20.3"));
        var dropped = DesktopLookStateText.For(Reading(DesktopLookStatus.LayerDropped, dropped: ["badge", "sound"], problems: ["badge refused"]));

        Assert.Equal(("Applied. Claude Desktop is showing this look.", DesktopLookTone.Good, null),
            (applied.Text, applied.Tone, applied.Detail));
        Assert.StartsWith("Waiting for a session.", waiting.Text);
        Assert.Equal((DesktopLookTone.Waiting, "no state file yet"), (waiting.Tone, waiting.Detail));
        Assert.StartsWith("App updated, re-checking.", rechecking.Text);
        Assert.Equal("the app was updated", rechecking.Detail);
        Assert.StartsWith("Not supported on this version", unsupported.Text);
        Assert.Equal((DesktopLookTone.Warning, "palette refused"), (unsupported.Tone, unsupported.Detail));
        Assert.StartsWith("This version of Claude Desktop is too old", tooOld.Text);
        Assert.Equal((DesktopLookTone.Warning, "app 20.1 is older than 20.3"), (tooOld.Tone, tooOld.Detail));
        Assert.Equal("Applied, but this version dropped: badge, sound.", dropped.Text);
        Assert.Equal((DesktopLookTone.Warning, "badge refused"), (dropped.Tone, dropped.Detail));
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

    // The real source reads desktop-look/state/<id>.json under the settings
    // directory: no file waits for a session, a drawn file is applied.
    [Fact]
    public void TheDiskSourceReadsTheProfilesStateFile()
    {
        const string id = "Claude-cb598-disk";
        var file = DesktopLookPaths.StateFile(id);
        var source = new DiskDesktopLookStateSource();
        try
        {
            Assert.Equal(DesktopLookStatus.WaitingForSession, source.Read(id).Status);

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file,
                "{\"version\":1,\"profile\":\"" + id + "\",\"at\":\"2026-12-24T20:00:00Z\",\"appVersion\":null,"
                + "\"engineVersion\":\"2.1.358\",\"surfaces\":[\"desktop\"],\"drawn\":true,"
                + "\"layers\":{\"palette\":\"set\",\"badge\":\"drawn\",\"backdrop\":\"set\",\"style\":\"set\",\"sound\":\"off\"},"
                + "\"problems\":[]}");

            Assert.Equal(DesktopLookStatus.Applied, source.Read(id).Status);
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }
}
