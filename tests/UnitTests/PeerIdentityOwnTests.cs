using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-551: this machine's peer identity is parsed by BouncyCastle into a key
// and a certificate DER, and signs with that key, so no OS key store is ever
// asked for anything. What has to hold is that nothing about the identity
// changes for the far side: the same DER, the same pin, the same signature.
//
// Replaces PeerIdentityLoadTests, whose stuck, shared, recycled and swapped
// loaders all modelled a keychain import that no longer happens. The four
// parse cases it had are kept here.
public sealed class PeerIdentityOwnTests
{
    private static X509Certificate2 Made(string cn)
    {
        using var key = RSA.Create(2048);
        using var made = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private static readonly Lazy<X509Certificate2> First = new(() => Made("first"));
    private static readonly Lazy<X509Certificate2> Second = new(() => Made("second"));

    // --- U1: the parse -----------------------------------------------------------

    [Fact]
    public void AnIdentityParsesToItsKeyItsCertificateAndItsPin()
    {
        var own = PeerIdentity.OwnFrom(First.Value.Export(X509ContentType.Pkcs12));

        Assert.True(own.Key.IsPrivate);
        Assert.Equal(First.Value.RawData, own.CertificateDer);
        Assert.Equal(PeerIdentity.PinOf(First.Value), own.Pin);
    }

    // The parse the pin relies on, against the .NET recipe older builds used.
    [Fact]
    public void TheDerReadFromAPkcs12IsTheCertificatesRawData() =>
        Assert.Equal(First.Value.RawData, PeerIdentity.CertificateDerOf(First.Value.Export(X509ContentType.Pkcs12)));

    // A PKCS#12 holding only a certificate has no identity in it; it is
    // refused rather than pinned by whatever certificate happens to be inside.
    [Fact]
    public void APkcs12WithNoPrivateKeyIsRefused()
    {
        using var publicOnly = X509CertificateLoader.LoadCertificate(First.Value.RawData);
        var blob = publicOnly.Export(X509ContentType.Pkcs12);

        Assert.Throws<CryptographicException>(() => PeerIdentity.CertificateDerOf(blob));
        Assert.Throws<CryptographicException>(() => PeerIdentity.OwnFrom(blob));
    }

    [Fact]
    public void GarbageIsNotAPkcs12()
    {
        Assert.ThrowsAny<Exception>(() => PeerIdentity.CertificateDerOf([1, 2, 3, 4]));
        Assert.ThrowsAny<Exception>(() => PeerIdentity.OwnFrom([1, 2, 3, 4]));
    }

    // --- U2: the signature ---------------------------------------------------------

    // PKCS#1 v1.5 is deterministic, so the strongest check there is: the
    // managed key signs exactly what the .NET key signs for the same message.
    [Fact]
    public void TheManagedSignatureIsByteForByteTheOneDotNetMakes()
    {
        var own = PeerIdentity.OwnFrom(First.Value.Export(X509ContentType.Pkcs12));
        var message = RandomNumberGenerator.GetBytes(300);

        var managed = PeerIdentity.Sign(own, message);

        Assert.Equal(PeerIdentity.Sign(First.Value, message).Sig, managed.Sig);
        Assert.Equal(First.Value.RawData, managed.CertificateDer);
    }

    [Fact]
    public void AFlippedMessageByteIsRefused()
    {
        var own = PeerIdentity.OwnFrom(First.Value.Export(X509ContentType.Pkcs12));
        var message = RandomNumberGenerator.GetBytes(64);
        var signed = PeerIdentity.Sign(own, message);

        using var key = First.Value.GetRSAPublicKey()!;
        Assert.True(key.VerifyData(message, signed.Sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        message[0] ^= 1;
        Assert.False(key.VerifyData(message, signed.Sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Fact]
    public void ASignatureFromAnotherIdentityDoesNotVerifyUnderThisOne()
    {
        var other = PeerIdentity.OwnFrom(Second.Value.Export(X509ContentType.Pkcs12));
        var message = RandomNumberGenerator.GetBytes(64);

        using var key = First.Value.GetRSAPublicKey()!;
        Assert.False(key.VerifyData(message, PeerIdentity.Sign(other, message).Sig,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    // The X509 overload, kept for tests and as the reference above, still
    // refuses a certificate with no private key.
    [Fact]
    public void SigningWithAPublicOnlyCertificateIsRefused()
    {
        using var publicOnly = X509CertificateLoader.LoadCertificate(First.Value.RawData);
        Assert.Throws<CryptographicException>(() => PeerIdentity.Sign(publicOnly, [1]));
    }
}

// The process-wide identity: parsed once, logged once, forgotten on request.
// In the Settings collection because it reads and writes PeerIdentity's
// statics and the identity file under ORBWEAVER_SETTINGS_DIR, as other
// suites there do.
[Collection("Settings")]
public sealed class PeerIdentityOwnIdentityTests : IDisposable
{
    public PeerIdentityOwnIdentityTests() => PeerIdentity.ForgetForTests();
    public void Dispose() => PeerIdentity.ForgetForTests();

    [Fact]
    public async Task TheIdentityIsParsedOnceAndItsPinIsTheAnnouncedPin()
    {
        var heard = new List<(string What, string Detail)>();
        void H(string w, string d) { lock (heard) heard.Add((w, d)); }
        MirrorLog.Heard += H;
        try
        {
            var parsed = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(PeerIdentity.OwnIdentity)));

            Assert.All(parsed, p => Assert.Same(parsed[0], p));
            Assert.Equal(PeerIdentity.OwnPin(), parsed[0].Pin);
            lock (heard) Assert.Single(heard, e => e.What == "peer-identity-loaded");
        }
        finally { MirrorLog.Heard -= H; }
    }

    [Fact]
    public async Task SignAsyncSignsWithTheProcessIdentity()
    {
        var message = RandomNumberGenerator.GetBytes(32);

        var signed = await PeerIdentity.SignAsync(message);

        Assert.Equal(PeerIdentity.OwnIdentity().CertificateDer, signed.CertificateDer);
        Assert.Equal(PeerIdentity.Sign(PeerIdentity.OwnIdentity(), message).Sig, signed.Sig);
    }

    [Fact]
    public async Task WarmingParsesTheIdentityOffTheCaller()
    {
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void H(string w, string _) { if (w == "peer-identity-loaded") loaded.TrySetResult(); }
        MirrorLog.Heard += H;
        try
        {
            PeerIdentity.Warm();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { MirrorLog.Heard -= H; }
    }

    // A failed parse is logged by Warm rather than lost in a discarded task.
    // The stored file is replaced with one whose PKCS#12 has no key entry.
    [Fact]
    public async Task AWarmUpThatFailsIsLogged()
    {
        _ = PeerIdentity.OwnPin(); // the file exists
        var path = Path.Combine(OrbweaverSettings.Directory, "peer-identity.json");
        var original = File.ReadAllText(path);

        try
        {
            using var key = RSA.Create(2048);
            using var made = new CertificateRequest("CN=nokey", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            using var publicOnly = X509CertificateLoader.LoadCertificate(made.RawData);
            var broken = System.Text.Json.Nodes.JsonNode.Parse(original)!;
            broken["pkcs12"] = Convert.ToBase64String(publicOnly.Export(X509ContentType.Pkcs12));
            File.WriteAllText(path, broken.ToJsonString());
            PeerIdentity.ForgetForTests();

            var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void H(string w, string d) { if (w == "peer-identity-load-failed") failed.TrySetResult(d); }
            MirrorLog.Heard += H;
            try
            {
                PeerIdentity.Warm();
                Assert.Contains("CryptographicException", await failed.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            finally { MirrorLog.Heard -= H; }
        }
        finally
        {
            File.WriteAllText(path, original);
            PeerIdentity.ForgetForTests();
        }
    }
}
