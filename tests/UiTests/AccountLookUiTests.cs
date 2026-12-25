using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Xunit;

namespace Orbweaver.UiTests;

// CB-592: one identity for a Claude Desktop profile and its usage account,
// driven through the surfaces a person uses: the profile row's account picker,
// the orb editor's colour, and the tray swatch they both end up painting.
// ClaudeDesktopManager.RepaintProfile is faked throughout: the real one
// rebuilds a tinted clone of Claude.app.
[Collection("Settings")]
public class AccountLookUiTests : IDisposable
{
    private readonly Func<IReadOnlyList<AccountOrbIdentity>> _accounts = SettingsWindow.UsageAccounts;
    private readonly Action<string, bool> _repaint = ClaudeDesktopManager.RepaintProfile;
    private readonly List<string> _repainted = new();

    // A fresh account per test: settings.json is shared by the assembly, and a
    // profile another test linked to a shared key would show up in this one's
    // labels as "shared with".
    private static AccountOrbIdentity NewWork()
    {
        var dir = "/tmp/cb592-ui-work-" + Guid.NewGuid().ToString("N")[..8];
        return new(dir, AccountOrbs.PositionKey(dir), AccountUsageSource.ClaudeCode, "acme-work");
    }

    private readonly AccountOrbIdentity _work = NewWork();
    private readonly AccountOrbIdentity _codex =
        new("/tmp/cb592-ui-codex", AccountOrbs.PositionKey("/tmp/cb592-ui-codex"), AccountUsageSource.Codex, "codex-acct");

    public AccountLookUiTests()
    {
        OrbweaverSettings.ReloadForTests();
        ClaudeDesktopManager.RepaintProfile = (folder, _) => _repainted.Add(folder);
        SettingsWindow.UsageAccounts = () => new[] { _work, _codex };
        AccountOrbCustomization.Reset(_work.PositionKey);
    }

    public void Dispose()
    {
        AccountOrbCustomization.Reset(_work.PositionKey);
        SettingsWindow.UsageAccounts = _accounts;
        ClaudeDesktopManager.RepaintProfile = _repaint;
    }

    private static string Folder() => "Claude-cb592ui-" + Guid.NewGuid().ToString("N")[..8];

    private static SettingsWindow NewWindow() =>
        (SettingsWindow)typeof(SettingsWindow)
            .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!
            .Invoke(null);

    private static ProfileView Profile(string folder) =>
        new(DisplayName: folder, Directory: "/tmp/" + folder, IsDefault: false, IsRunning: false,
            Pid: 0, Activity: ProfileActivity.None, Message: null, ThemeMode: "system");

    // The account picker is the row's last ComboBox; the colour picker stays first.
    private static ComboBox AccountPicker(Control row) =>
        row.GetLogicalDescendants().OfType<ComboBox>().Last();

    // ---- the profile row's account picker --------------------------------------

    [AvaloniaFact]
    public void ThePickerOffersNoneAndTheClaudeAccountsOnly()
    {
        var picker = AccountPicker(NewWindow().Row(Profile(Folder())));

        var items = picker.ItemsSource!.Cast<string>().ToList();
        Assert.Equal(new[] { "none", "acme-work" }, items);
        Assert.Equal(0, picker.SelectedIndex);
    }

    [AvaloniaFact]
    public void ThePickerNamesAnAccountByItsChosenName()
    {
        AccountOrbCustomization.SetName(_work.PositionKey, "Acme Corp");

        var picker = AccountPicker(NewWindow().Row(Profile(Folder())));

        Assert.Contains("Acme Corp", picker.ItemsSource!.Cast<string>());
    }

    [AvaloniaFact]
    public void PickingAnAccountLinksTheProfileAndRepaintsIt()
    {
        var folder = Folder();
        var picker = AccountPicker(NewWindow().Row(Profile(folder)));

        picker.SelectedIndex = 1;

        Assert.Equal(_work.PositionKey, OrbweaverSettings.For(folder).Account);
        Assert.Contains(folder, _repainted);

        picker.SelectedIndex = 0;
        Assert.Null(OrbweaverSettings.For(folder).Account);
    }

