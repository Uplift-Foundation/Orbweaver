using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace Orbweaver
{
    // Noise_XX_25519_AESGCM_SHA256, which is what Muse's gateway speaks inside
    // its WebSocket (CB-521). Both roles, although the app is only ever the
    // initiator: the responder is what the published test vectors need to be
    // checked from both ends, and what a loopback fake gateway runs so the
    // transport can be tested against a real handshake instead of a mock of
    // one.
    //
    // Written against the Noise specification (revision 34, sections 5 and
    // 7.5) rather than ported from a library, and pinned by the cacophony
    // vector for this exact protocol name in MuseNoiseTests. No new package:
    // X25519 comes from BouncyCastle, which the app already ships for
    // OpenClaw's TLS, and the rest from System.Security.Cryptography.
    //
    // Pure. No sockets, no clock, and the only randomness is the ephemeral
    // key, which a caller may supply — that is the seam the vectors use.
    internal sealed class MuseNoiseHandshake
    {
        internal const string ProtocolName = "Noise_XX_25519_AESGCM_SHA256";
        internal const int KeyLength = 32;
        internal const int TagLength = 16;

        // A Noise message is at most 65535 bytes on the wire, tag included.
        internal const int MaxMessageLength = 65535;

        private enum Token { E, S, EE, ES, SE }

        // XX:  -> e      <- e, ee, s, es      -> s, se
        private static readonly Token[][] Pattern =
        [
            [Token.E],
            [Token.E, Token.EE, Token.S, Token.ES],
            [Token.S, Token.SE],
        ];

        private readonly bool _initiator;
        private readonly byte[] _staticPrivate;
        private readonly byte[] _staticPublic;
        private readonly byte[] _ephemeralPrivate;
        private readonly byte[] _ephemeralPublic;

        private byte[]? _remoteEphemeral;
        private byte[] _chainingKey;
        private byte[] _hash;
        private byte[]? _key;
        private ulong _nonce;
        private int _step;

        public MuseNoiseHandshake(
            bool initiator,
            byte[] staticPrivate,
            byte[]? ephemeralPrivate = null,
            ReadOnlySpan<byte> prologue = default)
        {
            if (staticPrivate.Length != KeyLength)
                throw new ArgumentException("a 25519 private key is 32 bytes", nameof(staticPrivate));
            if (ephemeralPrivate is not null && ephemeralPrivate.Length != KeyLength)
                throw new ArgumentException("a 25519 private key is 32 bytes", nameof(ephemeralPrivate));

            _initiator = initiator;
            _staticPrivate = staticPrivate;
            _staticPublic = PublicKeyOf(staticPrivate);
            _ephemeralPrivate = ephemeralPrivate ?? RandomNumberGenerator.GetBytes(KeyLength);
            _ephemeralPublic = PublicKeyOf(_ephemeralPrivate);

            // The name is 28 bytes, so it is zero-padded to the hash length
            // rather than hashed (section 5.2); a longer name would be hashed.
            _hash = new byte[32];
            System.Text.Encoding.ASCII.GetBytes(ProtocolName).CopyTo(_hash, 0);
            _chainingKey = (byte[])_hash.Clone();
            MixHash(prologue);
        }

        public bool IsComplete => _step == Pattern.Length;

        // The peer's static public key, known once its `s` token has been read.
        public byte[]? RemoteStatic { get; private set; }

        // h after the last handshake message; what channel binding would use,
        // and what the vectors publish.
        public byte[] HandshakeHash => (byte[])_hash.Clone();

        public byte[] WriteMessage(ReadOnlySpan<byte> payload = default)
        {
            ExpectTurn(writing: true);

            using var message = new MemoryStream();

            foreach (var token in Pattern[_step])
            {
                switch (token)
                {
                    case Token.E:
                        message.Write(_ephemeralPublic);
                        MixHash(_ephemeralPublic);
                        break;
                    case Token.S:
                        message.Write(EncryptAndHash(_staticPublic));
                        break;
                    default:
                        MixKey(DhFor(token));
                        break;
                }
            }

            message.Write(EncryptAndHash(payload));
            _step++;

            if (message.Length > MaxMessageLength)
                throw new InvalidOperationException("Noise handshake message exceeds 65535 bytes");

            return message.ToArray();
        }

        // Returns the payload. Throws CryptographicException when the message
        // does not authenticate, and InvalidDataException when it is too short
        // to hold what the pattern says it must.
        public byte[] ReadMessage(ReadOnlySpan<byte> message)
        {
            ExpectTurn(writing: false);

            foreach (var token in Pattern[_step])
            {
                switch (token)
                {
                    case Token.E:
                        _remoteEphemeral = Take(ref message, KeyLength).ToArray();
                        MixHash(_remoteEphemeral);
                        break;
                    case Token.S:
                        // Encrypted, and so 16 bytes longer, whenever a key
                        // has been mixed — which in XX is always by this point.
                        var length = _key is null ? KeyLength : KeyLength + TagLength;
                        RemoteStatic = DecryptAndHash(Take(ref message, length));
                        break;
                    default:
                        MixKey(DhFor(token));
                        break;
                }
            }

            var payload = DecryptAndHash(message);
            _step++;
            return payload;
        }

        // The two transport ciphers, named for what this side does with each.
        // The initiator sends on the first HKDF output and the responder on
        // the second (section 5.2, Split).
        public (MuseNoiseCipher Send, MuseNoiseCipher Receive) Split()
        {
            if (!IsComplete)
                throw new InvalidOperationException("the Noise handshake has not finished");

            var (first, second) = Hkdf(_chainingKey, default);
            return _initiator
                ? (new MuseNoiseCipher(first), new MuseNoiseCipher(second))
                : (new MuseNoiseCipher(second), new MuseNoiseCipher(first));
        }

        private void ExpectTurn(bool writing)
        {
            if (IsComplete)
                throw new InvalidOperationException("the Noise handshake has already finished");

            // The initiator writes the even messages.
            var mine = (_step % 2 == 0) == _initiator;
            if (mine != writing)
                throw new InvalidOperationException(
                    writing ? "it is the peer's turn to write" : "it is this side's turn to write");
        }

        private byte[] DhFor(Token token)
        {
            var remoteEphemeral = _remoteEphemeral
                ?? throw new InvalidOperationException("no remote ephemeral key yet");

            // es is always initiator-ephemeral with responder-static, and se
            // the reverse, so which of our own keys is used depends on role.
            return token switch
            {
                Token.EE => Dh(_ephemeralPrivate, remoteEphemeral),
                Token.ES => _initiator ? Dh(_ephemeralPrivate, Remote()) : Dh(_staticPrivate, remoteEphemeral),
                _ => _initiator ? Dh(_staticPrivate, remoteEphemeral) : Dh(_ephemeralPrivate, Remote()),
            };

            byte[] Remote() => RemoteStatic
                ?? throw new InvalidOperationException("no remote static key yet");
        }

        private void MixHash(ReadOnlySpan<byte> data)
        {
            var joined = new byte[_hash.Length + data.Length];
            _hash.CopyTo(joined, 0);
            data.CopyTo(joined.AsSpan(_hash.Length));
            _hash = SHA256.HashData(joined);
        }

        private void MixKey(byte[] input)
        {
            (_chainingKey, _key) = Hkdf(_chainingKey, input);
            _nonce = 0;
        }

        private byte[] EncryptAndHash(ReadOnlySpan<byte> plaintext)
        {
            var output = _key is null
                ? plaintext.ToArray()
                : MuseNoiseCipher.Seal(_key, _nonce++, _hash, plaintext);
            MixHash(output);
            return output;
        }

        private byte[] DecryptAndHash(ReadOnlySpan<byte> ciphertext)
        {
            var output = _key is null
                ? ciphertext.ToArray()
                : MuseNoiseCipher.Open(_key, _nonce++, _hash, ciphertext);
            MixHash(ciphertext);
            return output;
        }

        private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> from, int count)
        {
            if (from.Length < count)
                throw new InvalidDataException("Noise handshake message is truncated");

            var head = from[..count];
            from = from[count..];
            return head;
        }

        internal static byte[] PublicKeyOf(byte[] privateKey)
        {
            var publicKey = new byte[KeyLength];
            X25519.ScalarMultBase(privateKey, 0, publicKey, 0);
            return publicKey;
        }

        private static byte[] Dh(byte[] privateKey, byte[] publicKey)
        {
            var shared = new byte[KeyLength];
            X25519.ScalarMult(privateKey, 0, publicKey, 0, shared, 0);
            return shared;
        }

        // Noise's HKDF with two outputs (section 4.3): HMAC chained by hand,
        // because the counter bytes and the empty `info` are the spec's own
        // and not something to trust a general-purpose HKDF's defaults for.
        private static (byte[] First, byte[] Second) Hkdf(byte[] chainingKey, ReadOnlySpan<byte> input)
        {
            var temp = HMACSHA256.HashData(chainingKey, input);
            var first = HMACSHA256.HashData(temp, new byte[] { 0x01 });

            var block = new byte[first.Length + 1];
            first.CopyTo(block, 0);
            block[^1] = 0x02;

            return (first, HMACSHA256.HashData(temp, block));
        }
    }

    // One direction of a finished Noise session. Stateful — the nonce is a
    // counter — so two callers must never share one concurrently; the gateway
    // serialises each direction for exactly that reason.
    internal sealed class MuseNoiseCipher
    {
        private readonly byte[] _key;
        private ulong _nonce;

        internal MuseNoiseCipher(byte[] key) => _key = key;

        // The largest plaintext that still fits one Noise message.
        internal const int MaxPlaintextLength =
            MuseNoiseHandshake.MaxMessageLength - MuseNoiseHandshake.TagLength;

        public byte[] Encrypt(ReadOnlySpan<byte> plaintext)
        {
            if (plaintext.Length > MaxPlaintextLength)
                throw new ArgumentException("plaintext does not fit one Noise message", nameof(plaintext));

            return Seal(_key, _nonce++, default, plaintext);
        }

        // A failed decrypt does not advance the nonce (section 5.1), though in
        // practice nothing recovers from one: the stream is out of step and
        // the connection is finished.
        public byte[] Decrypt(ReadOnlySpan<byte> ciphertext)
        {
            var plaintext = Open(_key, _nonce, default, ciphertext);
            _nonce++;
            return plaintext;
        }

        internal static byte[] Seal(byte[] key, ulong nonce, ReadOnlySpan<byte> ad, ReadOnlySpan<byte> plaintext)
        {
            var output = new byte[plaintext.Length + MuseNoiseHandshake.TagLength];

            using var aes = new AesGcm(key, MuseNoiseHandshake.TagLength);
            aes.Encrypt(NonceBytes(nonce), plaintext, output.AsSpan(0, plaintext.Length),
                output.AsSpan(plaintext.Length), ad);

            return output;
        }

        internal static byte[] Open(byte[] key, ulong nonce, ReadOnlySpan<byte> ad, ReadOnlySpan<byte> ciphertext)
        {
            if (ciphertext.Length < MuseNoiseHandshake.TagLength)
                throw new CryptographicException("Noise ciphertext is shorter than its tag");

            var split = ciphertext.Length - MuseNoiseHandshake.TagLength;
            var output = new byte[split];

            using var aes = new AesGcm(key, MuseNoiseHandshake.TagLength);
            aes.Decrypt(NonceBytes(nonce), ciphertext[..split], ciphertext[split..], output, ad);

            return output;
        }

        // AES-GCM's 96-bit nonce is four zero bytes then the counter
        // big-endian (section 12.4). ChaChaPoly's would be little-endian,
        // which is the easiest way to get this subtly wrong.
        private static byte[] NonceBytes(ulong nonce)
        {
            var bytes = new byte[12];
            BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(4), nonce);
            return bytes;
        }
    }
}
