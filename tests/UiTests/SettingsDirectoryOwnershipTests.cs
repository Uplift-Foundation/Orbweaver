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

    // The full-run failure, forced without knowing the real writer: a thread
    // keeps creating files in the inherited directory's desktop-look folder
    // while the class is built and disposed, as CB-592-qa's run had something
    // doing. A class that deletes that folder races the writer and throws
    // "Directory not empty" (or deletes the writer's files); one that only
    // deletes its own directory cannot. Twenty build-and-dispose rounds under
    // the writer, every one of which must leave the writer's folder standing.
    [AvaloniaFact]
    public void TheLookSettingsTestsAreIndependentOfAnotherWriterInTheInheritedDirectory() => Around(planted =>
    {
        var folder = Path.Combine(planted, "desktop-look");
        using var stop = new CancellationTokenSource();
        var writes = 0;
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "writer-" + Interlocked.Increment(ref writes) + ".json"), "{}");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
        SpinWait.SpinUntil(() => Volatile.Read(ref writes) > 0);
        try
        {
            for (var round = 0; round < 20; round++)
            {
                new DesktopLookSettingsTests().Dispose();
                Assert.True(File.Exists(Path.Combine(folder, "someone-elses.json")), "round " + round + " deleted a file in a folder the class did not create");
            }
        }
        finally
        {
            stop.Cancel();
            writer.Wait();
        }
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
