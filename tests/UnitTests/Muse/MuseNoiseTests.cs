using System.Security.Cryptography;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// The published cacophony vector for Noise_XX_25519_AESGCM_SHA256
// (haskell-cryptography/cacophony, vectors/cacophony.txt, Unlicense), which is
// the protocol name Muse's gateway negotiates. Checked from both ends: every
// message this implementation writes must equal the vector's ciphertext, and
// the other role must read the vector's payload back out of it.
public class MuseNoiseTests
{
    private static readonly byte[] Prologue = Convert.FromHexString("4a6f686e2047616c74");
    private const string InitStatic = "e61ef9919cde45dd5f82166404bd08e38bceb5dfdfded0a34c8df7ed542214d1";
    private const string InitEphemeral = "893e28b9dc6ca8d611ab664754b8ceb7bac5117349a4439a6b0569da977c464a";
    private const string RespStatic = "4a3acbfdb163dec651dfa3194dece676d437029c62a408b4c5ea9114246e4893";
    private const string RespEphemeral = "bbdb4cdbd309f1a1f2e1456967fe288cadd6f712d65dc7b7793d5e63da6b375b";
    private const string HandshakeHash = "1b7aefb1125762aa21a252890d00af54519638b76437444538f9a52f21e2e0dc";

    // Payload, ciphertext. Messages alternate, initiator first.
    private static readonly (string Payload, string Ciphertext)[] Messages =
    [
        ("4c756477696720766f6e204d69736573",
         "ca35def5ae56cec33dc2036731ab14896bc4c75dbb07a61f879f8e3afa4c79444c756477696720766f6e204d69736573"),
        ("4d757272617920526f746862617264",
         "95ebc60d2b1fa672c1f46a8aa265ef51bfe38e7ccb39ec5be34069f144808843757117acceb05bd7a45733bc22015c97a9d0cbaf41b80446d5988ff5127235d76b79eade70f473d6a4ef521fdcbeda5340d01e028ba793fc059f2724a83af05f12dda0448a7621a926b379a92477fd"),
        ("462e20412e20486179656b",
         "c90f1cf77eba4e50edb038991565e36c9758943a989229b6051244dc4fbecb6946744b401af2ee1a5881b65fbb87fd07cb6a328ececc9ce6ce84c399dc332d4fd521fa4bb7f467ce909395"),
        ("4361726c204d656e676572", "bc3fa77f6aca3e8466d7dc6bea10013e88a6a29add5132b461806c"),
        ("4a65616e2d426170746973746520536179", "250b01074cdfe0df2ecf8ccbf1737b15a2ddb5b52fd9a396604e9c793cee3b3bb9"),
        ("457567656e2042f6686d20766f6e2042617765726b",
         "449d4d433b3cdc3d02bf6fc881774b9df54366ebcffb9689bb13f14709822cd7ef42bcdb4d"),
    ];

    private static byte[] Hex(string s) => Convert.FromHexString(s);

    private static (MuseNoiseHandshake Initiator, MuseNoiseHandshake Responder) Pair() =>
        (new MuseNoiseHandshake(true, Hex(InitStatic), Hex(InitEphemeral), Prologue),
         new MuseNoiseHandshake(false, Hex(RespStatic), Hex(RespEphemeral), Prologue));

    private static void RunHandshake(MuseNoiseHandshake initiator, MuseNoiseHandshake responder)
    {
        for (var i = 0; i < 3; i++)
        {
            var (writer, reader) = i % 2 == 0 ? (initiator, responder) : (responder, initiator);
            var wire = writer.WriteMessage(Hex(Messages[i].Payload));

            Assert.Equal(Messages[i].Ciphertext, Convert.ToHexStringLower(wire));
            Assert.Equal(Messages[i].Payload, Convert.ToHexStringLower(reader.ReadMessage(wire)));
        }
    }

    [Fact]
    public void Handshake_matches_the_published_vector_from_both_ends()
    {
        var (initiator, responder) = Pair();
        Assert.False(initiator.IsComplete);

        RunHandshake(initiator, responder);

        Assert.True(initiator.IsComplete);
        Assert.True(responder.IsComplete);
        Assert.Equal(HandshakeHash, Convert.ToHexStringLower(initiator.HandshakeHash));
        Assert.Equal(HandshakeHash, Convert.ToHexStringLower(responder.HandshakeHash));
        Assert.Equal(MuseNoiseHandshake.PublicKeyOf(Hex(RespStatic)), initiator.RemoteStatic);
        Assert.Equal(MuseNoiseHandshake.PublicKeyOf(Hex(InitStatic)), responder.RemoteStatic);
    }

