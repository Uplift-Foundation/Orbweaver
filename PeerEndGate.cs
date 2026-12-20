using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Orbweaver
{
    // CB-437: whether an `end` was really signed by the paired desk the link
    // names, for this desk.
    //
    // The same trust as LaunchGate.PeerSigner and PeerTrustAnswer: the
    // certificate is believed only because it hashes to the pin paired for
    // that machine, and then only its public key is used, RSA PKCS#1 v1.5 over
    // SHA-256. What differs is the message (PeerEndContract.Message), whose
    // own domain keeps a launch or trust-answer signature from the same key
    // from ever verifying as an end. This authenticates the asker; it is not a
    // setting, and there is no switch behind it.
    internal static class PeerEndGate
    {
        internal static bool Verify(string pinnedPin, string ownPin, byte[] certDer, PeerEndContract.Fields f, string sig)
        {
            if (RelayCrypto.FromBase64Url(f.Nonce) is not { Length: AnswerGate.NonceLength }) return false;
            if (RelayCrypto.FromBase64Url(sig) is not { Length: > 0 } raw || ownPin.Length == 0) return false;
            if (!PeerIdentity.Trusts(pinnedPin.Length == 0 ? null : new PeerIdentity.Peer(pinnedPin, ""),
                    PeerIdentity.PinOfDer(certDer))) return false;
            try
            {
                using var cert = X509CertificateLoader.LoadCertificate(certDer);
                using var key = cert.GetRSAPublicKey();
                return key is not null && key.VerifyData(PeerEndContract.Message(ownPin, f), raw,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
    }
}
