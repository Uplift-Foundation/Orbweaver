using Xunit;

namespace Orbweaver.Tests;

// CB-592: the impure half of the identity source, and the repaint it drives,
// against the isolated settings.json TestBootstrap points at. Folder names and
// account keys are unique per test, because the assembly shares one file.
[Collection("Settings")]
public class AccountLooksSettingsTests : IDisposable
{
    private readonly Action<string, bool> _repaint = ClaudeDesktopManager.RepaintProfile;
    private readonly List<(string Folder, bool ColourMoved)> _repainted = new();

    public AccountLooksSettingsTests()
    {
        ClaudeDesktopManager.RepaintProfile = (folder, moved) => _repainted.Add((folder, moved));
    }

    public void Dispose() => ClaudeDesktopManager.RepaintProfile = _repaint;

    private static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N");

    [Fact]
    public void AnUnlinkedProfileReadsExactlyWhatItDidBefore()
    {
        var folder = Unique("Claude-cb592-");
        OrbweaverSettings.Update(folder, p => { p.Name = "Mine"; p.Color = "red"; });

        var look = AccountLooks.ForProfile(folder, isDefault: false);

        Assert.Equal("Mine", look.Name);
        Assert.Equal("red", look.ColourName);
        Assert.Equal("red", ClaudeDesktopColors.NameFor(folder, isDefault: false));
        Assert.Equal("D75F5F", ClaudeDesktopColors.HexFor(folder, isDefault: false));
    }

    [Fact]
    public void AnUnnamedProfileFallsBackToItsFolderName()
    {
        var folder = Unique("Claude-cb592-");
        Assert.Equal(folder["Claude-".Length..], AccountLooks.ForProfile(folder, isDefault: false).Name);
        Assert.Equal("given", AccountLooks.ForProfile(folder, isDefault: false, fallbackName: "given").Name);
    }

    [Fact]
    public void ALinkedProfileWearsTheAccountsColourNameAndLabel()
    {
        var folder = Unique("Claude-cb592-");
        var key = Unique("account:/tmp/cb592-");
        OrbweaverSettings.SetProfileAccount(folder, key);
        AccountOrbCustomization.SetColour(key, "purple");
        AccountOrbCustomization.SetName(key, "Acme");

        var look = AccountLooks.ForProfile(folder, isDefault: false);

        Assert.Equal("purple", look.ColourName);
        Assert.Equal("Acme", look.Name);
        Assert.Equal(key, look.AccountKey);
        Assert.Equal(ClaudeDesktopColors.ByName("purple"), ClaudeDesktopColors.For(folder, isDefault: false));
        AccountOrbCustomization.Reset(key);
    }

    [Fact]
    public void ALinkedProfileTakesThePolledLabelWhenTheAccountHasNoName()
    {
        var folder = Unique("Claude-cb592-");
        const string dir = "/tmp/cb592-polled";
        OrbweaverSettings.SetProfileAccount(folder, AccountOrbs.PositionKey(dir));
        AccountOrbs.PublishLabels(new[] { new AccountUsage(dir, "polled-label", true, "team", null, null, null, DateTimeOffset.UnixEpoch) });
        try
        {
            Assert.Equal("polled-label", AccountLooks.ForProfile(folder, isDefault: false).Name);
        }
        finally
        {
            AccountOrbs.PublishLabels(Array.Empty<AccountUsage>());
        }
    }

    [Fact]
    public void SettingABlankAccountUnlinks()
    {
        var folder = Unique("Claude-cb592-");
        OrbweaverSettings.SetProfileAccount(folder, "account:x");
        Assert.Equal("account:x", OrbweaverSettings.For(folder).Account);

        OrbweaverSettings.SetProfileAccount(folder, "  ");
        Assert.Null(OrbweaverSettings.For(folder).Account);
        Assert.Contains(folder, OrbweaverSettings.ProfileFolders());
    }

    [Fact]
    public void OnlyTheProfilesLinkedToTheChangedAccountRepaint()
    {
        var key = Unique("account:/tmp/cb592-");
        var a = Unique("Claude-cb592a-");
        var b = Unique("Claude-cb592b-");
        var other = Unique("Claude-cb592c-");
        OrbweaverSettings.SetProfileAccount(a, key);
        OrbweaverSettings.SetProfileAccount(b, key);
        OrbweaverSettings.SetProfileAccount(other, Unique("account:/tmp/cb592-other-"));

        ClaudeDesktopManager.OnAccountLookChanged(key);

        Assert.Equal(new[] { a, b }.OrderBy(x => x), _repainted.Select(r => r.Folder).OrderBy(x => x));
    }

    // A rename changes no colour, so it must not rebuild a Dock icon on every
    // keystroke; a colour change must, and so must the first repaint, whose
    // icon colour is not known.
    [Fact]
    public void TheDockIconIsRebuiltOnlyWhenTheColourMoved()
    {
        var key = Unique("account:/tmp/cb592-");
        var folder = Unique("Claude-cb592-");
        OrbweaverSettings.SetProfileAccount(folder, key);

        // Written straight to settings, not through AccountOrbCustomization, so
        // a subscription another test left behind adds no repaints of its own.
        ClaudeDesktopManager.Repaint(folder);
        OrbweaverSettings.SetAccountOrbOverride(key, new AccountOrbOverride(null, "Renamed", null));
        ClaudeDesktopManager.Repaint(folder);
        // A colour the folder does not already derive, or this would be no move.
        var other = ClaudeDesktopColors.DerivedName(folder, isDefault: false) == "orange" ? "purple" : "orange";
        OrbweaverSettings.SetAccountOrbOverride(key, new AccountOrbOverride(null, "Renamed", null, Color: other));
        ClaudeDesktopManager.Repaint(folder);

        Assert.Equal(new[] { true, false, true }, _repainted.Select(r => r.ColourMoved));
        OrbweaverSettings.SetAccountOrbOverride(key, null);
    }

    // The tray subscribes once; a second call must not double every repaint.
    [Fact]
    public void WatchingTwiceSubscribesOnce()
    {
        var key = Unique("account:/tmp/cb592-");
        var folder = Unique("Claude-cb592-");
        OrbweaverSettings.SetProfileAccount(folder, key);

        ClaudeDesktopManager.WatchAccountLooks();
        ClaudeDesktopManager.WatchAccountLooks();
        AccountOrbCustomization.SetColour(key, "green");

        Assert.Single(_repainted, r => r.Folder == folder);
        AccountOrbCustomization.Reset(key);
    }
}
