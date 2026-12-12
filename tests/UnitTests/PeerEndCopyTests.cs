using Xunit;

namespace Orbweaver.Tests;

// CB-437: one sentence per outcome on the remote End row, and the far desk's
// own words used only where it is the one that knows the reason.
public class PeerEndCopyTests
{
    [Fact]
    public void TheWorkingWordsNameTheMachine() =>
        Assert.Equal("Ending on mini…", PeerEndCopy.Working("mini"));

    [Fact]
    public void ABlankMachineIsCalledTheOtherDesktop() =>
        Assert.Equal("Ending on the other desktop…", PeerEndCopy.Working("  "));

    [Fact]
    public void ASentenceStartingWithACapitalReadsAfterTheColonInLowerCaseButAnAcronymIsKept()
    {
        Assert.Equal("Couldn't end: it is hosting the daemon.", PeerEndCopy.Failure(PeerEndCodes.HostingDaemon, "It is hosting the daemon.", "mini"));
        Assert.Equal("Couldn't end: MCP servers depend on it.", PeerEndCopy.Failure(PeerEndCodes.NotEndable, "MCP servers depend on it.", "mini"));
        Assert.Equal("Couldn't end: x", PeerEndCopy.Failure(PeerEndCodes.EndFailed, "x", "mini"));
    }

    [Theory]
    [InlineData(PeerEndCodes.NotEndable, "it is a desktop chat.")]
    [InlineData(PeerEndCodes.HostingDaemon, "it hosts 3 background jobs.")]
    [InlineData(PeerEndCodes.EndFailed, "it is still running.")]
    public void TheFarDesksReasonIsUsedVerbatimWhereItKnowsTheReason(string code, string why) =>
        Assert.Equal("Couldn't end: " + why, PeerEndCopy.Failure(code, "  " + why + " ", "mini"));

    [Theory]
    [InlineData(PeerEndCodes.NotEndable, "it can't be ended from here.")]
    [InlineData(PeerEndCodes.HostingDaemon, "other sessions depend on it.")]
    [InlineData(PeerEndCodes.EndFailed, "it was asked to stop and is still running.")]
    public void WithoutAReasonThoseThreeFallBackToAFixedSentence(string code, string expected)
    {
        Assert.Equal(expected, PeerEndCopy.Explain(code, null, "mini"));
        Assert.Equal(expected, PeerEndCopy.Explain(code, " ", "mini"));
    }

    [Theory]
    [InlineData(PeerEndCodes.UnknownSession, "mini no longer has that session.")]
    [InlineData(PeerEndCodes.Unsupported, "mini runs an older Orbweaver that can't end sessions. Update it first.")]
    [InlineData(PeerEndCodes.BadSignature, "mini did not accept this desktop's signature. Pair the two again.")]
    [InlineData(PeerEndCodes.Expired, "the request reached mini too late. Try again.")]
    [InlineData(PeerEndCodes.Replayed, "mini had already seen that request. Try again.")]
    [InlineData(PeerEndCodes.BadFrame, "mini could not read the request.")]
    [InlineData(PeerEndCodes.NoAnswer, "mini didn't answer; it may need updating.")]
    [InlineData(PeerEndCodes.LinkLost, "the link to mini dropped.")]
    [InlineData(PeerEndCodes.CannotSign, "this desktop could not sign the request.")]
    [InlineData("something_new", "mini gave an answer this version doesn't understand (something_new).")]
    public void EveryOtherCodeHasItsOwnSentenceAndIgnoresWhateverWhySaid(string code, string expected) =>
        Assert.Equal(expected, PeerEndCopy.Explain(code, "an invented reason", "mini"));

    [Fact]
    public void ABlankMachineReadsAsTheOtherDesktopInASentence() =>
        Assert.Equal("the other desktop no longer has that session.",
            PeerEndCopy.Explain(PeerEndCodes.UnknownSession, null, ""));
}
