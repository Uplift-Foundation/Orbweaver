using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Orbweaver.IntegrationTests;

// CB-301 against the real loader and a real identity file.
//
// The unit tests stand a fake loader in for the PKCS#12 parse. What they cannot
// show is that the real load still hands the handshake a key it can use, and
// that the pin is still the pin of that certificate as .NET reads it — which
// is how every paired machine, 1.0.17 included, computes it. If the two ever
// disagreed, every paired machine would refuse this one as an interception.
//
// "Settings" because PeerIdentity reads and writes under ORBWEAVER_SETTINGS_DIR,
// beside PeerMirrorEndToEndTests which seeds pins in the same file.
[Collection("Settings")]
public class PeerIdentityLoadRoundTripTests
{
    [Fact]
    public async Task TheRealLoadGivesAUsableCertificateWithThePinWeAnnounce()
    {
        PeerIdentity.ForgetForTests();

        var own = await PeerIdentity.CertificateAsync(TimeSpan.FromSeconds(30));

        Assert.True(own.Key.IsPrivate, "the handshake needs the private key to offer this certificate");
        Assert.Equal(own.Pin, PeerIdentity.OwnPin());

        // Loaded once: the handshake path gets the very same instance.
        Assert.Same(own, await PeerIdentity.HandshakeCertificateAsync(CancellationToken.None));

        // And it is the identity on disk, not one made up per process: read
        // again from the same file, the pin is unchanged.
        var pin = PeerIdentity.OwnPin();
        PeerIdentity.ForgetForTests();

        Assert.Equal(pin, PeerIdentity.OwnPin());
        Assert.Equal(pin, (await PeerIdentity.CertificateAsync(TimeSpan.FromSeconds(30))).Pin);
    }

    // The pin never waits on the shared load, asserted against the real
    // identity file with a loader that fails the test if anything calls it.
    // The expected pin is .NET's own reading of the same file, which is also
    // the downgrade path: a build before CB-547 loading what this one wrote.
    // That no keychain is touched at all is PeerNoKeychainTests.
    [Fact]
    public void TakingThePinFromTheRealIdentityNeverImportsAKey()
    {
        PeerIdentity.ForgetForTests();
        var expected = PeerIdentity.PinOf(
            X509CertificateLoader.LoadPkcs12(StoredPkcs12(), null, X509KeyStorageFlags.Exportable));

        var calls = 0;
        using (PeerIdentity.UseLoaderForTests(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("the pin must not import a key");
        }))
        {
            for (var i = 0; i < 20; i++)
            {
                PeerIdentity.ForgetForTests();
                Assert.Equal(expected, PeerIdentity.OwnPin());
            }
        }

        Assert.Equal(0, calls);
    }

    // The upgrade path, on both rids, stated on its own so a failure names it:
    // every machine that upgrades holds a PKCS#12 that .NET exported on its own
    // OS (CNG on Windows, Security.framework on macOS), and until CB-547 the app
    // only ever read the certificate out of it. Now the key bag is read too,
    // by BouncyCastle, and must sign what .NET verifies against that
    // certificate. The recipe is 1.0.17's PeerIdentity.Create, line for line.
    [Fact]
    public void AKeyFromAPkcs12DotNetExportedOnThisOsSignsWhatDotNetVerifies()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=upgraded", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

        var own = PeerIdentity.OwnOf(certificate.Export(X509ContentType.Pkcs12));

        Assert.True(own.Key.IsPrivate);
        Assert.Equal(certificate.RawData, own.CertificateDer);

        var message = "upgrade"u8.ToArray();
        var signature = PeerIdentity.Sign(own, message).Sig;
        using var publicKey = certificate.GetRSAPublicKey()!;
        Assert.True(publicKey.VerifyData(message, signature,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1));

        // The control: the same signature over another message is refused.
        Assert.False(publicKey.VerifyData("upgradf"u8.ToArray(), signature,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1));
    }

    // The downgrade path, on both rids: an identity this build writes
    // (BouncyCastle's PKCS#12) loads in .NET the way 1.0.17's DefaultLoader
    // loaded it, as the same certificate with the same pin, and .NET signs with
    // its key exactly as this build does. So a machine that goes back to an
    // older build keeps its identity and its pairings.
    [Fact]
    public void AnIdentityThisBuildWritesLoadsInDotNetForADowngrade()
    {
        var pkcs12 = PeerIdentity.NewPkcs12("downgrade, with a comma");
        var own = PeerIdentity.OwnOf(pkcs12);

        using var loaded = X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.Exportable);

        Assert.True(loaded.HasPrivateKey);
        Assert.Equal(own.CertificateDer, loaded.RawData);
        Assert.Equal(own.Pin, PeerIdentity.PinOf(loaded));
        Assert.Equal("downgrade, with a comma", loaded.GetNameInfo(X509NameType.SimpleName, forIssuer: false));

        using var key = loaded.GetRSAPrivateKey()!;
        var message = "downgrade"u8.ToArray();
        Assert.Equal(
            key.SignData(message, System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1),
            PeerIdentity.Sign(own, message).Sig);
    }

    // The identity file as written, read independently of PeerIdentity.
    private static byte[] StoredPkcs12()
    {
        _ = PeerIdentity.OwnPin(); // makes sure the file exists
        var path = Path.Combine(OrbweaverSettings.Directory, "peer-identity.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return Convert.FromBase64String(doc.RootElement.GetProperty("pkcs12").GetString()!);
    }
}
