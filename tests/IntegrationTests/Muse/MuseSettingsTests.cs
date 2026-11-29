using System.Text.Json.Nodes;
using Xunit;

namespace Orbweaver.Tests;

// CB-521: the five Muse keys through a real settings.json. The upgrade case
// matters most: a file written before the keys existed loads as "off, side chats
// on, with chats", and a key a later build adds survives a save here.
[Collection("Settings")]
public class MuseSettingsTests : IDisposable
{
    private readonly string? _dirBefore = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _dirBefore);
        OrbweaverSettings.ReloadForTests();
    }

    private static string PointAtNewDir(string? file = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb521-muse-settings-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        if (file != null) File.WriteAllText(Path.Combine(dir, "settings.json"), file);
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", dir);
        OrbweaverSettings.ReloadForTests();
        return dir;
    }

    [Fact]
    public void AllFiveKeysSurviveSaveAndLoad()
    {
        var dir = PointAtNewDir();

        OrbweaverSettings.MuseEnabled = true;
        OrbweaverSettings.MuseReplyEnabled = true;
        OrbweaverSettings.MuseSideChats = false;
        OrbweaverSettings.MuseCronMode = ClusterMode.Hidden;
        OrbweaverSettings.MuseNodeId = "0123456789abcdef";

        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "settings.json")))!;
        Assert.True(root["museEnabled"]!.GetValue<bool>());
        Assert.True(root["museReplyEnabled"]!.GetValue<bool>());
        Assert.False(root["museSideChats"]!.GetValue<bool>());
        Assert.Equal(OrbClusters.Name(ClusterMode.Hidden), root["museCronMode"]!.GetValue<string>());
        Assert.Equal("0123456789abcdef", root["museNodeId"]!.GetValue<string>());

        OrbweaverSettings.ReloadForTests();
        Assert.True(OrbweaverSettings.MuseEnabled);
        Assert.True(OrbweaverSettings.MuseReplyEnabled);
        Assert.False(OrbweaverSettings.MuseSideChats);
        Assert.Equal(ClusterMode.Hidden, OrbweaverSettings.MuseCronMode);
        Assert.Equal("0123456789abcdef", OrbweaverSettings.MuseNodeId);
    }

    [Fact]
    public void AnOlderFileLoadsTheDefaults_AndKeepsKeysItDoesNotKnow()
    {
        var dir = PointAtNewDir("""{"version":1,"claudeCloudEnabled":true,"someFutureKey":42}""");

        Assert.False(OrbweaverSettings.MuseEnabled);
        Assert.False(OrbweaverSettings.MuseReplyEnabled);
        Assert.True(OrbweaverSettings.MuseSideChats);
        Assert.Equal(ClusterMode.WithChats, OrbweaverSettings.MuseCronMode);
        Assert.Equal("", OrbweaverSettings.MuseNodeId);

        OrbweaverSettings.MuseEnabled = true;
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "settings.json")))!;
        Assert.Equal(42, root["someFutureKey"]!.GetValue<int>());
        Assert.True(root["claudeCloudEnabled"]!.GetValue<bool>());
        Assert.True(root["museEnabled"]!.GetValue<bool>());
    }

    [Fact]
    public void TheMuseKeysAreNotRoundTrippedAsUnknownKeys_SoSaveDoesNotDuplicateThem()
    {
        var dir = PointAtNewDir("""{"version":1,"museEnabled":true,"museCronMode":"own"}""");
        OrbweaverSettings.MuseSideChats = false;   // forces a save
        var text = File.ReadAllText(Path.Combine(dir, "settings.json"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "\"museEnabled\""));
        Assert.True(OrbweaverSettings.MuseEnabled);
        Assert.Equal(ClusterMode.OwnShape, OrbweaverSettings.MuseCronMode);
    }
}
