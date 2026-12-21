using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orbweaver
{
    // CB-584 (frames-v31): pictures sent from the phone to a local CLI session. Two sealed
    // phone-to-desk frames and the desk's replies, additive over frames-v4's seal and typeable
    // rule. The header (`pic_send`) names the caption and the pictures; the desk answers which
    // ones it will take (`pic_ready`); the phone then sends each as `pic_part` windows, which
    // PhonePictures puts back together; and the final reply says what reached the session.
    //
    // What happens to the caption and the bytes once they are whole is CB-583's receiving side
    // (PictureSendHandler), unchanged: no third typing path.

    // One picture the header names.
    internal sealed record PicHeader(string Hash, string Mime, long BytesTotal);

    // The header, frames-v31 pic_send. Text is 0 to 8,000 bytes under frames-v4's typeable rule.
    internal sealed record PicSendRequest(string Ref, string SessionId, string Text, IReadOnlyList<PicHeader> Pics) : RelayRequest(Ref);

    // One window of one picture. PicRef is the `ref` inside the plaintext (the header's envelope id);
    // Ref, as on every request, is this part's own envelope id. Every field but the two refs can be
    // missing or the wrong type, because the verdict on a part belongs to PhonePictures and the
    // answer for a bad one is the picture's, never a reply of its own.
    internal sealed record PicPartRequest(
        string Ref, string? PicRef, string? Hash, long? BytesTotal, long? FromByte, string? Data) : RelayRequest(Ref);

    internal static class PicFrames
    {
        internal const string SendType = "pic_send", PartType = "pic_part", Cap = "send_pictures";

        internal const string Ready = "pic_ready", Sent = "pic_sent";

        // The codes frames-v31 adds. no_pictures, too_many, too_large, not_picture, unreadable and
        // unsaved are PeerPictures' own words and are shared as they are.
        internal const string MissingPart = "missing_part", BadPart = "bad_part", BadHash = "bad_hash",
            BadPicture = "bad_picture", Busy = "busy";

        internal const string BusyWhy = "Still sending the last pictures.";

        internal const int MaxPictures = 8;
        internal const long MaxPictureBytes = 2_097_152;
        internal static readonly TimeSpan PartTimeout = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(600);

        private static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // The sealed requests: pic_send's shape (a failure is bad_frame, carrying the session id when it
        // named one) and pic_part's (never a reply).
        internal static RelayRequest ParseSend(JsonElement f, string reference)
        {
            var sid = Str(f, "session_id");
            RelayRequest Bad() => new BadFrameRequest(reference, string.IsNullOrEmpty(sid) ? null : sid);

            if (string.IsNullOrEmpty(sid) || Str(f, "text") is not { } text || !RelayText.Typeable(text, allowEmpty: true)) return Bad();
            if (!f.TryGetProperty("pics", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) return Bad();

            var pics = new List<PicHeader>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in list.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object || Str(p, "hash") is not { } hash || !IsHash(hash) || !seen.Add(hash)) return Bad();
                if (Str(p, "mime") is not { } mime) return Bad();
                if (!p.TryGetProperty("bytes_total", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt64(out var total)) return Bad();
                pics.Add(new PicHeader(hash, mime, total));
            }
            return new PicSendRequest(reference, sid, text, pics);
        }

        internal static RelayRequest ParsePart(JsonElement f, string reference)
        {
            long? Int(string name) => f.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
            return new PicPartRequest(reference, Str(f, "ref"), Str(f, "hash"), Int("bytes_total"), Int("from_byte"), Str(f, "data"));
        }

        internal static bool IsHash(string? s) => s is not null && Hex64.IsMatch(s);

        // What the desk will take of each header entry, first match wins: a row that takes no
        // pictures, the ninth onward, a type other than PNG or JPEG, then a size of 0 or over
        // 2 MiB. Null means wanted.
        internal static IReadOnlyList<string?> Screen(IReadOnlyList<PicHeader> pics, bool rowTakesPictures)
        {
            var codes = new string?[pics.Count];
            for (var i = 0; i < codes.Length; i++)
            {
                codes[i] =
                    !rowTakesPictures ? PeerPictures.NoPictures
                    : i >= MaxPictures ? PeerPictures.TooMany
                    : pics[i].Mime is not ("image/png" or "image/jpeg") ? PeerPictures.NotPicture
                    : pics[i].BytesTotal is <= 0 or > MaxPictureBytes ? PeerPictures.TooLarge
                    : null;
            }
            return codes;
        }

        // ---- the desk's replies, in frames-v4's canonical form ------------------------------------

        internal static string ReadyReply(string reference, string sessionId, IEnumerable<string> want) =>
            new CanonicalJson().Str("t", "ok").Str("ref", reference).Str("code", Ready).Str("session_id", sessionId)
                .Array("want", want.Select(CanonicalJson.Quote)).ToString();

        internal static string SentReply(string reference, string sessionId, IReadOnlyList<(string Hash, string Code)> failed)
        {
            var j = new CanonicalJson().Str("t", "ok").Str("ref", reference).Str("code", Sent).Str("session_id", sessionId);
            return Failed(j, failed).ToString();
        }

        // `why` rides only where frames-v4 lets the desk's own sentence ride, and on busy.
        internal static string ErrReply(string reference, string code, string sessionId, string? why, IReadOnlyList<(string Hash, string Code)> failed)
        {
            var j = new CanonicalJson().Str("t", "err").Str("ref", reference).Str("code", code).Str("session_id", sessionId);
            if (why is not null && (code == Busy || Array.IndexOf(RelayReplies.CodesWithWhy, code) >= 0)) j.Str("why", why);
            return Failed(j, failed).ToString();
        }

        private static CanonicalJson Failed(CanonicalJson j, IReadOnlyList<(string Hash, string Code)> failed) =>
            failed.Count == 0 ? j : j.Array("failed", failed.Select(f =>
                new CanonicalJson().Str("hash", f.Hash).Str("code", f.Code).ToString()));

        // What a session got, as the final reply: every picture that did not arrive is named in
        // `failed`, in header order and then any stray; the caption and the others reached the
        // session unless the line went by no route (that code, with its sentence) or there was
        // nothing to deliver at all (no caption and no picture saved: bad_picture).
        internal static string Final(
            string reference, string sessionId, string text, IReadOnlyList<(string Hash, string State)> pictures,
            IReadOnlyList<(string Hash, string Code)> strays, (string Code, string? Why)? routeErr)
        {
            var failed = pictures.Where(p => p.State != "saved").Select(p => (p.Hash, p.State)).Concat(strays).ToList();
            if (text.Length == 0 && pictures.All(p => p.State != "saved")) return ErrReply(reference, BadPicture, sessionId, null, failed);
            if (routeErr is { } err) return ErrReply(reference, err.Code, sessionId, err.Why, failed);
            return SentReply(reference, sessionId, failed);
        }

        // The contract's word for a code the receiving side or one of its routes gave. Routes built in
        // RelayInput already speak frames-v4; the receiving side's own fallbacks speak the peer link's.
        internal static string CodeOf(string code) => code switch
        {
            MirrorProtocol.ErrBadPicture => BadPicture,
            MirrorProtocol.ErrNoPane => RelayReplies.Untypeable,
            MirrorProtocol.ErrNotAtPrompt => RelayReplies.NotAtPrompt,
            MirrorProtocol.ErrTypeFailed or MirrorProtocol.ErrDeliverFailed or MirrorProtocol.ErrNotRegistered => RelayReplies.TypingFailed,
            _ => Array.IndexOf(RelayReplies.ErrCodes, code) >= 0 ? code : RelayReplies.TypingFailed,
        };

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    // What a message in flight came to: every picture that arrived whole, every one that did not,
    // and everything the receiving side needs to deliver it.
    internal sealed record FinishedPictures(
        string Phone, string Ref, string SessionId, string Text, IReadOnlyList<PicHeader> Header,
        IReadOnlyList<string?> Screened, IReadOnlyList<byte[]?> Bytes, IReadOnlyList<string?> Reassembly,
        IReadOnlyList<(string Hash, string Code)> Strays);

    // The pure half of frames-v31's reassembly (reassembly.*), keyed by phone: one message in flight
    // per phone, a repeated ref answered with what it was answered before, a part taken when its
    // from_byte is the bytes held, and a message done when every wanted picture is whole or has
    // failed, or 30 s after the last thing it took. Time comes in as an argument so the 30 s is a test.
    internal sealed class PhonePictures
    {
        internal enum Begun { Started, Busy, Repeat }

        private sealed class Picture(PicHeader header)
        {
            internal readonly PicHeader Header = header;
            internal readonly List<byte> Held = new();
            internal byte[]? Whole;
            internal string? Failure;
            internal bool Settled => Whole is not null || Failure is not null;
        }

        private sealed class Message(string reference, string sessionId, string text, IReadOnlyList<PicHeader> header, IReadOnlyList<string?> screened, DateTimeOffset at)
        {
            internal readonly string Ref = reference, SessionId = sessionId, Text = text;
            internal readonly IReadOnlyList<PicHeader> Header = header;
            internal readonly IReadOnlyList<string?> Screened = screened;
            internal readonly Dictionary<string, Picture> Wanted = new(StringComparer.Ordinal);
            internal readonly List<(string Hash, string Code)> Strays = new();
            internal DateTimeOffset LastAt = at;
            internal bool AllSettled => Wanted.Values.All(p => p.Settled);
        }

        private readonly object _gate = new();
        private readonly Dictionary<string, Message> _inFlight = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Phone, string Ref), (string Reply, DateTimeOffset Until)> _replies = new();

        // The header was accepted and answered with headerReply. Busy when this phone's last message is
        // still going (and a repeat of that very ref is a Repeat, not a Busy); Repeat carries what the
        // ref was last answered with.
        internal (Begun Kind, string? Reply) Begin(
            string phone, PicSendRequest header, IReadOnlyList<string?> screened, string headerReply, DateTimeOffset now)
        {
            lock (_gate)
            {
                foreach (var stale in _replies.Where(r => r.Value.Until <= now).Select(r => r.Key).ToList()) _replies.Remove(stale);
                if (_replies.TryGetValue((phone, header.Ref), out var given)) return (Begun.Repeat, given.Reply);
                if (_inFlight.ContainsKey(phone)) return (Begun.Busy, null);

                var message = new Message(header.Ref, header.SessionId, header.Text, header.Pics, screened, now);
                for (var i = 0; i < header.Pics.Count; i++)
                    if (screened[i] is null) message.Wanted[header.Pics[i].Hash] = new Picture(header.Pics[i]);
                _inFlight[phone] = message;
                _replies[(phone, header.Ref)] = (headerReply, now + PicFrames.RepeatWindow);
                return (Begun.Started, null);
            }
        }

        // What the final reply was, so a repeat of the ref gets it and the line is never sent twice.
        internal void Remember(string phone, string reference, string reply, DateTimeOffset now)
        {
            lock (_gate) _replies[(phone, reference)] = (reply, now + PicFrames.RepeatWindow);
        }

        // One part. A part for a message that is not this phone's one in flight is dropped, with no reply.
        internal void Part(string phone, PicPartRequest part, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (!_inFlight.TryGetValue(phone, out var message) || part.PicRef != message.Ref || part.Hash is null) return;

                if (!message.Wanted.TryGetValue(part.Hash, out var picture))
                {
                    // A hash the header named but the desk refused has already failed; one it never named is
                    // named in failed as a bad part, once.
                    if (!message.Header.Any(h => h.Hash == part.Hash) && !message.Strays.Any(s => s.Hash == part.Hash))
                        message.Strays.Add((part.Hash, PicFrames.BadPart));
                    return;
                }
                if (picture.Settled) return;

                var total = picture.Header.BytesTotal;
                if (part.Data is not { } data || part.FromByte is not { } at || !Base64Url.Valid(data) || part.BytesTotal != total)
                {
                    picture.Failure = PicFrames.BadPart;
                    return;
                }

                var raw = Base64Url.Decode(data);
                var held = picture.Held.Count;
                if (at == held)
                {
                    if (held + raw.Length > total) { picture.Failure = PicFrames.BadPart; return; }
                    picture.Held.AddRange(raw);
                    message.LastAt = now;
                    if (picture.Held.Count == total)
                    {
                        var all = picture.Held.ToArray();
                        if (Convert.ToHexString(SHA256.HashData(all)).Equals(picture.Header.Hash, StringComparison.OrdinalIgnoreCase)) picture.Whole = all;
                        else picture.Failure = PicFrames.BadHash;
                    }
                }
                else if (at < held)
                {
                    // An identical duplicate is ignored; the same offset with other bytes is not.
                    if (at + raw.Length > held || !picture.Held.GetRange((int)at, raw.Length).SequenceEqual(raw)) picture.Failure = PicFrames.BadPart;
                }
                else picture.Failure = PicFrames.MissingPart;
            }
        }

        // The messages that are done now, removed: every wanted picture whole or failed, or 30 s since the
        // last part taken (a picture still short then is missing_part).
        internal IReadOnlyList<FinishedPictures> TakeFinished(DateTimeOffset now)
        {
            var finished = new List<FinishedPictures>();
            lock (_gate)
            {
                foreach (var (phone, message) in _inFlight.ToList())
                {
                    if (!message.AllSettled && now - message.LastAt < PicFrames.PartTimeout) continue;
                    _inFlight.Remove(phone);

                    var bytes = new List<byte[]?>();
                    var reassembly = new List<string?>();
                    foreach (var h in message.Header)
                    {
                        message.Wanted.TryGetValue(h.Hash, out var p);
                        bytes.Add(p?.Whole);
                        reassembly.Add(p is null ? null : p.Whole is not null ? null : p.Failure ?? PicFrames.MissingPart);
                    }
                    finished.Add(new FinishedPictures(phone, message.Ref, message.SessionId, message.Text, message.Header,
                        message.Screened, bytes, reassembly, message.Strays));
                }
            }
            return finished;
        }
    }

    // base64url without padding (frames-v31 pic_part.data): the alphabet A-Z a-z 0-9 - _, no `=`, and a
    // length that is not 1 mod 4.
    internal static class Base64Url
    {
        internal static bool Valid(string s)
        {
            if (s.Length == 0 || s.Length % 4 == 1) return false;
            foreach (var c in s)
                if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) return false;
            return true;
        }

        internal static byte[] Decode(string s)
        {
            var b64 = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '='));
        }
    }
}
