using Xunit;

namespace Orbweaver.Tests;

// CB-556: a far session whose hook found no tmux on its PATH (tmux_missing in its
// status) reaches the near desk's remote row through the real server, codec and
// client, as the code `tmux_unreachable` and nothing else; a session that found
// tmux, and a Codex session, carry nothing.
public partial class MirrorRoundTripTests
{
    [Fact]
    public async Task A_far_status_with_tmux_missing_reaches_the_near_remote_row_as_a_code()
    {
        var harness = new Harness(_dir);
        harness.AddSession("lost", WriteTranscript("warn-lost.jsonl", Conversation(1)), s => s.TmuxMissing = true);
        harness.AddSession("found", WriteTranscript("warn-found.jsonl", Conversation(1)));
        harness.AddCodexSession("codex", WriteTranscript("warn-codex.jsonl", Conversation(1)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        var rows = RemoteControlSessions.RemotesFromRoster("acct", harness.Client.Known(), DateTime.UtcNow);

        Assert.Equal("tmux_unreachable", rows.Single(r => r.Name == "lost").Warn);
        Assert.Null(rows.Single(r => r.Name == "found").Warn);
        Assert.Null(rows.Single(r => r.Name == "codex").Warn);
    }
}
