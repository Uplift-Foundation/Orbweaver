using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orbweaver
{
    // CB-363 (frames-v24, Orbweaver-Mobile contracts/frames-v24.json): a phone opening a file a chat linked to.
    //
    // The phone sends `file_request` (class action, unsigned: like list_dir it reads and changes nothing) naming a
    // local session of this desk and the decoded path its ChatMarkdown produced. The desk answers with at most
    // MaxWindowsPerRequest `file` windows (class chat, ck Ck("file:" + ref), online only), or `ok file_same` when the
    // phone's stamp still matches, or one `err`. The phone asks for the next batch itself, with `from_byte` = bytes
    // received and the `stamp` it was given, so a transfer is a series of short pulls rather than one long push:
    // the relay forwards inside the sender's read loop, and eight frames bound how long one file can hold every
    // other frame this desk sends. Cancelling is the phone not asking again, resuming after a dropped socket is the
    // same request, and the desk holds nothing between batches and re-runs the whole policy on every one.
    //
    // A shape fault parses to a request the handler answers bad_frame, as ListDirRequest does, because the
    // contract's order is the rate limit first: a flood of malformed frames must cost the desk one counter.
    internal sealed record FileRequest(string Ref, string? SessionId, string? Path, long FromByte, string? Stamp, bool ShapeOk)
        : RelayRequest(Ref);

    internal static class FileFrames
    {
        internal const string RequestType = "file_request";
        internal const string WindowType = "file";
        internal const string Cap = "open_file";
        internal const string CkPrefix = "file:";
        internal static string CkFor(string reference) => CkPrefix + reference;

        // The ok code for a from_byte 0 request whose stamp still matches the file: no bytes cross.
        internal const string Same = "file_same";

        // The refusals v24 adds to frames-v4's err codes. forbidden_path, unreadable and rate_limited are v11's.
        internal const string Busy = "busy", NotFound = "not_found", TooLarge = "too_large",
            NotOpenable = "not_openable", Changed = "changed";

        // max_file_bytes: the desktop's peer-link cap, so a file that opens on the desk from a remote session
        // opens on the phone too. Its own contract number, so QA's 50 MB measurement can lower it alone.
        internal const long MaxBytes = MirrorProtocol.MaxFileBytes;

        // max_windows_per_request, and the canonical bound on one window (v4/v5/v21's).
        internal const int MaxWindowsPerRequest = 8;
        internal const int MaxWindowBytes = TranscriptWatch.MaxWindowBytes;

        internal const int MaxStampChars = 40;

        // from_byte's ceiling: 2^53 - 1, the largest integer both phones' JSON numbers hold exactly.
        internal const long MaxFromByte = 9_007_199_254_740_991;

        // not_openable's `why`: one of three fixed sentences, at most 140 characters, written for a phone.
        internal const string ExecutableWhy = "Executable files can't be opened from the phone.";
        internal const string KindWhy = "Only documents, images, audio and video open from the phone.";
        internal const string OtherWhy = "That file can't be opened from the phone.";

        // `<mtime ms, optional leading minus>-<size digits>`, MirrorProtocol.ParseFileStamp's grammar written
        // strictly: no plus sign, no spaces, and both halves must fit a long.
        private static readonly Regex StampShape = new(@"^-?[0-9]+-[0-9]+$", RegexOptions.CultureInvariant);

        internal static bool StampOk(string stamp) =>
            stamp.Length <= MaxStampChars && StampShape.IsMatch(stamp) && MirrorProtocol.ParseFileStamp(stamp) is not null;

        // path: 1 to 4,096 UTF-8 bytes, no C0 or DEL, no Unicode format character (PeerFileRules.ShapeOk).
        // from_byte: a JSON integer from 0 to 2^53 - 1 (no fraction, no exponent). stamp: optional, required when
        // from_byte > 0.
        internal static FileRequest Parse(JsonElement f, string reference)
        {
            string? Str(string name) => f.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var sid = Str("session_id");
            var path = Str("path");
            var ok = !string.IsNullOrEmpty(sid) && path is not null && PeerFileRules.ShapeOk(path);

            long from = 0;
            if (!f.TryGetProperty("from_byte", out var fb) || fb.ValueKind != JsonValueKind.Number || !fb.TryGetInt64(out from) || from < 0 || from > MaxFromByte)
                ok = false;

            string? stamp = null;
            if (f.TryGetProperty("stamp", out var s))
            {
                stamp = s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                if (stamp is null || !StampOk(stamp)) ok = false;
            }
            if (from > 0 && stamp is null) ok = false;

            return new FileRequest(reference, string.IsNullOrEmpty(sid) ? null : sid, ok ? path : null, ok ? from : 0, ok ? stamp : null, ok);
        }

        // The windows one batch is cut into, before a byte is read: (from_byte, bytes) for each. Greedy and maximal,
        // as v5's and v21's chunkers are: each window carries as many bytes as keep its whole canonical JSON, with its
        // own from_byte at its real width, within MaxWindowBytes, so every window but the one reaching bytes_total is
        // full. A window's size depends only on the lengths of its fields (base64url needs no escaping), which is why
        // the plan can be made from the numbers alone. At most MaxWindowsPerRequest; a zero-length file is one window
        // carrying nothing. `from` is at most `total`.
        internal static IReadOnlyList<(long From, int Count)> Plan(string reference, string stamp, long total, long from)
        {
            var plan = new List<(long, int)>();
            do
            {
                var empty = Encoding.UTF8.GetByteCount(Frame(reference, stamp, total, from, ""));
                var room = MaxWindowBytes - empty;
                // Characters of data that fit; n bytes encode to 4 * (n / 3) + (0, 2 or 3) characters unpadded.
                var fit = room / 4 * 3 + (room % 4) switch { 2 => 1, 3 => 2, _ => 0 };
                var take = (int)Math.Min(Math.Max(1, fit), total - from);
                plan.Add((from, take));
                from += take;
            } while (from < total && plan.Count < MaxWindowsPerRequest);
            return plan;
        }

        internal static string Window(string reference, string stamp, long total, long from, ReadOnlySpan<byte> data) =>
            Frame(reference, stamp, total, from, MusePictureFrames.Base64Url(data));

        private static string Frame(string reference, string stamp, long total, long from, string data) =>
            new CanonicalJson().Str("t", WindowType).Str("ref", reference).Str("stamp", stamp)
                .Num("bytes_total", total).Num("from_byte", from).Str("data", data).ToString();
    }
}
