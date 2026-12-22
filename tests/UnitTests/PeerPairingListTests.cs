using Xunit;

namespace Orbweaver.UnitTests;

// What the pairing list shows, and what each row says about itself.
//
// Pure because the interesting part is which machines appear at all: a paired
// machine that has gone quiet has to keep its row, and a machine announcing
// itself that nobody has paired with has to get one — and those two are exactly
// the rows a "list what is connected" implementation would drop.
public class PeerPairingListTests
{
    private static PeerDiscovery.Seen Seen(string machine) =>
        new(machine, "192.168.1.20", 7677, "pin", DateTime.UnixEpoch);

    private static IReadOnlyList<PeerSessions.Listed> List(
        IEnumerable<string>? announcing = null,
        IEnumerable<string>? paired = null,
        IEnumerable<string>? connected = null,
        IReadOnlyDictionary<string, PeerLink.DialOutcome>? failed = null)
    {
        var live = (connected ?? Array.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outcomes = new Dictionary<string, PeerLink.DialOutcome>(
            failed ?? new Dictionary<string, PeerLink.DialOutcome>(), StringComparer.OrdinalIgnoreCase);

        return failed is null
            ? PeerSessions.Listing(
                (announcing ?? Array.Empty<string>()).Select(Seen).ToList(),
                paired ?? Array.Empty<string>(),
                live.Contains)
            : PeerSessions.Listing(
                (announcing ?? Array.Empty<string>()).Select(Seen).ToList(),
                paired ?? Array.Empty<string>(),
                live.Contains,
                m => outcomes.TryGetValue(m, out var o) ? o : PeerLink.DialOutcome.None);
    }

    // --- who gets a row ------------------------------------------------------

    [Fact]
    public void AMachineAnnouncingItselfGetsARowEvenUnpaired()
    {
        // Without this there is nothing to type a code next to, so pairing has
        // no first step.
        var row = Assert.Single(List(announcing: new[] { "mac-mini" }));

        Assert.Equal("mac-mini", row.Machine);
        Assert.False(row.Paired);
        Assert.True(row.Seen);
    }

    [Fact]
    public void APairedMachineKeepsItsRowWhileItIsOff()
    {
        // The row *is* the answer: "paired, not here". Dropping it would say
        // the pairing had been lost, which is a different and much worse claim.
        var row = Assert.Single(List(paired: new[] { "mac-mini" }));

        Assert.True(row.Paired);
        Assert.False(row.Seen);
        Assert.False(row.Connected);
    }

    [Fact]
    public void AMachineBothPairedAndAnnouncingGetsOneRowRatherThanTwo()
    {
        var row = Assert.Single(List(
            announcing: new[] { "mac-mini" }, paired: new[] { "mac-mini" }));

        Assert.True(row.Paired);
        Assert.True(row.Seen);
    }

    [Fact]
    public void MachineNamesAreMatchedWithoutRegardToCase()
    {
        // Discovery reports whatever Environment.MachineName says, and the
        // identity file holds whatever was written when pairing happened. macOS
        // and Windows disagree about the case of a host name often enough that
        // matching exactly would produce two rows for one machine.
        var row = Assert.Single(List(
            announcing: new[] { "MAC-MINI" }, paired: new[] { "mac-mini" }));

        Assert.True(row.Paired);
        Assert.True(row.Seen);
    }

    [Fact]
    public void RowsAreInAStableOrderRatherThanDiscoveryOrder()
    {
        // The list is rebuilt every time the pane is, so an order that followed
        // whichever machine last announced would reshuffle under the cursor.
        var rows = List(announcing: new[] { "zeta", "alpha" }, paired: new[] { "mid" });

        Assert.Equal(new[] { "alpha", "mid", "zeta" }, rows.Select(r => r.Machine));
    }

    [Fact]
    public void NothingAnywhereIsNoRows()
    {
        Assert.Empty(List());
    }

    // --- what a row says -----------------------------------------------------

    [Fact]
    public void AConnectedMachineSaysSo()
    {
        var row = Assert.Single(List(
            announcing: new[] { "mini" }, paired: new[] { "mini" }, connected: new[] { "mini" }));

        Assert.True(row.Connected);
        Assert.Equal("Connected", PeerSessions.RowStatus(row));
    }

    [Fact]
    public void APairedMachineOnTheNetworkIsConnecting()
    {
        var row = Assert.Single(List(announcing: new[] { "mini" }, paired: new[] { "mini" }));

        Assert.Equal("Paired — connecting…", PeerSessions.RowStatus(row));
    }

    // CB-551: "not on this network" was never measured. With no announcement
    // and no failed handshake on record, all that is known is that nothing has
    // answered.
    [Fact]
    public void APairedMachineNothingHasHeardFromIsNotReachable()
    {
        var row = Assert.Single(List(paired: new[] { "mini" }));

        Assert.Equal("Paired — not reachable", PeerSessions.RowStatus(row));
    }

    [Fact]
    public void APairedMachineWhoseDialGotNoAnswerIsNotReachable()
    {
        var row = Assert.Single(List(paired: new[] { "mini" },
            failed: new Dictionary<string, PeerLink.DialOutcome> { ["mini"] = PeerLink.DialOutcome.NoAnswer }));

        Assert.Equal(PeerLink.DialOutcome.NoAnswer, row.LastDial);
        Assert.Equal("Paired — not reachable", PeerSessions.RowStatus(row));
    }

    // The locked-keychain mini: TCP answered, TLS did not finish. It is on the
    // network, and saying otherwise sent people looking at the wrong problem.
    [Fact]
    public void APairedMachineThatAnsweredButFailedTheHandshakeSaysSo()
    {
        var row = Assert.Single(List(paired: new[] { "mini" },
            failed: new Dictionary<string, PeerLink.DialOutcome> { ["MINI"] = PeerLink.DialOutcome.HandshakeFailed }));

        Assert.Equal("Paired — can't complete connection", PeerSessions.RowStatus(row));
    }

    // Announcing is not progress when the handshake keeps failing; the failure
    // outranks "connecting…", which would otherwise spin forever.
    [Fact]
    public void AFailedHandshakeOutranksAnnouncing()
    {
        var row = Assert.Single(List(announcing: new[] { "mini" }, paired: new[] { "mini" },
            failed: new Dictionary<string, PeerLink.DialOutcome> { ["mini"] = PeerLink.DialOutcome.HandshakeFailed }));

        Assert.Equal("Paired — can't complete connection", PeerSessions.RowStatus(row));
    }

    // A machine announcing itself whose last dial got no answer is still worth
    // calling "connecting": it is there, and the next tick dials its new address.
    [Fact]
    public void AnAnnouncingMachineWithNoAnswerIsStillConnecting()
    {
        var row = Assert.Single(List(announcing: new[] { "mini" }, paired: new[] { "mini" },
            failed: new Dictionary<string, PeerLink.DialOutcome> { ["mini"] = PeerLink.DialOutcome.NoAnswer }));

        Assert.Equal("Paired — connecting…", PeerSessions.RowStatus(row));
    }

    // The far machine answered with a certificate other than the paired one.
    // It outranks everything but Connected, because redialling cannot fix it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APairedMachineWithANewIdentitySaysToPairAgain(bool seen)
    {
        var row = new PeerSessions.Listed("mini", Paired: true, Connected: false, Seen: seen,
            LastDial: PeerLink.DialOutcome.PinChanged);

        Assert.Equal("Paired — identity changed, pair again", PeerSessions.RowStatus(row));
    }

    // Connected wins over any stale failure.
    [Fact]
    public void ConnectedOutranksAnOldFailure()
    {
        var row = new PeerSessions.Listed("mini", Paired: true, Connected: true, Seen: false,
            LastDial: PeerLink.DialOutcome.HandshakeFailed);

        Assert.Equal("Connected", PeerSessions.RowStatus(row));
    }

    // A failed pairing on an unpaired machine is still an unpaired machine.
    [Fact]
    public void AnUnpairedMachineWithAFailedDialIsStillJustUnpaired()
    {
        var row = new PeerSessions.Listed("mini", Paired: false, Connected: false, Seen: true,
            LastDial: PeerLink.DialOutcome.HandshakeFailed);

        Assert.Equal("Found — not paired", PeerSessions.RowStatus(row));
    }

    [Fact]
    public void AnUnpairedMachineSaysWhatIsMissing()
    {
        var row = Assert.Single(List(announcing: new[] { "mini" }));

        Assert.Equal("Found — not paired", PeerSessions.RowStatus(row));
    }

    // --- whether a typed code is worth a dial --------------------------------

    private const string Full = "ABCD-EFGH-JKLM-NPQR";

    [Fact]
    public void AFullCodeIsWorthTrying()
    {
        Assert.True(SettingsWindow.PairingWorthTrying(Full));
        Assert.True(SettingsWindow.PairingWorthTrying(PeerIdentity.NewPairingCode()));
    }

    [Theory]
    [InlineData("abcdefghjklmnpqr")]
    [InlineData("ABCD EFGH JKLM NPQR")]
    public void GroupingAndCaseAreForgiven(string typed)
    {
        // Codes get read aloud and typed in groups.
        Assert.True(SettingsWindow.PairingWorthTrying(typed));
    }

    [Fact]
    public void APastedCodeIsTriedAndATruncatedPasteIsNot()
    {
        // What the Copy button puts on the clipboard, after it has been through
        // a chat message or a note: dashes, stray spaces, lower case.
        const string pasted = " abcd-efgh jklm-npqr ";

        Assert.True(SettingsWindow.PairingWorthTrying(pasted));
        Assert.False(SettingsWindow.PairingWorthTrying(pasted[..^3]));
    }

    [Fact]
    public void SurroundingSpaceIsForgiven()
    {
        // Codes get read aloud and pasted. A trailing space is not a wrong code.
        Assert.True(SettingsWindow.PairingWorthTrying("  " + Full + " "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123456")]
    [InlineData("ABCD-EFGH-JKLM-NPQ")]
    [InlineData("ABCD-EFGH-JKLM-NPQRS")]
    [InlineData("ABCD-EFGH-JKLM-NPQ0")]
    [InlineData("ABCD-EFGH-JKLM-NPQ!")]
    public void AnythingElseIsNotWorthSpendingAConnectionOn(string? code)
    {
        // A half-typed code that dials comes back refused, which reads as the
        // pairing having failed rather than as not having been attempted.
        Assert.False(SettingsWindow.PairingWorthTrying(code));
    }
}
