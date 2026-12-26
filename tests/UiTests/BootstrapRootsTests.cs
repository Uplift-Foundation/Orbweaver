using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UiTests;

// CB-610: the host's own profile and bundle roots, as the bootstrap left them.
// A test class that points the variables at its own scratch folder never sees
// these, so without this case the two bootstrap lines could go unnoticed.
public class BootstrapRootsTests
{
    [Theory]
    [InlineData("profile")]
    [InlineData("bundle")]
    public void TheHostPointsTheRootAtAnEmptyScratchFolderOfItsOwn(string which)
    {
        var root = which == "profile" ? TestBootstrap.BootProfileRoot : TestBootstrap.BootBundleRoot;

        Assert.False(string.IsNullOrEmpty(root), "the bootstrap did not set ORBWEAVER_" + which.ToUpperInvariant() + "_ROOT");
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(root!), StringComparison.Ordinal);
        Assert.True(Directory.Exists(root));
        // Nothing in this suite makes profiles or bundles there: a test that
        // needs some points the variable at a folder of its own.
        Assert.Empty(Directory.EnumerateFileSystemEntries(root!));
    }

    [Fact]
    public void TheHostSwitchesTheBackgroundRefreshOff() => Assert.True(TestBootstrap.BootRefreshOff);
}
