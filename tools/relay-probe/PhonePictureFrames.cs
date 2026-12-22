using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // CB-584 (frames-v31): the stand-in phone's `send-pictures` verb. The frames are built the way a phone builds
    // them (the header in the contract's key order, the parts cut greedily at 40,000 bytes of canonical plaintext),
    // so the bytes the probe sends are the bytes a test feeds the desk's own reader, and what QA sends a real desk
    // from the mini is the same as what the unit tests replay. Its own file, linked into tests/UnitTests like
    // PhoneFileTransfer.
    //
    // The probe is not a phone and does not shrink a picture: it sends the file it is given, PNG or JPEG, as it
    // is, which is what makes a deliberately wrong file (text declared as a picture) a negative control.
    internal sealed class PhonePictureSend
    {
        internal const int PartPlaintextBytes = 40_000;

        internal sealed record Picture(string Hash, string Mime, byte[] Bytes);

        internal PhonePictureSend(string sessionId, string text, IReadOnlyList<Picture> pictures)
        {
            SessionId = sessionId;
            Text = text;
            Pictures = pictures;
        }

        internal string SessionId { get; }
        internal string Text { get; }
        internal IReadOnlyList<Picture> Pictures { get; }

        // PNG or JPEG by the file's own first bytes, which is what the phone would write on the wire; anything
        // else is sent as `declaredMime` (or application/octet-stream), so a refusal can be asked for.
        internal static Picture Of(byte[] bytes, string? declaredMime = null)
        {
            var mime = declaredMime
                ?? (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 ? "image/png"
                    : bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? "image/jpeg" : "application/octet-stream");
            return new Picture(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), mime, bytes);
        }

        private static string Q(string s) => CanonicalJson.Quote(s);

        // {"t":"pic_send","session_id":…,"text":…,"pics":[{"hash","mime","bytes_total"}…]}
        internal string Header() =>
            new CanonicalJson().Str("t", "pic_send").Str("session_id", SessionId).Str("text", Text)
                .Array("pics", Pictures.Select(p => new CanonicalJson().Str("hash", p.Hash).Str("mime", p.Mime).Num("bytes_total", p.Bytes.Length).ToString())).ToString();

        private static string Part(string reference, Picture p, int from, int count) =>
            new CanonicalJson().Str("t", "pic_part").Str("ref", reference).Str("hash", p.Hash).Num("bytes_total", p.Bytes.Length)
                .Num("from_byte", from).Str("data", Base64Url(p.Bytes.AsSpan(from, count))).ToString();

        private static string Base64Url(ReadOnlySpan<byte> raw) => Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        // One picture's parts, in order: each as many raw bytes as still fit 40,000 bytes of plaintext, the last
        // whatever is left.
        internal static IEnumerable<string> Parts(string reference, Picture p)
        {
            var at = 0;
            while (at < p.Bytes.Length)
            {
                // Start at what the frame has room for: its bytes around an empty "data", then four base64url
                // characters for every three raw bytes. Walking down from 40,000 rebuilt a ~50 KB frame some ten
                // thousand times per full part.
                var room = PartPlaintextBytes - Encoding.UTF8.GetByteCount(Part(reference, p, at, 0));
                var count = Math.Min(p.Bytes.Length - at, room * 3 / 4);
                while (Encoding.UTF8.GetByteCount(Part(reference, p, at, count)) > PartPlaintextBytes) count--;
                yield return Part(reference, p, at, count);
                at += count;
            }
        }

        // The parts of every picture the desk wants, in header order (what `want` names, never anything else).
        internal IEnumerable<string> PartsFor(string reference, IReadOnlyCollection<string> want) =>
            Pictures.Where(p => want.Contains(p.Hash)).SelectMany(p => Parts(reference, p));

        // The `want` of a pic_ready reply, or null when the reply is something else (the final reply, or an err).
        internal static IReadOnlyList<string>? Want(JsonElement reply) =>
            reply.TryGetProperty("code", out var code) && code.GetString() == "pic_ready" && reply.TryGetProperty("want", out var want)
                ? want.EnumerateArray().Select(w => w.GetString()!).ToList() : null;

        // One line to say what a final reply was.
        internal static string Describe(JsonElement reply)
        {
            string S(string n) => reply.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var failed = reply.TryGetProperty("failed", out var f)
                ? " failed=[" + string.Join(",", f.EnumerateArray().Select(x => x.GetProperty("hash").GetString()![..8] + ":" + x.GetProperty("code").GetString())) + "]" : "";
            return $"{S("t")} {S("code")}{(S("why").Length > 0 ? $" why=\"{S("why")}\"" : "")}{failed}";
        }
    }
}
