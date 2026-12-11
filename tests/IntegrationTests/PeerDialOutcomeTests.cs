using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Orbweaver.IntegrationTests;

// CB-551: a dial leaves behind how far it got, and the settings row reads it.
// Real loopback sockets, because the distinction is made on the wire: a port
// nobody holds refuses the TCP connect, and a port somebody holds accepts it
// and then the handshake is what fails. The handshake itself is the seam, so
// nothing here touches a keychain or depends on the TLS stack under it.
public class PeerDialOutcomeTests
{
    private static readonly Lazy<X509Certificate2> Cert = new(() =>
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=outcome", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    });

    private static PeerLink Link(Func<Task> handshake)
    {
        _ = Cert.Value; // keygen outside the dial's clock
        return new PeerLink(new PeerLink.Seams(
            Deliver: (_, _) => Task.CompletedTask,
            KnownPeer: _ => null,
            OwnCertificate: _ => Task.FromResult(Cert.Value),
            ClientHandshake: (_, _, _) => handshake()))
        { DialTimeout = TimeSpan.FromSeconds(5) };
    }

    private static (TcpListener Listener, int Port) Accepting()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            var held = new List<TcpClient>();
            try { while (true) held.Add(await listener.AcceptTcpClientAsync()); }
            catch { foreach (var c in held) c.Dispose(); }
        });
        return (listener, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // Nothing listening: the TCP connect is refused, so nothing answered.
    [Fact]
    public async Task APortNobodyHoldsIsRecordedAsNoAnswer()
    {
        using var link = Link(() => throw new InvalidOperationException("never reached"));

        Assert.False(await link.ConnectAsync("mini", "127.0.0.1", ClosedPort()));

        Assert.Equal(PeerLink.DialOutcome.NoAnswer, link.LastDial("mini"));
    }

    // The locked-keychain shape from the dialler's side: TCP accepted, TLS
    // failed. The machine is there, and the row must not say otherwise.
    [Fact]
    public async Task AHandshakeThatFailsAfterTheSocketIsUpIsRecordedAsHandshakeFailed()
    {
        using var link = Link(() => throw new AuthenticationException("handshake refused"));
        var (listener, port) = Accepting();
        try
        {
            Assert.False(await link.ConnectAsync("mini", "127.0.0.1", port));

            Assert.Equal(PeerLink.DialOutcome.HandshakeFailed, link.LastDial("mini"));
        }
        finally { listener.Stop(); }
    }

    // A handshake that completes with a certificate nobody pinned is refused
    // by us, which is still a connection that could not be completed.
    [Fact]
    public async Task AnUntrustedPinIsRecordedAsHandshakeFailed()
    {
        using var link = Link(() => Task.CompletedTask);
        var (listener, port) = Accepting();
        try
        {
            Assert.False(await link.ConnectAsync("mini", "127.0.0.1", port));

            Assert.Equal(PeerLink.DialOutcome.HandshakeFailed, link.LastDial("mini"));
        }
        finally { listener.Stop(); }
    }

    // The later outcome replaces the earlier: a machine that stopped refusing
    // TLS and went away reads as unreachable, not as still failing TLS.
    [Fact]
    public async Task TheLatestDialWins()
    {
        using var link = Link(() => throw new AuthenticationException("handshake refused"));
        var (listener, port) = Accepting();
        try
        {
            Assert.False(await link.ConnectAsync("mini", "127.0.0.1", port));
            Assert.Equal(PeerLink.DialOutcome.HandshakeFailed, link.LastDial("mini"));
        }
        finally { listener.Stop(); }

        Assert.False(await link.ConnectAsync("mini", "127.0.0.1", ClosedPort()));
        Assert.Equal(PeerLink.DialOutcome.NoAnswer, link.LastDial("mini"));
    }
}
