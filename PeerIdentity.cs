using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using BigInteger = Org.BouncyCastle.Math.BigInteger;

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

        // The certificate is stored as PKCS#12 rather than a keypair. That was
        // for SslStream, which wanted an X509Certificate2 with a private key
        // attached; since CB-547 nothing hands it to SslStream, but the format
        // stays exactly as it was, so an existing identity keeps its pin and
        // nobody re-pairs, and a downgraded build still reads a file this one
        // wrote.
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

        // This machine's identity as TLS and the launch signature use it: the
        // private key, the certificate's DER, and the pin of that DER. All of
        // it parsed out of the stored PKCS#12 by BouncyCastle (CB-547), so the
        // key never goes near an OS key store.
        internal sealed record Own(AsymmetricKeyParameter Key, byte[] CertificateDer, string Pin);

        // **Loaded once, never under Gate, and never waited on forever (CB-301).**
        //
        // This used to re-import the PKCS#12 on every call, inside `lock (Gate)`
        // — on every announce and every handshake. On macOS an import with a
        // private key was a keychain operation: .NET created a fresh temporary
        // keychain per import (measured, ~130 ms and one `<guid>.keychain` file
        // in the temp directory each), and one import that waited on a
        // SecurityAgent prompt held Gate indefinitely; the whole peer link froze
        // with no log line, on the MacBook on 2026-10-30. CB-547 then removed the
        // keychain altogether: OwnOf is BouncyCastle, in process memory.
        //
        // The shape stays, because it is still right: one load per process,
        // started outside Gate through `Loader`, shared by every caller as a
        // single task, and a caller waits at most `wait`. First run includes
        // RSA-2048 keygen in managed code, which can take a moment and has no
        // business on a handshake's clock. A stall is logged and that caller
        // gets a TimeoutException, which both handshakes already catch and log.
        // A stall does not start a second load. A load that fails is logged and
        // forgotten, so the next caller tries again.
        internal static Func<byte[], Own> Loader = OwnOf;

        // Guards only the swap of `_load`. Never held across a load, and never
        // taken while holding Gate.
        private static readonly object LoadGate = new();
        private static Task<Own>? _load;
        private static string? _pin;

        internal static async Task<Own> CertificateAsync(
            TimeSpan wait, CancellationToken ct = default)
        {
            try
            {
                return await CurrentLoad().WaitAsync(wait, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A fixed detail, so SayOnce collapses a long stall into one
                // line restated every few minutes rather than one per tick.
                MirrorLog.SayOnce("peer-identity-stalled", $"waited={wait.TotalSeconds:0.#}s still loading");
                throw;
            }
        }

        // Starts the load at launch, so it is done (or visibly stalled) before
        // the first handshake needs it and `peer-identity-loaded` lands in the
        // mirror-log beside `peer-listening`.
        internal static void Warm() =>
            _ = CertificateAsync(WarmWait).ContinueWith(
                t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        internal static readonly TimeSpan WarmWait = TimeSpan.FromSeconds(30);

        // What a handshake waits for the identity before giving up on this
        // attempt. Long enough for a cold load; short enough that a stuck one
        // costs a dial tick, not the link. The load itself carries on, so the
        // next tick may find it done.
        internal static readonly TimeSpan HandshakeWait = TimeSpan.FromSeconds(10);

        internal static Task<Own> HandshakeCertificateAsync(CancellationToken ct) =>
            CertificateAsync(HandshakeWait, ct);

        private static Task<Own> CurrentLoad()
        {
            lock (LoadGate)
            {
                if (_load is not null) return _load;

                var loader = Loader;
                var load = Task.Run(() => LoadNow(loader));
                _load = load;

                // Forgotten on failure so the next caller retries. Compared by
                // identity because ForgetForTests may already have replaced it.
                _ = load.ContinueWith(
                    failed => { lock (LoadGate) if (ReferenceEquals(_load, failed)) _load = null; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

                return load;
            }
        }

        private static Own LoadNow(Func<byte[], Own> loader)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                var own = loader(StoredPkcs12());
                MirrorLog.Say("peer-identity-loaded", $"ms={started.ElapsedMilliseconds}");
                return own;
            }
            catch (Exception ex)
            {
                MirrorLog.SayOnce("peer-identity-load-failed", $"{ex.GetType().Name}: {ex.Message}");
                throw;
            }
        }

        // The stored PKCS#12, creating the identity on first use. File I/O and
        // (once ever) RSA keygen under Gate, as before; neither touches a
        // keychain.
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
        // certificate. RSA PKCS#1 v1.5 with SHA-256, which LaunchGate.PeerSigner
        // verifies.
        //
        // BouncyCastle's SHA256withRSA over the loaded key (CB-547), not .NET's
        // RSA: on macOS a .NET private key lives in a keychain and signs through
        // securityd, the very queue the 2026-12-08 outage sat in. PKCS#1 v1.5 is
        // deterministic, so this is byte-identical to what .NET produced for the
        // same key and message (measured, and pinned by a golden vector in
        // PeerIdentityKeychainFreeTests), and every peer already deployed verifies it
        // unchanged. Waits as long as a handshake would.
        internal sealed record Signature(byte[] Sig, byte[] CertificateDer);

        internal static async Task<Signature> SignAsync(byte[] message, CancellationToken ct = default)
        {
            var own = await HandshakeCertificateAsync(ct).ConfigureAwait(false);
            return Sign(own, message);
        }

        internal static Signature Sign(Own own, byte[] message)
        {
            var signer = SignerUtilities.GetSigner("SHA256withRSA");
            signer.Init(true, own.Key);
            signer.BlockUpdate(message, 0, message.Length);
            return new Signature(signer.GenerateSignature(), own.CertificateDer);
        }

        // What the far side will pin us by.
        //
        // Read straight out of the PKCS#12 bytes rather than through the shared
        // load: the announce loop asks for it, and it has no business waiting
        // on a load. Cached after the first parse.
        internal static string OwnPin()
        {
            if (Volatile.Read(ref _pin) is { } pin) return pin;

            pin = OwnOf(StoredPkcs12()).Pin;
            Volatile.Write(ref _pin, pin);
            return pin;
        }

        // The key, the certificate that carries it, and that certificate's
        // pin, out of a PKCS#12 with an empty password. BouncyCastle, so no OS
        // key store is involved at all. The DER is byte-identical to
        // X509Certificate2.RawData for the same blob, which is what keeps the
        // pin the same pin it always was.
        internal static Own OwnOf(byte[] pkcs12)
        {
            var store = new Pkcs12StoreBuilder().Build();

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

        // A new identity, as the PKCS#12 bytes that are stored.
        //
        // The same certificate .NET's CertificateRequest.CreateSelfSigned made
        // before CB-547: RSA-2048 (e = 65537), self-signed with SHA256withRSA,
        // valid from a day ago for ten years, no extensions, an empty password.
        // Ten years, because this certificate is not trusted for being unexpired
        // — it is trusted for being the one that was pinned, and an expiry would
        // only mean re-pairing every machine on a timer.
        //
        // In BouncyCastle because CreateSelfSigned was measured dropping a
        // `.keychain` file in the temp directory on macOS for as long as the
        // certificate lived. Pure, so it is tested rather than excluded.
        //
        // The name is built from the CN oid and the machine's name as a UTF-8
        // value, never parsed out of a "CN=..." string, so a machine name with
        // a comma, a plus or a quote in it cannot break the certificate or add
        // a field. Built as DER rather than through X509Name's (oids, values)
        // constructor, because that one still converts each value: a leading
        // '#' is read as hex-encoded DER and a leading '\' is dropped.
        internal static byte[] NewPkcs12(string commonName)
        {
            var random = new SecureRandom();

            var keys = new RsaKeyPairGenerator();
            keys.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(65537), random, 2048, 100));
            var pair = keys.GenerateKeyPair();

            var name = X509Name.GetInstance(new DerSequence(
                new DerSet(new DerSequence(X509Name.CN, new DerUtf8String(commonName)))));
            var now = DateTime.UtcNow;

            var generator = new X509V3CertificateGenerator();
            generator.SetSerialNumber(new BigInteger(64, random).Add(BigInteger.One));
            generator.SetIssuerDN(name);
            generator.SetSubjectDN(name);
            generator.SetNotBefore(now.AddDays(-1));
            generator.SetNotAfter(now.AddYears(10));
            generator.SetPublicKey(pair.Public);

            var certificate = generator.Generate(new Asn1SignatureFactory("SHA256WITHRSA", pair.Private, random));

            var store = new Pkcs12StoreBuilder().Build();
            store.SetKeyEntry("peer", new AsymmetricKeyEntry(pair.Private), [new X509CertificateEntry(certificate)]);

            using var bytes = new MemoryStream();
            store.Save(bytes, Array.Empty<char>(), random);
            return bytes.ToArray();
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
        // Also forgets the loaded identity and the pin, which are derived from
        // `_cached` and would otherwise outlive it.
        internal static void ForgetForTests()
        {
            lock (Gate) _cached = null;
            lock (LoadGate) _load = null;
            Volatile.Write(ref _pin, null);
        }

        // Swaps the loader for one test, and puts it back — and forgets any
        // load made with either — when the returned handle is disposed.
        internal static IDisposable UseLoaderForTests(Func<byte[], Own> loader)
        {
            var previous = Loader;
            Loader = loader;
            lock (LoadGate) _load = null;

            return new Restore(() =>
            {
                Loader = previous;
                lock (LoadGate) _load = null;
            });
        }

        private sealed class Restore(Action undo) : IDisposable
        {
            public void Dispose() => undo();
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

        private static Stored Create()
        {
            var stored = new Stored(
                Convert.ToBase64String(NewPkcs12(MachineNames.Mine())),
                new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase));

            Save(stored);
            return stored;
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
