using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // CB-437 (frames-v26, Orbweaver-Mobile contracts/frames-v26.json): End a session from the phone.
    //
    // Everything pure about it lives here, so the contract's vectors replay with no window, process or relay behind
    // them: the shape of the request, the signed body, and the checks that come before the desk looks at a session.
    // What is done about a session is SessionEnder's (the same core the orb menu and the peer link end through),
    // reached through RelayRemote.Seams.End.

    // `end_session`: a signed, sealed action. Unlike `interrupt` (frames-v19), which cannot approve anything or
    // start a process, ending a session cannot be undone, so it takes launch's rule: the phone signs after its
    // biometric step and that signature is its confirmation. Sig is the 64 raw bytes already decoded.
    internal sealed record EndSessionRequest(string Ref, string SessionId, string Nonce, long ExpiresAt, byte[] Sig)
        : RelayRequest(Ref);

    // What the desk's End core answered for one session, in the contract's own words: `ended`, or one of the
    // refusals below with the desk's sentence where the code carries one.
    internal sealed record EndReport(string Code, string? Why = null)
    {
        internal bool Ended => Code == EndFrames.Ok;
    }

    internal static class EndFrames
    {
        // caps: a phone builds End only for a desk that names this. It sorts first of every name defined so far.
        internal const string Cap = "end_session";
        internal const string Type = "end_session";

        // Its own domain, so an end body can never verify as a launch or an answer, and the reverse.
        internal const string Domain = "orbweaver-end-v1";

        internal const string Ok = "ended";

        // frames-v26 err codes with the desk's own sentence (`why`); the other codes are frames-v4's.
        internal const string NotEndable = "not_endable", HostingDaemon = "hosting_daemon", EndFailed = "end_failed";

        internal const int MaxSessionIdLength = 128;
        internal const int MaxReason = 200;

        // limits.end_far_future_seconds: the same slack launch has.
        internal const int FarFutureSeconds = 300;

        // frames-v26 end_failed_sentence, and the desk's sentence for a row that is not a process.
        internal const string EndFailedSentence = "It was asked to stop and is still running.";
        internal const string NotAProcessWhy = "That isn't a session this desk can end.";

        // The body the phone signs: exactly {session_id, nonce, expires_at}, canonical, in that order, rebuilt
        // from the frame's own fields so any other layout the phone signed fails as bad_signature.
        internal static string Body(string sessionId, string nonce, long expiresAt) =>
            new CanonicalJson().Str("session_id", sessionId).Str("nonce", nonce).Num("expires_at", expiresAt).ToString();

        internal static byte[] Message(string body) =>
            [.. Encoding.UTF8.GetBytes(Domain), .. Encoding.UTF8.GetBytes(body)];

        internal static bool Verify(byte[] phoneIdPublic, EndSessionRequest r) =>
            RelayCrypto.Verify(phoneIdPublic, Message(Body(r.SessionId, r.Nonce, r.ExpiresAt)), r.Sig);

        // A missing or non-string session_id, nonce or sig, an id that is not 1 to 128 of [A-Za-z0-9-], a
        // non-integer expires_at or a sig that is not 64 bytes of base64url is bad_frame, which never carries a
        // session id: the request is not trusted to name one yet. Any key the desk does not know is ignored.
        internal static RelayRequest Parse(JsonElement f, string reference)
        {
            if (Str(f, "session_id") is not { } sid || !SessionIdOk(sid)
                || Str(f, "nonce") is not { } nonce
                || Str(f, "sig") is not { } sig || RelayCrypto.FromBase64Url(sig) is not { Length: RelayCrypto.SignatureLength } raw
                || !f.TryGetProperty("expires_at", out var e) || e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var expires))
                return new BadFrameRequest(reference, null);
            return new EndSessionRequest(reference, sid, nonce, expires, raw);
        }

        internal static bool SessionIdOk(string id)
        {
            if (id.Length is 0 or > MaxSessionIdLength) return false;
            foreach (var c in id)
                if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-')) return false;
            return true;
        }

        // check_order up to the session: bad_signature, expired, replayed. Null means every one passed (and the
        // nonce is now recorded, so a second request carrying it is replayed). The signature comes before the
        // nonce is recorded, so a forged frame cannot fill the window, and the expiry before it too, so an expired
        // frame does not spend its nonce.
        internal static string? Decide(EndSessionRequest r, string phoneId, byte[] phoneIdPublic, DateTimeOffset now, NonceWindow nonces)
        {
            if (!Verify(phoneIdPublic, r)) return RelayReplies.BadSignature;

            var secs = now.ToUnixTimeSeconds();
            if (secs >= r.ExpiresAt || r.ExpiresAt > secs + FarFutureSeconds) return RelayReplies.Expired;

            return nonces.TryAdd(phoneId, r.Nonce, now) ? null : RelayReplies.Replayed;
        }

        // The codes the desk's End core may answer a phone with. Anything else it says is end_failed, so a
        // confused core can never put an invented code on the wire.
        internal static string CodeFor(string code) => code switch
        {
            Ok or RelayReplies.UnknownSession or NotEndable or HostingDaemon or EndFailed => code,
            _ => EndFailed,
        };

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
