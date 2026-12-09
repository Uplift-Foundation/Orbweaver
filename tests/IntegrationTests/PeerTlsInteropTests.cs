using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;
using Xunit.Abstractions;

namespace Orbweaver.IntegrationTests;

// CB-547: this build's BouncyCastle TLS against .NET SslStream configured
// exactly as 1.0.17's PeerLink configured it, over real loopback sockets.
//
// **This is the upgrade.** Machines are upgraded one at a time, so for a while
// every new build talks to old ones, in both roles: a new Mac dials an old
// Windows box and an old mini dials a new Mac. On macOS SslStream is
// Security.framework and speaks TLS 1.2 only; on Windows it is SChannel, which
// also speaks 1.3 and which nobody has measured against BouncyCastle on a desk.
// CI runs this class on both rids, so the win-x64 leg is that measurement. The
// negotiated version and suite are written to the test output on each.
//
// Each pair is also run with the old side forced to TLS 1.2, which is every
// 1.0.17 Mac and the floor both builds share, and with this build's side
// holding each identity it can have: one .NET exported on this OS, which is
// what every machine that upgrades already holds, and one NewPkcs12 made, which
// is what a fresh install holds. And the refusals that make the
// link safe are held to here against a real far side: no client certificate,
// a certificate presented over a key that is not its own, and a certificate
// nobody paired with.
public class PeerTlsInteropTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(20);

    // The 1.0.17 side: a certificate made the way PeerIdentity.Create made it
    // then, loaded the way its DefaultLoader loaded it.
    private static readonly Lazy<X509Certificate2> Old = new(() => DotNetCert("old"));

    // This build's side, as a fresh install makes and parses it.
    private static readonly Lazy<PeerIdentity.Own> New = new(() => PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("new")));

    // This build's side on a machine that upgraded: the identity 1.0.17 wrote
    // on this OS, parsed the way the app now does.
    private static readonly Lazy<PeerIdentity.Own> Upgraded = new(() => PeerIdentity.OwnOf(Pkcs12As1017("upgraded")));

    private static PeerIdentity.Own Ours(bool upgraded) => upgraded ? Upgraded.Value : New.Value;

    // PeerIdentity.Create as 1.0.17 had it, line for line.
    private static byte[] Pkcs12As1017(string cn)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return certificate.Export(X509ContentType.Pkcs12);
    }

    private static X509Certificate2 DotNetCert(string cn) =>
        X509CertificateLoader.LoadPkcs12(Pkcs12As1017(cn), null, X509KeyStorageFlags.Exportable);

    private static SslProtocols Versions(bool only12) =>
        only12 ? SslProtocols.Tls12 : SslProtocols.Tls12 | SslProtocols.Tls13;

    // 1.0.17's options, field for field, bar the version a test forces.
    private static SslServerAuthenticationOptions OldServer(bool only12) => new()
    {
        ServerCertificate = Old.Value,
        ClientCertificateRequired = true,
        EnabledSslProtocols = Versions(only12),
        RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null
    };

    private static SslClientAuthenticationOptions OldClient(bool only12, bool withCertificate = true) => new()
    {
        TargetHost = "new",
        ClientCertificates = withCertificate ? new X509Certificate2Collection(Old.Value) : null,
        EnabledSslProtocols = Versions(only12),
        RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null
    };

    private static async Task<(TcpClient Dialler, TcpClient Accepted)> Sockets()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var dialler = new TcpClient();
            var accepting = listener.AcceptTcpClientAsync();
            await dialler.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            return (dialler, await accepting.WaitAsync(Hang));
        }
        finally { listener.Stop(); }
    }

    private static async Task FrameEachWay(Stream fresh, Stream old)
    {
        await PeerProtocol.WriteAsync(fresh, PeerProtocol.Message(PeerProtocol.Window, "new-to-old"));
        Assert.Equal("new-to-old", (await PeerProtocol.ReadAsync(old).WaitAsync(Hang))!.Id);

        await PeerProtocol.WriteAsync(old, PeerProtocol.Message(PeerProtocol.Window, "old-to-new"));
        Assert.Equal("old-to-new", (await PeerProtocol.ReadAsync(fresh).WaitAsync(Hang))!.Id);
    }

    private void Negotiated(string who, SslStream old) =>
        output.WriteLine($"{who}: {RuntimeEnvironment()} negotiated {old.SslProtocol} {old.NegotiatedCipherSuite}");

    private static string RuntimeEnvironment() =>
        $"{System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier} {Environment.OSVersion.VersionString}";

    // --- both directions ------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ANewDiallerConnectsToAnOldListener(bool only12, bool upgraded)
    {
        var ours = Ours(upgraded);
        var (dialler, accepted) = await Sockets();
        using var _d = dialler;
        using var _a = accepted;
        await using var old = new SslStream(accepted.GetStream());

        var serving = old.AuthenticateAsServerAsync(OldServer(only12));
        var session = await PeerTls.ConnectAsync(dialler.GetStream(), ours, CancellationToken.None).WaitAsync(Hang);
        await serving.WaitAsync(Hang);
        Negotiated($"old listener, only12={only12}, upgraded={upgraded}", old);

        Assert.Equal(Old.Value.RawData, session.RemoteCertificateDer);
        Assert.Equal(ours.CertificateDer, old.RemoteCertificate!.GetRawCertData());
        if (only12) Assert.Equal(SslProtocols.Tls12, old.SslProtocol);
        await FrameEachWay(session.Stream, old);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnOldDiallerConnectsToANewListener(bool only12, bool upgraded)
    {
        var ours = Ours(upgraded);
        var (dialler, accepted) = await Sockets();
        using var _d = dialler;
        using var _a = accepted;
        await using var old = new SslStream(dialler.GetStream());

        var accepting = PeerTls.AcceptAsync(accepted.GetStream(), ours, CancellationToken.None);
        await old.AuthenticateAsClientAsync(OldClient(only12)).WaitAsync(Hang);
        var session = await accepting.WaitAsync(Hang);
        Negotiated($"old dialler, only12={only12}, upgraded={upgraded}", old);

        Assert.Equal(Old.Value.RawData, session.RemoteCertificateDer);
        Assert.Equal(ours.CertificateDer, old.RemoteCertificate!.GetRawCertData());
        if (only12) Assert.Equal(SslProtocols.Tls12, old.SslProtocol);
        await FrameEachWay(session.Stream, old);
    }

    // An old peer closing its socket (SslStream.Dispose sends no close_notify)
    // is a clean hangup on a real socket too, in either role: BouncyCastle
    // answers the EOF with its own close_notify, which the OS accepts after a
    // FIN, and the read is 0 rather than an IOException. CI runs this on both
    // rids, since Windows resets a socket differently from macOS.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOldPeerHangingUpReadsAsTheEnd(bool newDials)
    {
        var (dialler, accepted) = await Sockets();
        var (ourSocket, oldSocket) = newDials ? (dialler, accepted) : (accepted, dialler);
        using var _o = ourSocket;
        var old = new SslStream(oldSocket.GetStream());

        PeerTls.Session session;
        if (newDials)
        {
            var serving = old.AuthenticateAsServerAsync(OldServer(only12: false));
            session = await PeerTls.ConnectAsync(ourSocket.GetStream(), New.Value, CancellationToken.None).WaitAsync(Hang);
            await serving.WaitAsync(Hang);
        }
        else
        {
            var accepting = PeerTls.AcceptAsync(ourSocket.GetStream(), New.Value, CancellationToken.None);
            await old.AuthenticateAsClientAsync(OldClient(only12: false)).WaitAsync(Hang);
            session = await accepting.WaitAsync(Hang);
        }

        await old.DisposeAsync();
        oldSocket.Dispose();

        Assert.Null(await PeerProtocol.ReadAsync(session.Stream).WaitAsync(Hang));
        Assert.Equal(0, session.Stream.Read(new byte[1], 0, 1));
    }

    // --- refusals -------------------------------------------------------------------

    // ClientCertificateRequired, kept: an old dialler offering no certificate
    // is refused by the new listener during the handshake.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOldDiallerWithNoCertificateIsRefused(bool only12)
    {
        var (dialler, accepted) = await Sockets();
        using var _d = dialler;
        using var _a = accepted;
        await using var old = new SslStream(dialler.GetStream());

        var accepting = PeerTls.AcceptAsync(accepted.GetStream(), New.Value, CancellationToken.None);
        var dialling = old.AuthenticateAsClientAsync(OldClient(only12, withCertificate: false));

        var refused = await Record.ExceptionAsync(() => accepting.WaitAsync(Hang));
        Assert.IsAssignableFrom<IOException>(refused); // a TLS alert, not a timeout

        dialler.Dispose();
        await Record.ExceptionAsync(() => dialling.WaitAsync(Hang)); // its own failure; observed
    }

    // A certificate copied without its key must not pass as its owner: the
    // pin is of the certificate alone. An old peer, in either role, checks the
    // new side's proof of the key and refuses it.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ACertificateOverTheWrongKeyIsRefusedByAnOldPeer(bool newDials, bool only12)
    {
        var other = PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("other"));
        var liar = New.Value with { Key = other.Key };

        var (dialler, accepted) = await Sockets();
        using var _d = dialler;
        using var _a = accepted;

        if (newDials)
        {
            await using var old = new SslStream(accepted.GetStream());
            var serving = old.AuthenticateAsServerAsync(OldServer(only12));
            var dialling = PeerTls.ConnectAsync(dialler.GetStream(), liar, CancellationToken.None);

            var refused = await Record.ExceptionAsync(() => serving.WaitAsync(Hang));
            Assert.NotNull(refused);
            Assert.IsNotType<TimeoutException>(refused);

            dialler.Dispose();
            await Record.ExceptionAsync(() => dialling.WaitAsync(Hang));
        }
        else
        {
            await using var old = new SslStream(dialler.GetStream());
            var accepting = PeerTls.AcceptAsync(accepted.GetStream(), liar, CancellationToken.None);

            var refused = await Record.ExceptionAsync(() => old.AuthenticateAsClientAsync(OldClient(only12)).WaitAsync(Hang));
            Assert.NotNull(refused);
            Assert.IsNotType<TimeoutException>(refused);

            accepted.Dispose();
            await Record.ExceptionAsync(() => accepting.WaitAsync(Hang));
        }
    }

    // The pin, end to end through PeerLink: a new desk dialling an old one
    // whose certificate it never paired with is refused after the handshake
    // with `pin-not-trusted`, and the same dial with the right pin connects
    // (the control, so a link that refused everything would fail here).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewDeskRefusesAnOldListenerItDidNotPair(bool paired)
    {
        var machine = $"cb547-old-{(paired ? "pinned" : "stranger")}-{Guid.NewGuid():N}";
        var heard = new List<(string What, string Detail)>();
        void Hear(string w, string d) { lock (heard) heard.Add((w, d)); }
        MirrorLog.Heard += Hear;

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            await using var old = new SslStream(accepted.GetStream());
            await old.AuthenticateAsServerAsync(OldServer(only12: false));
            try { await PeerProtocol.ReadAsync(old).WaitAsync(Hang); } catch { } // the hello, or the hangup
        });

        try
        {
            using var link = new PeerLink(new PeerLink.Seams(
                Deliver: (_, _) => Task.CompletedTask,
                KnownPeer: m => new PeerIdentity.Peer(
                    paired ? PeerIdentity.PinOf(Old.Value) : New.Value.Pin, m),
                OwnCertificate: _ => Task.FromResult(New.Value)));

            var connected = await link.ConnectAsync(machine, "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)
                .WaitAsync(Hang);

            Assert.Equal(paired, connected);
            lock (heard)
                Assert.Equal(!paired, heard.Any(e => e.What == "peer-refused"
                    && e.Detail == $"to={machine} pin-not-trusted"));
        }
        finally
        {
            MirrorLog.Heard -= Hear;
            listener.Stop();
            await Record.ExceptionAsync(() => serving.WaitAsync(Hang));
        }
    }
}
