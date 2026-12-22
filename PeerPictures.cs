using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Orbweaver
{
    // CB-583: pictures pasted into a remote session's chat panel, and what crosses the peer link
    // to carry them (the PICS request).
    //
    // Pure: bytes and numbers in, decisions out, no disk and no socket, so each limit, each
    // refusal and the container's shape is a unit case rather than a far machine misbehaving on
    // cue. Both machines run these same functions, on purpose: the near side checks a message
    // before it is sent so nothing hopeless crosses, and the far side checks it again because a
    // peer is never trusted to have checked (it may be an older or a hand-written client).
    internal static class PeerPictures
    {
        // The limits are new with this ticket. A local paste has none today (ChatAttachments
        // only writes a PNG and sweeps after six hours); a message that crosses a link to
        // another machine has to be bounded, because the far side holds every piece in memory
        // until the last one lands.
        public const int MaxPictures = 8;
        public const long MaxPictureBytes = 20L * 1024 * 1024;
        public const long MaxMessageBytes = 50L * 1024 * 1024;

        // Why one picture did not go. A code, never a sentence: the near side words it.
        public const string TooMany = "too_many";
        public const string TooLarge = "too_large";
        public const string OverMessage = "over_message";
        public const string NotPicture = "not_picture";
        public const string Unreadable = "unreadable";
        public const string Unsaved = "unsaved";
        public const string NoPictures = "no_pictures";

        // The far side's own limits can differ from what this side thought (a peer on another
        // build), so it names what it refused in the reply and this side reads the same code.
        public static bool IsKnownReason(string? code) =>
            code is TooMany or TooLarge or OverMessage or NotPicture or Unreadable or Unsaved or NoPictures;

        // Which of these sizes (in the order the pictures were pasted) fit, as a reason for each
        // one that does not and null for each that does. The first MaxPictures are the ones in
        // play; a picture past that is too_many whatever its size. A picture over MaxPictureBytes
        // is too_large and takes nothing from the message budget. The pictures that remain are
        // taken in order while the running total stays within MaxMessageBytes, and one that would
        // push it over is over_message (a later, smaller one may still fit).
        public static IReadOnlyList<string?> Screen(IReadOnlyList<long> sizes)
        {
            var reasons = new string?[sizes.Count];
            long total = 0;

            for (var i = 0; i < sizes.Count; i++)
            {
                if (i >= MaxPictures) { reasons[i] = TooMany; continue; }
                if (sizes[i] > MaxPictureBytes) { reasons[i] = TooLarge; continue; }
                if (total + sizes[i] > MaxMessageBytes) { reasons[i] = OverMessage; continue; }
                total += sizes[i];
            }

            return reasons;
        }

        // What these bytes really are, by their own first bytes and never by a name or a type
        // somebody sent: "png", "jpg" or null. Only these two are saved on the far machine,
        // because they are the two a CLI's reader opens from a path.
        public static string? KindOf(ReadOnlySpan<byte> bytes)
        {
            ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            if (bytes.Length > png.Length && bytes[..png.Length].SequenceEqual(png)) return "png";
            if (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "jpg";
            return null;
        }

        // The line a local paste types: the caption, then every path as its own word. Shared by
        // the local session and the far side's handler so a remote paste reads to the far CLI
        // exactly as a local one does.
        public static string TypedLine(string caption, IReadOnlyList<string> paths) =>
            paths.Aggregate(caption.Trim(), (line, path) => line.Length == 0 ? path : line + " " + path);

        // --- the container ---------------------------------------------------------------
        //
        // One PICS message is one payload, cut into PictureChunkBytes pieces by the client and
        // reassembled by MirrorAssembly on the far side, the way a FILE answer is (the other
        // way round). The payload holds the caption and the pictures, and nothing about them
        // but their bytes: no names and no types, because the far side trusts neither.
        //
        //   "PICS1" | int32 caption length | caption (UTF-8) | int32 count | count x (int32 length | bytes)
        //
        // Lengths are big-endian and are checked against what is left before anything is
        // allocated, so a lying length costs a refusal and not memory.

        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("PICS1");

        public static byte[] Encode(string caption, IReadOnlyList<byte[]> pictures)
        {
            var text = Encoding.UTF8.GetBytes(caption);
            using var ms = new System.IO.MemoryStream();
            ms.Write(Magic);
            WriteInt(ms, text.Length);
            ms.Write(text);
            WriteInt(ms, pictures.Count);
            foreach (var picture in pictures)
            {
                WriteInt(ms, picture.Length);
                ms.Write(picture);
            }
            return ms.ToArray();
        }

        // The caption and pictures in a container, or null when it is not one: wrong magic, a
        // length that runs past the end, bytes left over, or more pictures than MaxPictures * 2
        // (a count only a hostile peer sends; the limits then answer for everything under it).
        public static (string Caption, IReadOnlyList<byte[]> Pictures)? Decode(byte[] payload)
        {
            var at = 0;
            if (payload.Length < Magic.Length || !payload.AsSpan(0, Magic.Length).SequenceEqual(Magic)) return null;
            at += Magic.Length;

            if (!TryReadInt(payload, ref at, out var textLength) || textLength > payload.Length - at) return null;
            var caption = Encoding.UTF8.GetString(payload, at, textLength);
            at += textLength;

            if (!TryReadInt(payload, ref at, out var count) || count > MaxPictures * 2) return null;

            var pictures = new List<byte[]>(count);
            for (var i = 0; i < count; i++)
            {
                if (!TryReadInt(payload, ref at, out var length) || length > payload.Length - at) return null;
                pictures.Add(payload.AsSpan(at, length).ToArray());
                at += length;
            }

            return at == payload.Length ? (caption, pictures) : null;
        }

        private static void WriteInt(System.IO.Stream to, int value) =>
            to.Write([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

        private static bool TryReadInt(byte[] from, ref int at, out int value)
        {
            value = 0;
            if (from.Length - at < 4) return false;
            value = (from[at] << 24) | (from[at + 1] << 16) | (from[at + 2] << 8) | from[at + 3];
            at += 4;
            return value >= 0;
        }

        // The most a message that obeys the limits can occupy once it is a container: the pictures,
        // a 1 MB allowance for the caption (a person's message is not otherwise bounded here) and
        // the container's own few bytes.
        public const long MaxBufferedBytes = MaxMessageBytes + 1024 * 1024 + 4096;

        // The most pieces a message that obeys the limits can take: the pictures, the caption's
        // allowance and the container's own bytes, over the piece size, rounded up. A first piece
        // that says more is refused before a second is buffered.
        public static int MaxPieces =>
            (int)((MaxBufferedBytes + MirrorProtocol.PictureChunkBytes - 1) / MirrorProtocol.PictureChunkBytes);

        // --- what the far side says back ---------------------------------------------------

        // `rej` on an OK or an ERR: "0:too_large,2:not_picture", the index of each picture that
        // did not arrive, in the order it was sent, and why. Colon and comma are not the frame's
        // separators (BuildFrame refuses `;` and `=` only).
        public static string EncodeRejected(IReadOnlyList<(int Index, string Code)> rejected) =>
            string.Join(",", rejected.Select(r => $"{r.Index}:{r.Code}"));

        public static IReadOnlyList<(int Index, string Code)> ParseRejected(string? field)
        {
            var result = new List<(int, string)>();
            if (string.IsNullOrEmpty(field)) return result;

            foreach (var part in field.Split(','))
            {
                var colon = part.IndexOf(':');
                if (colon <= 0 || !int.TryParse(part.AsSpan(0, colon), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var index))
                    continue;

                var code = part[(colon + 1)..];
                result.Add((index, IsKnownReason(code) ? code : NotPicture));
            }

            return result;
        }

        // The far paths of the pictures it kept, carried as the payload-free field `pth`
        // (base64 of the paths joined by a newline), so the near side can recognise the line the
        // far transcript echoes back.
        public static string EncodePaths(IReadOnlyList<string> paths) =>
            MirrorProtocol.Encode(string.Join("\n", paths));

        public static IReadOnlyList<string> ParsePaths(string? field) =>
            string.IsNullOrEmpty(field)
                ? Array.Empty<string>()
                : MirrorProtocol.Decode(field).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
}
