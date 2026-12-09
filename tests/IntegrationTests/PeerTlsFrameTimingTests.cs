using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;
using Xunit.Abstractions;

namespace Orbweaver.IntegrationTests;

// CB-547: how long one large frame takes over BouncyCastle's managed TLS and
// the Duplex stream, against what develop's SslStream took on the same machine.
//
// A measurement to quote in the PR, not a gate: wall-clock numbers depend on
// the machine and on whatever else is running, so this returns at once unless
// ORBWEAVER_TLS_TIMING=1. Each frame is sent one way over loopback and timed
// from the first write to the last byte read:
//
// - 6 KB, a small frame, where what dominates is the fixed cost per frame:
//   Duplex starts a thread for every read and write it hands to BouncyCastle;
// - 512 KB, about the largest transcript window measured on the mini (524KB,
//   per the comment on PeerProtocol.MaxMessageBytes), which is the real case;
// - 1 MB, and 16 MB (half that ceiling), where the cipher itself dominates.
//
// Each connection first carries enough frames for the JIT to finish optimising
// BouncyCastle's cipher (a cold process runs it unoptimised, which roughly
// triples a 512 KB frame), then the median of seven is printed.
//
//   ORBWEAVER_TLS_TIMING=1 dotnet test tests/IntegrationTests \
//     --filter "FullyQualifiedName~PeerTlsFrameTimingTests" --logger "console;verbosity=detailed"
public class PeerTlsFrameTimingTests(ITestOutputHelper output)
{
    private static readonly int[] FrameChars = [6 * 1024, 512 * 1024, 1024 * 1024, 16 * 1024 * 1024];

    private static X509Certificate2 DotNetCert(string cn)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private static async Task<(TcpClient, TcpClient)> Sockets()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var dialler = new TcpClient();
            var accepting = listener.AcceptTcpClientAsync();
            await dialler.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            return (dialler, await accepting);
        }
        finally { listener.Stop(); }
    }

    private static async Task<(Stream Sender, Stream Receiver, string What)> Develop()
    {
        var a = DotNetCert("develop-a");
        var b = DotNetCert("develop-b");
        var (d, s) = await Sockets();
        var server = new SslStream(s.GetStream());
        var client = new SslStream(d.GetStream());
        var serving = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = b, ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = (_, c, _, _) => c is not null
        });
        await client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "develop-b", ClientCertificates = new X509Certificate2Collection(a),
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = (_, c, _, _) => c is not null
        });
        await serving;
        return (client, server, $"develop SslStream<->SslStream {client.SslProtocol} {client.NegotiatedCipherSuite}");
    }

    private static async Task<(Stream Sender, Stream Receiver, string What)> Fresh()
    {
        var a = PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("new-a"));
        var b = PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("new-b"));
        var (d, s) = await Sockets();
        var accepting = PeerTls.AcceptAsync(s.GetStream(), b, CancellationToken.None);
        var client = await PeerTls.ConnectAsync(d.GetStream(), a, CancellationToken.None);
        var server = await accepting;
        return (client.Stream, server.Stream, "new PeerTls<->PeerTls (version not read; both ends offer 1.3)");
    }

    private static async Task<(Stream Sender, Stream Receiver, string What)> Mixed()
    {
        var a = PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("new-a"));
        var b = DotNetCert("old-b");
        var (d, s) = await Sockets();
        var server = new SslStream(s.GetStream());
        var serving = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = b, ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = (_, c, _, _) => c is not null
        });
        var client = await PeerTls.ConnectAsync(d.GetStream(), a, CancellationToken.None);
        await serving;
        return (client.Stream, server, $"new PeerTls -> old SslStream {server.SslProtocol} {server.NegotiatedCipherSuite}");
    }

    private static async Task<double> OneFrameMs(Stream sender, Stream receiver, PeerProtocol.PeerMessage frame)
    {
        var watch = Stopwatch.StartNew();
        var reading = PeerProtocol.ReadAsync(receiver);
        await PeerProtocol.WriteAsync(sender, frame);
        var got = await reading;
        watch.Stop();
        Assert.Equal(frame.Id, got!.Id);
        return watch.Elapsed.TotalMilliseconds;
    }

    [Fact]
    public async Task OneLargeFrameOverEachTransport()
    {
        if (Environment.GetEnvironmentVariable("ORBWEAVER_TLS_TIMING") != "1") return;

        output.WriteLine(System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier);
        foreach (var chars in FrameChars)
        {
            var frame = PeerProtocol.Message(PeerProtocol.Window, "big",
                body: PeerProtocol.BodyOf(new string('x', chars)));
            output.WriteLine($"frame: {PeerProtocol.Encode(frame).Length:N0} bytes on the wire before TLS");

            foreach (var make in new Func<Task<(Stream, Stream, string)>>[] { Develop, Fresh, Mixed })
            {
                var (sender, receiver, what) = await make();
                for (var i = 0; i < (chars <= 1024 * 1024 ? 40 : 4); i++) await OneFrameMs(sender, receiver, frame);

                var runs = new List<double>();
                for (var i = 0; i < 7; i++) runs.Add(await OneFrameMs(sender, receiver, frame));
                runs.Sort();

                output.WriteLine($"  {what}: median {runs[3]:0.00} ms (runs {string.Join(", ", runs.Select(r => r.ToString("0.00")))})");
                sender.Dispose();
                receiver.Dispose();
            }
        }
    }
}
