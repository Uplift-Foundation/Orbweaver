using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Orbweaver.IntegrationTests;

// CB-551: the managed TLS against the platform's own, over real loopback
// sockets, on both CI rids.
//
// SslStream lives only here now, as the stand-in for an older build of this
// app: during a rollout one machine has the new build and the other does not,
// and the two must still pair and talk in both directions. On macOS SslStream
// is SecureTransport and speaks TLS 1.2 only; on Windows it is SChannel and
// prefers 1.3. So each rid exercises a different half of the interop matrix,
// which is the point of running it on both.
public class PeerTlsInteropTests
{
    private static X509Certificate2 NewCert(string cn)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    // The new build's identity, and the older build's certificate.
    private static readonly Lazy<PeerIdentity.Own> New = new(() => PeerIdentity.OwnFrom(PeerIdentity.NewPkcs12("CN=new-build")));
    private static readonly Lazy<X509Certificate2> Old = new(() => NewCert("old-build"));
    private static readonly Lazy<X509Certificate2> Other = new(() => NewCert("someone-else"));

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private static string OldPin => PeerIdentity.PinOf(Old.Value);

    private static PeerLink NewBuild(string trustedPin, List<PeerProtocol.PeerMessage>? got = null) =>
        new(new PeerLink.Seams(
            Deliver: (_, m) => { if (got is not null) lock (got) got.Add(m); return Task.CompletedTask; },
            KnownPeer: machine => new PeerIdentity.Peer(trustedPin, machine),
            Own: () => New.Value));

    // --- T1: the new build accepts, the old build dials ---------------------------------

    private static async Task OldBuildDialsNewBuild(SslProtocols protocols)
    {
        _ = New.Value;
        using var link = NewBuild(OldPin);
        var named = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.PeerConnected += m => named.TrySetResult(m);
        link.Listen(0);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, link.BoundPort).WaitAsync(Bound);
        await using var tls = new SslStream(tcp.GetStream());