    // Linking to an account with no colour gives the account this profile's
    // colour, so nothing changes on screen and the orb gains it as a rim.
    [AvaloniaFact]
    public void LinkingToAnAccountWithNoColourCopiesTheProfilesColourIntoIt()
    {
        var folder = Folder();
        var before = ClaudeDesktopColors.NameFor(folder, isDefault: false);

        SettingsWindow.ApplyProfileAccount(folder, isDefault: false, _work.PositionKey);

        Assert.Equal(before, AccountOrbCustomization.Current(_work.PositionKey)!.Color);
        Assert.Equal(before, ClaudeDesktopColors.NameFor(folder, isDefault: false));
    }

    // A second profile linked to an account that already has a colour takes
    // the account's: the copy happens only when the account has none.
    [AvaloniaFact]
    public void LinkingASecondProfileTakesTheAccountsColour()
    {
        var first = Folder();
        var second = Folder();
        OrbweaverSettings.Update(first, p => p.Color = "red");
        OrbweaverSettings.Update(second, p => p.Color = "blue");

        SettingsWindow.ApplyProfileAccount(first, isDefault: false, _work.PositionKey);
        SettingsWindow.ApplyProfileAccount(second, isDefault: false, _work.PositionKey);

        Assert.Equal("red", AccountOrbCustomization.Current(_work.PositionKey)!.Color);
        Assert.Equal("red", ClaudeDesktopColors.NameFor(second, isDefault: false));
    }

    // The row says so before the second link is made: the account names the
    // profile already wearing it, and the hint says what linking does.
    [AvaloniaFact]
    public void TheRowSaysWhoAlreadyWearsAnAccountBeforeTheLink()
    {
        var first = Folder();
        OrbweaverSettings.SetProfileAccount(first, _work.PositionKey);

        var row = NewWindow().Row(Profile(Folder()));
        var items = AccountPicker(row).ItemsSource!.Cast<string>().ToList();

        Assert.Equal("acme-work (shared with " + first["Claude-".Length..] + ")", items[1]);
        Assert.Contains(row.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == SettingsWindow.LinkHint);

        // The profile itself is never "shared with" itself.
        var own = AccountPicker(NewWindow().Row(Profile(first))).ItemsSource!.Cast<string>().ToList();
        Assert.Equal("acme-work", own[1]);
    }

    // Two profiles already wearing the account are both named, in ordinal
    // order whichever was linked first, and a profile linked to some other
    // account is not named at all.
    [AvaloniaFact]
    public void EveryOtherProfileWearingTheAccountIsNamedInOrder()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var zed = "Claude-zed-" + suffix;
        var abe = "Claude-abe-" + suffix;
        OrbweaverSettings.SetProfileAccount(zed, _work.PositionKey);
        OrbweaverSettings.SetProfileAccount(abe, _work.PositionKey);
        OrbweaverSettings.SetProfileAccount(Folder(), "account:/tmp/cb592-elsewhere-" + suffix);

        var items = AccountPicker(NewWindow().Row(Profile(Folder()))).ItemsSource!.Cast<string>().ToList();

