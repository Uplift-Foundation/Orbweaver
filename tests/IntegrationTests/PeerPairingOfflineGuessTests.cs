using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Orbweaver.IntegrationTests;

// CB-346, round 1: what a party that takes part in one pairing exchange learns
// about the pairing code.
//
// The proofs of PR #428 keep the code off the wire, but a proof is a keyed hash
// of values the other party also holds (both nonces, both pins). Whoever sits
// at the dialling end of one exchange, without knowing the code, is handed the
// accepting side's proof, and with it can test a guess without talking to
// anybody again. How long the search takes is then only the size of the code
// space, so a six-digit code falls in a moment.
//
// This runs a real exchange between a real listening PeerLink and an
// interceptor that does not know the code, keeps the transcript, and searches
// the code space offline against it. The control beside it is a legitimate
// pairing between two real PeerLinks, so a gate that refused everything would
// not pass the negative case.
[Collection("Settings")]
public class PeerPairingOfflineGuessTests
{
    private static X509Certificate2 NewCert(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(
            made.Export(X509ContentType.Pkcs12), password: null, X509KeyStorageFlags.Exportable);
    }

    private static readonly Lazy<X509Certificate2> ServerCert = new(() => NewCert("accepting"));
    private static readonly Lazy<X509Certificate2> InterceptorCert = new(() => NewCert("interceptor"));

    private static PeerLink Link(X509Certificate2 cert, List<PeerProtocol.PeerMessage>? got = null) =>
        new(new PeerLink.Seams(
            Deliver: (_, message) => { if (got is not null) lock (got) got.Add(message); return Task.CompletedTask; },
            KnownPeer: _ => null,
            OwnCertificate: _ => Task.FromResult(PeerTestIdentity.Own(cert))));

    // Everything the interceptor holds after dialling: both nonces, both pins and
    // the accepting side's proof. All of it was sent to it, none of it needed
    // the code.
    private sealed record Transcript(string ClientNonce, string ServerNonce, string ServerPin, string ClientPin, string Proof);

    private static async Task<Transcript> InterceptAsync(int port)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(10));
        using var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "accepting",
            ClientCertificates = new X509Certificate2Collection(InterceptorCert.Value),
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null
        }).WaitAsync(TimeSpan.FromSeconds(10));

        var serverPin = PeerIdentity.PinOf(X509CertificateLoader.LoadCertificate(tls.RemoteCertificate!.GetRawCertData()));
        var clientNonce = PeerIdentity.NewNonce();

        await PeerProtocol.WriteAsync(tls, PeerProtocol.Message(
            PeerProtocol.Hello, PeerProtocol.NewId(), name: "interceptor", nonce: clientNonce));

        var answer = await PeerProtocol.ReadAsync(tls).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(answer);
        Assert.Equal(PeerProtocol.Ok, answer!.Type);
        Assert.False(string.IsNullOrEmpty(answer.Proof), "the accepting side sent no proof");

        return new Transcript(
            clientNonce, answer.Nonce!, serverPin, PeerIdentity.PinOf(InterceptorCert.Value), answer.Proof!);
    }

    // The offline search: every six-digit code, tried against the transcript
    // alone, with no further exchange.
    private static string? SearchDigits(Transcript t)
    {
        for (var i = 0; i < 1_000_000; i++)
        {
            var guess = i.ToString("D6");
            if (PeerIdentity.PairingProof(guess, PeerIdentity.ServerRole,
                    t.ClientNonce, t.ServerNonce, t.ServerPin, t.ClientPin) == t.Proof)
                return guess;
        }

        return null;
    }

    // How many codes there are, from what the generator actually makes: the
    // distinct symbols over many codes, to the power of the length. A guess
    // budget is only out of reach if this is large.
    private static double CodeSpaceBits()
    {
        var codes = Enumerable.Range(0, 400)
            .Select(_ => new string(PeerIdentity.NewPairingCode().Where(char.IsLetterOrDigit).ToArray()))
            .ToList();

        var symbols = codes.SelectMany(c => c).Distinct().Count();
        return codes.Min(c => c.Length) * Math.Log2(symbols);
    }

    [Fact]
    public async Task AnInterceptorThatDoesNotKnowTheCodeCannotRecoverItOffline()
    {
        using var server = Link(ServerCert.Value);
        var code = server.OpenForPairing();
        server.Listen(0);

        var transcript = await InterceptAsync(server.BoundPort);

        // The transcript must not hold the code in the clear either.
        Assert.DoesNotContain(code, transcript.Proof + transcript.ServerNonce + transcript.ClientNonce);

        // Negative control: on a six-digit code this search recovers it.
        var recovered = SearchDigits(transcript);
        Assert.True(recovered is null,
            $"an offline search over six-digit codes recovered the pairing code from one exchange ({recovered})");

        // And the space it would have to search instead is out of reach.
        Assert.True(CodeSpaceBits() >= 64, $"the code space is only 2^{CodeSpaceBits():0.#}");
    }

    private static async Task InScratchAsync(Func<Task> body)
    {
        var previous = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
        var scratch = Path.Combine(Path.GetTempPath(), "cb-pair-" + Guid.NewGuid());
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", scratch);
        PeerIdentity.ForgetForTests();

        try { await body(); }
        finally
        {
            Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", previous);
            PeerIdentity.ForgetForTests();
            try { Directory.Delete(scratch, recursive: true); } catch { }
        }
    }

    [Fact]
    public Task ALegitimatePairingStillCompletes() => InScratchAsync(async () =>
    {
        var onServer = new List<PeerProtocol.PeerMessage>();
        using var server = Link(ServerCert.Value, onServer);
        using var client = Link(InterceptorCert.Value);
        var code = server.OpenForPairing();
        server.Listen(0);

        var announced = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PeerConnected += m => announced.TrySetResult(m);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.True(await client.ConnectAsync("accepting", "127.0.0.1", server.BoundPort, cts.Token, pairingCode: code));
        Assert.Equal("accepting", await announced.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    });

    [Fact]
    public Task AWrongCodeIsNotConfirmed() => InScratchAsync(async () =>
    {
        using var server = Link(ServerCert.Value);
        using var client = Link(InterceptorCert.Value);
        server.OpenForPairing();
        server.Listen(0);

        var announced = false;
        client.PeerConnected += _ => announced = true;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAsync("accepting", "127.0.0.1", server.BoundPort, cts.Token, pairingCode: "ZZZZ-ZZZZ-ZZZZ-ZZZZ");
        await Task.Delay(500);

        Assert.False(announced);
        Assert.False(client.IsConnected("accepting"));
    });
}
