using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using BcCertificateRequest = Org.BouncyCastle.Tls.CertificateRequest;

namespace Orbweaver
{
    // The peer link's TLS, done in managed code by BouncyCastle (CB-551).
    //
    // It used to be SslStream, which on macOS is SecureTransport: the private
    // key is imported into a temporary keychain and every handshake signature
    // goes through securityd. On a Mac whose login keychain is locked (the
    // mini, always, by design) both calls park on securityd with no way to
    // cancel them, and the link never came up. Nothing here asks the OS for
    // anything but sockets, so every await in a handshake is socket I/O that
    // honours its token. That is what let the CB-301/411/416/526 stall
    // machinery be deleted rather than kept.
    //
    // One path on every platform, rather than macOS only, so both CI rids test
    // the code that ships. The far side may still be an older build on
    // SslStream: a Mac one speaks TLS 1.2 only, which is why 1.2 is offered
    // and why PKCS#1 is kept as the fallback signature (SecureTransport's
    // CertificateRequest offers no PSS). PeerTlsInteropTests pins both.
    //
    // Who the far side *is* is not decided here. The handshake only collects
    // the far leaf's DER; PeerLink pins it afterwards, exactly as it did with
    // SslStream, so the trust decisions and their log lines are unchanged.
    internal static class PeerTls
    {
        internal static ProtocolVersion[] Versions => ProtocolVersion.TLSv13.DownTo(ProtocolVersion.TLSv12);

        internal static readonly int[] CipherSuites =
        {
            CipherSuite.TLS_AES_128_GCM_SHA256,
            CipherSuite.TLS_AES_256_GCM_SHA384,
            CipherSuite.TLS_CHACHA20_POLY1305_SHA256,
            CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
            CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
            CipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
        };

        internal static readonly SignatureAndHashAlgorithm Pss = SignatureAndHashAlgorithm.rsa_pss_rsae_sha256;

        internal static readonly SignatureAndHashAlgorithm Pkcs1 =
            SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha256, SignatureAlgorithm.rsa);

