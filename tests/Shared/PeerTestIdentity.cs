using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;

namespace Orbweaver;

// CB-547: a test's .NET certificate as the PeerIdentity.Own the app now signs
// and handshakes with.
//
// The launch and peer suites build their fixtures as X509Certificate2, because
// the far side of half of them is a real SslStream (the "1.0.17 peer"), and they
// read pins and RawData off them. The app side no longer takes one: its key is
// a BouncyCastle key parsed out of PKCS#12. So the fixture is exported to
// PKCS#12 and read back through PeerIdentity.OwnOf, the same parse the app's
// own identity goes through, once per certificate. A certificate with no
// private key fails that parse with the app's own CryptographicException.
internal static class PeerTestIdentity
{
    private static readonly ConditionalWeakTable<X509Certificate2, PeerIdentity.Own> Owns = new();

    internal static PeerIdentity.Own Own(X509Certificate2 certificate) =>
        Owns.GetValue(certificate, c => PeerIdentity.OwnOf(c.Export(X509ContentType.Pkcs12)));

    // What PeerIdentity.Sign(X509Certificate2, ...) used to be, for the suites
    // that sign as a fixture certificate.
    internal static PeerIdentity.Signature Sign(X509Certificate2 certificate, byte[] message) =>
        PeerIdentity.Sign(Own(certificate), message);
}
