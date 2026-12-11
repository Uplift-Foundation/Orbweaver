using System.Security.Cryptography;
using System.Threading.Channels;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-551: the peer link's managed TLS, with no socket. Both ends run over an
// in-memory duplex with a small bounded buffer, so backpressure is real: a
// writer whose far reader is not reading waits, exactly as on a socket. That
// is what lets CB-322's both-ends-writing deadlock be pinned here at unit
// level, beside the loopback test that pins it on real sockets.
public class PeerTlsTests
{
    private static readonly Lazy<PeerIdentity.Own> A = new(() => PeerIdentity.OwnFrom(PeerIdentity.NewPkcs12("CN=a")));
    private static readonly Lazy<PeerIdentity.Own> B = new(() => PeerIdentity.OwnFrom(PeerIdentity.NewPkcs12("CN=b")));

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    // --- an in-memory duplex ----------------------------------------------------------

    // One end of a pair. Writes are cut into 4 KB chunks and the channel holds
    // `capacity` of them, so a writer blocks once that much is unread.
    // Disposing an end completes its outgoing half: the far end reads 0.
    internal sealed class End(ChannelReader<byte[]> input, ChannelWriter<byte[]> output) : Stream
    {
        private byte[]? _chunk;
        private int _at;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_chunk is null || _at == _chunk.Length)
            {
                if (!await input.WaitToReadAsync(ct)) return 0;
                if (!input.TryRead(out _chunk)) return 0;
                _at = 0;
            }

            var take = Math.Min(buffer.Length, _chunk.Length - _at);
            _chunk.AsSpan(_at, take).CopyTo(buffer.Span);
            _at += take;
            return take;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            for (var offset = 0; offset < buffer.Length; offset += 4096)
                await output.WriteAsync(buffer.Slice(offset, Math.Min(4096, buffer.Length - offset)).ToArray(), ct);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            output.TryComplete();
            base.Dispose(disposing);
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

    internal static (End Left, End Right) Pair(int capacity = 4)
    {
        Channel<byte[]> Make() => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        var leftToRight = Make();
        var rightToLeft = Make();
        return (new End(rightToLeft.Reader, leftToRight.Writer), new End(leftToRight.Reader, rightToLeft.Writer));
    }

    // A handshake between the two real peers, server on the left.
    private static async Task<(ManagedTlsStream Server, ManagedTlsStream Client, PeerTlsServer S, PeerTlsClient C)> Connected(int capacity = 4)
    {
        var (left, right) = Pair(capacity);
        var s = new PeerTlsServer(A.Value);
        var c = new PeerTlsClient(B.Value);

        var accept = ManagedTlsStream.AcceptAsync(left, s, CancellationToken.None);
        var connect = ManagedTlsStream.ConnectAsync(right, c, CancellationToken.None);
        await Task.WhenAll(accept, connect).WaitAsync(Bound);

        return (accept.Result, connect.Result, s, c);
    }

    private static async Task<byte[]> ReadExactly(Stream stream, int count)
    {
        var got = new byte[count];
        await stream.ReadExactlyAsync(got).AsTask().WaitAsync(Bound);
        return got;
    }

    // --- U3: the handshake --------------------------------------------------------------

    [Fact]
    public async Task BothSidesSeeTheOthersCertificateAndSpeakTls13()
    {
        var (server, client, s, c) = await Connected();
        using (server) using (client)
        {
            Assert.Equal(A.Value.Pin, PeerIdentity.PinOfDer(c.ServerDer!));
            Assert.Equal(B.Value.Pin, PeerIdentity.PinOfDer(s.ClientDer!));
            Assert.StartsWith("tls=TLS 1.3", c.Negotiated);
            Assert.StartsWith("tls=TLS 1.3", s.Negotiated);

            await client.WriteAsync("hello"u8.ToArray());
            Assert.Equal("hello"u8.ToArray(), await ReadExactly(server, 5));

            await server.WriteAsync("world"u8.ToArray());
            Assert.Equal("world"u8.ToArray(), await ReadExactly(client, 5));
        }
    }

    // What the far side pinned is what PeerLink then judges, and a known peer
    // with another pin is still refused there, unchanged.
    [Fact]
    public async Task ACapturedPinIsJudgedByTheExistingRule()
    {
        var (server, client, _, c) = await Connected();
        using (server) using (client)
        {
            var offered = PeerIdentity.PinOfDer(c.ServerDer!);

            Assert.True(PeerLink.Accepts(new PeerIdentity.Peer(A.Value.Pin, "a"), offered));
            Assert.False(PeerLink.Accepts(new PeerIdentity.Peer(B.Value.Pin, "a"), offered));
        }
    }