    [Fact]
    public void Transport_messages_match_the_published_vector_in_both_directions()
    {
        var (initiator, responder) = Pair();
        RunHandshake(initiator, responder);

        var i = initiator.Split();
        var r = responder.Split();

        // The vector keeps alternating after the handshake: 3 and 5 are the
        // responder's, 4 the initiator's.
        for (var n = 3; n < 6; n++)
        {
            var (send, receive) = n % 2 == 0 ? (i.Send, r.Receive) : (r.Send, i.Receive);
            var wire = send.Encrypt(Hex(Messages[n].Payload));

            Assert.Equal(Messages[n].Ciphertext, Convert.ToHexStringLower(wire));
            Assert.Equal(Messages[n].Payload, Convert.ToHexStringLower(receive.Decrypt(wire)));
        }
    }

    // What the app actually does: empty payloads, no prologue, a fresh
    // ephemeral. There is no vector for a random key, so the check is that two
    // independent states agree and that the tunnel then carries data.
    [Fact]
    public void Empty_payload_handshake_with_generated_keys_yields_a_working_tunnel()
    {
        var initiator = new MuseNoiseHandshake(true, RandomNumberGenerator.GetBytes(32));
        var responder = new MuseNoiseHandshake(false, RandomNumberGenerator.GetBytes(32));

        var first = initiator.WriteMessage();
        Assert.Equal(32, first.Length);
        Assert.Empty(responder.ReadMessage(first));
        Assert.Empty(initiator.ReadMessage(responder.WriteMessage()));
        Assert.Empty(responder.ReadMessage(initiator.WriteMessage()));

        var (send, _) = initiator.Split();
        var (_, receive) = responder.Split();

        for (var n = 0; n < 3; n++)
            Assert.Equal(new byte[] { 1, 2, (byte)n }, receive.Decrypt(send.Encrypt([1, 2, (byte)n])));
    }

    [Fact]
    public void A_tampered_handshake_message_is_refused()
    {
        var (initiator, responder) = Pair();
        responder.ReadMessage(initiator.WriteMessage());

        var second = responder.WriteMessage();
        second[^1] ^= 1;

        Assert.ThrowsAny<CryptographicException>(() => initiator.ReadMessage(second));
    }

    [Fact]
    public void A_truncated_handshake_message_is_refused()
    {
        var (initiator, responder) = Pair();
        var first = initiator.WriteMessage();

        Assert.Throws<InvalidDataException>(() => responder.ReadMessage(first.AsSpan(0, 31)));
    }

    [Fact]
    public void A_failed_decrypt_does_not_advance_the_nonce()
    {
        var (initiator, responder) = Pair();
        RunHandshake(initiator, responder);
        var (send, _) = responder.Split();
        var (_, receive) = initiator.Split();

        var wire = send.Encrypt([9]);
        var bad = (byte[])wire.Clone();
        bad[0] ^= 1;

        Assert.ThrowsAny<CryptographicException>(() => receive.Decrypt(bad));
        Assert.ThrowsAny<CryptographicException>(() => receive.Decrypt(new byte[15]));
        Assert.Equal(new byte[] { 9 }, receive.Decrypt(wire));
    }

    [Fact]
    public void Turn_order_and_completion_are_enforced()
    {
        var (initiator, responder) = Pair();

        Assert.Throws<InvalidOperationException>(() => initiator.ReadMessage(new byte[32]));
        Assert.Throws<InvalidOperationException>(() => responder.WriteMessage());
        Assert.Throws<InvalidOperationException>(() => initiator.Split());

        RunHandshake(initiator, responder);

        Assert.Throws<InvalidOperationException>(() => initiator.WriteMessage());
        Assert.Throws<InvalidOperationException>(() => responder.ReadMessage(new byte[32]));
    }

    [Fact]
    public void Keys_of_the_wrong_length_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new MuseNoiseHandshake(true, new byte[31]));
        Assert.Throws<ArgumentException>(() => new MuseNoiseHandshake(true, new byte[32], new byte[33]));
    }

    [Fact]
    public void A_plaintext_too_big_for_one_noise_message_is_refused()
    {
        var cipher = new MuseNoiseCipher(new byte[32]);

        Assert.Equal(65535, cipher.Encrypt(new byte[MuseNoiseCipher.MaxPlaintextLength]).Length);
        Assert.Throws<ArgumentException>(() => cipher.Encrypt(new byte[MuseNoiseCipher.MaxPlaintextLength + 1]));
    }

    [Fact]
    public void A_handshake_message_over_65535_bytes_is_refused_when_written()
    {
        var initiator = new MuseNoiseHandshake(true, RandomNumberGenerator.GetBytes(32));

        var e = Assert.Throws<InvalidOperationException>(() => initiator.WriteMessage(new byte[70_000]));
        Assert.Contains("65535", e.Message);
    }
}
