using Xunit;

namespace Orbweaver.UnitTests;

// CB-411: the decisions behind the keychain-hang fix, with no socket and no
// certificate. Since CB-547 the real handshake (PeerTls) honours its token, so
// nothing here is reachable through it; this is the safety net for a handshake
// that does not, driven through a stand-in. PeerLink.BoundedHandshakeAsync is what ConnectAsync and
// HandshakeInboundAsync (both [ExcludeFromCodeCoverage]) hand their handshake
// to, so the bound, the cap and the dial bound are covered here rather than
// excluded. The wiring through real sockets is PeerLinkKeychainHangTests.
public class PeerHandshakeBoundTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);

    private static PeerLink Link() => new(new PeerLink.Seams(
        Deliver: (_, _) => Task.CompletedTask,
        KnownPeer: _ => null,
        OwnCertificate: _ => throw new InvalidOperationException("no certificate in this test")))
    { StallGrace = TimeSpan.FromMilliseconds(50) };

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!done()) { Assert.True(DateTime.UtcNow < until, "condition not reached"); await Task.Delay(5); }
    }

    // A handshake that has not returned when the setup clock fires is abandoned
    // as a stall, whose message says it ignored its cancellation; the cap goes up.
    [Fact]
    public async Task AHandshakeThatIgnoresItsTokenIsAbandonedAsAStall()
    {
        using var link = Link();
        var gate = Gate();
        using var setup = new CancellationTokenSource(Short);

        var stalled = await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
            link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s", "mini"));

        Assert.Contains("to=mini", stalled.Message);
        Assert.Contains("did not stop when cancelled", stalled.Message);
        Assert.DoesNotContain("keychain", stalled.Message); // CB-547: no longer true
        Assert.Contains("0.1s", stalled.Message);
        Assert.Equal(1, link.StuckHandshakes);

        gate.SetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // The inbound side passes no machine; the line then has no "to=".
    [Fact]
    public async Task AnInboundStallNamesNoMachine()
    {
        using var link = Link();
        var gate = Gate();
        using var setup = new CancellationTokenSource(Short);

        var stalled = await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
            link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s"));

        Assert.DoesNotContain("to=", stalled.Message);
        gate.SetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // Control: a handshake that finishes sets nothing.
    [Fact]
    public async Task AHandshakeThatCompletesLeavesNoCap()
    {
        using var link = Link();
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await link.BoundedHandshakeAsync(() => Task.CompletedTask, CancellationToken.None, setup.Token, "10s");

        Assert.Equal(0, link.StuckHandshakes);
    }

    // Control: a handshake that fails (rather than hangs) surfaces its own
    // exception on the old failure path and sets no cap.
    [Fact]
    public async Task AHandshakeThatThrowsKeepsItsOwnExceptionAndSetsNoCap()
    {
        using var link = Link();
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<InvalidOperationException>(() => link.BoundedHandshakeAsync(
            () => throw new InvalidOperationException("bad certificate"),
            CancellationToken.None, setup.Token, "10s"));

        Assert.Equal(0, link.StuckHandshakes);
    }

    // Shutdown during a hang is a cancellation, not a stall. The
    // thread is still stuck in the native call, though, so it is still counted:
    // reporting it as free would let a new handshake strand a second thread.
    [Fact]
    public async Task ShutdownDuringAHangIsACancellationButTheThreadIsStillCounted()
    {
        using var link = Link();
        var gate = Gate();
        using var shutdown = new CancellationTokenSource();
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);

        var pending = link.BoundedHandshakeAsync(() => gate.Task, shutdown.Token, setup.Token, "10s");
        shutdown.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, link.StuckHandshakes);

        gate.SetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // The ordinary CB-301 shape: a far side that accepts TCP and never speaks.
    // The real handshake honours its token but takes a moment to unwind, so
    // IsCompleted is still false when the clock fires. That is a silent peer,
    // not a stuck call, and it must neither say so nor take the cap.
    [Fact]
    public async Task ACooperativeHandshakeThatUnwindsAfterTheClockIsNotAStall()
    {
        using var link = Link();
        link.StallGrace = TimeSpan.FromSeconds(5); // far longer than the 100 ms unwind
        using var setup = new CancellationTokenSource(Short);

        var thrown = await Record.ExceptionAsync(() => link.BoundedHandshakeAsync(async () =>
        {
            try { await Task.Delay(Timeout.Infinite, setup.Token); }
            catch (OperationCanceledException)
            {
                await Task.Delay(100); // unwinding takes a moment
                throw;
            }
        }, CancellationToken.None, setup.Token, "0.1s", "mini"));

        Assert.IsNotType<PeerLink.HandshakeStalled>(thrown);
        Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.Equal(0, link.StuckHandshakes);
    }

    // Shutdown does not wait out the grace: a 30 s grace must not delay it.
    [Fact]
    public async Task ShutdownSkipsTheGrace()
    {
        using var link = Link();
        link.StallGrace = TimeSpan.FromSeconds(30);
        var gate = Gate();
        using var shutdown = new CancellationTokenSource();
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);

        var pending = link.BoundedHandshakeAsync(() => gate.Task, shutdown.Token, setup.Token, "10s");
        shutdown.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, link.StuckHandshakes);

        gate.SetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // A deaf call (it never looks at its token) that nevertheless returns inside
    // the grace was only slow, not stuck: no stall, no cap.
    [Fact]
    public async Task ADeafCallThatReturnsInsideTheGraceIsNotStuck()
    {
        using var link = Link();
        link.StallGrace = TimeSpan.FromSeconds(5);
        var gate = Gate();
        using var setup = new CancellationTokenSource(Short);

        var pending = link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s");
        await Task.Delay(Short * 2); // the clock has fired and the call is still out
        gate.SetResult();

        Assert.Null(await Record.ExceptionAsync(() => pending));
        Assert.Equal(0, link.StuckHandshakes);
    }

    // A counter, not a flag: two abandoned handshakes hold the cap until both return.
    [Fact]
    public async Task TheCapHoldsUntilEveryAbandonedHandshakeHasReturned()
    {
        using var link = Link();
        var first = Gate();
        var second = Gate();

        foreach (var gate in new[] { first, second })
        {
            using var setup = new CancellationTokenSource(Short);
            await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
                link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s"));
        }

        Assert.Equal(2, link.StuckHandshakes);

        first.SetResult();
        await Until(() => link.StuckHandshakes == 1);
        await Task.Delay(50);
        Assert.Equal(1, link.StuckHandshakes); // still blocked

        // The second returns by throwing: the clear is not on the happy path only.
        second.SetException(new InvalidOperationException("late failure"));
        await Until(() => link.StuckHandshakes == 0);
    }

    // CB-416: one handshake whose native call never returns must not refuse the
    // next dial or inbound, and a handshake after it completes normally.
    [Fact]
    public async Task OneStuckHandshakeDoesNotBlockTheNextOne()
    {
        using var link = Link();
        var gate = Gate();
        using var setup = new CancellationTokenSource(Short);

        await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
            link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s"));
        Assert.Equal(1, link.StuckHandshakes);

        Assert.False(link.HandshakeBlocked("dial", "mini"));
        Assert.False(link.HandshakeBlocked("inbound"));

        using var next = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await link.BoundedHandshakeAsync(() => Task.CompletedTask, CancellationToken.None, next.Token, "10s");

        gate.SetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // The leak stays bounded: past MaxAbandonedHandshakes abandoned calls (never
    // returning), dials and inbounds are refused and logged, and allowed again
    // once a stuck call returns.
    [Fact]
    public async Task HandshakesAreRefusedAtTheOverallBoundAndAllowedAgainBelowIt()
    {
        using var link = Link();
        var gates = Enumerable.Range(0, PeerLink.MaxAbandonedHandshakes).Select(_ => Gate()).ToList();

        foreach (var gate in gates)
        {
            Assert.False(link.HandshakeBlocked("dial", "mini"));
            using var setup = new CancellationTokenSource(Short);
            await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
                link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s"));
        }

        Assert.Equal(PeerLink.MaxAbandonedHandshakes, link.StuckHandshakes);
        Assert.True(link.HandshakeBlocked("dial", "mini"));
        Assert.True(link.HandshakeBlocked("inbound"));

        gates[0].SetResult();
        await Until(() => link.StuckHandshakes == PeerLink.MaxAbandonedHandshakes - 1);
        Assert.False(link.HandshakeBlocked("dial", "mini"));

        foreach (var gate in gates) gate.TrySetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // CB-416: MaxStuckHandshakes calls that never return must not refuse the
    // next dial or inbound. On origin/develop this is refused for as long as the
    // calls are stuck.
    [Fact]
    public async Task HandshakesProceedWhileMaxStuckCallsNeverReturn()
    {
        var recycled = 0;
        using var link = new PeerLink(new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask, KnownPeer: _ => null,
            OwnCertificate: _ => throw new InvalidOperationException("no certificate in this test"),
            RecycleTlsContext: () => recycled++))
        { StallGrace = TimeSpan.FromMilliseconds(50) };
        var gates = Enumerable.Range(0, PeerLink.MaxStuckHandshakes).Select(_ => Gate()).ToList();

        foreach (var gate in gates)
        {
            using var setup = new CancellationTokenSource(Short);
            await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
                link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s"));
        }

        Assert.Equal(PeerLink.MaxStuckHandshakes, link.StuckHandshakes);

        Assert.False(link.HandshakeBlocked("dial", "mini"));
        Assert.Equal(1, recycled);
        Assert.Equal(1, link.Recycles);
        Assert.False(link.HandshakeBlocked("inbound"));
        Assert.Equal(1, recycled); // the fresh context is not at its cap

        using var next = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await link.BoundedHandshakeAsync(() => Task.CompletedTask, CancellationToken.None, next.Token, "10s");

        // Still the same three threads: nothing new was leaked.
        Assert.Equal(PeerLink.MaxStuckHandshakes, link.StuckHandshakes);

        foreach (var gate in gates) gate.SetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // A recycle that throws must not take the dial down with it.
    [Fact]
    public async Task AFailingRecycleStillLetsTheHandshakeProceed()
    {
        using var link = new PeerLink(new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask, KnownPeer: _ => null,
            OwnCertificate: _ => throw new InvalidOperationException("no certificate in this test"),
            RecycleTlsContext: () => throw new InvalidOperationException("keychain gone")))
        { StallGrace = TimeSpan.FromMilliseconds(50) };
        var gates = Enumerable.Range(0, PeerLink.MaxStuckHandshakes).Select(_ => Gate()).ToList();

        foreach (var gate in gates)
        {
            using var setup = new CancellationTokenSource(Short);
            await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
                link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s"));
        }

        Assert.False(link.HandshakeBlocked("dial", "mini"));

        foreach (var gate in gates) gate.SetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // Negative control: below the cap nothing is recycled.
    [Fact]
    public async Task BelowTheCapNothingIsRecycled()
    {
        var recycled = 0;
        using var link = new PeerLink(new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask, KnownPeer: _ => null,
            OwnCertificate: _ => throw new InvalidOperationException("no certificate in this test"),
            RecycleTlsContext: () => recycled++))
        { StallGrace = TimeSpan.FromMilliseconds(50) };
        var gate = Gate();
        using var setup = new CancellationTokenSource(Short);
        await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
            link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "0.1s"));

        Assert.False(link.HandshakeBlocked("dial", "mini"));
        Assert.Equal(0, recycled);
        Assert.Equal(0, link.Recycles);

        gate.SetResult();
        await Until(() => link.StuckHandshakes == 0);
    }

    // The timeout and the stuck call's return landing together must leave the
    // count at exactly zero, never negative and never stuck on.
    [Fact]
    public async Task ATimeoutRacingTheStuckCallsReturnAlwaysEndsAtZero()
    {
        using var link = Link();

        for (var i = 0; i < 200; i++)
        {
            var gate = Gate();
            using var setup = new CancellationTokenSource();
            using var go = new ManualResetEventSlim();

            var pending = link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "x");

            var cancel = Task.Run(() => { go.Wait(); setup.Cancel(); });
            var finish = Task.Run(() => { go.Wait(); gate.TrySetResult(); });
            go.Set();
            await Task.WhenAll(cancel, finish);

            try { await pending; } catch (PeerLink.HandshakeStalled) { }

            await Until(() => link.StuckHandshakes == 0);
            Assert.True(link.StuckHandshakes >= 0);
        }
    }

    // The stuck call returning after the link is gone neither throws nor leaves
    // the count behind.
    [Fact]
    public async Task ALateReturnAfterDisposeIsHarmless()
    {
        var link = Link();
        var gate = Gate();
        using var setup = new CancellationTokenSource(Short);

        await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
            link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "x"));

        link.Dispose();
        gate.SetResult();

        await Until(() => link.StuckHandshakes == 0);
    }

    // The abandoned task's later fault is observed, not left for the finalizer.
    [Fact]
    public async Task AnAbandonedHandshakesLaterFaultIsObserved()
    {
        var unobserved = new List<string>();
        void Hear(object? _, UnobservedTaskExceptionEventArgs e)
        {
            lock (unobserved) unobserved.AddRange(e.Exception.Flatten().InnerExceptions.Select(x => x.Message));
        }

        TaskScheduler.UnobservedTaskException += Hear;
        try
        {
            await Abandon();

            for (var i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); await Task.Delay(10); }

            lock (unobserved) Assert.DoesNotContain("cb411-late-fault", unobserved);
        }
        finally { TaskScheduler.UnobservedTaskException -= Hear; }

        static async Task Abandon()
        {
            using var link = Link();
            var gate = Gate();
            using var setup = new CancellationTokenSource(Short);

            await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() =>
                link.BoundedHandshakeAsync(() => gate.Task, CancellationToken.None, setup.Token, "x"));

            gate.SetException(new InvalidOperationException("cb411-late-fault"));
            await Until(() => link.StuckHandshakes == 0);
        }
    }

    // A handshake whose start blocks the calling thread synchronously (the real
    // native call) must not block the caller: the bound still fires.
    [Fact]
    public async Task ASynchronouslyBlockingStartDoesNotBlockTheCaller()
    {
        using var link = Link();
        using var release = new ManualResetEventSlim();
        using var setup = new CancellationTokenSource(Short);

        await Assert.ThrowsAsync<PeerLink.HandshakeStalled>(() => link.BoundedHandshakeAsync(
            () => { release.Wait(); return Task.CompletedTask; },
            CancellationToken.None, setup.Token, "x"));

        release.Set();
        await Until(() => link.StuckHandshakes == 0);
    }

    // --- HandshakeBlocked / the seam defaults ---------------------------------------

    // CB-547: with no seam, the handshakes are BouncyCastle's (PeerTls), not
    // SslStream's.
    [Fact]
    public void ThePeerTlsHandshakesAreTheDefaults()
    {
        var seams = new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask, KnownPeer: _ => null,
            OwnCertificate: _ => throw new InvalidOperationException());

        Func<Stream, PeerIdentity.Own, CancellationToken, Task<PeerTls.Session>> connect = PeerTls.ConnectAsync;
        Func<Stream, PeerIdentity.Own, CancellationToken, Task<PeerTls.Session>> accept = PeerTls.AcceptAsync;
        Assert.Equal(connect, seams.AsClient);
        Assert.Equal(accept, seams.AsServer);

        Func<Stream, PeerIdentity.Own, CancellationToken, Task<PeerTls.Session>> mine =
            (s, _, _) => Task.FromResult(new PeerTls.Session(s, null));
        Assert.Same(mine, (seams with { ClientHandshake = mine }).AsClient);
        Assert.Same(mine, (seams with { ServerHandshake = mine }).AsServer);
    }

    // --- closing what never became a link -------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardClosesTheStreamWhetherOrNotTheHandshakeStalled(bool stalled)
    {
        var tls = new Tracked();

        PeerLink.Discard(tls, client: null, stalled);

        await Until(() => tls.Disposed);
    }

    // Shutdown while a handshake is stuck: the stream the stuck call holds may
    // block on Dispose, and closing it must not take the caller with it.
    [Fact]
    public async Task DiscardAfterAStallDoesNotBlockOnADisposeThatBlocks()
    {
        using var release = new ManualResetEventSlim();
        var tls = new BlocksOnDispose(release);

        await Task.Run(() => PeerLink.Discard(tls, client: null, stalled: true)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(tls.Disposed);   // still blocked inside Dispose, off-thread
        release.Set();
        await Until(() => tls.Disposed);
    }

    private sealed class BlocksOnDispose(ManualResetEventSlim release) : MemoryStream
    {
        private int _disposed;
        public bool Disposed => Volatile.Read(ref _disposed) == 1;
        protected override void Dispose(bool disposing)
        {
            release.Wait();
            Volatile.Write(ref _disposed, 1);
            base.Dispose(disposing);
        }
    }

    private sealed class Tracked : MemoryStream
    {
        private int _disposed;
        public bool Disposed => Volatile.Read(ref _disposed) == 1;
        protected override void Dispose(bool disposing) { Volatile.Write(ref _disposed, 1); base.Dispose(disposing); }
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