        Assert.Equal("acme-work (shared with abe-" + suffix + ", zed-" + suffix + ")", items[1]);
    }

    // Unlinking leaves the account's colour where it is: the orb keeps its rim.
    [AvaloniaFact]
    public void UnlinkingLeavesTheAccountsColour()
    {
        var folder = Folder();
        SettingsWindow.ApplyProfileAccount(folder, isDefault: false, _work.PositionKey);
        var colour = AccountOrbCustomization.Current(_work.PositionKey)!.Color;

        SettingsWindow.ApplyProfileAccount(folder, isDefault: false, null);

        Assert.Null(OrbweaverSettings.For(folder).Account);
        Assert.Equal(colour, AccountOrbCustomization.Current(_work.PositionKey)!.Color);
    }

    // ---- the orb's rim ------------------------------------------------------------

    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly AccountUsage Usage =
        new(null, "acme", true, "team", null, null, null, Now);

    [AvaloniaFact]
    public void AnOrbWithNoColourKeepsTheVeryRimBrushItWasDrawnWith()
    {
        var orb = new AccountOrbWindow("k");
        var plain = orb.DiscRim.Stroke;
        Assert.Equal(Avalonia.Media.Color.Parse("#B8FFFFFF"), ((Avalonia.Media.ISolidColorBrush)plain!).Color);

        orb.UpdateFrom(Usage, new AccountOrbLook("AC", "acme", null), Now);
        Assert.Same(plain, orb.DiscRim.Stroke);
        Assert.Null(orb.RimHex);

        orb.UpdateFrom(Usage, new AccountOrbLook("AC", "acme", null, "#875FD7"), Now);
        Assert.Equal(Avalonia.Media.Color.Parse("#875FD7"), ((Avalonia.Media.ISolidColorBrush)orb.DiscRim.Stroke!).Color);
        Assert.Equal("#875FD7", orb.RimHex);

        orb.UpdateFrom(Usage, new AccountOrbLook("AC", "acme", null), Now);
        Assert.Same(plain, orb.DiscRim.Stroke);
        orb.Close();
    }

    [AvaloniaFact]
    public void TheEditorPreviewWearsTheRimToo()
    {
        var panel = new AccountOrbEditorPanel(_work);
        var plain = panel.PreviewRim.Stroke;

        AccountOrbCustomization.SetColour(_work.PositionKey, "teal");
        panel.Refresh();
        Assert.Equal(Avalonia.Media.Color.Parse("#00AFAF"), ((Avalonia.Media.ISolidColorBrush)panel.PreviewRim.Stroke!).Color);

        AccountOrbCustomization.SetColour(_work.PositionKey, null);
        panel.Refresh();
        Assert.Same(plain, panel.PreviewRim.Stroke);
    }

    [AvaloniaFact]
    public void ALinkedRowOpensOnItsAccount()
    {
        var folder = Folder();
        OrbweaverSettings.SetProfileAccount(folder, _work.PositionKey);

        Assert.Equal(1, AccountPicker(NewWindow().Row(Profile(folder))).SelectedIndex);
    }

    // An account that has not answered a poll yet is still the link; opening
    // Settings must show it, not quietly offer "none".
    [AvaloniaFact]
    public void ALinkToAnAccountNotYetPolledIsStillShown()
    {
        var folder = Folder();
        OrbweaverSettings.SetProfileAccount(folder, "account:/tmp/cb592-unpolled");

        var picker = AccountPicker(NewWindow().Row(Profile(folder)));

        Assert.Equal("/tmp/cb592-unpolled", picker.SelectedItem);
    }

    [AvaloniaFact]
    public void ALinkedRowShowsAndWritesTheAccountsNameAndColour()
    {
        var folder = Folder();
        OrbweaverSettings.Update(folder, p => { p.Name = "Mine"; p.Color = "red"; });
        OrbweaverSettings.SetProfileAccount(folder, _work.PositionKey);
        AccountOrbCustomization.SetName(_work.PositionKey, "Acme");
        AccountOrbCustomization.SetColour(_work.PositionKey, "blue");

        var row = NewWindow().Row(Profile(folder));
        var nameBox = row.GetLogicalDescendants().OfType<TextBox>().First();
        var colour = row.GetLogicalDescendants().OfType<ComboBox>().First();
        Assert.Equal("Acme", nameBox.Text);
        Assert.Equal(ClaudeDesktopColors.Names.ToList().IndexOf("blue") + 1, colour.SelectedIndex);

        SettingsWindow.StoreProfileName(folder, "  Acme Two ");
        SettingsWindow.StoreProfileColour(folder, "green");

        var over = AccountOrbCustomization.Current(_work.PositionKey)!;
        Assert.Equal("Acme Two", over.Name);
        Assert.Equal("green", over.Color);
        Assert.Equal("Mine", OrbweaverSettings.For(folder).Name);
        Assert.Equal("red", OrbweaverSettings.For(folder).Color);
    }

    [AvaloniaFact]
    public void AnUnlinkedRowWritesItsOwnNameAndColour()
    {
        var folder = Folder();

        SettingsWindow.StoreProfileName(folder, " Solo ");
        SettingsWindow.StoreProfileColour(folder, "teal");

        Assert.Equal("Solo", OrbweaverSettings.For(folder).Name);
        Assert.Equal("teal", OrbweaverSettings.For(folder).Color);
        Assert.Null(AccountOrbCustomization.Current(_work.PositionKey));
    }

    // ---- the orb editor's colour --------------------------------------------------

    [AvaloniaFact]
    public void TheEditorsColourStartsOnNoneAndWritesAChoice()
    {
        var panel = new AccountOrbEditorPanel(_work);
        Assert.Equal(0, panel.ColourBox.SelectedIndex);

        panel.ColourBox.SelectedIndex = AccountOrbEditorPanel.ColourOptions.ToList().IndexOf("purple");

        Assert.Equal("purple", AccountOrbCustomization.Current(_work.PositionKey)!.Color);
    }

    [AvaloniaFact]
    public void TheEditorsColourFollowsAWriteFromElsewhereAndClearsBackToNone()
    {
        var panel = new AccountOrbEditorPanel(_work);
        AccountOrbCustomization.SetColour(_work.PositionKey, "orange");
        panel.Refresh();
        Assert.Equal(AccountOrbEditorPanel.ColourOptions.ToList().IndexOf("orange"), panel.ColourBox.SelectedIndex);

        panel.ColourBox.SelectedIndex = 0;

        Assert.Null(AccountOrbCustomization.Current(_work.PositionKey));
    }

    // Choosing what is already stored is not an edit, so the stamp the phone
    // orders edits by does not move.
    [AvaloniaFact]
    public void ReChoosingTheStoredColourWritesNothing()
    {
        AccountOrbCustomization.SetColour(_work.PositionKey, "red");
        var stamped = AccountOrbCustomization.Current(_work.PositionKey)!.UpdatedAt;
        var panel = new AccountOrbEditorPanel(_work);
        var writes = 0;
        void Count(string _) => writes++;
        AccountOrbCustomization.Changed += Count;
        try
        {
            panel.CommitColour();
            panel.ColourBox.SelectedIndex = -1;
            panel.CommitColour();
        }
        finally
        {
            AccountOrbCustomization.Changed -= Count;
        }

        Assert.Equal(0, writes);
        Assert.Equal(stamped, AccountOrbCustomization.Current(_work.PositionKey)!.UpdatedAt);
    }

    // ---- the tray: the surface the first two end up painting ------------------------

    [AvaloniaFact]
    public void TheTraySwatchWearsTheLinkedAccountsColour()
    {
        var folder = Folder();
        OrbweaverSettings.Update(folder, p => p.Color = "red");
        var before = ClaudeDesktopSection.BuildProfileItem(Profile(folder)).Icon;
        Assert.Same(ClaudeDesktopSection.Swatch(ClaudeDesktopColors.ByName("red"), filled: false), before);

        OrbweaverSettings.SetProfileAccount(folder, _work.PositionKey);
        AccountOrbCustomization.SetColour(_work.PositionKey, "purple");

        var after = ClaudeDesktopSection.BuildProfileItem(Profile(folder)).Icon;
        Assert.Same(ClaudeDesktopSection.Swatch(ClaudeDesktopColors.ByName("purple"), filled: false), after);
    }
}
