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
    [InlineData("  ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("..\\up")]
    public void AnIdThatIsNotAFolderNameIsRefused(string id)
    {
        Assert.Throws<ArgumentException>(() => DesktopLookPaths.LookFile(Settings, id));
        Assert.Throws<ArgumentException>(() => DesktopLookPaths.StateFile(Settings, id));
    }

    [Theory]
    [InlineData("A", true)]
    [InlineData("Claude-Work", true)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    public void IsProfileIdAgreesWithWhatCheckedIdAccepts(string id, bool expected)
    {
        Assert.Equal(expected, DesktopLookPaths.IsProfileId(id));
    }

    // CB-598: the id check is an allow-list now, and it is also what the launch
    // and the look writer use, so every folder name a real profile can have
    // must still pass: Claude Desktop's own, and Claude-<the name a person typed>.
    [Theory]
    [InlineData("Claude")]
    [InlineData("Claude-Profile-2")]
    [InlineData("Claude-Work")]
    [InlineData("Claude-My Work")]
    [InlineData("Claude-José")]
    [InlineData("Claude-日本語")]
    [InlineData("Claude-Ops (EU)")]
    [InlineData("Claude-O'Brien & Co.")]
    [InlineData("Claude-🚀 Launch")]
    [InlineData("Claude-👩‍💻")]
    [InlineData("Claude-Team_2026 #1")]
    [InlineData("Claude-Ünïcödé–Ñame")]
    // CB-598-qa: what macOS smart punctuation and an ordinary keyboard type.
    [InlineData("Claude-Bob’s")]
    [InlineData("Claude-“Quoted”")]
    [InlineData("Claude-Wait…")]
    [InlineData("Claude-A·B")]
    [InlineData("Claude-No Break")]
    public void EveryRealShapedProfileFolderNamePasses(string id)
    {
        Assert.True(DesktopLookPaths.IsProfileId(id));
        Assert.Equal(Path.Combine(Settings, "desktop-look", "state", id + ".json"), DesktopLookPaths.StateFile(Settings, id));
    }

    [Theory]
    [InlineData("A\0B")]
    [InlineData("C:x")]
    [InlineData("C:\\abs")]
    [InlineData("/abs")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("a\u007fb")]
    [InlineData("a\u2028b")]
    [InlineData("a\u2029b")]
    [InlineData("a\u200bb")]
    [InlineData("a\ue000b")]
    [InlineData("a\u0378b")]
    public void ACharacterAFolderNameCannotSafelyHoldIsRefused(string id)
    {
        Assert.False(DesktopLookPaths.IsProfileId(id));
        Assert.Throws<ArgumentException>(() => DesktopLookPaths.StateFile(Settings, id));
    }

    // A lone surrogate, kept out of InlineData so test discovery never has to
    // serialise one.
    [Fact]
    public void ALoneSurrogateIsRefused()
    {
        Assert.False(DesktopLookPaths.IsProfileId("a\ud800b"));
        Assert.False(DesktopLookPaths.IsProfileId("a\udc00"));
        Assert.True(DesktopLookPaths.IsProfileId("a\ud83d\ude80"));
    }
}
