using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbweaver
{
    // This machine's identity to another copy of this app, and its memory of the
    // ones it has been paired with.
    //
    // Three things, and each answers a different question:
    //
    //  * **A self-signed certificate** — "is this connection private?" Both ends
    //    of a peer link are this app, so there is no certificate authority in the
    //    picture and nothing to buy. TLS is here for confidentiality and
    //    integrity, not for a name.
    //
    //  * **A SHA-256 pin of that certificate** — "is this the machine I paired
    //    with?" Identity is the fingerprint, exactly as OpenClawSocket already
    //    treats the gateway's self-signed cert, and for the same reason: a
    //    generated certificate has no meaningful subject to validate. Trust on
    //    first use, remembered from then on, and a *change* is refused rather
    //    than shrugged at, because that is the one shape an interception takes.
    //
    //  * **A pairing code** — "did a person agree to this?" Shown on the far
    //    machine and typed on this one, once. Without it, anything that can
    //    reach the port could ask for a transcript.
    //
    // The private key never leaves this file and the file never leaves this
    // machine, which is the same promise OpenClawIdentity makes about its
    // keypair — and this deliberately mirrors that file's layout so there is one
    // shape to learn rather than two.
    internal static class PeerIdentity
    {
        // Alongside settings.json rather than in the temp directory. An identity
        // that vanished on reboot would ask the user to re-pair every machine
        // every time, which is the one part of this that cannot be automatic.
        private static string Path_ =>
            System.IO.Path.Combine(OrbweaverSettings.Directory, SecretFiles.PeerIdentity);

        private static readonly object Gate = new();
        private static Stored? _cached;

        // The certificate is stored as PKCS#12 rather than a keypair. It used to
        // be handed to SslStream, which wanted that shape; since CB-551 it is
        // parsed by BouncyCastle instead (OwnFrom), and the format stays so an
        // identity written by any build is read by every other, in both
        // directions.
        internal sealed record Stored(
            [property: JsonPropertyName("pkcs12")] string Pkcs12Base64,
            [property: JsonPropertyName("peers")] Dictionary<string, Peer> Peers);

        // A machine we have paired with. `Pin` is the identity; `Machine` is only
        // ever shown to a person.
        internal sealed record Peer(
            [property: JsonPropertyName("pin")] string Pin,
            [property: JsonPropertyName("machine")] string Machine,
            [property: JsonPropertyName("address")] string? Address = null);

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        // --- this machine --------------------------------------------------------

        // **Parsed once, by BouncyCastle, with no OS key store anywhere (CB-551).**
        //
        // This used to be an X509Certificate2 loaded with LoadPkcs12 and handed
        // to SslStream. On macOS both of those are keychain operations: the
        // import moves the key into a temporary keychain, and SslStream's TLS
        // signature asks securityd to sign with it. On the Mac mini, whose
        // login keychain is always locked, a one-second `sample` of the
        // installed app caught both parked in mach_msg to securityd
        // (`X509MoveToKeychain`, and `SSLHandshake → SecKeyCreateSignature`),
        // and the peer link never came up. CB-301, 411, 416 and 526 bounded,
        // capped and recycled those stalls; none could remove them, because any
        // key securityd holds can stall.
        //
        // So the key is never handed to the OS. The PKCS#12 is parsed here,
        // in managed code, into the private key parameters and the
        // certificate's DER, and the peer link's TLS (PeerTls) and the
        // launch signature (Sign) both use those directly. Parsing is CPU
        // only, ~100–300 ms cold, so it is cached and needs no timeout.
        internal sealed record Own(
            Org.BouncyCastle.Crypto.AsymmetricKeyParameter Key, byte[] CertificateDer, string Pin);

        private static Own? _own;

        // The key entry of a PKCS#12: its private key and its certificate's
        // DER. Pure, so the parse is testable on any blob. Refuses a PKCS#12
        // with no key entry rather than returning a half identity.
        internal static Own OwnFrom(byte[] pkcs12)
        {
            var store = new Org.BouncyCastle.Pkcs.Pkcs12StoreBuilder().Build();

            using (var stream = new MemoryStream(pkcs12))
                store.Load(stream, Array.Empty<char>());

            foreach (var alias in store.Aliases)
            {
                if (!store.IsKeyEntry(alias)) continue;

                var der = store.GetCertificate(alias).Certificate.GetEncoded();
                return new Own(store.GetKey(alias).Key, der, PinOfDer(der));
            }

            throw new CryptographicException("the stored identity has no certificate with a private key");
        }

        // This machine's identity, parsed on first use and kept for the life of
        // the process. Under its own lock rather than Gate, so a parse never
        // holds up Peers() or PeerFor().
        private static readonly object OwnGate = new();

        internal static Own OwnIdentity()
        {
            if (Volatile.Read(ref _own) is { } own) return own;

            lock (OwnGate)
            {
                if (_own is not null) return _own;

                var started = System.Diagnostics.Stopwatch.StartNew();
                own = OwnFrom(StoredPkcs12());
                MirrorLog.Say("peer-identity-loaded", $"ms={started.ElapsedMilliseconds}");

                Volatile.Write(ref _own, own);
                return own;
            }
        }

        // Parses the identity at launch, off the caller's thread, so the first
        // handshake finds it ready and `peer-identity-loaded` lands in the
        // mirror log beside `peer-listening`. A failure is logged here and
        // surfaces again at the first handshake, which logs its own.
        internal static void Warm() =>
            _ = Task.Run(OwnIdentity).ContinueWith(
                t => MirrorLog.SayOnce("peer-identity-load-failed",
                    $"{t.Exception!.GetBaseException().GetType().Name}: {t.Exception.GetBaseException().Message}"),
                TaskContinuationOptions.OnlyOnFaulted);

        // The stored PKCS#12, creating the identity on first use. File I/O and
        // (once ever) RSA keygen under Gate; neither touches a key store.
        private static byte[] StoredPkcs12()
        {
            lock (Gate)
            {
                _cached ??= Load() ?? Create();
                return Convert.FromBase64String(_cached.Pkcs12Base64);
            }
        }

        // CB-357: this machine's signature over `message`, with the DER of the
        // certificate whose key made it, so a peer can check the certificate
        // against the pin it paired with and then the signature against the
        // certificate. RSA PKCS#1 v1.5 with SHA-256, which is what
        // LaunchGate.PeerSigner verifies.
        //
        // Signed by BouncyCastle with the parsed key (CB-551): the old path
        // signed through the key's temporary keychain, which is one of the two
        // calls found parked on securityd on the locked mini.
        internal sealed record Signature(byte[] Sig, byte[] CertificateDer);

        // Completes synchronously; kept a Task so PeerLaunchClient.SignerFor
        // and its callers did not change shape.
        internal static Task<Signature> SignAsync(byte[] message, CancellationToken ct = default) =>
            Task.FromResult(Sign(OwnIdentity(), message));

        internal static Signature Sign(Own own, byte[] message)
        {
            var signer = Org.BouncyCastle.Security.SignerUtilities.GetSigner("SHA256withRSA");
            signer.Init(true, own.Key);
            signer.BlockUpdate(message, 0, message.Length);
            return new Signature(signer.GenerateSignature(), own.CertificateDer);
        }

        // The same signature from an X509Certificate2 with its key attached.
        // Not on the app's path any more: the tests use it to sign as a
        // second identity, or as an older build would have, and it is the
        // reference U2 holds the BouncyCastle signature byte-equal to.
        internal static Signature Sign(X509Certificate2 certificate, byte[] message)
        {
            using var key = certificate.GetRSAPrivateKey()
                ?? throw new CryptographicException("the peer certificate has no RSA private key");
            return new Signature(
                key.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                certificate.RawData);
        }

        // What the far side will pin us by.
        //
        // Read straight out of the PKCS#12 bytes rather than through a loaded
        // certificate: the pin is a hash of the public certificate and needs
        // no private key, so it has no business importing one. It used to
        // import one every announce, which is how the announce loop came to be
        // one of the two threads found holding the keychain.
        internal static string OwnPin()
        {
            if (Volatile.Read(ref _pin) is { } pin) return pin;

            pin = PinOfDer(CertificateDerOf(StoredPkcs12()));
            Volatile.Write(ref _pin, pin);
            return pin;
        }

        private static string? _pin;

        // The DER of the certificate that carries the private key in a PKCS#12,
        // parsed by BouncyCastle so that no OS key store is involved at all.
        // Byte-identical to X509Certificate2.RawData for the same blob, which is
        // what keeps the pin the same pin it always was.
        internal static byte[] CertificateDerOf(byte[] pkcs12)
        {
            var store = new Org.BouncyCastle.Pkcs.Pkcs12StoreBuilder().Build();

            using (var stream = new MemoryStream(pkcs12))
                store.Load(stream, Array.Empty<char>());

            foreach (var alias in store.Aliases)
                if (store.IsKeyEntry(alias)) return store.GetCertificate(alias).Certificate.GetEncoded();

            throw new CryptographicException("the stored identity has no certificate with a private key");
        }

        // The fingerprint of a certificate, as lowercase hex of the SHA-256 over
        // its DER bytes.
        //
        // The same computation OpenClawSocket.PinnedAuthentication performs on
        // the gateway's leaf, written the same way so the two are recognisably
        // one idea. Public so a test can assert a pin without a connection.
        internal static string PinOf(X509Certificate2 certificate) => PinOfDer(certificate.RawData);

        internal static string PinOfDer(byte[] der) => Convert.ToHexStringLower(SHA256.HashData(der));

        // --- the machines we have paired with -------------------------------------

        internal static IReadOnlyDictionary<string, Peer> Peers()
        {
            lock (Gate)
            {
                _cached ??= Load() ?? Create();
                return new Dictionary<string, Peer>(_cached.Peers, StringComparer.OrdinalIgnoreCase);
            }
        }

        internal static Peer? PeerFor(string machine)
        {
            lock (Gate)
            {
                _cached ??= Load() ?? Create();
                return _cached.Peers.TryGetValue(machine, out var peer) ? peer : null;
            }
        }

        internal static void Remember(Peer peer)
        {
            lock (Gate)
            {
                _cached ??= Load() ?? Create();
                _cached.Peers[peer.Machine] = peer;
                Save(_cached);
            }
        }

        internal static void Forget(string machine)
        {
            lock (Gate)
            {
                _cached ??= Load() ?? Create();
                if (_cached.Peers.Remove(machine)) Save(_cached);
            }
        }

        // Whether a certificate offered by `machine` is the one we paired with.
        //
        // Pure, and the reason it is: this is the security decision of the whole
        // feature, and it should be assertable without a socket, a certificate
        // store or a second machine. The three arms are the whole of it — never
        // seen it (refuse; pairing is a deliberate act), seen it and it matches
        // (accept), seen it and it does not (refuse, loudly).
        internal static bool Trusts(Peer? known, string offeredPin) =>
            known is not null
            && !string.IsNullOrWhiteSpace(offeredPin)
            && string.Equals(known.Pin, offeredPin, StringComparison.OrdinalIgnoreCase);

        // --- pairing --------------------------------------------------------------

        // A code a person reads off one screen and types into another.
        //
        // Sixteen symbols from a 32-symbol alphabet: 80 bits (CB-346). The
        // proofs of a pairing are keyed hashes of values both ends hold, so a
        // party in one exchange can test any guess against the transcript with
        // no further contact. Nothing but the size of the code space then
        // limits that search, and six digits fell in a moment. At 2^80 it is
        // out of reach of any attacker for a code that lives five minutes.
        //
        // The alphabet leaves out 0, 1, I, O and the other look-alikes, so a
        // code read aloud or copied by eye is unambiguous. Shown in groups of
        // four; the groups and the case are for the eye, and every comparison
        // goes through NormalizeCode.
        internal const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        internal const int CodeLength = 16;

        internal static string NewPairingCode()
        {
            var chars = new char[CodeLength];
            for (var i = 0; i < CodeLength; i++)
                chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];

            var code = new string(chars);
            return string.Join('-', Enumerable.Range(0, CodeLength / 4).Select(g => code.Substring(g * 4, 4)));
        }

        // The form a code is held and proved in: no spaces or dashes, upper case.
        // Null for nothing.
        internal static string? NormalizeCode(string? code) =>
            code is null
                ? null
                : new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();

        // Whether text is a full code, as typed or as shown.
        internal static bool IsPairingCode(string? code) =>
            NormalizeCode(code) is { Length: CodeLength } n && n.All(c => CodeAlphabet.Contains(c));

        // Compared without leaking how much of it matched.
        //
        // A six-digit code guessed one digit at a time is a thousand tries
        // rather than a million, and an ordinary string compare returns as soon
        // as it disagrees. Fixed-time is cheap here and the alternative is a
        // real weakening of the only thing standing between a stranger on the
        // network and a transcript.
        internal static bool CodeMatches(string? expected, string? offered)
        {
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(offered)) return false;
            if (expected.Length != offered.Length) return false;

            var difference = 0;
            for (var i = 0; i < expected.Length; i++) difference |= expected[i] ^ offered[i];

            return difference == 0;
        }

        // The two proofs of a pairing (CB-346).
        //
        // The code is never sent. Each side proves it holds it with a keyed
        // hash over a fresh nonce from each side and the two certificates of
        // this handshake, so a proof is valid for one handshake only and one
        // certificate pair only. `role` keeps the two proofs from being
        // replayed as one another: the accepting side proves first, and the
        // dialler sends its own only after checking that one.
        internal const string ServerRole = "server";
        internal const string ClientRole = "client";

        internal static string PairingProof(
            string code, string role, string clientNonce, string serverNonce, string serverPin, string clientPin)
        {
            var data = Encoding.UTF8.GetBytes(string.Join("|",
                "orbweaver-pair-v2", role, clientNonce, serverNonce,
                serverPin.ToLowerInvariant(), clientPin.ToLowerInvariant()));

            using var mac = new HMACSHA256(Encoding.UTF8.GetBytes(NormalizeCode(code)!));
            return Convert.ToHexString(mac.ComputeHash(data)).ToLowerInvariant();
        }

        internal static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        // --- disk -----------------------------------------------------------------

        // A test seam, and the only one this file needs: everything else is
        // deterministic given a certificate and a directory, and the directory
        // already moves with ORBWEAVER_SETTINGS_DIR.
        //
        // Also forgets the parsed identity and the pin, which are derived from
        // `_cached` and would otherwise outlive it.
        internal static void ForgetForTests()
        {
            lock (Gate) _cached = null;
            lock (OwnGate) Volatile.Write(ref _own, null);
            Volatile.Write(ref _pin, null);
        }

        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
        private static Stored? Load()
        {
            try
            {
                if (!File.Exists(Path_)) return null;

                var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(Path_), Json);

                return stored is null || string.IsNullOrWhiteSpace(stored.Pkcs12Base64)
                    ? null
                    : stored;
            }
            catch
            {
                // A corrupt identity is replaced rather than fatal. The cost is
                // re-pairing; the alternative is an app that will not start.
                return null;
            }
        }

        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
        private static Stored Create()
        {
            var stored = new Stored(
                Convert.ToBase64String(NewPkcs12($"CN={MachineNames.Mine()}")),
                new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase));

            Save(stored);
            return stored;
        }

        // A new identity as a PKCS#12 with an empty password: RSA 2048, self-
        // signed, SHA-256 with PKCS#1, exactly what the .NET CertificateRequest
        // path made before. Generated by BouncyCastle (CB-551) so a fresh
        // headless Mac creates its identity without any key store either.
        // The result still loads through X509CertificateLoader.LoadPkcs12, so
        // a file written by this build is readable by an older one after a
        // downgrade; PeerIdentityLoadRoundTripTests pins both readers.
        //
        // Ten years, because this certificate is not trusted for being
        // unexpired. It is trusted for being the one that was pinned, and an
        // expiry would only mean re-pairing every machine on a timer.
        internal static byte[] NewPkcs12(string subject)
        {
            var random = new Org.BouncyCastle.Security.SecureRandom();

            var generator = new Org.BouncyCastle.Crypto.Generators.RsaKeyPairGenerator();
            generator.Init(new Org.BouncyCastle.Crypto.KeyGenerationParameters(random, 2048));
            var pair = generator.GenerateKeyPair();

            var name = new Org.BouncyCastle.Asn1.X509.X509Name(subject);
            var now = DateTime.UtcNow;

            var builder = new Org.BouncyCastle.X509.X509V3CertificateGenerator();
            builder.SetSerialNumber(Org.BouncyCastle.Math.BigInteger.ProbablePrime(120, random));
            builder.SetIssuerDN(name);
            builder.SetSubjectDN(name);
            builder.SetNotBefore(now.AddDays(-1));
            builder.SetNotAfter(now.AddYears(10));
            builder.SetPublicKey(pair.Public);

            var certificate = builder.Generate(
                new Org.BouncyCastle.Crypto.Operators.Asn1SignatureFactory("SHA256WITHRSA", pair.Private, random));

            var store = new Org.BouncyCastle.Pkcs.Pkcs12StoreBuilder().Build();
            store.SetKeyEntry("peer",
                new Org.BouncyCastle.Pkcs.AsymmetricKeyEntry(pair.Private),
                new[] { new Org.BouncyCastle.Pkcs.X509CertificateEntry(certificate) });

            using var output = new MemoryStream();
            store.Save(output, Array.Empty<char>(), random);
            return output.ToArray();
        }

        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
        private static void Save(Stored stored)
        {
            try
            {
                OwnerOnlyFile.WriteAllText(Path_, JsonSerializer.Serialize(stored, Json));
            }
            catch
            {
                // An identity that cannot be written still works for this run.
                // The user re-pairs next launch, which is better than refusing
                // to run at all.
            }
        }
    }
}
