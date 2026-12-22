using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.UiTests;

// The pairing section of the settings window.
//
// Unlike the relay section beside it, this one is not a switch and a warning —
// it is a switch and a list of machines with an action per row, because the
// thing a person has to *do* here is pair two of them. So what these assert is
// mostly which controls a given state puts on screen: a state that offers no way
// forward is the failure mode, and it is invisible from the code.
//
// In the Settings collection because every one of these reads or writes the
// process-wide settings static — see SettingsCollection.cs.
[Collection("Settings")]
public class SettingsPeerLinkTests : IDisposable
{
    // Put back, because the setter writes settings.json — so ReloadForTests in
    // the *next* test reads the value this one left rather than a default.
    // Three tests elsewhere failed on exactly that before this was added, and
    // each read as a regression in the code they cover rather than as leakage.
    public void Dispose()
    {
        OrbweaverSettings.ReloadForTests();
        OrbweaverSettings.PeerLinkEnabled = false;
    }

    private static SettingsWindow NewWindow()
    {
        var ctor = typeof(SettingsWindow).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes);
        Assert.NotNull(ctor);

        return (SettingsWindow)ctor!.Invoke(null);
    }

    private static SettingsWindow WithLink(bool on)
    {
        OrbweaverSettings.ReloadForTests();
        OrbweaverSettings.PeerLinkEnabled = on;

        return NewWindow();
    }

    private static IEnumerable<T> Descendants<T>(Control root) where T : Control
    {
        if (root is T self) yield return self;

        var children = root switch
        {
            Panel panel => panel.Children.OfType<Control>(),
            Decorator decorator when decorator.Child is Control only => new[] { only },
            ContentControl holder when holder.Content is Control only => new[] { only },
            _ => Enumerable.Empty<Control>()
        };

        foreach (var child in children)
        foreach (var found in Descendants<T>(child))
            yield return found;
    }

    private static string AllText(Control root) =>
        string.Join(" ", Descendants<TextBlock>(root).Select(t => t.Text));

    // --- the switch ----------------------------------------------------------

    [AvaloniaFact]
    public void SwitchedOffTheSectionIsJustTheSwitch()
    {
        // One row and no list: there is nothing to pair with until the socket
        // is open, and offering an empty list would read as "nothing found"
        // rather than "not looking".
        var rows = WithLink(false).PeerLinkRows();

        Assert.Single(rows);
    }

    [AvaloniaFact]
    public void SwitchedOffThereIsNoLabelForTheTickerToWrite()
    {
        var window = WithLink(false);
        _ = window.PeerLinkRows();

        Assert.Null(window.PeerLinkStatusText);
    }

    [AvaloniaFact]
    public void TheSwitchSaysWhatItCostsWhichIsNothing()
    {
        // The one thing a person cannot discover by looking at this feature is
        // how it differs from the relay directly below it, which does cost.
        var text = AllText(Assert.IsAssignableFrom<Control>(WithLink(false).PeerLinkRows()[0]));

        Assert.Contains("counts against your usage", text);
        Assert.Contains("pair", text, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public void TheSectionIsOfferedOnBothPlatforms()
    {
        // Deliberately not derived from OperatingSystem: the relay section is
        // macOS-only because it lives in tmux, and the entire reason this uses
        // SslStream rather than the gateway's hand-rolled TLS is that it is the
        // same on Windows. A platform gate creeping in here would be a
        // regression that only one CI leg could see.
        Assert.NotEmpty(WithLink(false).PeerLinkRows());
        Assert.NotEmpty(WithLink(true).PeerLinkRows());
    }

    // --- switched on ---------------------------------------------------------

    [AvaloniaFact]
    public void SwitchedOnThereIsAStatusLineAndAWayToPair()
    {
        var window = WithLink(true);
        var rows = window.PeerLinkRows();

        Assert.True(rows.Length >= 3);
        Assert.NotNull(window.PeerLinkStatusText);
    }

    [AvaloniaFact]
    public void SwitchedOnWithNoMachinesSaysHowOneWouldAppear()
    {
        // The link is not started in a headless test, so discovery has found
        // nothing and nothing is paired — which is exactly the state a user is
        // in the first time they open this.
        var rows = WithLink(true).PeerLinkRows();
        var text = string.Join(" ", rows.Select(r => AllText(Assert.IsAssignableFrom<Control>(r))));

        Assert.Contains("No other machines yet", text);
    }

    [AvaloniaFact]
    public void TheTickerWritesTheLinkLine()
    {
        var window = WithLink(true);
        _ = window.PeerLinkRows();

        window.OnStatusTick(null, EventArgs.Empty);

        // Not asserting the wording — PeerSessions.StatusText has its own tests
        // for that. What matters here is that the label exists and the tick
        // reaches it, which is the wiring that has been forgotten twice.
        Assert.False(string.IsNullOrWhiteSpace(window.PeerLinkStatusText));
    }

    // --- one machine's row ---------------------------------------------------

    [AvaloniaFact]
    public void AnUnpairedMachineOffersABoxForTheCode()
    {
        var row = WithLink(true).PeerRow(
            new PeerSessions.Listed("mac-mini", Paired: false, Connected: false, Seen: true));

        var control = Assert.IsAssignableFrom<Control>(row);

        Assert.Single(Descendants<TextBox>(control));
        Assert.Contains(Descendants<Button>(control), b => (string?)b.Content == "Pair");
        Assert.Contains("Found — not paired", AllText(control));
    }

    [AvaloniaFact]
    public void APairedMachineOffersAWayOutRatherThanAnotherCodeBox()
    {
        var row = WithLink(true).PeerRow(
            new PeerSessions.Listed("mac-mini", Paired: true, Connected: true, Seen: true));

        var control = Assert.IsAssignableFrom<Control>(row);

        Assert.Empty(Descendants<TextBox>(control));
        Assert.Contains(Descendants<Button>(control), b => (string?)b.Content == "Forget");
        Assert.Contains("Connected", AllText(control));
    }

    [AvaloniaFact]
    public void APairedMachineThatIsAwaySaysWhichProblemItIs()
    {
        var row = WithLink(true).PeerRow(
            new PeerSessions.Listed("mac-mini", Paired: true, Connected: false, Seen: false));

        Assert.Contains(
            "not reachable",
            AllText(Assert.IsAssignableFrom<Control>(row)));
    }

    // CB-551: the locked-keychain mini answered TCP and failed TLS, and its row
    // said it was on another network.
    [AvaloniaFact]
    public void APairedMachineThatAnsweredButCouldNotFinishSaysSo()
    {
        var row = WithLink(true).PeerRow(
            new PeerSessions.Listed("mac-mini", Paired: true, Connected: false, Seen: false,
                LastDial: PeerLink.DialOutcome.HandshakeFailed));

        var text = AllText(Assert.IsAssignableFrom<Control>(row));

        Assert.Contains("can't complete connection", text);
        Assert.DoesNotContain("not on this network", text);
    }

    // CB-551: the add-by-address row's two boxes and button took the row's
    // width, and its label wrapped one or two letters per line down the side.
    // The label now has a line of its own; laid out at the settings window's
    // own width it must be wider than a few letters and taller than one line
    // must not be.
    [AvaloniaFact]
    public void TheAddByAddressLabelGetsALineOfItsOwn()
    {
        var row = SettingsWindow.StackedRow("Add a machine by address",
            WithLink(true).AddByAddress(), "Some help.");

        row.Measure(new Avalonia.Size(560, double.PositiveInfinity));
        row.Arrange(new Avalonia.Rect(0, 0, 560, row.DesiredSize.Height));

        var label = Descendants<TextBlock>(row).First(t => t.Text == "Add a machine by address");
        var boxes = Descendants<TextBox>(row).ToList();

        // One line: as tall as a single letter in the same font, however wide
        // the headless font draws it.
        var one = new TextBlock { Text = "A", FontSize = label.FontSize };
        one.Measure(Avalonia.Size.Infinity);

        Assert.Equal(one.DesiredSize.Height, label.Bounds.Height, 1);
        Assert.Equal(2, boxes.Count);
        Assert.Equal(1, Grid.GetRow((Control)boxes[0].Parent!));
        Assert.Equal(0, Grid.GetRow(label));
    }

    [AvaloniaFact]
    public void AStackedRowWithoutHelpIsTwoLines()
    {
        var row = Assert.IsAssignableFrom<Grid>(
            SettingsWindow.StackedRow("Label", new Button { Content = "x" }));

        Assert.Equal(2, row.RowDefinitions.Count);
        Assert.Equal(2, row.Children.Count);
    }

    [AvaloniaFact]
    public void EveryRowNamesItsMachine()
    {
        // The complaint this whole transport exists to answer was a panel that
        // would not say which machine it was talking about.
        var row = WithLink(true).PeerRow(
            new PeerSessions.Listed("mac-mini", Paired: false, Connected: false, Seen: true));

        Assert.Contains("mac-mini", AllText(Assert.IsAssignableFrom<Control>(row)));
    }

    // --- adding a machine nobody announced -----------------------------------

    [AvaloniaFact]
    public void ThereIsAWayInForAMachineDiscoveryCannotSee()
    {
        // The fallback stopped being hypothetical the day a third-party binary
        // on this machine got EHOSTUNREACH opening plain TCP to a host `ssh`
        // reaches from the same shell. Discovery is multicast; multicast is the
        // first thing a network — or macOS Local Network consent — takes away.
        var rows = WithLink(true).PeerLinkRows();
        var text = string.Join(" ", rows.Select(r => AllText(Assert.IsAssignableFrom<Control>(r))));

        Assert.Contains("Add a machine by address", text);
    }

    [AvaloniaFact]
    public void AddingByAddressAsksForAnAddressAndACodeAndNothingElse()
    {
        // Two boxes, not three. The far end says what it is called in its answer
        // to the greeting, so a name field would only be a way to get it wrong —
        // and a wrong one files the pairing under a name that machine never uses.
        var control = Assert.IsAssignableFrom<Control>(WithLink(true).AddByAddress());

        Assert.Equal(2, Descendants<TextBox>(control).Count());
        Assert.Contains(Descendants<Button>(control), b => (string?)b.Content == "Add");
    }

    [AvaloniaFact]
    public void TheAddressBoxShowsWhatAnAddressLooksLike()
    {
        var boxes = Descendants<TextBox>(
            Assert.IsAssignableFrom<Control>(WithLink(true).AddByAddress())).ToList();

        Assert.Contains(boxes, b => b.Watermark is not null && b.Watermark.Contains('.'));
        Assert.Contains(boxes, b => b.Watermark == "code");
    }

    // --- the pairing code ----------------------------------------------------

    // A real link that is never started: its expiry and its closing are the
    // thing under test, and nothing here opens a socket or a window on one.
    private sealed class Pairing : IDisposable
    {
        public DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        public PeerLink Link { get; }
        public SettingsWindow Window { get; }

        public Pairing()
        {
            Window = WithLink(true);
            Link = new PeerLink(new PeerLink.Seams(
                Deliver: (_, _) => Task.CompletedTask,
                KnownPeer: _ => null,
                Own: () => throw new InvalidOperationException("no socket in this test")))
            {
                Now = () => Now
            };
            Window.OpenPairing = Link.OpenForPairing;
            Window.OpenPairingCode = Link.OpenCode;
            Window.UtcNow = () => Now;
        }

        public void Dispose() => Link.Dispose();
    }

    private static Button Named(Control root, string content) =>
        Descendants<Button>(root).Single(b => (string?)b.Content == content);

    private static string ShownCode(Control root) => Descendants<TextBox>(root).Single().Text!;

    private static void Tick(SettingsWindow window) => window.OnStatusTick(null, EventArgs.Empty);

    [AvaloniaFact]
    public void BeforeAskingThereIsOnlyTheInvitation()
    {
        var control = WithLink(true).PairingCodeControl();

        Assert.True(Named(control, "Show a code").IsEnabled);
        Assert.Empty(Descendants<TextBox>(control));
    }

    [AvaloniaFact]
    public void TheCodeIsSelectableTextAndTheButtonStaysUsable()
    {
        using var pairing = new Pairing();
        var control = pairing.Window.PairingCodeControl();

        RaiseClick(Named(control, "Show a code"));

        var box = Descendants<TextBox>(control).Single();
        Assert.True(box.IsReadOnly);
        Assert.True(box.IsEnabled);
        Assert.True(PeerIdentity.IsPairingCode(box.Text));
        box.SelectAll();
        Assert.Equal(box.Text, box.SelectedText);

        var first = box.Text;
        RaiseClick(Named(control, "Show a new code"));
        Assert.NotEqual(first, ShownCode(control));
    }

    [AvaloniaFact]
    public async Task CopyPutsExactlyTheShownCodeOnTheClipboardAndSaysSoBriefly()
    {
        using var pairing = new Pairing();
        var window = pairing.Window;

        // The clipboard is shared by every headless test.
        await window.Clipboard!.ClearAsync();

        _ = window.PeerLinkRows();
        var pane = window.PairingCodeControl();
        RaiseClick(Named(pane, "Show a code"));
        Assert.True(string.IsNullOrEmpty(await window.Clipboard!.TryGetTextAsync()));

        RaiseClick(Named(pane, "Copy"));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(ShownCode(pane), await window.Clipboard!.TryGetTextAsync());
        var copy = Named(pane, "Copied");

        pairing.Now += SettingsWindow.CopiedLife;
        Tick(window);

        Assert.Equal("Copy", copy.Content);
    }

    [AvaloniaFact]
    public void AClipboardThatRefusesDoesNotThrowOrClaimToHaveCopied()
    {
        using var pairing = new Pairing();
        pairing.Window.CopyText = _ => Task.FromException(new InvalidOperationException("held"));
        var control = pairing.Window.PairingCodeControl();
        RaiseClick(Named(control, "Show a code"));

        RaiseClick(Named(control, "Copy"));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Copy", Named(control, "Copy").Content);
    }

    [AvaloniaFact]
    public void ARebuildKeepsTheCode()
    {
        using var pairing = new Pairing();
        var window = pairing.Window;
        var before = window.PairingCodeControl();
        RaiseClick(Named(before, "Show a code"));
        var code = ShownCode(before);

        window.Rebuild();
        var after = window.PairingCodeControl();

        Assert.Equal(code, ShownCode(after));
        Assert.NotNull(Named(after, "Copy"));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALapsedOrUsedCodeLeavesTheRow(bool lapsed)
    {
        using var pairing = new Pairing();
        var window = pairing.Window;
        window.PeerListing = () => Array.Empty<PeerSessions.Listed>();
        _ = window.PeerLinkRows();
        var control = window.PairingCodeControl();
        RaiseClick(Named(control, "Show a code"));

        // Control: a tick inside the window leaves it where it is.
        pairing.Now += TimeSpan.FromMinutes(4);
        Tick(window);
        Assert.Single(Descendants<TextBox>(control));

        if (lapsed) pairing.Now += TimeSpan.FromMinutes(1);
        else pairing.Link.ClosePairing();
        Tick(window);

        Assert.Empty(Descendants<TextBox>(control));
        Assert.NotNull(Named(control, "Show a code"));
    }

    [AvaloniaFact]
    public void ADeadCodeIsNotRedrawnByARebuild()
    {
        using var pairing = new Pairing();
        var window = pairing.Window;
        RaiseClick(Named(window.PairingCodeControl(), "Show a code"));
        pairing.Now += PeerLink.PairingWindowLife;

        Assert.Empty(Descendants<TextBox>(window.PairingCodeControl()));
    }

    [AvaloniaFact]
    public void WithNoLinkItSaysSoAndOffersNothingToCopy()
    {
        var window = WithLink(true);
        window.OpenPairing = () => null;
        var control = window.PairingCodeControl();

        RaiseClick(Named(control, "Show a code"));

        Assert.Contains("Not listening", AllText(control));
        Assert.DoesNotContain(Descendants<Button>(control), b => (string?)b.Content == "Copy");
        Assert.Empty(Descendants<TextBox>(control));
        Assert.True(Named(control, "Show a code").IsEnabled);
    }

    private static void RaiseClick(Button button) =>
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
}
