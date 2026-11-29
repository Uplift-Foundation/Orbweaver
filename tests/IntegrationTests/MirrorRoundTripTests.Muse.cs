using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2: a Muse agent signed in on the far desktop shows on this one over the peer link.
// The far desktop serves what its own Muse scan draws; nothing about the sign-in crosses.
public partial class MirrorRoundTripTests
{
    private static SessionStatus MuseStatus(string title, bool dimmed = false, string state = "idle") => new()
    {
        Source = SessionSource.Muse,
        Title = title,
        State = state,
        Presence = dimmed ? OrbPresence.Parked : OrbPresence.Present,
    };

    [Fact]
    public async Task AMuseOrbOnTheFarDesktopArrivesInTheRoster()
    {
        var harness = new Harness(_dir);
        harness.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria", state: "generating")));
        harness.MuseRows.Add((MuseScan.TaskKeyFor("t1"), MuseStatus("Nightly digest", dimmed: true)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var known = harness.Client.Known().Select(k => k.Entry).OrderBy(e => e.Name).ToList();
        Assert.Equal(2, known.Count);
        Assert.All(known, e => Assert.Equal(MirrorProtocol.CliMuse, e.Cli));
        Assert.All(known, e => Assert.False(e.HasTranscript || e.HasPane));

        var main = known.Single(e => e.Name == "Aria");
        Assert.Equal(RemoteMirrorServer.RouteFor(MuseScan.MainKey), main.Route);
        Assert.Equal("generating", main.Status);
        Assert.True(main.Parked is null or false);

        // Dimmed (expired or not signed in) rides the flag a peer already draws dimmed.
        Assert.True(known.Single(e => e.Name == "Nightly digest").Parked);
    }

    [Fact]
    public async Task TheMuseSendSwitchTravelsAsTheDeliveryFlag()
    {
        var off = new Harness(_dir) { ReplyEnabled = false };
        off.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));
        await off.Client.AskWhatTheyHaveAsync(off.Peers);
        Assert.False(off.Client.Known().Single().Entry.CanDeliver);

        var on = new Harness(_dir) { ReplyEnabled = true };
        on.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));
        await on.Client.AskWhatTheyHaveAsync(on.Peers);
        Assert.True(on.Client.Known().Single().Entry.CanDeliver);
    }

    [Fact]
    public async Task ANonMuseRowInTheMuseListIsNotOffered()
    {
        var harness = new Harness(_dir);
        harness.MuseRows.Add(("x", new SessionStatus { Source = SessionSource.ClaudeCode, Title = "stray" }));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Empty(harness.Client.Known());
    }

    [Fact]
    public async Task ARosterAskedByNameDoesNotCarryMuseOrbs()
    {
        // A named ask is a question about particular sessions, so the Muse list stays out of it.
        var harness = new Harness(_dir);
        harness.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));

        await harness.Client.DiscoverAsync(harness.Peers, new[] { "Aria" });

        Assert.Empty(harness.Client.Known());
    }

    [Fact]
    public async Task ANamelessColouredMuseOrbIsCalledMuseAndKeepsItsColour()
    {
        var harness = new Harness(_dir);
        var status = MuseStatus("");
        status.Color = "#8844cc";
        harness.MuseRows.Add((MuseScan.MainKey, status));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var entry = harness.Client.Known().Single().Entry;
        Assert.Equal("Muse", entry.Name);
        Assert.Equal("#8844cc", entry.Color);
    }
}