        // What a server asks a client to sign with: PSS first, PKCS#1 after it
        // for an SslStream client on macOS, which can only do the latter.
        internal static IList<SignatureAndHashAlgorithm> Requested => new List<SignatureAndHashAlgorithm>
        {
            SignatureAndHashAlgorithm.rsa_pss_rsae_sha256,
            SignatureAndHashAlgorithm.rsa_pss_rsae_sha384,
            SignatureAndHashAlgorithm.rsa_pss_rsae_sha512,
            SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha256, SignatureAlgorithm.rsa),
            SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha384, SignatureAlgorithm.rsa),
            SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha512, SignatureAlgorithm.rsa),
        };

        // Which signature to make, given what the far side offered. Pure.
        //
        // PSS whenever offered; PKCS#1 SHA-256 when it is not and the version
        // is below 1.3 (TLS 1.3 forbids PKCS#1 in handshake signatures); null
        // when neither fits, which the caller turns into handshake_failure.
        // A null list means the far side sent no signature_algorithms at all,
        // which is "anything" by the spec's default.
        internal static SignatureAndHashAlgorithm? SignatureFor(
            IList<SignatureAndHashAlgorithm>? offered, bool tls13)
        {
            bool Offers(SignatureAndHashAlgorithm wanted) =>
                offered is null || offered.Any(o => o.Hash == wanted.Hash && o.Signature == wanted.Signature);

            if (Offers(Pss)) return Pss;
            if (!tls13 && Offers(Pkcs1)) return Pkcs1;
            return null;
        }

        // This side's certificate and a signer over its key, for one handshake.
        internal static TlsCredentialedSigner Signer(
            TlsContext context, PeerIdentity.Own own,
            IList<SignatureAndHashAlgorithm>? offered, byte[]? requestContext)
        {
            var crypto = (BcTlsCrypto)context.Crypto;
            var tls13 = TlsUtilities.IsTlsV13(context);

            var algorithm = SignatureFor(offered, tls13)
                ?? throw new TlsFatalAlert(AlertDescription.handshake_failure);

            var leaf = crypto.CreateCertificate(own.CertificateDer);
            var chain = tls13
                ? new Certificate(requestContext ?? TlsUtilities.EmptyBytes, new[] { new CertificateEntry(leaf, null) })
                : new Certificate(new[] { leaf });

            return new BcDefaultTlsCredentialedSigner(
                new TlsCryptoParameters(context), crypto, own.Key, chain, algorithm);
        }

        internal static string Describe(TlsContext context) =>
            $"tls={context.ServerVersion} suite=0x{context.SecurityParameters.CipherSuite:X4}";
    }

    // The accepting side. Requires a client certificate, as SslStream's
    // ClientCertificateRequired did, and keeps its DER for the pin.
    internal sealed class PeerTlsServer : DefaultTlsServer
    {
        private readonly PeerIdentity.Own _own;

        internal PeerTlsServer(PeerIdentity.Own own) : base(new BcTlsCrypto(new SecureRandom())) => _own = own;

        // The far side's leaf, set once the handshake has seen it.
        internal byte[]? ClientDer { get; private set; }

        // "tls=… suite=0x…" once the handshake is done, for the connect log.
        internal string? Negotiated { get; private set; }

        protected override ProtocolVersion[] GetSupportedVersions() => PeerTls.Versions;

        protected override int[] GetSupportedCipherSuites() =>
            TlsUtilities.GetSupportedCipherSuites(Crypto, PeerTls.CipherSuites);

        // One answer for both versions. DefaultTlsServer would otherwise pick
        // a credential per key exchange and look for an RSA signer only under
        // ECDHE_RSA in 1.2; returning it here covers 1.2 and 1.3 alike.
        public override TlsCredentials GetCredentials() =>
            PeerTls.Signer(m_context, _own, m_context.SecurityParameters.ClientSigAlgs, null);

        public override BcCertificateRequest GetCertificateRequest() =>
            TlsUtilities.IsTlsV13(m_context)
                ? new BcCertificateRequest(TlsUtilities.EmptyBytes, PeerTls.Requested, null, null)
                : new BcCertificateRequest(new short[] { ClientCertificateType.rsa_sign }, PeerTls.Requested, null);

        public override void NotifyClientCertificate(Certificate clientCertificate)
        {
            if (clientCertificate is null || clientCertificate.IsEmpty)
                throw new TlsFatalAlert(AlertDescription.certificate_required);

            ClientDer = clientCertificate.GetCertificateAt(0).GetEncoded();
        }

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            Negotiated = PeerTls.Describe(m_context);
        }
    }

    // The dialling side. Sends no SNI: an SslStream server here has no
    // selection callback, and SslStream as a *client* used to refuse a
    // TargetHost that is not a valid DNS name, such as a machine name with a
    // space in it, which was a dial failure nobody had reported yet.
    internal sealed class PeerTlsClient : DefaultTlsClient
    {
        private readonly PeerIdentity.Own _own;

        internal PeerTlsClient(PeerIdentity.Own own) : base(new BcTlsCrypto(new SecureRandom())) => _own = own;

        internal byte[]? ServerDer { get; private set; }

        internal string? Negotiated { get; private set; }

        protected override ProtocolVersion[] GetSupportedVersions() => PeerTls.Versions;

        protected override int[] GetSupportedCipherSuites() =>
            TlsUtilities.GetSupportedCipherSuites(Crypto, PeerTls.CipherSuites);

        protected override IList<ServerName>? GetSniServerNames() => null;

        public override TlsAuthentication GetAuthentication() => new Authentication(this);

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            Negotiated = PeerTls.Describe(m_context);
        }

        private sealed class Authentication(PeerTlsClient owner) : TlsAuthentication
        {
            public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                var chain = serverCertificate?.Certificate;
                if (chain is null || chain.IsEmpty) throw new TlsFatalAlert(AlertDescription.bad_certificate);

                owner.ServerDer = chain.GetCertificateAt(0).GetEncoded();
            }

            public TlsCredentials GetClientCredentials(BcCertificateRequest request) =>
                PeerTls.Signer(owner.m_context, owner._own,
                    request.SupportedSignatureAlgorithms, request.GetCertificateRequestContext());
        }
    }

    // A BouncyCastle TLS connection as a Stream, over any Stream.
    //
    // Modelled on OpenClawSocket.TlsDuplexStream (non-blocking protocol, one
    // lock for the protocol object, one gate for ordered writes), with four
    // differences, each for a reason that class does not have:
    //
    //  1. **Any Stream underneath**, not a NetworkStream, so the unit suite can
    //     run it over an in-memory duplex.
    //  2. **A read never waits on the write gate.** That class awaits a drain
    //     after every inbound record; here both ends can be mid-write of a 15 MB
    //     frame at once, and a reader parked behind its own writer while the
    //     writer waits for the far reader is CB-322's deadlock again. A record
    //     that needs an answer (a key update, an alert) starts a drain without
    //     awaiting it.
    //  3. **Writes are sliced** to 64 KB of plaintext, so a 15 MB frame is not
    //     queued as 15 MB of ciphertext in memory before the first byte moves.
    //  4. **The handshake honours its token.** Every await in it is I/O on the
    //     inner stream, handed the caller's token, which is why PeerLink's
    //     DialTimeout and InboundSetupTimeout are enough on their own now.
    //
    // Dispose closes the inner stream without an awaited close_notify, as the
    // OpenClaw class does; the far side reads end of stream.
    internal sealed class ManagedTlsStream : Stream
    {
        internal const int Slice = 64 * 1024;

        private readonly Stream _inner;
        private readonly TlsProtocol _tls;

        // Guards the protocol object alone, and is never held across I/O.
        private readonly object _gate = new();

        // Orders ciphertext onto the wire. Never disposed, for the reason
        // OpenClawSocket.TlsDuplexStream gives: a drain's `finally` can run
        // after Dispose.
        private readonly SemaphoreSlim _netWrite = new(1, 1);

        private readonly byte[] _cipherIn = new byte[16 * 1024];

        private ManagedTlsStream(Stream inner, TlsProtocol tls)
        {
            _inner = inner;
            _tls = tls;
        }

        internal static async Task<ManagedTlsStream> ConnectAsync(Stream inner, TlsClient client, CancellationToken ct)
        {
            var protocol = new TlsClientProtocol();
            var stream = new ManagedTlsStream(inner, protocol);

            lock (stream._gate) protocol.Connect(client);
            await stream.HandshakeAsync(ct).ConfigureAwait(false);
            return stream;
        }

        internal static async Task<ManagedTlsStream> AcceptAsync(Stream inner, TlsServer server, CancellationToken ct)
        {
            var protocol = new TlsServerProtocol();
            var stream = new ManagedTlsStream(inner, protocol);

            lock (stream._gate) protocol.Accept(server);
            await stream.HandshakeAsync(ct).ConfigureAwait(false);
            return stream;
        }

        private async Task HandshakeAsync(CancellationToken ct)
        {
            await PumpOutAsync(ct).ConfigureAwait(false);

            while (Handshaking)
            {
                var read = await _inner.ReadAsync(_cipherIn, ct).ConfigureAwait(false);
                if (read == 0) throw new IOException("the far side closed the connection during the TLS handshake");

                try
                {
                    lock (_gate) _tls.OfferInput(_cipherIn, 0, read);
                }
                catch
                {
                    // A fatal alert is queued as output before the throw; send
                    // it, so the far side learns why rather than seeing EOF.
                    try { await PumpOutAsync(ct).ConfigureAwait(false); } catch { }
                    throw;
                }

                await PumpOutAsync(ct).ConfigureAwait(false);
            }
        }

        private bool Handshaking
        {
            get { lock (_gate) return _tls.IsHandshaking; }
        }

        // Moves whatever ciphertext the protocol has produced onto the wire,
        // holding the gate for the whole drain so records keep their order.
        private async Task PumpOutAsync(CancellationToken ct)
        {
            await _netWrite.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                while (true)
                {
                    byte[]? chunk = null;

                    lock (_gate)
                    {
                        var available = _tls.GetAvailableOutputBytes();
                        if (available > 0)
                        {
                            chunk = new byte[available];
                            _tls.ReadOutput(chunk, 0, available);
                        }
                    }

                    if (chunk is null) return;

                    await _inner.WriteAsync(chunk, ct).ConfigureAwait(false);
                    await _inner.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _netWrite.Release();
            }
        }

        // A drain the reader starts and does not wait for (difference 2). Its
        // failure is the connection failing, which the next read or write
        // reports in its own words, so it is observed and dropped here.
        private void DrainBehind() =>
            _ = PumpOutAsync(CancellationToken.None).ContinueWith(
                t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (true)
            {
                lock (_gate)
                {
                    var available = _tls.GetAvailableInputBytes();
                    if (available > 0)
                    {
                        var take = Math.Min(buffer.Length, available);
                        var plain = new byte[take];
                        _tls.ReadInput(plain, 0, take);
                        plain.CopyTo(buffer.Span);
                        return take;
                    }

                    if (_tls.IsClosed) return 0;
                }

                var read = await _inner.ReadAsync(_cipherIn, ct).ConfigureAwait(false);
                if (read == 0) return 0;

                bool answer;
                lock (_gate)
                {
                    _tls.OfferInput(_cipherIn, 0, read);
                    answer = _tls.GetAvailableOutputBytes() > 0;
                }

                if (answer) DrainBehind();
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            for (var offset = 0; offset < buffer.Length; offset += Slice)
            {
                var slice = buffer.Slice(offset, Math.Min(Slice, buffer.Length - offset)).ToArray();

                lock (_gate) _tls.WriteApplicationData(slice, 0, slice.Length);
                await PumpOutAsync(ct).ConfigureAwait(false);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        // Stream demands the synchronous pair. Nothing on the peer path calls
        // them; they exist so the type is a complete Stream.
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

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
            if (disposing)
            {
                try { _inner.Dispose(); } catch { }
            }

            base.Dispose(disposing);
        }
    }
}
