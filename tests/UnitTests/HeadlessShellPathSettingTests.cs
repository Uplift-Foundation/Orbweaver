using System.Text.Json.Nodes;
using Xunit;

namespace Orbweaver.Tests;

// CB-556: headlessShellPath, the switch for the ~/.zshenv block. Default on, a
// real file round trip, and the key listed in KnownKeys (a key a model property
// writes but KnownKeys misses is written twice and Save throws).
[Collection("Settings")]
public class HeadlessShellPathSettingTests : IDisposable
{
    public void Dispose()
    {
        OrbweaverSettings.ReloadForTests();
        OrbweaverSettings.HeadlessShellPath = true;
    }

    private static void Write(string json)
    {
        Directory.CreateDirectory(OrbweaverSettings.Directory);
        File.WriteAllText(OrbweaverSettings.Path_, json);
        OrbweaverSettings.ReloadForTests();
    }

    private static JsonObject Read() =>
        JsonNode.Parse(File.ReadAllText(OrbweaverSettings.Path_))!.AsObject();

    [Fact]
    public void AFileWithNoKeyReadsOn()
    {
        Write("{}");
        Assert.True(OrbweaverSettings.HeadlessShellPath);
    }

    [Fact]
    public void OffRoundTripsThroughARealFile_NextToSomeoneElsesKey()
    {
        Write("{ \"someoneElsesKey\": 7 }");

        OrbweaverSettings.HeadlessShellPath = false;

        var onDisk = Read();
        Assert.False(onDisk["headlessShellPath"]!.GetValue<bool>());
        Assert.Equal(7, onDisk["someoneElsesKey"]!.GetValue<int>());
        OrbweaverSettings.ReloadForTests();
        Assert.False(OrbweaverSettings.HeadlessShellPath);
    }

    [Fact]
    public void SavingTwiceNeverWritesTheKeyTwiceOrThrows()
    {
        Write("{ \"headlessShellPath\": false }");

        OrbweaverSettings.HeadlessShellPath = true;
        OrbweaverSettings.HeadlessShellPath = false;

        var text = File.ReadAllText(OrbweaverSettings.Path_);
        Assert.Equal(1, text.Split("headlessShellPath").Length - 1);
    }
}
