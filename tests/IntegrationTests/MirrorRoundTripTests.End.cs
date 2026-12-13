using Xunit;

namespace Orbweaver.Tests;

// CB-437: the roster's `end` capability through the real server and codec. A
// desk that answers `end` stamps it on every session it could end itself; a
// desk that does not (every Buddy before this, and any host with no end
// handler) writes no `end` at all, so no peer offers the item for it.
public partial class MirrorRoundTripTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_roster_carries_end_only_from_a_desk_that_answers_it(bool offered)
    {
        var harness = new Harness(_dir, endOffered: offered);
        harness.AddSession("claude work", WriteTranscript("claude-end.jsonl", Conversation(1)));
        harness.AddCodexSession("codex work", WriteTranscript("codex-end.jsonl", Conversation(1)));

        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("end1"));
        var known = MirrorProtocol.DecodeRoster(ReassembledPayload(harness.ToClient, "end1"))!.ToList();

        Assert.Equal(2, known.Count);
        Assert.All(known, e => Assert.Equal(offered ? PeerEndContract.RosterCapability : null, e.End));
    }
}
