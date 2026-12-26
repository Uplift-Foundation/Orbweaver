using System.Reflection;
using Avalonia.Headless.XUnit;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UiTests;

// CB-598: ORBWEAVER_SETTINGS_DIR is process-wide. A class that points it at a
// scratch directory has to put the previous one back, and a class that deletes
// its look folder has to delete only a folder it made. CB-592-qa's full run
// had DesktopLookSettingsTests delete the desktop-look folder of a directory
// NewChatWindowRemoteResumeTests had left behind. Each case here builds the
// class by hand inside a directory it plants, so the order is this test's own
// and nothing depends on which class xunit runs first.
[Collection("Settings")]
public class SettingsDirectoryOwnershipTests
{
    private static string Plant()
    {
        var dir = Directory.CreateTempSubdirectory("cb598-inherited-").FullName;
        Directory.CreateDirectory(Path.Combine(dir, "desktop-look"));
        File.WriteAllText(Path.Combine(dir, "desktop-look", "someone-elses.json"), "{}");
        return dir;
    }

    private static void Around(Action<string> body)
    {
        var was = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
        var planted = Plant();
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", planted);
        OrbweaverSettings.ReloadForTests();
        try
        {
            body(planted);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", was);
            OrbweaverSettings.ReloadForTests();
            Directory.Delete(planted, recursive: true);
        }
    }

    [AvaloniaFact]
    public void TheLookSettingsTestsLeaveTheDirectoryTheyInheritedAlone() => Around(planted =>
    {
        new DesktopLookSettingsTests().Dispose();

        Assert.True(File.Exists(Path.Combine(planted, "desktop-look", "someone-elses.json")));
        Assert.Equal(planted, Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR"));
    });

    [AvaloniaFact]
    public void TheRemoteResumeTestsPutTheSettingsDirectoryBack() => Around(planted =>
    {
        var resume = new NewChatWindowRemoteResumeTests();
        typeof(NewChatWindowRemoteResumeTests).GetMethod("FreshSettings", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
        Assert.NotEqual(planted, Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR"));
        resume.Dispose();

        Assert.Equal(planted, Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR"));
    });
}
