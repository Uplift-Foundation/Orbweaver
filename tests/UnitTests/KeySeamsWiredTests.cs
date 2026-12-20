using System;
using Xunit;

namespace Orbweaver.Tests;

// CB-568, from QA on the mini's real app: a linked machine's Yes on a live teammate's card was refused key-unwired,
// and so was a stopped teammate's, in the wrong words. The real key seams had been given to the phone only. The desk
// panel's sessions and the peer server are built here the way the app builds them, and must carry them. Nothing is
// pressed through them.
public class KeySeamsWiredTests
{
    [Fact]
    public void ThePeerServerTheAppBuildsCanPressAKey()
    {
        using var host = new PeerMirrorHost();
        host.Serve(() => [".claude"], () => []);
        Assert.NotNull(host.Server!.AskKeySeams);
    }

    [Fact]
    public void TheDeskPanelSessionTheAppBuildsCanPressAKey()
    {
        using var chat = SessionManager.NewLocalChat("s1", new SessionStatus { Source = SessionSource.ClaudeCode, State = "idle" });
        Assert.NotNull(chat.KeySeams);
    }

    // A stopped teammate's Yes is refused in its own words, before anything the pane or the seams could refuse.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async System.Threading.Tasks.Task AStoppedTeammatesYesSaysSoEvenWithNothingWired(bool withStatus, bool withSeams)
    {
        var store = new InMemoryAskRequests { Stopped = true };
        var request = Orbweaver.UnitTests.AskKeyAnswerTeammateTests.Request("bash-short") with { SessionId = "s1" };
        store.Open(request);
        var pressed = 0;
        var seams = withSeams ? new AskKeyAnswer.Seams(_ => { pressed++; return System.Threading.Tasks.Task.FromResult<string?>(""); },
            (_, _) => { pressed++; return System.Threading.Tasks.Task.FromResult(true); },
            _ => System.Threading.Tasks.Task.FromResult<Func<System.Threading.Tasks.Task>?>(() => System.Threading.Tasks.Task.CompletedTask)) : null;

        var result = await AskKeyAnswer.AnswerAndWithdrawAsync(withStatus ? new SessionStatus { SessionId = "s1" } : null, request, OptionKinds.Approve, store, seams);

        Assert.Equal(AskKeyAnswer.HasStopped, result.Why);
        Assert.False(result.Pressed);
        Assert.Equal(0, pressed);
    }
}
