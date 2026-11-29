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
        var note = SlashRouting.RefusalNote(name, SlashRouting.PeerMessageReason);

        Assert.StartsWith($"Not sent: {name} can't run from here — {SlashRouting.PeerMessageReason}.", note);
        Assert.Contains("To end the session", note);
        Assert.Contains("on the machine that runs it", note);
    }

    [Theory]
    [InlineData("/model")]
    [InlineData("/compact")]
    public void AnotherRefusedCommandKeepsItsNote(string name)
    {
        var plain = $"Not sent: {name} can't run from here — {SlashRouting.PeerMessageReason}.";

        Assert.Equal(plain, SlashRouting.RefusalNote(name, SlashRouting.PeerMessageReason));
    }

    [Fact]
    public void ModelStillRoutesAsAControlRequestOnABridge()
    {
        Assert.Equal(SlashRouteKind.Control, SlashRouting.Resolve(SlashChannel.Bridge, "/model", "opus").Kind);
    }
}
