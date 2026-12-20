using Orbweaver;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-517: /exit and /quit are refused on a bridge or peer channel, and the
// note has to say how to end the session instead of only why it was refused.
public class SlashRouteExitTests
{
    [Theory]
    [InlineData(SlashChannel.Bridge, "/exit")]
    [InlineData(SlashChannel.Bridge, "/quit")]
    [InlineData(SlashChannel.PeerSocket, "/exit")]
    [InlineData(SlashChannel.PeerSocket, "/quit")]
    public void ExitAndQuitAreStillNotSent(SlashChannel channel, string name)
    {
        Assert.Equal(SlashRouteKind.Unavailable, SlashRouting.Resolve(channel, name, "").Kind);
    }

    [Theory]
    [InlineData("/exit")]
    [InlineData("/quit")]
    [InlineData("/EXIT")]
    public void TheNoteForExitSaysHowToEndTheSession(string name)
    {
        var note = SlashRouting.RefusalNote(name, SlashRouting.PeerMessageReason, endHint: true);

        Assert.StartsWith($"Not sent: {name} can't run from here — {SlashRouting.PeerMessageReason}.", note);
        Assert.Contains("To end the session", note);
        Assert.Contains("on the machine that runs it", note);
    }

    [Fact]
    public void TheNoteNamesTheMachineWhenTheRowHasOne()
    {
        var note = SlashRouting.RefusalNote("/exit", SlashRouting.PeerMessageReason, machine: "the Mac mini", endHint: true);

        Assert.Contains("on the Mac mini", note);
        Assert.DoesNotContain("on the machine that runs it", note);
    }

    [Fact]
    public void TheNotePointsToTheOrbMenuWhenItOffersEndThisSession()
    {
        var note = SlashRouting.RefusalNote("/quit", SlashRouting.PeerMessageReason, canEndFromOrb: true, endHint: true);

        Assert.Contains("End this session", note);
        Assert.Contains("orb's menu", note);
    }

    [Theory]
    [InlineData("/model")]
    [InlineData("/compact")]
    public void AnotherRefusedCommandKeepsItsNote(string name)
    {
        var plain = $"Not sent: {name} can't run from here — {SlashRouting.PeerMessageReason}.";

        Assert.Equal(plain, SlashRouting.RefusalNote(name, SlashRouting.PeerMessageReason));
        Assert.Equal(plain, SlashRouting.RefusalNote(name, SlashRouting.PeerMessageReason, "the Mac mini", true));
    }

    // The Cloud and OpenClaw sessions call RefusalNote without the opt-in.
    [Theory]
    [InlineData("/exit")]
    [InlineData("/quit")]
    public void ACallWithoutTheOptInGetsExactlyThePlainNote(string name)
    {
        var plain = $"Not sent: {name} can't run from here — {SlashRouting.PeerMessageReason}.";

        Assert.Equal(plain, SlashRouting.RefusalNote(name, SlashRouting.PeerMessageReason));
        Assert.Equal(plain, SlashRouting.RefusalNote(name, SlashRouting.PeerMessageReason, null, true));
    }

    [Fact]
    public void ModelStillRoutesAsAControlRequestOnABridge()
    {
        Assert.Equal(SlashRouteKind.Control, SlashRouting.Resolve(SlashChannel.Bridge, "/model", "opus").Kind);
    }
}
