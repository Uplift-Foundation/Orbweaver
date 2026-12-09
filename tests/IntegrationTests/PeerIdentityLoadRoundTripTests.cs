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

    // The identity file as written, read independently of PeerIdentity.
    private static byte[] StoredPkcs12()
    {
        _ = PeerIdentity.OwnPin(); // makes sure the file exists
        var path = Path.Combine(OrbweaverSettings.Directory, "peer-identity.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return Convert.FromBase64String(doc.RootElement.GetProperty("pkcs12").GetString()!);
    }
}
