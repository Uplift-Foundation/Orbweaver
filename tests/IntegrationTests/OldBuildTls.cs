using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Orbweaver.TestSupport;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using BcCertificateRequest = Org.BouncyCastle.Tls.CertificateRequest;

namespace Orbweaver.IntegrationTests;

// CB-559: the older build of this app, as the far end of a peer link's TLS.
//
// Before CB-551 the peer link was SslStream. During a rollout one machine has
// the new build and the other does not, so the tests stand an SslStream end in
// front of the new build's managed TLS and check they still pair and talk.
//
// On Windows that is still SslStream, because SChannel there takes a key from
// a PKCS#12 without a keychain. On macOS SslStream with a client or server
// certificate is the problem: SecureTransport needs the private key in a
// keychain, so the PKCS#12 import and the handshake's signature both go
// through securityd, and a few hundred of them in one `coverage.sh` run
// crashed it five times on 13 Dec. So there the older build is a BouncyCastle
// end constrained to what SecureTransport offers: TLS 1.2 only, and PKCS#1
// signatures only (PeerTls.Pkcs1, never PSS). Same sockets, same certificates,
// same frames, same assertions. What a Mac run no longer exercises is Apple's
// own TLS implementation talking to ours, and that is not reachable without
// the keychain; it was only ever the older build's, and PeerTlsTests pins the
// wire shape it has.
internal static class OldBuildTls
{
    internal sealed record End(Stream Stream, byte[]? RemoteDer);

    private static readonly ConcurrentDictionary<TestCert, X509Certificate2> Imported = new();

    // Windows only: the certificate with its key, for SslStream.
    private static X509Certificate2 ForSslStream(TestCert identity) =>
        Imported.GetOrAdd(identity, c => X509CertificateLoader.LoadPkcs12(c.Pkcs12, null, X509KeyStorageFlags.Exportable));

    // The older build dials. `acceptServer` is handed the server's certificate
    // DER, as RemoteCertificateValidationCallback was; false refuses.
    internal static async Task<End> DialAsync(
        TcpClient tcp, TestCert identity, string targetHost, SslProtocols protocols,
        Func<byte[]?, bool> acceptServer, TimeSpan bound)
    {
        if (OperatingSystem.IsMacOS())
        {
            var client = new Tls12Client(identity.Own, acceptServer);
            var stream = await ManagedTlsStream.ConnectAsync(tcp.GetStream(), client, CancellationToken.None).WaitAsync(bound);
            return new End(stream, client.ServerDer);
        }

        var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = targetHost,
            ClientCertificates = new X509Certificate2Collection(ForSslStream(identity)),
            EnabledSslProtocols = protocols,
            RemoteCertificateValidationCallback = (_, cert, _, _) => acceptServer(cert?.GetRawCertData())
        }).WaitAsync(bound);
        return new End(tls, tls.RemoteCertificate?.GetRawCertData());
    }

    // The older build accepts, and requires the dialler's certificate.
    // `acceptClient` is handed its DER; false refuses.
    internal static async Task<End> AcceptAsync(
        TcpClient tcp, TestCert identity, SslProtocols protocols, Func<byte[]?, bool> acceptClient)
    {
        if (OperatingSystem.IsMacOS())
        {
            var server = new Tls12Server(identity.Own, acceptClient);
            var stream = await ManagedTlsStream.AcceptAsync(tcp.GetStream(), server, CancellationToken.None);
            return new End(stream, server.ClientDer);
        }

        var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = ForSslStream(identity),
            ClientCertificateRequired = true,
            EnabledSslProtocols = protocols,
            RemoteCertificateValidationCallback = (_, cert, _, _) => acceptClient(cert?.GetRawCertData())
        });
        return new End(tls, tls.RemoteCertificate?.GetRawCertData());
    }

    // A 1.2-only client that signs PKCS#1, as SecureTransport does.
    private sealed class Tls12Client(PeerIdentity.Own own, Func<byte[]?, bool> accept)
        : DefaultTlsClient(new BcTlsCrypto(new SecureRandom()))
    {
        internal byte[]? ServerDer;

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();

        public override TlsAuthentication GetAuthentication() => new Auth(this, own, accept);

        private sealed class Auth(Tls12Client owner, PeerIdentity.Own own, Func<byte[]?, bool> accept) : TlsAuthentication
        {
            public void NotifyServerCertificate(TlsServerCertificate c)
            {
                owner.ServerDer = c.Certificate.GetCertificateAt(0).GetEncoded();
                if (!accept(owner.ServerDer)) throw new TlsFatalAlert(AlertDescription.bad_certificate);
            }

            public TlsCredentials GetClientCredentials(BcCertificateRequest request) =>
                PeerTls.Signer(owner.m_context, own, request.SupportedSignatureAlgorithms, request.GetCertificateRequestContext());
        }
    }

    // A 1.2-only server that requires a client certificate and offers only PKCS#1.
    private sealed class Tls12Server(PeerIdentity.Own own, Func<byte[]?, bool> accept)
        : DefaultTlsServer(new BcTlsCrypto(new SecureRandom()))
    {
        internal byte[]? ClientDer;

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();

        public override TlsCredentials GetCredentials() =>
            PeerTls.Signer(m_context, own, m_context.SecurityParameters.ClientSigAlgs, null);

        public override BcCertificateRequest GetCertificateRequest() =>
            new(new short[] { ClientCertificateType.rsa_sign }, new[] { PeerTls.Pkcs1 }, null);

        public override void NotifyClientCertificate(Certificate clientCertificate)
        {
            if (clientCertificate.IsEmpty) throw new TlsFatalAlert(AlertDescription.certificate_required);
            ClientDer = clientCertificate.GetCertificateAt(0).GetEncoded();
            if (!accept(ClientDer)) throw new TlsFatalAlert(AlertDescription.bad_certificate);
        }
    }
}
