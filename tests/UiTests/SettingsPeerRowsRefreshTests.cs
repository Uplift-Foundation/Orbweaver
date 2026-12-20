using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.UiTests;

// CB-564: the machine rows in the pairing section follow the link. They were
// built once from the listing at open time and never ticked, so a machine that
// connected afterwards still read "not reachable" until the window was reopened.
//
// Drives OnStatusTick directly with a fake listing, the way the other status
// lines are tested. In the Settings collection for the usual reason.
[Collection("Settings")]
public class SettingsPeerRowsRefreshTests : IDisposable
{
    public void Dispose()
    {
        OrbweaverSettings.ReloadForTests();
        OrbweaverSettings.PeerLinkEnabled = false;
    }

    private static PeerSessions.Listed Mini(bool connected, bool paired = true) =>
        new("mini", paired, connected, Seen: false);

    private static SettingsWindow WindowShowing(Func<IReadOnlyList<PeerSessions.Listed>> listing)
    {
        OrbweaverSettings.ReloadForTests();
        OrbweaverSettings.PeerLinkEnabled = true;

        var ctor = typeof(SettingsWindow).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!;
        var window = (SettingsWindow)ctor.Invoke(null);
        window.PeerListing = listing;

        // Rebuilt so the rows are drawn from the fake, not from the real link.
        window.Rebuild();
        return window;
    }

