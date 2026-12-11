using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;

namespace Orbweaver.IntegrationTests;

// CB-551: PeerLink takes this machine's identity as a parsed PeerIdentity.Own,
// while the tests that stand in an older build hold an X509Certificate2 for
// SslStream. This makes the one from the other, from the same PKCS#12, so a
// test's two sides really are the same key and the same pin.
internal static class TestOwn
{
    private static readonly ConditionalWeakTable<X509Certificate2, PeerIdentity.Own> Cache = new();

    internal static PeerIdentity.Own Of(X509Certificate2 certificate) =>
        Cache.GetValue(certificate, c => PeerIdentity.OwnFrom(c.Export(X509ContentType.Pkcs12)));
}
