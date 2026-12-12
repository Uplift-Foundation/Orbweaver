using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using static Orbweaver.RelayCrypto;

namespace Orbweaver
{
    // CB-437 (frames-v26): the signed `end_session` plaintext, built the way the phone builds it, for the stand-in
    // phone's `end` verb. Its own file, linked into tests/UnitTests like PhoneFileTransfer, so the bytes the probe
    // sends are the bytes a test feeds to the desk's own gate.
    //
    // The body the desk rebuilds is {session_id, nonce, expires_at}, signed under orbweaver-end-v1 with the pairing
    // identity key. badSig signs the body of a different session, so every other field is right and only the
    // signature is wrong: the desk must answer bad_signature and end nothing, which is the paired negative control
    // for a real end.
    internal static class PhoneEndFrame
    {
        private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        internal static string Build(KeyPair phoneId, string sessionId, bool badSig = false, DateTimeOffset? now = null)
        {
            var nonce = Base64Url(RandomNumberGenerator.GetBytes(16));
            var expires = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() + 120;
            var signed = EndFrames.Body(badSig ? sessionId + "-x" : sessionId, nonce, expires);
            var body = new Dictionary<string, object>
            {
                ["t"] = EndFrames.Type, ["session_id"] = sessionId, ["nonce"] = nonce, ["expires_at"] = expires,
                ["sig"] = Base64Url(Sign(phoneId, EndFrames.Message(signed))),
            };
            return JsonSerializer.Serialize(body, Relaxed);
        }
    }
}
