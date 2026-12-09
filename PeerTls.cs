using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace Orbweaver
{
    // The peer link's TLS, in managed code (CB-547).
    //
    // **Why not SslStream.** On macOS SslStream is Security.framework, and its
    // handshake signs with the private key through SecKeyCreateSignature, which
    // goes through securityd. On 2026-12-08 four of those calls sat in securityd
    // on the Mac mini for 67 minutes behind an unrelated Keychain consent prompt,
    // with the CB-416 recycled import queued beside them, and the peer link was
    // down for the whole of it. They released within a second of a person
    // approving the prompt. Nothing in this app asked for that prompt and nothing
    // here could answer it, so the fix is to stop needing securityd at all:
    // BouncyCastle does the handshake, the key never leaves process memory, and
    // there is no keychain for anything to wait on. The same certificate and the
    // same pin as before, so nothing a machine has paired with changes.
    //
    // **What the wire looks like, and why it still talks to 1.0.17.** TLS 1.3
    // down to 1.2, exactly the versions 1.0.17's SslStream enables. Suites: the
    // three TLS 1.3 ones, then ECDHE_RSA with AES-GCM or ChaCha20 for 1.2. Every
    // CBC, DHE and RSA-key-exchange suite BouncyCastle would offer by default is
    // dropped: nothing on the other end needs them. Measured on macOS 27.2,
    // where SslStream speaks 1.2 only, in both directions with mutual
    // authentication: ECDHE-RSA AES-GCM, rsa_pkcs1_sha256, each side seeing the
    // other's exact certificate. Windows (SChannel) is measured on CI's win-x64
    // leg by PeerTlsInteropTests, not on a desk: TLS 1.3 with
    // TLS_AES_256_GCM_SHA384 in both directions, and 1.2 when the far side is
    // held to it.
    //
    // No SNI. 1.0.17 set TargetHost to the machine name, and an SslStream
    // server with one fixed certificate never reads it.
    //
    // **What is trusted is unchanged.** Neither side validates a chain, a name
    // or an expiry, exactly as before: the certificate is self-signed and is
    // believed only for hashing to the pin a person paired with. So each side
    // here does one thing with the other's certificate: refuses an empty chain
    // (as `cert is not null` did) and records the leaf's DER, which PeerLink
    // pins after the handshake exactly as it did off SslStream. BouncyCastle
    // itself checks that the peer holds that certificate's key (CertificateVerify,
    // or the ServerKeyExchange signature in 1.2). PeerTlsTests holds it to that
    // with a certificate presented over the wrong key, by either end and at
    // either version; PeerTlsInteropTests holds a 1.0.17 peer to the same in
    // both roles.
    internal static class PeerTls
    {
        // A finished handshake: the stream to talk on, and the DER of the
        // certificate the far side presented, for PeerLink to pin.
        internal sealed record Session(Stream Stream, byte[]? RemoteCertificateDer);

        // One crypto provider for the process. It holds only a SecureRandom,
        // which BouncyCastle makes safe to share between threads.
        private static readonly BcTlsCrypto Provider = new(new SecureRandom());

        private static readonly ProtocolVersion[] Versions = ProtocolVersion.TLSv13.DownTo(ProtocolVersion.TLSv12);

        private static readonly int[] Suites =
        [
            CipherSuite.TLS_AES_128_GCM_SHA256,
            CipherSuite.TLS_AES_256_GCM_SHA384,
            CipherSuite.TLS_CHACHA20_POLY1305_SHA256,
            CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
            CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
            CipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
        ];

        // Dials: this side is the TLS client and presents `own` when asked.
        internal static Task<Session> ConnectAsync(Stream transport, PeerIdentity.Own own, CancellationToken ct) =>
            ConnectAsync(transport, own, Versions, ct);

        internal static Task<Session> ConnectAsync(
            Stream transport, PeerIdentity.Own own, ProtocolVersion[] versions, CancellationToken ct) =>
            RunAsync(transport, ct, () =>
            {
                var client = new Client(own, versions);
                var protocol = new TlsClientProtocol(transport);
                protocol.Connect(client);
                return new Session(new Duplex(protocol, transport), client.RemoteCertificateDer);
            });

        // Accepts: this side is the TLS server, presents `own`, and always asks
        // for the client's certificate.
        internal static Task<Session> AcceptAsync(Stream transport, PeerIdentity.Own own, CancellationToken ct) =>
            AcceptAsync(transport, own, Versions, ct);

        internal static Task<Session> AcceptAsync(
            Stream transport, PeerIdentity.Own own, ProtocolVersion[] versions, CancellationToken ct) =>
            RunAsync(transport, ct, () =>
            {
                var server = new Server(own, versions);
                var protocol = new TlsServerProtocol(transport);
                protocol.Accept(server);
                return new Session(new Duplex(protocol, transport), server.RemoteCertificateDer);
            });

        // **The token really cancels now.** BouncyCastle's handshake is a
        // blocking read and write on the transport, so closing the transport is
        // what ends it: measured at 5 ms against a silent peer. SslStream's Apple
        // handshake ignored its token entirely (CB-411), which is why PeerLink
        // still has BoundedHandshakeAsync and its stuck counters; with this, a
        // silent peer unwinds inside StallGrace and is never counted stuck.
        //
        // On its own thread (LongRunning), because it blocks for as long as the
        // far side takes to answer, up to the caller's setup bound.
        //
        // The registration is dropped before returning, so the caller can cancel
        // its setup token after adopting the link (PeerLink does, deliberately)
        // without closing the link it just made. If the token fired in the same
        // instant the handshake finished, the transport is already closed and
        // the session is dead on arrival, so that is reported as the cancellation
        // it was rather than handed out.
        internal static async Task<Session> RunAsync(Stream transport, CancellationToken ct, Func<Session> handshake)
        {
            ct.ThrowIfCancellationRequested();

            var closed = 0;
            var registration = ct.Register(() =>
            {
                Volatile.Write(ref closed, 1);

                // Never throws out of whoever cancelled: a CancelAfter timer or
                // PeerLink's own Cancel, where nobody would observe it. A
                // transport that fails to close leaves a handshake that
                // BoundedHandshakeAsync still bounds and counts.
                try { transport.Close(); } catch (Exception) { }
            });

            try
            {
                var session = await Task.Factory.StartNew(
                    handshake, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                    .ConfigureAwait(false);

                // Waits for a callback already running, so `closed` is final.
                registration.Dispose();

                if (Volatile.Read(ref closed) == 1)
                    throw new OperationCanceledException("the tls handshake was cancelled as it finished", ct);

                return session;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ct.IsCancellationRequested)
            {
                // What closing the transport looks like from inside BouncyCastle:
                // an IOException or ObjectDisposedException mid-read. The
                // caller asked for this, so it gets the cancellation it asked for.
                throw new OperationCanceledException("the tls handshake was cancelled", ex, ct);
            }
            finally
            {
                registration.Dispose();
            }
        }

        // Our signature algorithm for a handshake. Pure, because it is the one
        // negotiation decision that is ours rather than BouncyCastle's.
        //
        // TLS 1.3 forbids PKCS#1 v1.5 in handshake signatures, so it is PSS.
        // TLS 1.2 prefers PKCS#1 v1.5, which is what macOS SslStream was measured
        // offering and choosing, and falls back to PSS (RSAE: an ordinary RSA
        // key, no PSS-specific certificate) for a peer that only offers that.
        internal static SignatureAndHashAlgorithm ChooseSignatureAlgorithm(
            bool tls13, IList<SignatureAndHashAlgorithm>? peerAlgs)
        {
            if (!tls13 && peerAlgs is not null
                && peerAlgs.Any(a => a.Hash == Pkcs1Sha256.Hash && a.Signature == Pkcs1Sha256.Signature))
                return Pkcs1Sha256;

            return SignatureAndHashAlgorithm.rsa_pss_rsae_sha256;
        }

        private static readonly SignatureAndHashAlgorithm Pkcs1Sha256 =
            SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha256, SignatureAlgorithm.rsa);

        // `own` as TLS credentials for this handshake. TLS 1.3 carries the
        // certificate in an entry with a request context (empty for a server);
        // 1.2 carries a bare chain.
        private static TlsCredentialedSigner Signer(
            TlsContext context, PeerIdentity.Own own, IList<SignatureAndHashAlgorithm>? peerAlgs, byte[] requestContext)
        {
            var tls13 = TlsUtilities.IsTlsV13(context);
            var certificate = Provider.CreateCertificate(own.CertificateDer);
            var chain = tls13
                ? new Certificate(requestContext, [new CertificateEntry(certificate, null)])
                : new Certificate([certificate]);

            return new BcDefaultTlsCredentialedSigner(
                new TlsCryptoParameters(context), Provider, own.Key, chain,
                ChooseSignatureAlgorithm(tls13, peerAlgs));
        }

        // The leaf of what the far side presented. An empty chain is refused,
        // which is what `cert is not null` did for SslStream.
        private static byte[] LeafOf(Certificate? chain, short alert) =>
            chain is null || chain.IsEmpty
                ? throw new TlsFatalAlert(alert)
                : chain.GetCertificateAt(0).GetEncoded();

        internal sealed class Client(PeerIdentity.Own own, ProtocolVersion[] versions)
            : DefaultTlsClient(Provider), TlsAuthentication
        {
            internal byte[]? RemoteCertificateDer { get; private set; }

            protected override ProtocolVersion[] GetSupportedVersions() => versions;

            protected override int[] GetSupportedCipherSuites() => TlsUtilities.GetSupportedCipherSuites(Provider, Suites);

            // A clean hangup without close_notify reads as end of stream, as it
            // did on SslStream, so PeerProtocol still sees an ordinary disconnect.
            public override bool RequiresCloseNotify() => false;

            public override TlsAuthentication GetAuthentication() => this;

            public void NotifyServerCertificate(TlsServerCertificate serverCertificate) =>
                RemoteCertificateDer = LeafOf(serverCertificate.Certificate, AlertDescription.bad_certificate);

            public TlsCredentials GetClientCredentials(CertificateRequest request) =>
                Signer(m_context, own, request.SupportedSignatureAlgorithms, request.GetCertificateRequestContext());
        }

        internal sealed class Server(PeerIdentity.Own own, ProtocolVersion[] versions) : DefaultTlsServer(Provider)
        {
            internal byte[]? RemoteCertificateDer { get; private set; }

            protected override ProtocolVersion[] GetSupportedVersions() => versions;

            protected override int[] GetSupportedCipherSuites() => TlsUtilities.GetSupportedCipherSuites(Provider, Suites);

            public override bool RequiresCloseNotify() => false;

            public override TlsCredentials GetCredentials() =>
                Signer(m_context, own, m_context.SecurityParameters.ClientSigAlgs, TlsUtilities.EmptyBytes);

            // Always asked for, as ClientCertificateRequired did. No CA names:
            // there is no CA. 1.2 also says which key types it takes.
            public override CertificateRequest GetCertificateRequest()
            {
                var algorithms = TlsUtilities.GetDefaultSupportedSignatureAlgorithms(m_context);

                return TlsUtilities.IsTlsV13(m_context)
                    ? new CertificateRequest(TlsUtilities.EmptyBytes, algorithms, null, null)
                    : new CertificateRequest(
                        [ClientCertificateType.rsa_sign, ClientCertificateType.ecdsa_sign], algorithms, null);
            }

            public override void NotifyClientCertificate(Certificate clientCertificate) =>
                RemoteCertificateDer = LeafOf(clientCertificate, AlertDescription.handshake_failure);
        }

        // The established connection, as a Stream PeerLink can read and write
        // at the same time.
        //
        // **BouncyCastle's own Stream deadlocks under PeerLink, measured.** It
        // overrides only the synchronous Read and Write, so every async call
        // falls through to base Stream's async-over-sync, which serialises all
        // of them on one semaphore: a WriteAsync never starts while the pump's
        // ReadAsync is pending, and the pump is always pending. BouncyCastle's
        // synchronous Read and Write on two threads were measured fine. So every
        // async overload here runs the synchronous call on its own thread
        // (LongRunning: a read blocks until the far side sends, which may be
        // minutes) and never reaches the base implementation.
        //
        // **Dispose closes the socket and nothing else.** No close_notify and no
        // BouncyCastle lock: a reader blocked inside BouncyCastle holds its read
        // side, and a writer stuck on a full send buffer holds its write side,
        // so anything that waited on either could hang the caller. Closing the
        // transport fails them both at once (measured at 1 ms for a blocked
        // read). SslStream.Dispose sent no close_notify either.
        internal sealed class Duplex(TlsProtocol protocol, Stream transport) : Stream
        {
            public override int Read(byte[] buffer, int offset, int count) =>
                protocol.ReadApplicationData(buffer, offset, count);

            public override int Read(Span<byte> buffer) => protocol.ReadApplicationData(buffer);

            public override void Write(byte[] buffer, int offset, int count) =>
                protocol.WriteApplicationData(buffer, offset, count);

            public override void Write(ReadOnlySpan<byte> buffer) => protocol.WriteApplicationData(buffer);

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
                ct.IsCancellationRequested
                    ? ValueTask.FromCanceled<int>(ct)
                    : new(Blocking(() => Read(buffer.Span)));

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
                ct.IsCancellationRequested
                    ? ValueTask.FromCanceled(ct)
                    : new(Blocking(() =>
                    {
                        Write(buffer.Span);
                        return 0;
                    }));

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

            private static Task<T> Blocking<T>(Func<T> call) =>
                Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // BouncyCastle writes each record straight to the transport.
            public override void Flush() => transport.Flush();

            public override Task FlushAsync(CancellationToken ct) => transport.FlushAsync(ct);

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) transport.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
