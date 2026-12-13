using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Orbweaver.TestSupport;

// CB-559: a certificate-and-key for a test, made without touching the OS key
// store.
//
// On macOS three .NET calls are keychain operations: CertificateRequest
// .CreateSelfSigned, X509CertificateLoader.LoadPkcs12 and CopyWithPrivateKey.
// Each makes a temporary keychain under $TMPDIR and asks securityd to manage
// it, and a few hundred of those in one `coverage.sh` run crashed securityd
// five times on 13 Dec, which locked the login keychain and signed iMessage
// out. (A certificate loaded from public bytes alone, and RSA.Create with
// SignData, are not keychain operations; measured on the Mac mini.)
//
// So a test never builds a key-bearing X509Certificate2. It makes one of these,
// which is the same PKCS#12 production writes (PeerIdentity.NewPkcs12, by
// BouncyCastle), parsed the way production parses it (PeerIdentity.OwnFrom).
// What a test used to read off the X509Certificate2 is here: the DER, the pin,
// the PKCS#12, a public-only X509Certificate2 for anything that only reads the
// certificate, and an RSA key (a plain in-memory one, built from the managed
// parameters) for the one reference signer that wants a .NET key.
//
// Parsing is CPU only, so a TestCert is cheap enough to make per test; a
// static Lazy is still the habit for the ones several tests share.
internal sealed class TestCert
{
    private readonly Lazy<X509Certificate2> _public;

    private TestCert(string commonName, byte[] pkcs12)
    {
        CommonName = commonName;
        Pkcs12 = pkcs12;
        Own = PeerIdentity.OwnFrom(pkcs12);
        _public = new Lazy<X509Certificate2>(() => X509CertificateLoader.LoadCertificate(Own.CertificateDer));
    }

    internal static TestCert Make(string commonName) =>
        new(commonName, PeerIdentity.NewPkcs12($"CN={commonName}"));

    internal string CommonName { get; }

    // The same bytes a stored identity holds.
    internal byte[] Pkcs12 { get; }

    // The parsed identity PeerLink, PeerTls and the launch signer take.
    internal PeerIdentity.Own Own { get; }

    internal byte[] Der => Own.CertificateDer;

    internal string Pin => Own.Pin;

    // The certificate alone: no key, so no key store is involved in holding it.
    internal X509Certificate2 Public => _public.Value;

    // A .NET RSA key with the same private key. RSA.Create + ImportParameters
    // is an in-memory SecKey on macOS and creates no keychain.
    internal RSA NewKey()
    {
        var rsa = RSA.Create();
        rsa.ImportParameters(DotNetUtilities.ToRSAParameters((RsaPrivateCrtKeyParameters)Own.Key));
        return rsa;
    }

    // A PKCS#12 with a certificate and no private key, which PeerIdentity
    // refuses as a stored identity. Built by BouncyCastle for the same reason.
    internal static byte[] PublicOnlyPkcs12(TestCert from)
    {
        var certificate = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(from.Der);
        var store = new Org.BouncyCastle.Pkcs.Pkcs12StoreBuilder().Build();
        store.SetCertificateEntry("peer", new Org.BouncyCastle.Pkcs.X509CertificateEntry(certificate));

        using var output = new MemoryStream();
        store.Save(output, Array.Empty<char>(), new SecureRandom());
        return output.ToArray();
    }

    // A self-signed certificate over a P-256 key: a pinned certificate that
    // has no RSA key in it. Only the DER, since nothing signs with it.
    internal static byte[] EcCertificateDer(string commonName)
    {
        var random = new SecureRandom();
        var generator = new Org.BouncyCastle.Crypto.Generators.ECKeyPairGenerator();
        generator.Init(new Org.BouncyCastle.Crypto.Parameters.ECKeyGenerationParameters(
            Org.BouncyCastle.Asn1.X9.X9ObjectIdentifiers.Prime256v1, random));
        var pair = generator.GenerateKeyPair();

        var name = new Org.BouncyCastle.Asn1.X509.X509Name($"CN={commonName}");
        var now = DateTime.UtcNow;
        var builder = new Org.BouncyCastle.X509.X509V3CertificateGenerator();
        builder.SetSerialNumber(Org.BouncyCastle.Math.BigInteger.ProbablePrime(120, random));
        builder.SetIssuerDN(name);
        builder.SetSubjectDN(name);
        builder.SetNotBefore(now.AddDays(-1));
        builder.SetNotAfter(now.AddYears(1));
        builder.SetPublicKey(pair.Public);

        return builder.Generate(
            new Org.BouncyCastle.Crypto.Operators.Asn1SignatureFactory("SHA256WITHECDSA", pair.Private, random)).GetEncoded();
    }
}
