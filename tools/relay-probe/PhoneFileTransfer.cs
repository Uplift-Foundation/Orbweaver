using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Orbweaver
{
    // CB-363 (frames-v24): the phone's half of one file fetch, as the stand-in phone runs it. The checks are the ones
    // the architect's plan gives the phones' FileTransfer, so a probe run proves the desk's windows pass what a phone
    // will hold them to, not merely that bytes arrived:
    //
    //   a window counts only if its ref is the outstanding request's, its stamp and bytes_total equal the first
    //   window's, bytes_total is at most max_file_bytes, from_byte equals the bytes received so far, data is unpadded
    //   base64url (empty only when the total is 0), and no more than max_windows_per_request answered one request.
    //
    // Any violation fails the transfer. A frame for another ref is ignored, never an error: it belongs to something
    // else this phone asked for. Pure: it builds request plaintexts and reads replies; the caller sends and receives.
    // Compiled into tests/UnitTests too, which drives it against windows the desk's own code built.
    internal sealed class PhoneFileTransfer
    {
        internal const long MaxFileBytes = 52_428_800;
        internal const int MaxWindowsPerRequest = 8;

        internal enum Step { Continue, BatchDone, Complete, Same, Refused, Failed }

        private readonly string _sessionId;
        private readonly string _path;
        private readonly MemoryStream _data = new();
        private string? _outstanding;
        private int _windowsThisRequest;
        private readonly bool _resuming;

        internal PhoneFileTransfer(string sessionId, string path, long fromByte = 0, string? stamp = null)
        {
            _sessionId = sessionId;
            _path = path;
            Received = fromByte;
            Stamp = stamp;
            _resuming = fromByte > 0;
        }

        internal long Received { get; private set; }
        internal string? Stamp { get; private set; }
        internal long? Total { get; private set; }
        internal int Windows { get; private set; }
        internal int Batches { get; private set; }
        internal string? Code { get; private set; }
        internal string? Why { get; private set; }
        internal string? Failure { get; private set; }
        internal byte[] Bytes => _data.ToArray();
        internal string Sha256 => Convert.ToHexString(SHA256.HashData(_data.ToArray())).ToLowerInvariant();

        // The next request's plaintext: from_byte is what has arrived, and the stamp once one is known (the first
        // request carries one only when the caller started with it, as a cached copy does).
        internal string NextRequest()
        {
            var j = new CanonicalJson().Str("t", FileFrames.RequestType).Str("session_id", _sessionId).Str("path", _path)
                .Num("from_byte", Received);
            if (Stamp is not null) j.Str("stamp", Stamp);
            return j.ToString();
        }

        internal void Sent(string reference)
        {
            _outstanding = reference;
            _windowsThisRequest = 0;
            Batches++;
        }

        internal Step Accept(JsonElement msg)
        {
            if (Str(msg, "ref") != _outstanding || _outstanding is null) return Step.Continue;
            switch (Str(msg, "t"))
            {
                case "ok" when Str(msg, "code") == FileFrames.Same:
                    Code = FileFrames.Same;
                    return Step.Same;
                case "err":
                    Code = Str(msg, "code");
                    Why = Str(msg, "why");
                    return Step.Refused;
                case "file":
                    return Window(msg);
                default:
                    return Fail("an unexpected reply");
            }
        }

        private Step Window(JsonElement w)
        {
            if (++_windowsThisRequest > MaxWindowsPerRequest) return Fail("more windows than one request allows");
            // A resumed transfer, or any window after the first, continues one version.
            if (Str(w, "stamp") is not { } stamp || !FileFrames.StampOk(stamp)) return Fail("a bad stamp");
            if ((Total is not null || _resuming) && stamp != Stamp) return Fail("the stamp changed");
            if (!Long(w, "bytes_total", out var total) || total < 0 || total > MaxFileBytes) return Fail("a bad total");
            if (MirrorProtocol.ParseFileStamp(stamp)!.Value.Size != total) return Fail("a stamp whose size is not the total");
            if (Total is { } t && t != total) return Fail("the total changed");
            if (!Long(w, "from_byte", out var from) || from != Received) return Fail("a window out of order");
            if (Str(w, "data") is not { } data || Decode(data) is not { } bytes) return Fail("data that is not base64url");
            if (bytes.Length == 0 && total != 0) return Fail("an empty window");
            if (from + bytes.Length > total) return Fail("more bytes than the total");

            Stamp = stamp;
            Total = total;
            _data.Write(bytes);
            Received += bytes.Length;
            Windows++;
            if (Received == total) return Step.Complete;
            return _windowsThisRequest == MaxWindowsPerRequest ? Step.BatchDone : Step.Continue;
        }

        private Step Fail(string why)
        {
            Failure = $"The file didn't arrive intact: {why}.";
            return Step.Failed;
        }

        // Unpadded base64url only: '=' and the standard alphabet's '+' and '/' are refused.
        internal static byte[]? Decode(string data)
        {
            if (data.Length % 4 == 1) return null;
            foreach (var c in data)
                if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) return null;
            var padded = data.Replace('-', '+').Replace('_', '/') + new string('=', (4 - data.Length % 4) % 4);
            return Convert.FromBase64String(padded);
        }

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static bool Long(JsonElement e, string name, out long value)
        {
            value = 0;
            return e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out value);
        }

        internal string Report(TimeSpan elapsed) => string.Create(CultureInfo.InvariantCulture,
            $"bytes={Received} sha256={Sha256} windows={Windows} batches={Batches} elapsed_ms={elapsed.TotalMilliseconds:F0}");
    }
}