        string? serverPin = null;
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "new-build",
            ClientCertificates = new X509Certificate2Collection(Old.Value),
            EnabledSslProtocols = protocols,
            RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                serverPin = cert is null ? null : PeerIdentity.PinOfDer(cert.GetRawCertData());
                return cert is not null;
            }
        }).WaitAsync(Bound);

        // Both pins are the ones each side holds.
        Assert.Equal(New.Value.Pin, serverPin);

        await PeerProtocol.WriteAsync(tls, PeerProtocol.Message(PeerProtocol.Hello, PeerProtocol.NewId(), name: "old-mac"));

        // The new build judged the old build's certificate against the pin it
        // trusts, accepted the hello and named the connection.
        Assert.Equal("old-mac", await named.Task.WaitAsync(Bound));
        Assert.True(link.IsConnected("old-mac"));

        var answer = await PeerProtocol.ReadAsync(tls, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(PeerProtocol.Ok, answer!.Type);
    }

    [Fact]
    public Task AnOlderBuildDiallingTheNewOneConnects() =>
        OldBuildDialsNewBuild(SslProtocols.Tls12 | SslProtocols.Tls13);

    // --- T2: the old build accepts, the new build dials ---------------------------------

    private static async Task NewBuildDialsOldBuild(SslProtocols protocols)
    {
        _ = New.Value;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        string? clientPin = null;
        var helloSeen = new TaskCompletionSource<PeerProtocol.PeerMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var endSeen = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var oldBuild = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            await using var tls = new SslStream(tcp.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = Old.Value,
                ClientCertificateRequired = true,
                EnabledSslProtocols = protocols,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    clientPin = cert is null ? null : PeerIdentity.PinOfDer(cert.GetRawCertData());
                    return cert is not null;
                }
            });

            helloSeen.TrySetResult(await PeerProtocol.ReadAsync(tls, CancellationToken.None));

            // The new build closes without close_notify; the old one reads
            // end of stream rather than hanging (or throws, which is a close too).
            try { endSeen.TrySetResult(await tls.ReadAsync(new byte[1])); }
            catch (IOException) { endSeen.TrySetResult(0); }
        });

        try
        {
            using (var link = NewBuild(OldPin))
            {
                Assert.True(await link.ConnectAsync("old-mac", "127.0.0.1", port).WaitAsync(Bound));

                var hello = await helloSeen.Task.WaitAsync(Bound);
                Assert.Equal(PeerProtocol.Hello, hello!.Type);
                Assert.Equal(New.Value.Pin, clientPin);
            }

            Assert.Equal(0, await endSeen.Task.WaitAsync(Bound));
            await oldBuild.WaitAsync(Bound);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public Task TheNewBuildDiallingAnOlderOneConnects() =>
        NewBuildDialsOldBuild(SslProtocols.Tls12 | SslProtocols.Tls13);

    // --- T3: SChannel at TLS 1.3 only, with RSA-PSS client auth -------------------------
    //
    // Windows only. macOS SslStream cannot speak 1.3 at all, so there it is not
    // a case. This is the interop the architect could not measure from the
    // MacBook; CI's win-x64 leg is where it is answered.

    [Fact]
    public async Task OnWindowsAnOlderBuildAtTls13OnlyDialsTheNewOne()
    {
        if (!OperatingSystem.IsWindows()) return;
        await OldBuildDialsNewBuild(SslProtocols.Tls13);
    }

    [Fact]
    public async Task OnWindowsTheNewBuildDialsAnOlderOneAtTls13Only()
    {
        if (!OperatingSystem.IsWindows()) return;
        await NewBuildDialsOldBuild(SslProtocols.Tls13);
    }

    // --- T4: the negative control, both directions ---------------------------------------
    //
    // The same setup with the pin each side trusts changed to someone else's.
    // If T1 and T2 passed because nothing was being checked, these would pass
    // the handshake and connect too.

    [Fact]
    public async Task TheNewBuildRefusesAnOlderBuildWhosePinItDoesNotKnow()
    {
        _ = New.Value;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var oldBuild = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            await using var tls = new SslStream(tcp.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = Old.Value,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null
            });
            try { await tls.ReadAsync(new byte[1]); } catch (IOException) { }
        });

        var heard = new List<(string What, string Detail)>();
        void H(string w, string d) { lock (heard) heard.Add((w, d)); }
        MirrorLog.Heard += H;

        try
        {
            using var link = NewBuild(PeerIdentity.PinOf(Other.Value));

            Assert.False(await link.ConnectAsync("old-mac-t4", "127.0.0.1", port).WaitAsync(Bound));
            Assert.False(link.IsConnected("old-mac-t4"));
            lock (heard) Assert.Contains(heard, e => e.What == "peer-refused" && e.Detail == "to=old-mac-t4 pin-not-trusted");

            await oldBuild.WaitAsync(Bound);
        }
        finally { MirrorLog.Heard -= H; listener.Stop(); }
    }

    [Fact]
    public async Task AnOlderBuildWhosePinTheNewBuildDoesNotKnowIsNotNamed()
    {
        _ = New.Value;
        using var link = NewBuild(PeerIdentity.PinOf(Other.Value));
        link.Listen(0);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, link.BoundPort).WaitAsync(Bound);
        await using var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "new-build",
            ClientCertificates = new X509Certificate2Collection(Old.Value),
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null
        }).WaitAsync(Bound);

        await PeerProtocol.WriteAsync(tls, PeerProtocol.Message(PeerProtocol.Hello, PeerProtocol.NewId(), name: "old-mac-t4b"));

        PeerProtocol.PeerMessage? answer = null;
        try { answer = await PeerProtocol.ReadAsync(tls, CancellationToken.None).WaitAsync(Bound); }
        catch (IOException) { }

        Assert.True(answer is null || answer.Type == PeerProtocol.Err, $"expected a refusal, got {answer?.Type}");
        Assert.False(link.IsConnected("old-mac-t4b"));
    }
}
