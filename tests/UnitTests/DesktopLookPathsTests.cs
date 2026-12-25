using Xunit;

namespace Orbweaver.Tests;

// CB-594: where the look file and the mod's state file live. The paths are the
// seam between Orbweaver and a mod running inside Claude Desktop's sessions, and
// a wrong one fails silently on both sides, so each rule has a case.
public class DesktopLookPathsTests
{
    private static readonly string Settings = Path.Combine(Path.GetTempPath(), "cb594-settings");

    [Fact]
    public void TheDirectoryIsDesktopLookUnderTheSettingsDirectory()
    {
        Assert.Equal(Path.Combine(Settings, "desktop-look"), DesktopLookPaths.Directory(Settings));
    }

    [Fact]
    public void TheLookFileIsTheProfileIdDotJsonInThatDirectory()
    {
        Assert.Equal(
            Path.Combine(Settings, "desktop-look", "Claude-Profile-2.json"),
            DesktopLookPaths.LookFile(Settings, "Claude-Profile-2"));
    }

    [Fact]
    public void TheStateFileIsUnderState()
    {
        Assert.Equal(
            Path.Combine(Settings, "desktop-look", "state", "Claude.json"),
            DesktopLookPaths.StateFile(Settings, "Claude"));
    }

    [Fact]
    public void TheOverloadsWithoutADirectoryReadTheSettingsDirectoryTheOverrideNames()
    {
        // TestBootstrap points ORBWEAVER_SETTINGS_DIR at a scratch directory, so
        // this is the override being honoured, not the real settings folder.
        var settings = OrbweaverSettings.Directory;

        Assert.Equal(Path.Combine(settings, "desktop-look"), DesktopLookPaths.Directory());
        Assert.Equal(Path.Combine(settings, "desktop-look", "A.json"), DesktopLookPaths.LookFile("A"));
        Assert.Equal(Path.Combine(settings, "desktop-look", "state", "A.json"), DesktopLookPaths.StateFile("A"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("..\\up")]
    public void AnIdThatIsNotAFolderNameIsRefused(string id)
    {
        Assert.Throws<ArgumentException>(() => DesktopLookPaths.LookFile(Settings, id));
        Assert.Throws<ArgumentException>(() => DesktopLookPaths.StateFile(Settings, id));
    }

    // CB-598, the lead's final rule: refused only where the id could leave
    // state/, make a read throw, or (on Windows) name a second file. Each row
    // is checked under both systems' rules, whichever system runs the suite,
    // and the platform's own rule is the one IsProfileId(id) applies.
    public static TheoryData<string, bool, bool> Rows => DesktopLookIdTable.Rows;

    [Theory]
    [MemberData(nameof(Rows))]
    public void AnIdIsRefusedOnlyWhereItCouldEscapeThrowOrNameASecondFile(string id, bool unix, bool windows)
    {
        Assert.Equal(unix, DesktopLookPaths.IsProfileId(id, windows: false));
        Assert.Equal(windows, DesktopLookPaths.IsProfileId(id, windows: true));

        var here = OperatingSystem.IsWindows() ? windows : unix;
        Assert.Equal(here, DesktopLookPaths.IsProfileId(id));
        if (here)
        {
            Assert.Equal(Path.Combine(Settings, "desktop-look", "state", id + ".json"), DesktopLookPaths.StateFile(Settings, id));
        }
        else
        {
            Assert.Throws<ArgumentException>(() => DesktopLookPaths.StateFile(Settings, id));
        }
    }

    // A lone surrogate is not a control character, so the rule passes it; if
    // a file system refuses the name, Read's catch turns that into waiting.
    // Kept out of the table so test discovery never serialises one.
    [Fact]
    public void ALoneSurrogateIsNotRefused()
    {
        Assert.True(DesktopLookPaths.IsProfileId("a\ud800b", windows: false));
        Assert.True(DesktopLookPaths.IsProfileId("a\ud800b", windows: true));
    }
}
