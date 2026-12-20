using Xunit;

namespace Orbweaver.UnitTests;

// The outer bound on one dial (CB-411), which outlived the keychain-stall
// machinery CB-551 deleted. PeerSessions.DialPeerAsync bounds a dial from
// outside so one that never returns cannot hold the single-flight dial tick,
// whatever the reason; with the handshake now managed code that honours its
// token this should never fire, and costs nothing to keep.
//
// Also Discard, which closes what never became a link.
public class PeerHandshakeBoundTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // --- closing what never became a link -------------------------------------------

    [Fact]
    public void DiscardClosesTheStreamAndTheSocket()
    {
        var inner = new Tracked();
        var client = new System.Net.Sockets.TcpClient();

        PeerLink.Discard(inner, client);

        Assert.True(inner.Disposed);
        Assert.Throws<ObjectDisposedException>(() => client.GetStream());
    }

    [Fact]
    public void DiscardToleratesNothingToCloseAndAThrowingDispose()
    {
        PeerLink.Discard(null, null);
        PeerLink.Discard(new ThrowsOnDispose(), null);
    }

    private sealed class Tracked : MemoryStream
    {
        public bool Disposed;
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    private sealed class ThrowsOnDispose : MemoryStream
    {
        protected override void Dispose(bool disposing) => throw new IOException("already gone");
    }

    // --- the dial bound -------------------------------------------------------------

    [Fact]
    public void TheOuterBoundIsLongerThanTheDialsOwn() =>
        Assert.True(PeerSessions.DialBound(TimeSpan.FromSeconds(15)) > TimeSpan.FromSeconds(15));

    // A dial that never returns is cut off, logged and reported as not connected.
    [Fact]
    public async Task ADialThatNeverReturnsIsAbandonedAtItsBound()
    {
        var heard = new List<(string What, string Detail)>();
        void H(string w, string d) { lock (heard) heard.Add((w, d)); }
        MirrorLog.Heard += H;
        try
        {
            var never = Gate();
            var ok = await PeerSessions.DialPeerAsync("cb411-hang", async () => { await never.Task; return true; }, Short);

            Assert.False(ok);
            lock (heard) Assert.Contains(heard, e => e.What == "peer-dial-abandoned:cb411-hang");
        }
        finally { MirrorLog.Heard -= H; }
    }

    // A slow dial that is not hung is not cut off, and its answer is returned.
    [Fact]
    public async Task ASlowButFinishingDialIsNotCutOff()
    {
        var gate = Gate();
        var dial = PeerSessions.DialPeerAsync("cb411-slow", async () => { await gate.Task; return true; }, TimeSpan.FromSeconds(10));

        await Task.Delay(Short);
        Assert.False(dial.IsCompleted);

        gate.SetResult();
        Assert.True(await dial);
    }

    [Fact]
    public async Task ADialThatThrowsIsLoggedNotPropagated()
    {
        var heard = new List<(string What, string Detail)>();
        void H(string w, string d) { lock (heard) heard.Add((w, d)); }
        MirrorLog.Heard += H;
        try
        {
            var ok = await PeerSessions.DialPeerAsync(
                "cb411-throws", () => throw new InvalidOperationException("boom"), TimeSpan.FromSeconds(10));

            Assert.False(ok);
            lock (heard) Assert.Contains(heard, e => e.What == "peer-dial-failed:cb411-throws" && e.Detail.Contains("boom"));
        }
        finally { MirrorLog.Heard -= H; }
    }

    // The tick's shape: one peer hangs, the others are still dialled, whatever
    // follows the loop still runs, and the next tick is not skipped because the
    // single-flight latch was released.
    [Fact]
    public async Task OneHungPeerCostsTheTickItsBoundAndNothingElse()
    {
        var tick = new SingleFlight();
        var never = Gate();
        var dialled = new List<string>();
        var afterLoop = 0;

        async Task Body()
        {
            foreach (var machine in new[] { "a-hangs", "b-ok", "c-ok" })
            {
                await PeerSessions.DialPeerAsync(machine, async () =>
                {
                    lock (dialled) dialled.Add(machine);
                    if (machine == "a-hangs") await never.Task;
                    return true;
                }, Short);
            }

            afterLoop++; // AskWhatTheyHaveAsync's place
        }

        Assert.True(await tick.RunAsync(Body));
        Assert.Equal(new[] { "a-hangs", "b-ok", "c-ok" }, dialled);
        Assert.Equal(1, afterLoop);
        Assert.False(tick.Running);

        Assert.True(await tick.RunAsync(() => Task.CompletedTask)); // not skipped
    }
}
