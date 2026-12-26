using System;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Xunit;

namespace Orbweaver.UiTests;

// CB-599: the Claude Desktop controls that only do something on macOS. The window
// overlay is a macOS window (ClaudeDesktopOverlay.Start returns at once anywhere
// else) and the per-profile Dock tint drives a cloned bundle that only
// LaunchMac makes, so Windows must not offer either. Every case takes the
// platform as an argument, so both arms run on both rids.
[Collection("Settings")]
public class SettingsDesktopPlatformControlsTests
{
    private static SettingsWindow NewWindow()
    {
        var ctor = typeof(SettingsWindow).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes);
        Assert.NotNull(ctor);

        return (SettingsWindow)ctor!.Invoke(null);
    }

    private static ProfileView Profile(string folder = "Claude-Cb599-1") =>
        new(folder, "/tmp/" + folder, false, false, 0, ProfileActivity.None, null, "system");

    private static string?[] Labels(Control grid) =>
        grid.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();

    [AvaloniaFact]
    public void TheTintSwitchIsOfferedOnMacOSAndNotElsewhere()
    {
        var window = NewWindow();

        Assert.Contains(window.ClaudeDesktopRows(macOs: true).SelectMany(r => r.GetLogicalDescendants().OfType<TextBlock>()),
            t => t.Text == "Tint the active window");
        Assert.DoesNotContain(window.ClaudeDesktopRows(macOs: false).SelectMany(r => r.GetLogicalDescendants().OfType<TextBlock>()),
            t => t.Text == "Tint the active window");
        // The URL routing row is still macOS only and still there on that arm.
        Assert.Equal(2, window.ClaudeDesktopRows(macOs: true).Length);
        Assert.Empty(window.ClaudeDesktopRows(macOs: false));
    }

    [AvaloniaFact]
    public void TheColumnHeadingsLoseDockAndOverlayWithNoGapLeft()
    {
        var mac = (Grid)SettingsWindow.ColumnLabels(macOs: true);
        var other = (Grid)SettingsWindow.ColumnLabels(macOs: false);

        Assert.Equal(new[] { "Name", "Colour", "Swatch", "Dock", "Overlay" }, Labels(mac));
        Assert.Equal(6, mac.ColumnDefinitions.Count);
        Assert.Equal(new[] { "Name", "Colour", "Swatch" }, Labels(other));
        Assert.Equal(4, other.ColumnDefinitions.Count);
    }

    [AvaloniaFact]
    public void AProfileRowLosesTheDockSwitchAndTheOverlayChoiceAndKeepsItsDeleteButtonInTheLastColumn()
    {
        var window = NewWindow();
        var mac = (Grid)window.Row(Profile(), macOs: true);
        var other = (Grid)window.Row(Profile(), macOs: false);

        Assert.Single(mac.GetLogicalDescendants().OfType<CheckBox>(), c => Grid.GetColumn(c) == 3);
        Assert.Single(mac.GetLogicalDescendants().OfType<ComboBox>(), c => Grid.GetColumn(c) == 4);
        Assert.Equal(6, mac.ColumnDefinitions.Count);

        Assert.Equal(4, other.ColumnDefinitions.Count);
        Assert.Single(other.GetLogicalDescendants().OfType<CheckBox>());   // the swatch switch alone
        Assert.DoesNotContain(other.GetLogicalDescendants().OfType<ComboBox>(),
            c => c.ItemsSource is System.Collections.IEnumerable items && items.Cast<object>().SequenceEqual(SettingsWindow.OverlayChoices));
        var delete = other.GetLogicalDescendants().OfType<Button>().Single(b => b.Content as string == "Delete");
        Assert.Equal(3, Grid.GetColumn(delete));
        // The account line under the columns still spans the whole row.
        Assert.Equal(4, other.Children.OfType<StackPanel>().Select(Grid.GetColumnSpan).Single());
    }

    [AvaloniaFact]
    public void TheProfileSearchStillFindsTheRowsOnTheOtherArm()
    {
        var row = (SettingsWindow.SettingsRow)NewWindow().Row(Profile("Claude-Cb599-Find"), macOs: false);

        Assert.True(SettingsFilter.Matches("cb599-find", row.SearchText));
        Assert.False(SettingsFilter.Matches("no-such-profile", row.SearchText));
        Assert.True(((SettingsWindow.SettingsRow)SettingsWindow.ColumnLabels(macOs: false)).IsCardChrome);
    }

    [AvaloniaFact]
    public void TheOverlayAndDockSettingsStillRoundTripWhenTheirControlsAreHidden()
    {
        OrbweaverSettings.ReloadForTests();
        const string folder = "Claude-Cb599-Keep";
        OrbweaverSettings.Update(folder, p => { p.Overlay = DesktopOverlayMode.Always; p.TintDockIcon = false; });

        // Drawing the row on the other arm touches nothing.
        _ = NewWindow().Row(Profile(folder), macOs: false);
        OrbweaverSettings.FlushPendingSave();
        OrbweaverSettings.ReloadForTests();

        var kept = OrbweaverSettings.For(folder);
        Assert.Equal(DesktopOverlayMode.Always, kept.Overlay);
        Assert.False(kept.TintDockIcon);
        OrbweaverSettings.RemoveProfile(folder);
    }

    // Windows has no switch outside the macOS-only ones, so the group's first
    // card would be empty: it is left out there, and the profiles card is still
    // in the group beneath the heading.
    [AvaloniaFact]
    public void TheGroupDrawsNoEmptyCardOfSwitchesOnTheOtherArm()
    {
        var wasProfiles = SettingsWindow.LookProfilesSource;
        SettingsWindow.LookProfilesSource = () => [];
        try
        {
            var window = NewWindow();
            var mac = window.ClaudeDesktopCards(macOs: true);
            var other = window.ClaudeDesktopCards(macOs: false);

            Assert.Equal(2, mac.Count);   // the switches card and the profiles card
            Assert.Single(other);         // the profiles card alone
            Assert.DoesNotContain(other, card => card.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "Tint the active window"));
        }
        finally
        {
            SettingsWindow.LookProfilesSource = wasProfiles;
        }
    }

    // The note under the profiles table names only what exists on the platform:
    // Windows must not tell a person a Dock icon and a window tint exist.
    [AvaloniaFact]
    public void TheProfilesNoteNamesOnlyWhatTheArmHas()
    {
        var was = ClaudeDesktopManager.Snapshot;
        ClaudeDesktopManager.Publish(new DesktopSnapshot(true, new[] { Profile("Claude-Cb599-Note") }));
        try
        {
            string Note(bool macOs) => NewWindow().ProfilesCard(macOs).GetLogicalDescendants().OfType<TextBlock>()
                .Select(t => t.Text).Single(t => t is not null && t.StartsWith("Colour applies to the menu swatch", StringComparison.Ordinal))!;

            var mac = Note(macOs: true);
            Assert.Contains("Dock icon", mac);
            Assert.Contains("window tint", mac);

            var other = Note(macOs: false);
            Assert.StartsWith("Colour applies to the menu swatch. ", other);
            Assert.DoesNotContain("Dock", other);
            Assert.DoesNotContain("tint", other);
        }
        finally
        {
            ClaudeDesktopManager.Publish(was);
        }
    }

    // The settings search on the non-macOS arm: the group is found by its title
    // and by a profile's name, shows that profile's row and the card chrome that
    // explains it, and hides when nothing matches.
    [AvaloniaFact]
    public void TheSearchStillFindsTheGroupAndItsProfileRowsOnTheOtherArm()
    {
        var was = ClaudeDesktopManager.Snapshot;
        ClaudeDesktopManager.Publish(new DesktopSnapshot(true, new[] { Profile("Claude-Cb599-Alpha"), Profile("Claude-Cb599-Beta") }));
        try
        {
            var section = NewWindow().ClaudeDesktopGroup(macOs: false);
            var rows = section.GetLogicalDescendants().OfType<SettingsWindow.SettingsRow>().ToList();
            var alpha = rows.Single(r => r.SearchText?.Contains("Cb599-Alpha", StringComparison.OrdinalIgnoreCase) == true);
            var beta = rows.Single(r => r.SearchText?.Contains("Cb599-Beta", StringComparison.OrdinalIgnoreCase) == true);
            var headings = rows.Single(r => r.IsCardChrome && r.Children.OfType<TextBlock>().Any(t => t.Text == "Name"));

            // A profile's name: its row and the headings over it show, the other row does not.
            Assert.True(section.ApplyFilter("alpha"));
            Assert.True(section.IsVisible);
            Assert.True(alpha.IsVisible);
            Assert.False(beta.IsVisible);
            Assert.True(headings.IsVisible);

            // The group's title shows the whole group.
            Assert.True(section.ApplyFilter("claude desktop"));
            Assert.True(alpha.IsVisible);
            Assert.True(beta.IsVisible);

            // Nothing matches: the group hides.
            Assert.False(section.ApplyFilter("there is no such setting anywhere"));
            Assert.False(section.IsVisible);
        }
        finally
        {
            ClaudeDesktopManager.Publish(was);
        }
    }
}