    private static TextBlock? Status(SettingsWindow window) =>
        (TextBlock?)typeof(SettingsWindow)
            .GetField("_peerLinkStatus", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(window);

    private static string[] RowTexts(SettingsWindow window) =>
        ((IEnumerable<(string, bool, TextBlock)>)typeof(SettingsWindow)
            .GetField("_peerRowStatus", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(window)!)
        .Select(r => r.Item3.Text ?? "").ToArray();

    [AvaloniaFact]
    public void ARowFollowsTheListingAcrossATick()
    {
        var current = Mini(connected: false);
        var window = WindowShowing(() => new[] { current });

        Assert.Equal(new[] { "Paired — not reachable" }, RowTexts(window));

        current = Mini(connected: true);
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.Equal(new[] { "Connected" }, RowTexts(window));
    }

    [AvaloniaFact]
    public void AMachineAppearingRebuildsTheSection()
    {
        var listing = new List<PeerSessions.Listed> { Mini(false) };
        var window = WindowShowing(() => listing.ToList());
        var before = Status(window);
        Assert.NotNull(before);

        listing.Add(new PeerSessions.Listed("air", Paired: false, Connected: false, Seen: true));
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.NotSame(before, Status(window));
        Assert.Equal(2, RowTexts(window).Length);
    }

    [AvaloniaFact]
    public void AMachineBecomingPairedRebuildsBecauseItsControlsChange()
    {
        var current = Mini(false, paired: false);
        var window = WindowShowing(() => new[] { current });
        var before = Status(window);

        current = Mini(false, paired: true);
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.NotSame(before, Status(window));
    }

    private static List<TextBox> Inputs(SettingsWindow window) =>
        (List<TextBox>)typeof(SettingsWindow)
            .GetField("_peerInputs", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(window)!;

    [AvaloniaFact]
    public void ACodeBeingTypedDefersTheRebuildAndIsKept()
    {
        var listing = new List<PeerSessions.Listed> { Mini(false, paired: false) };
        var window = WindowShowing(() => listing.ToList());
        var before = Status(window);
        var box = Inputs(window).First(i => i.Watermark == "code");
        box.Text = "123";

        listing.Add(new PeerSessions.Listed("air", Paired: false, Connected: false, Seen: true));
        listing[0] = Mini(true, paired: false);
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.Same(before, Status(window));
        Assert.Equal("123", box.Text);
        // A row still present keeps ticking while the rebuild waits.
        Assert.Equal("Connected", RowTexts(window)[0]);
    }

    [AvaloniaFact]
    public void AFocusedEmptyBoxDefersTheRebuildUntilFocusLeaves()
    {
        var listing = new List<PeerSessions.Listed> { Mini(false, paired: false) };
        var window = WindowShowing(() => listing.ToList());
        window.Show();
        var before = Status(window);
        var box = Inputs(window).First(i => i.Watermark == "code");
        Assert.True(box.Focus());
        Assert.True(box.IsFocused);

        listing.Add(new PeerSessions.Listed("air", Paired: false, Connected: false, Seen: true));
        window.OnStatusTick(null, EventArgs.Empty);
        Assert.Same(before, Status(window));

        window.FocusManager!.Focus(null);
        Assert.False(box.IsFocused);
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.NotSame(before, Status(window));
    }

    [AvaloniaFact]
    public void ClearingTheBoxLetsTheNextTickRebuild()
    {
        var listing = new List<PeerSessions.Listed> { Mini(false, paired: false) };
        var window = WindowShowing(() => listing.ToList());
        var before = Status(window);
        var box = Inputs(window).First(i => i.Watermark == "code");
        box.Text = "123";
        listing.Add(new PeerSessions.Listed("air", Paired: false, Connected: false, Seen: true));
        window.OnStatusTick(null, EventArgs.Empty);
        Assert.Same(before, Status(window));

        box.Text = "";
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.NotSame(before, Status(window));
    }

    [AvaloniaFact]
    public void AMachineLeavingWhileTypingDoesNotThrowAndKeepsTheRest()
    {
        var listing = new List<PeerSessions.Listed>
        {
            Mini(false, paired: false),
            new("air", Paired: false, Connected: false, Seen: true)
        };
        var window = WindowShowing(() => listing.ToList());
        Inputs(window).First(i => i.Watermark == "code").Text = "1";

        listing.RemoveAt(1);
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.Equal(2, RowTexts(window).Length);
    }

    [AvaloniaFact]
    public void ALastDialChangeOnAnUnchangedSetRewritesTheRowText()
    {
        var current = new PeerSessions.Listed("mini", true, false, false, PeerLink.DialOutcome.NoAnswer);
        var window = WindowShowing(() => new[] { current });
        Assert.Equal(new[] { "Paired — not reachable" }, RowTexts(window));

        current = current with { LastDial = PeerLink.DialOutcome.HandshakeFailed };
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.Equal(new[] { "Paired — can't complete connection" }, RowTexts(window));
    }

    [AvaloniaFact]
    public void AnUnchangedListingNeitherRebuildsNorRewritesText()
    {
        var window = WindowShowing(() => new[] { Mini(false) });
        var before = Status(window);
        var rowLabel = ((IEnumerable<(string, bool, TextBlock)>)typeof(SettingsWindow)
            .GetField("_peerRowStatus", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(window)!).Single().Item3;

        window.OnStatusTick(null, EventArgs.Empty);
        window.OnStatusTick(null, EventArgs.Empty);

        Assert.Same(before, Status(window));
        Assert.Equal("Paired — not reachable", rowLabel.Text);
    }

    [AvaloniaFact]
    public void WithTheLinkOffATickNeverReadsTheListing()
    {
        OrbweaverSettings.ReloadForTests();
        OrbweaverSettings.PeerLinkEnabled = false;
        var ctor = typeof(SettingsWindow).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!;
        var window = (SettingsWindow)ctor.Invoke(null);
        var reads = 0;
        window.PeerListing = () => { reads++; return Array.Empty<PeerSessions.Listed>(); };

        window.OnStatusTick(null, EventArgs.Empty);

        Assert.Equal(0, reads);
    }

    // --- the pure comparison -------------------------------------------------

    [Fact]
    public void SameMachinesInAnyOrderAndCaseAreUnchanged()
    {
        var listing = new[] { Mini(true), new PeerSessions.Listed("Air", false, false, true) };

        Assert.False(SettingsWindow.PeerRowsChanged(
            new[] { ("AIR", false), ("mini", true) }, listing));
    }

    [Fact]
    public void ADifferentCountIsChanged() =>
        Assert.True(SettingsWindow.PeerRowsChanged(
            new[] { ("mini", true) }, Array.Empty<PeerSessions.Listed>()));

    [Fact]
    public void ADifferentNameIsChanged() =>
        Assert.True(SettingsWindow.PeerRowsChanged(
            new[] { ("air", true) }, new[] { Mini(true) }));

    [Fact]
    public void ADifferentPairedStateIsChanged() =>
        Assert.True(SettingsWindow.PeerRowsChanged(
            new[] { ("mini", false) }, new[] { Mini(true) }));
}