    // A client with no certificate gets certificate_required and no stream:
    // SslStream's ClientCertificateRequired, kept.
    [Fact]
    public async Task AClientWithNoCertificateIsRefused()
    {
        var (left, right) = Pair();

        var accept = ManagedTlsStream.AcceptAsync(left, new PeerTlsServer(A.Value), CancellationToken.None);
        var connect = ManagedTlsStream.ConnectAsync(right, new Anonymous(), CancellationToken.None);

        var refused = await Assert.ThrowsAsync<TlsFatalAlert>(() => accept.WaitAsync(Bound));
        Assert.Equal(AlertDescription.certificate_required, refused.AlertDescription);

        // The alert was sent, so the client learns why rather than seeing EOF.
        // In TLS 1.3 the client's handshake is complete once it has sent its
        // Finished, so the alert lands on its first read, not on the connect.
        var heard = await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            using var stream = await connect.WaitAsync(Bound);
            await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(Bound);
        });
        Assert.Contains("certificate_required", heard.ToString());
    }

    // A server certificate message with nothing in it is refused by the client.
    [Fact]
    public void AnEmptyServerCertificateIsRefused()
    {
        var auth = new PeerTlsClient(B.Value).GetAuthentication();

        var none = Assert.Throws<TlsFatalAlert>(() => auth.NotifyServerCertificate(null!));
        Assert.Equal(AlertDescription.bad_certificate, none.AlertDescription);
    }

    // An older Mac build is SslStream on SecureTransport, which speaks 1.2 only.
    // Both of ours must still connect to a 1.2-only far side in either role,
    // which exercises the 1.2 certificate request and the 1.2 chain shape.
    [Fact]
    public async Task OurServerAcceptsATls12OnlyClient()
    {
        var (left, right) = Pair();
        var s = new PeerTlsServer(A.Value);
        var twelve = new Tls12Client(B.Value);

        var accept = ManagedTlsStream.AcceptAsync(left, s, CancellationToken.None);
        var connect = ManagedTlsStream.ConnectAsync(right, twelve, CancellationToken.None);
        await Task.WhenAll(accept, connect).WaitAsync(Bound);

        using var server = accept.Result;
        using var client = connect.Result;

        Assert.StartsWith("tls=TLS 1.2", s.Negotiated);
        Assert.Equal(B.Value.Pin, PeerIdentity.PinOfDer(s.ClientDer!));
        Assert.Equal(A.Value.Pin, PeerIdentity.PinOfDer(twelve.ServerDer!));
    }

    [Fact]
    public async Task OurClientConnectsToATls12OnlyServer()
    {
        var (left, right) = Pair();
        var twelve = new Tls12Server(A.Value);
        var c = new PeerTlsClient(B.Value);

        var accept = ManagedTlsStream.AcceptAsync(left, twelve, CancellationToken.None);
        var connect = ManagedTlsStream.ConnectAsync(right, c, CancellationToken.None);
        await Task.WhenAll(accept, connect).WaitAsync(Bound);

        using var server = accept.Result;
        using var client = connect.Result;

        Assert.StartsWith("tls=TLS 1.2", c.Negotiated);
        Assert.Equal(A.Value.Pin, PeerIdentity.PinOfDer(c.ServerDer!));
        Assert.Equal(B.Value.Pin, PeerIdentity.PinOfDer(twelve.ClientDer!));
    }

    // --- U4: the stream ----------------------------------------------------------------

    // The reason the stall machinery could go: a far side that never speaks is
    // left by cancellation, promptly, through the handshake's own awaits.
    [Fact]
    public async Task CancellingAHandshakeAgainstASilentPeerEndsItPromptly()
    {
        var (left, _) = Pair();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ManagedTlsStream.ConnectAsync(left, new PeerTlsClient(B.Value), cancel.Token).WaitAsync(Bound));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AFarSideThatHangsUpMidHandshakeIsAnIOException()
    {
        var (left, right) = Pair();
        right.Dispose();

        var closed = await Assert.ThrowsAsync<IOException>(
            () => ManagedTlsStream.ConnectAsync(left, new PeerTlsClient(B.Value), CancellationToken.None).WaitAsync(Bound));
        Assert.Contains("during the TLS handshake", closed.Message);
    }

    [Fact]
    public async Task ALargeWriteArrivesByteForByte()
    {
        var (server, client, _, _) = await Connected();
        using (server) using (client)
        {
            var sent = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 17);

            var writing = client.WriteAsync(sent).AsTask();
            var got = await ReadExactly(server, sent.Length);
            await writing.WaitAsync(Bound);

            Assert.Equal(sent, got);
        }
    }

    // A read parked with nothing to read must not hold up a write on the same
    // stream: the link always has a reader parked.
    [Fact]
    public async Task AParkedReadDoesNotBlockAWrite()
    {
        var (server, client, _, _) = await Connected();
        using (server) using (client)
        {
            var parked = client.ReadAsync(new byte[16]).AsTask();
            await Task.Delay(50);
            Assert.False(parked.IsCompleted);

            await client.WriteAsync(new byte[] { 1, 2, 3 }).AsTask().WaitAsync(Bound);
            Assert.Equal(new byte[] { 1, 2, 3 }, await ReadExactly(server, 3));

            await server.WriteAsync(new byte[] { 9 });
            Assert.Equal(1, await parked.WaitAsync(Bound));
        }
    }

    // CB-322 at unit level: both ends write 2 MB at once over a 16 KB duplex,
    // each with a reader running. A reader that waited on its own side's write
    // gate would park behind a writer waiting on the far reader, and nothing
    // would move.
    [Fact]
    public async Task BothEndsWritingLargeFramesAtOnceDoNotDeadlock()
    {
        var (server, client, _, _) = await Connected(capacity: 4);
        using (server) using (client)
        {
            var fromServer = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
            var fromClient = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);

            var serverReads = ReadExactly(server, fromClient.Length);
            var clientReads = ReadExactly(client, fromServer.Length);

            await Task.WhenAll(
                server.WriteAsync(fromServer).AsTask(),
                client.WriteAsync(fromClient).AsTask()).WaitAsync(Bound);

            Assert.Equal(fromClient, await serverReads);
            Assert.Equal(fromServer, await clientReads);
        }
    }

    // A close_notify from the far side ends our reads with 0, and our answer
    // to it is sent without the reader waiting for it.
    [Fact]
    public async Task ACloseNotifyEndsTheReadAndIsAnswered()
    {
        var (left, right) = Pair();

        var accept = ManagedTlsStream.AcceptAsync(left, new PeerTlsServer(A.Value), CancellationToken.None);

        // The far side is BouncyCastle in blocking mode, which can send a
        // close_notify on demand; ManagedTlsStream deliberately never does.
        var far = new TlsClientProtocol(right);
        await Task.Run(() => far.Connect(new PeerTlsClient(B.Value))).WaitAsync(Bound);
        using var server = await accept.WaitAsync(Bound);

        await Task.Run(far.Close).WaitAsync(Bound);

        Assert.Equal(0, await server.ReadAsync(new byte[8]).AsTask().WaitAsync(Bound));
        Assert.Equal(0, await server.ReadAsync(new byte[8]).AsTask().WaitAsync(Bound));
    }

    [Fact]
    public async Task EndOfTheInnerStreamIsEndOfTheTlsStream()
    {
        var (server, client, _, _) = await Connected();
        using (server)
        {
            client.Dispose();
            Assert.Equal(0, await server.ReadAsync(new byte[8]).AsTask().WaitAsync(Bound));
        }
    }

    // The rest of Stream: the synchronous pair, and the parts a duplex has not.
    [Fact]
    public async Task TheSynchronousPairWorksAndTheRestOfStreamIsRefused()
    {
        var (server, client, _, _) = await Connected();
        using (server) using (client)
        {
            await Task.Run(() => client.Write(new byte[] { 4, 5 }, 0, 2)).WaitAsync(Bound);
            var got = new byte[2];
            Assert.Equal(2, await Task.Run(() => server.Read(got, 0, 2)).WaitAsync(Bound));
            Assert.Equal(new byte[] { 4, 5 }, got);

            await client.WriteAsync(new byte[] { 6 }, 0, 1, CancellationToken.None);
            Assert.Equal(1, await server.ReadAsync(got, 0, 2, CancellationToken.None));

            client.Flush();
            await client.FlushAsync();

            Assert.True(client.CanRead);
            Assert.True(client.CanWrite);
            Assert.False(client.CanSeek);
            Assert.Throws<NotSupportedException>(() => client.Length);
            Assert.Throws<NotSupportedException>(() => client.Position);
            Assert.Throws<NotSupportedException>(() => client.Position = 1);
            Assert.Throws<NotSupportedException>(() => client.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => client.SetLength(1));
        }
    }

    [Fact]
    public async Task DisposingClosesTheInnerStream()
    {
        var (left, right) = Pair();
        var accept = ManagedTlsStream.AcceptAsync(left, new PeerTlsServer(A.Value), CancellationToken.None);
        var connect = ManagedTlsStream.ConnectAsync(right, new PeerTlsClient(B.Value), CancellationToken.None);
        await Task.WhenAll(accept, connect).WaitAsync(Bound);

        accept.Result.Dispose();
        connect.Result.Dispose();

        Assert.True(left.Disposed);
        Assert.True(right.Disposed);
    }

    // --- U5: which signature -------------------------------------------------------------

    [Fact]
    public void PssIsChosenWheneverItIsOffered()
    {
        Assert.Same(PeerTls.Pss, PeerTls.SignatureFor(new[] { PeerTls.Pkcs1, PeerTls.Pss }, tls13: true));
        Assert.Same(PeerTls.Pss, PeerTls.SignatureFor(new[] { PeerTls.Pss }, tls13: false));
    }

    // SecureTransport's CertificateRequest offers no PSS: PKCS#1 is required.
    [Fact]
    public void Pkcs1IsTheFallbackBelowTls13() =>
        Assert.Same(PeerTls.Pkcs1, PeerTls.SignatureFor(new[] { PeerTls.Pkcs1 }, tls13: false));

    // TLS 1.3 forbids PKCS#1 in handshake signatures.
    [Fact]
    public void Tls13WithoutPssHasNoSignature() =>
        Assert.Null(PeerTls.SignatureFor(new[] { PeerTls.Pkcs1 }, tls13: true));

    [Fact]
    public void NothingUsableOfferedHasNoSignature() =>
        Assert.Null(PeerTls.SignatureFor(
            new[] { SignatureAndHashAlgorithm.GetInstance(Org.BouncyCastle.Tls.HashAlgorithm.sha1, SignatureAlgorithm.rsa) }, tls13: false));

    // No signature_algorithms at all means "anything", by the spec's default.
    [Fact]
    public void NoListMeansAnything() =>
        Assert.Same(PeerTls.Pss, PeerTls.SignatureFor(null, tls13: true));

    // --- stand-ins for the far side ------------------------------------------------------

    // A client that offers no certificate.
    private sealed class Anonymous() : DefaultTlsClient(new BcTlsCrypto(new SecureRandom()))
    {
        protected override ProtocolVersion[] GetSupportedVersions() => PeerTls.Versions;
        public override TlsAuthentication GetAuthentication() => new NoCredentials();

        private sealed class NoCredentials : TlsAuthentication
        {
            public void NotifyServerCertificate(TlsServerCertificate serverCertificate) { }
            public TlsCredentials? GetClientCredentials(CertificateRequest certificateRequest) => null;
        }
    }

    // A 1.2-only client, as an older Mac build's SslStream is.
    private sealed class Tls12Client(PeerIdentity.Own own) : DefaultTlsClient(new BcTlsCrypto(new SecureRandom()))
    {
        public byte[]? ServerDer;
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();
        public override TlsAuthentication GetAuthentication() => new Auth(this, own);

        private sealed class Auth(Tls12Client owner, PeerIdentity.Own own) : TlsAuthentication
        {
            public void NotifyServerCertificate(TlsServerCertificate c) => owner.ServerDer = c.Certificate.GetCertificateAt(0).GetEncoded();

            public TlsCredentials GetClientCredentials(CertificateRequest request) =>
                PeerTls.Signer(owner.m_context, own, request.SupportedSignatureAlgorithms, request.GetCertificateRequestContext());
        }
    }

    // A 1.2-only server that offers only PKCS#1, as SecureTransport does.
    private sealed class Tls12Server(PeerIdentity.Own own) : DefaultTlsServer(new BcTlsCrypto(new SecureRandom()))
    {
        public byte[]? ClientDer;
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();

        public override TlsCredentials GetCredentials() =>
            PeerTls.Signer(m_context, own, m_context.SecurityParameters.ClientSigAlgs, null);

        public override CertificateRequest GetCertificateRequest() =>
            new(new short[] { ClientCertificateType.rsa_sign }, new[] { PeerTls.Pkcs1 }, null);

        public override void NotifyClientCertificate(Certificate clientCertificate) =>
            ClientDer = clientCertificate.GetCertificateAt(0).GetEncoded();
    }
}
