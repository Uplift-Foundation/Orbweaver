using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-547: the identity and the launch signature in BouncyCastle, held to what
// .NET did before.
//
// Two promises matter. Signatures must not change: every peer already deployed
// verifies the CB-357 launch signature with .NET's RSA, and PKCS#1 v1.5 is
// deterministic, so the BouncyCastle signature has to be the same bytes, not
// merely valid. A golden vector recorded from .NET pins that independently of
// whatever this machine's .NET does today. And a new identity must be the
// certificate .NET used to make: RSA-2048, self-signed, ten years, no
// extensions, with the machine's name intact however odd it is.
public class PeerIdentityKeychainFreeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // --- the signature ---------------------------------------------------------------

    [Fact]
    public void BouncyCastleSignsTheSameBytesDotNetDoes()
    {
        using var rsa = RSA.Create(2048);
        var key = PrivateKeyFactory.CreateKey(rsa.ExportPkcs8PrivateKey());
        var own = new PeerIdentity.Own(key, [1, 2, 3], "pin");

        foreach (var message in new[] { Array.Empty<byte>(), "launch"u8.ToArray(), RandomNumberGenerator.GetBytes(4096) })
        {
            var signed = PeerIdentity.Sign(own, message);

            Assert.Equal(rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), signed.Sig);
            Assert.Equal(new byte[] { 1, 2, 3 }, signed.CertificateDer);
        }
    }

    private sealed record Golden(string Pkcs12, string Message, string Signature, string Pin);

    // Recorded once from .NET 10 on macOS with the recipe PeerIdentity.Create()
    // used before CB-547, so it is also an identity of the kind every desk
    // already has on disk: its pin must come out unchanged as well.
    [Fact]
    public void AGoldenVectorFromDotNetIsReproducedExactly()
    {
        var golden = JsonSerializer.Deserialize<Golden>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "peer-sign", "golden.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        var own = PeerIdentity.OwnOf(Convert.FromBase64String(golden.Pkcs12));
        var signed = PeerIdentity.Sign(own, Convert.FromBase64String(golden.Message));

        Assert.Equal(golden.Pin, own.Pin);
        Assert.Equal(Convert.FromBase64String(golden.Signature), signed.Sig);
    }

    private static LaunchFields Fields() =>
        new("/w", "claude", "", "", "", "", RelayCrypto.Base64Url(new byte[16]),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120, "default");

    // What a receiving desk runs on it: LaunchGate.PeerSigner, .NET public-key
    // verify, unchanged since 1.0.17. Paired with a refusal of the same
    // signature for another receiver, so an accept-everything verifier fails.
    [Fact]
    public void TheReceivingDesksGateAcceptsABouncyCastleSignature()
    {
        var own = PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("signer"));
        var receiver = new string('b', 64);
        var f = Fields();

        var signed = PeerIdentity.Sign(own, LaunchGate.PeerMessage(receiver, LaunchGate.Body(f)));

        Assert.True(new LaunchGate.PeerSigner(own.Pin, receiver, signed.CertificateDer).Signed(f, signed.Sig));
        Assert.False(new LaunchGate.PeerSigner(own.Pin, new string('c', 64), signed.CertificateDer).Signed(f, signed.Sig));
    }

    // --- a new identity ------------------------------------------------------------

    // Machine names are whatever the OS says. Every one of these would break or
    // change a name built by parsing "CN=...", and the last two would be
    // rewritten by X509Name's own value converter ('#' read as hex, '\' dropped).
    [Theory]
    [InlineData("mini")]
    [InlineData("")]
    [InlineData("Someone's MacBook Pro")]
    [InlineData("a,b=c+d")]
    [InlineData("quote\"d;semi<gt>")]
    [InlineData("ünïcødé-機器")]
    [InlineData(" spaced ")]
    [InlineData("#hash")]
    [InlineData("\\slash")]
    public void ANewIdentityIsTheCertificateDotNetMadeWithTheNameIntact(string name)
    {
        var own = PeerIdentity.OwnOf(PeerIdentity.NewPkcs12(name));
        var cert = new X509CertificateParser().ReadCertificate(own.CertificateDer);

        Assert.Equal(name, Assert.Single(cert.SubjectDN.GetValueList(X509Name.CN)));
        Assert.Equal(1, cert.SubjectDN.GetOidList().Count);
        Assert.True(cert.SubjectDN.Equivalent(cert.IssuerDN));

        var publicKey = (RsaKeyParameters)cert.GetPublicKey();
        Assert.Equal(2048, publicKey.Modulus.BitLength);
        Assert.Equal(65537, publicKey.Exponent.IntValue);

        cert.Verify(publicKey); // self-signed; throws if not
        Assert.Equal("SHA-256withRSA", cert.SigAlgName);
        Assert.Equal(3, cert.Version);
        Assert.Null(cert.CertificateStructure.TbsCertificate.Extensions);

        var now = DateTime.UtcNow;
        Assert.InRange(cert.NotBefore, now.AddDays(-1).AddMinutes(-5), now.AddDays(-1).AddMinutes(5));
        Assert.InRange(cert.NotAfter, now.AddYears(10).AddMinutes(-5), now.AddYears(10).AddMinutes(5));
        Assert.True(cert.SerialNumber.SignValue > 0);

        Assert.Equal(PeerIdentity.PinOfDer(own.CertificateDer), own.Pin);

        // The key in the file is the certificate's key.
        var signed = PeerIdentity.Sign(own, [5, 6, 7]);
        var verifier = SignerUtilities.GetSigner("SHA256withRSA");
        verifier.Init(false, publicKey);
        verifier.BlockUpdate([5, 6, 7], 0, 3);
        Assert.True(verifier.VerifySignature(signed.Sig));
    }

    // First run makes an RSA-2048 key in managed code, under PeerIdentity's
    // Gate, where Peers() and PeerFor() wait for it. How long that takes on
    // each rid is written to the output (CI's trx carries it). The bound is a
    // hang guard, far above anything a person would notice once in a
    // machine's life, not a target.
    [Fact]
    public void HowLongANewIdentityTakesToMake()
    {
        var times = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.NotEmpty(PeerIdentity.NewPkcs12("timed"));
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        output.WriteLine($"NewPkcs12 on {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}: " +
                         $"median {times[2]:0} ms, max {times[4]:0} ms (runs {string.Join(", ", times.Select(t => t.ToString("0")))})");
        Assert.True(times[2] < 10_000, $"median {times[2]:0} ms");
    }

    [Fact]
    public void EveryNewIdentityHasItsOwnKey()
    {
        var a = PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("same"));
        var b = PeerIdentity.OwnOf(PeerIdentity.NewPkcs12("same"));

        Assert.NotEqual(a.Pin, b.Pin);
    }
}
