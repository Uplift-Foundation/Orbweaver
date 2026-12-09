using Org.BouncyCastle.Tls;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-547: the peer link's BouncyCastle TLS, over an in-memory socket pair.
//
// What is pinned here, and why each one: the signature-algorithm choice is the
// one negotiation decision that is ours; both versions really work in both
// directions; Duplex does not reproduce the deadlock BouncyCastle's own Stream
// was measured having; Dispose releases a reader or a writer blocked inside
// BouncyCastle;
// a hangup without close_notify reads as a clean end; and the token really
// ends a handshake, so the CB-411 safety net in PeerLink never counts one stuck.
// Against .NET SslStream (the 1.0.17 peer) is PeerTlsInteropTests.
public class PeerTlsTests
{
    private static readonly Lazy<PeerIdentity.Own> A = new(() => PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("tls-a")));
    private static readonly Lazy<PeerIdentity.Own> B = new(() => PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("tls-b")));

    // Hang guards only; nothing asserts on how long anything takes.
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(15);

    private static readonly ProtocolVersion[] Only12 = [ProtocolVersion.TLSv12];
    private static readonly ProtocolVersion[] Only13 = [ProtocolVersion.TLSv13];

    // --- the signature algorithm --------------------------------------------------

    private static readonly SignatureAndHashAlgorithm Pkcs1 =
        SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha256, SignatureAlgorithm.rsa);
    private static readonly SignatureAndHashAlgorithm Pss = SignatureAndHashAlgorithm.rsa_pss_rsae_sha256;
    private static readonly SignatureAndHashAlgorithm Pkcs1Sha384 =
        SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha384, SignatureAlgorithm.rsa);

    [Fact]
    public void TheSignatureAlgorithmIsPssOn13AndPkcs1On12WhenOffered()
    {
        var table = new (bool Tls13, SignatureAndHashAlgorithm[]? Offered, SignatureAndHashAlgorithm Chosen)[]
        {
            // TLS 1.3 forbids PKCS#1 v1.5 in the handshake, whatever is offered.
            (true, null, Pss),
            (true, [Pkcs1], Pss),
            (true, [Pkcs1, Pss], Pss),
            // TLS 1.2: PKCS#1 v1.5 when offered, wherever it sits in the list
            // (what macOS SslStream offers and chooses, measured).
            (false, [Pkcs1, Pss], Pkcs1),
            (false, [Pss, Pkcs1], Pkcs1),
            // ...and PSS otherwise, including a list that names neither.
            (false, [Pss], Pss),
            (false, [Pkcs1Sha384], Pss),
            (false, [], Pss),
            (false, null, Pss),
        };

        foreach (var (tls13, offered, chosen) in table)
        {
            var got = PeerTls.ChooseSignatureAlgorithm(tls13, offered);
            Assert.True(got.Hash == chosen.Hash && got.Signature == chosen.Signature,
                $"tls13={tls13} offered=[{string.Join(",", offered ?? [])}] chose {got}, expected {chosen}");
        }
    }

    // --- handshakes ----------------------------------------------------------------

    private static async Task<(PeerTls.Session Client, PeerTls.Session Server)> Handshake(
        ProtocolVersion[]? client = null, ProtocolVersion[]? server = null,
        PeerIdentity.Own? clientOwn = null, PeerIdentity.Own? serverOwn = null, int capacity = int.MaxValue)
    {
        var (a, b) = MemoryDuplex.Pair(capacity);

        var accepting = server is null
            ? PeerTls.AcceptAsync(b, serverOwn ?? B.Value, CancellationToken.None)
            : PeerTls.AcceptAsync(b, serverOwn ?? B.Value, server, CancellationToken.None);
        var dialling = client is null
            ? PeerTls.ConnectAsync(a, clientOwn ?? A.Value, CancellationToken.None)
            : PeerTls.ConnectAsync(a, clientOwn ?? A.Value, client, CancellationToken.None);

        // Both are awaited even when one fails, so neither is left blocked on
        // a transport nobody closes.
        try
        {
            return (await dialling.WaitAsync(Hang), await accepting.WaitAsync(Hang));
        }
        catch
        {
            a.Dispose();
            b.Dispose();
            _ = accepting.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            _ = dialling.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task AssertAFrameEachWay(PeerTls.Session client, PeerTls.Session server)
    {
        await PeerProtocol.WriteAsync(client.Stream, PeerProtocol.Message(PeerProtocol.Window, "to-server"));
        Assert.Equal("to-server", (await PeerProtocol.ReadAsync(server.Stream).WaitAsync(Hang))!.Id);

        await PeerProtocol.WriteAsync(server.Stream, PeerProtocol.Message(PeerProtocol.Window, "to-client"));
        Assert.Equal("to-client", (await PeerProtocol.ReadAsync(client.Stream).WaitAsync(Hang))!.Id);
    }

    // The default on both ends, with each side seeing exactly the other's
    // certificate (what PeerLink pins), and a frame each way.
    [Fact]
    public async Task TwoDefaultEndsShakeHandsAndEachSeesTheOthersCertificate()
    {
        var (client, server) = await Handshake();

        Assert.Equal(B.Value.CertificateDer, client.RemoteCertificateDer);
        Assert.Equal(A.Value.CertificateDer, server.RemoteCertificateDer);
        await AssertAFrameEachWay(client, server);
    }

    // Each default end, against a counterpart pinned to one version: so the
    // default really speaks both, in both roles. 1.3 between two new builds is
    // a path macOS never ran before, and 1.2 is what every 1.0.17 Mac speaks.
    [Theory]
    [InlineData("1.3", true)]
    [InlineData("1.3", false)]
    [InlineData("1.2", true)]
    [InlineData("1.2", false)]
    public async Task EachDefaultEndSpeaksBothVersions(string version, bool pinnedIsClient)
    {
        var pinned = version == "1.3" ? Only13 : Only12;

        var (client, server) = pinnedIsClient
            ? await Handshake(client: pinned)
            : await Handshake(server: pinned);

        Assert.Equal(B.Value.CertificateDer, client.RemoteCertificateDer);
        Assert.Equal(A.Value.CertificateDer, server.RemoteCertificateDer);
        await AssertAFrameEachWay(client, server);
    }

    // Control for the theory above: pinning a version takes effect, so a
    // pinned pair that agrees on nothing does not connect.
    [Fact]
    public async Task EndsThatShareNoVersionDoNotConnect() =>
        await Assert.ThrowsAnyAsync<IOException>(() => Handshake(client: Only12, server: Only13));

    // BouncyCastle checks that a side holds the key of the certificate it
    // presents (CertificateVerify, or the 1.2 ServerKeyExchange signature).
    // The pin is of the certificate, so this is what stops a copied
    // certificate from passing as its owner.
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "1.2")]
    [InlineData(false, "1.2")]
    public async Task ACertificatePresentedOverTheWrongKeyIsRefused(bool clientLies, string? version)
    {
        var liar = new PeerIdentity.Own(B.Value.Key, A.Value.CertificateDer, A.Value.Pin);
        var versions = version is null ? null : Only12;

        await Assert.ThrowsAnyAsync<IOException>(() => clientLies
            ? Handshake(client: versions, server: versions, clientOwn: liar)
            : Handshake(client: versions, server: versions, serverOwn: liar));
    }

    // An empty chain is refused on either side, as `cert is not null` did.
    // Driven directly: a real BouncyCastle peer cannot be made to send one in
    // the server role, and PeerTls.Client always sends one in the client role.
    [Fact]
    public void AnEmptyOrMissingCertificateIsRefusedOnEitherSide()
    {
        var client = new PeerTls.Client(A.Value, Only12);
        var server = new PeerTls.Server(A.Value, Only12);

        Assert.Equal(AlertDescription.bad_certificate,
            Assert.Throws<TlsFatalAlert>(() => client.NotifyServerCertificate(new Presented(Certificate.EmptyChain))).AlertDescription);
        Assert.Equal(AlertDescription.bad_certificate,
            Assert.Throws<TlsFatalAlert>(() => client.NotifyServerCertificate(new Presented(null))).AlertDescription);
        Assert.Equal(AlertDescription.handshake_failure,
            Assert.Throws<TlsFatalAlert>(() => server.NotifyClientCertificate(Certificate.EmptyChain)).AlertDescription);
        Assert.Equal(AlertDescription.handshake_failure,
            Assert.Throws<TlsFatalAlert>(() => server.NotifyClientCertificate(null!)).AlertDescription);

        Assert.Null(client.RemoteCertificateDer);
        Assert.Null(server.RemoteCertificateDer);
    }

    private sealed class Presented(Certificate? chain) : TlsServerCertificate
    {
        public Certificate Certificate => chain!;
        public CertificateStatus CertificateStatus => null!;
    }

    // --- cancellation ----------------------------------------------------------------

    // The token really ends a handshake (SslStream's Apple handshake ignored it,
    // CB-411), so a silent far side unwinds inside StallGrace and PeerLink's
    // safety net never counts it stuck. The far side is never read at all.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingTheTokenEndsAHandshakeAndNothingIsCountedStuck(bool dial)
    {
        var (a, _) = MemoryDuplex.Pair();
        using var link = new PeerLink(new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask, KnownPeer: _ => null,
            OwnCertificate: _ => throw new InvalidOperationException("not used")))
        { StallGrace = TimeSpan.FromSeconds(10) };
        using var setup = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var thrown = await Record.ExceptionAsync(() => link.BoundedHandshakeAsync(
            () => dial ? PeerTls.ConnectAsync(a, A.Value, setup.Token) : PeerTls.AcceptAsync(a, A.Value, setup.Token),
            CancellationToken.None, setup.Token, "0.2s").WaitAsync(Hang));

        Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.Equal(0, link.StuckHandshakes);
        if (dial) Assert.True(a.Written > 0, "the dial never sent its ClientHello, so nothing was mid-handshake");
    }

    // A transport that throws while it is being closed must not throw out of
    // whoever cancelled the token: PeerLink's own Cancel, or a CancelAfter
    // timer, where nothing would ever observe it. The handshake still ends.
    [Fact]
    public async Task ATransportThatThrowsOnCloseDoesNotThrowOutOfCancel()
    {
        var transport = new ThrowsOnClose();
        using var cts = new CancellationTokenSource();

        var dialling = PeerTls.ConnectAsync(transport, A.Value, cts.Token);
        Assert.True(transport.Wrote.Wait(Hang), "the dial never sent its ClientHello, so nothing was mid-handshake");

        Assert.Null(Record.Exception(() => cts.Cancel()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dialling.WaitAsync(Hang));
    }

    private sealed class ThrowsOnClose : Stream
    {
        private readonly ManualResetEventSlim _closed = new();
        public readonly ManualResetEventSlim Wrote = new();

        public override int Read(byte[] buffer, int offset, int count)
        {
            _closed.Wait();
            throw new IOException("closed");
        }

        public override void Write(byte[] buffer, int offset, int count) => Wrote.Set();

        protected override void Dispose(bool disposing)
        {
            _closed.Set();
            if (disposing) throw new InvalidOperationException("closing failed");
        }

        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AnAlreadyCancelledTokenStartsNothing()
    {
        var (a, _) = MemoryDuplex.Pair();
        var ran = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PeerTls.RunAsync(
            a, new CancellationToken(canceled: true), () => { ran = true; return new PeerTls.Session(a, null); }));

        Assert.False(ran);
    }

    // The token firing in the very instant the handshake finished has already
    // closed the transport, so the session is dead: reported as the
    // cancellation it was, not handed to PeerLink to adopt.
    [Fact]
    public async Task ATokenThatFiresAsTheHandshakeFinishesIsACancellation()
    {
        var (a, _) = MemoryDuplex.Pair();
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PeerTls.RunAsync(
            a, cts.Token, () => { cts.Cancel(); return new PeerTls.Session(a, null); }));

        Assert.Throws<IOException>(() => a.ReadByte()); // closed by the token
    }

    // A handshake that fails on its own keeps its own exception: only a
    // cancelled one is turned into a cancellation. And once it has returned,
    // cancelling the token later does not close the link (PeerLink cancels its
    // setup token right after adopting, on purpose).
    [Fact]
    public async Task AFailureIsItsOwnAndALaterCancelLeavesTheLinkOpen()
    {
        var (a, _) = MemoryDuplex.Pair();
        await Assert.ThrowsAsync<InvalidDataException>(() => PeerTls.RunAsync(
            a, CancellationToken.None, () => throw new InvalidDataException("not a cancellation")));

        var (c, d) = MemoryDuplex.Pair();
        using var cts = new CancellationTokenSource();
        var session = await PeerTls.RunAsync(c, cts.Token, () => new PeerTls.Session(c, null));
        cts.Cancel();

        session.Stream.WriteByte(7);
        Assert.Equal(7, d.ReadByte());
    }

    // --- the stream ----------------------------------------------------------------

    // **The deadlock that made Duplex necessary**, both halves. On
    // BouncyCastle's own Stream a WriteAsync does not start while a ReadAsync
    // is pending (the control); on Duplex it does. PeerLink's pump always has a
    // read pending, so without this no frame could ever be sent.
    [Fact]
    public async Task AWriteCompletesWhileAReadIsPending()
    {
        var (client, server) = await Handshake();

        var buffer = new byte[1];
        var pending = client.Stream.ReadAsync(buffer).AsTask();
        await Task.Delay(100);
        Assert.False(pending.IsCompleted);

        await client.Stream.WriteAsync(new byte[] { 42 }).AsTask().WaitAsync(Hang);

        var got = new byte[1];
        Assert.Equal(1, await server.Stream.ReadAsync(got).AsTask().WaitAsync(Hang));
        Assert.Equal(42, got[0]);

        await server.Stream.WriteAsync(new byte[] { 9 }).AsTask().WaitAsync(Hang);
        Assert.Equal(1, await pending.WaitAsync(Hang));
        Assert.Equal(9, buffer[0]);
    }

    [Fact]
    public async Task ControlBouncyCastlesOwnStreamDoesDeadlockThere()
    {
        var (a, b) = MemoryDuplex.Pair();
        var accepting = PeerTls.AcceptAsync(b, B.Value, CancellationToken.None);
        var protocol = new TlsClientProtocol(a);
        await Task.Run(() => protocol.Connect(new PeerTls.Client(A.Value, Only13))).WaitAsync(Hang);
        await accepting.WaitAsync(Hang);

        var pending = protocol.Stream.ReadAsync(new byte[1]).AsTask();
        await Task.Delay(100);
        var write = protocol.Stream.WriteAsync(new byte[] { 1 }).AsTask();

        Assert.NotSame(write, await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(1))));

        // Released by closing both ends; observed so nothing escapes the test.
        a.Dispose();
        b.Dispose();
        await Task.WhenAny(Task.WhenAll(pending, write), Task.Delay(Hang));
        _ = pending.Exception;
        _ = write.Exception;
    }

    // Dispose closes the socket and takes no BouncyCastle lock, so a reader
    // blocked inside BouncyCastle is released rather than holding the caller.
    [Fact]
    public async Task DisposeReleasesAReaderBlockedInside()
    {
        var (client, _) = await Handshake();

        var pending = client.Stream.ReadAsync(new byte[1]).AsTask();
        await Task.Delay(100);
        Assert.False(pending.IsCompleted);

        client.Stream.Dispose();

        Assert.Same(pending, await Task.WhenAny(pending, Task.Delay(Hang)));
        Assert.True(pending.IsFaulted);
    }

    // ...and a writer: nobody reads the far end, so a write larger than the
    // pipe blocks inside BouncyCastle's WriteApplicationData until Dispose
    // closes the socket under it.
    [Fact]
    public async Task DisposeReleasesAWriterBlockedInside()
    {
        var (client, _) = await Handshake(capacity: 64 * 1024);

        var pending = client.Stream.WriteAsync(new byte[1024 * 1024]).AsTask();
        await Task.Delay(100);
        Assert.False(pending.IsCompleted);

        client.Stream.Dispose();

        Assert.Same(pending, await Task.WhenAny(pending, Task.Delay(Hang)));
        Assert.True(pending.IsFaulted);
    }

    // The far side closing its socket without close_notify (SslStream.Dispose
    // sends none) is a clean hangup: 0 bytes, so PeerProtocol reads null and
    // PeerLink treats it as an ordinary disconnect rather than a fault.
    [Fact]
    public async Task AHangupWithoutCloseNotifyReadsAsTheEnd()
    {
        var (client, server) = await Handshake();

        server.Stream.Dispose();

        Assert.Null(await PeerProtocol.ReadAsync(client.Stream).WaitAsync(Hang));
        Assert.Equal(0, client.Stream.Read(new byte[1], 0, 1));
    }

    // Every overload PeerLink, WatchedStream or PeerProtocol could reach, and
    // the members a non-seekable stream must refuse.
    [Fact]
    public async Task EveryOverloadCarriesBytesAndSeekingIsRefused()
    {
        var (client, server) = await Handshake();
        var s = client.Stream;

        s.Write([1, 2, 3], 0, 3);
        s.Write((ReadOnlySpan<byte>)new byte[] { 4 });
        await s.WriteAsync(new byte[] { 0, 5, 0 }, 1, 1, CancellationToken.None);
        s.Flush();
        await s.FlushAsync();

        var got = new byte[5];
        var n = 0;
        while (n < 5) n += await server.Stream.ReadAsync(got, n, 5 - n, CancellationToken.None).WaitAsync(Hang);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, got);

        server.Stream.Write([6, 7], 0, 2);
        var back = new byte[2];
        n = s.Read(back, 0, 2);
        if (n < 2) n += s.Read(back.AsSpan(n));
        Assert.Equal(new byte[] { 6, 7 }, back);

        Assert.True(s.CanRead);
        Assert.True(s.CanWrite);
        Assert.False(s.CanSeek);
        Assert.Throws<NotSupportedException>(() => s.Length);
        Assert.Throws<NotSupportedException>(() => s.Position);
        Assert.Throws<NotSupportedException>(() => s.Position = 0);
        Assert.Throws<NotSupportedException>(() => s.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => s.SetLength(0));
    }

    // A token already cancelled starts no read and no write (they could not be
    // taken back once on their thread).
    [Fact]
    public async Task ACancelledTokenStartsNoReadAndNoWrite()
    {
        var (client, server) = await Handshake();
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Stream.ReadAsync(new byte[1], cancelled).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Stream.WriteAsync(new byte[] { 1 }, cancelled).AsTask());

        // Nothing was written, so the next byte the server sees is this one.
        await client.Stream.WriteAsync(new byte[] { 8 });
        var got = new byte[1];
        Assert.Equal(1, await server.Stream.ReadAsync(got).AsTask().WaitAsync(Hang));
        Assert.Equal(8, got[0]);
    }
}
