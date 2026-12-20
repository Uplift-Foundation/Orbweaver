using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using SkiaSharp;

namespace Orbweaver
{
    // CB-521 round 2 (frames-v21 chat_image): a Muse chat picture as the bytes the desk will serve a phone, and the
    // bounded store that holds them by hash. The agent's picture can be any size Muse made; what goes on the wire
    // is a JPEG whose longest side is at most 1280 px and whose size is at most 600,000 bytes, so CB-322 (an 11 MB
    // picture wedged the peer link for a minute) cannot happen here. An animated picture is its first frame.
    //
    // The hash is of the bytes served, not of the source, so a phone verifies exactly what it assembled, and a
    // hash is answered only if it was offered on a line: nothing else this machine holds can be read through it.
    internal sealed class MusePictureOffer
    {
        internal const int MaxSide = 1280;
        internal const int MinSide = 64;
        internal const int MaxBytes = 600_000;
        internal const int Capacity = 32;
        internal const long MaxSourceBytes = 20L * 1024 * 1024;
        internal const string Mime = "image/jpeg";
        internal static readonly int[] Qualities = [80, 60];

        internal sealed record Offered(string Hash, string Mime, byte[] Bytes);

        internal delegate byte[]? Encoder(SKBitmap bitmap, int quality);

        // The ladder: longest side at most 1280, quality 80 then 60, then the side halves, until it fits. Null when
        // the source is not a picture Skia reads, is over the source cap, or cannot be brought under the budget
        // before the side falls below 64 px: that picture is not offered, and its line carries no img.
        internal static Offered? Encode(byte[] source, Encoder? encode = null)
        {
            if (source.Length == 0 || source.Length > MaxSourceBytes) return null;
            encode ??= SkiaJpeg;
            using var decoded = DecodeFirstFrame(source);
            if (decoded is null) return null;
            var side = Math.Min(MaxSide, Math.Max(decoded.Width, decoded.Height));
            // A picture smaller than 64 px is still tried once at its own size: the floor is for halving, not for admitting.
            while (true)
            {
                using var scaled = Scaled(decoded, side);
                foreach (var quality in Qualities)
                {
                    var bytes = encode(scaled, quality);
                    if (bytes is { Length: > 0 } && bytes.Length <= MaxBytes)
                        return new Offered(HashOf(bytes), Mime, bytes);
                }
                if (side / 2 < MinSide) return null;
                side /= 2;
            }
        }

        internal static string HashOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        private static SKBitmap? DecodeFirstFrame(byte[] source)
        {
            try
            {
                using var data = SKData.CreateCopy(source);
                using var codec = SKCodec.Create(data);
                if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0) return null;
                var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                var bitmap = new SKBitmap(info);
                var result = codec.GetPixels(info, bitmap.GetPixels());
                if (result is SKCodecResult.Success or SKCodecResult.IncompleteInput) return bitmap;
                bitmap.Dispose();
                return null;
            }
            catch (Exception) { return null; }
        }

        // The picture at `side` on its longer side (never enlarged), on white: JPEG has no alpha, and a
        // transparent picture left to the encoder comes out black.
        private static SKBitmap Scaled(SKBitmap source, int side)
        {
            var longer = Math.Max(source.Width, source.Height);
            var scale = Math.Min(1.0, (double)side / longer);
            var w = Math.Max(1, (int)Math.Round(source.Width * scale));
            var h = Math.Max(1, (int)Math.Round(source.Height * scale));
            var target = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using var canvas = new SKCanvas(target);
            canvas.Clear(SKColors.White);
            using var resized = scale < 1.0 ? source.Resize(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.High) : null;
            canvas.DrawBitmap(resized ?? source, 0, 0);
            return target;
        }

        internal static byte[]? SkiaJpeg(SKBitmap bitmap, int quality)
        {
            using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, quality);
            return data?.ToArray();
        }

        // ---- the store ---------------------------------------------------------

        private readonly object _gate = new();
        private readonly Dictionary<string, Offered> _byHash = new(StringComparer.Ordinal);
        private readonly LinkedList<string> _age = new();
        private readonly Dictionary<string, int> _pins = new(StringComparer.Ordinal);
        private readonly int _capacity;

        internal MusePictureOffer(int capacity = Capacity) { _capacity = capacity; }

        internal static MusePictureOffer Shared { get; } = new();

        internal int Count { get { lock (_gate) return _byHash.Count; } }

        // Encodes and holds the picture, returning what was offered, or null when it cannot be. A picture already
        // held under its served hash is not held twice. The oldest is let go past the capacity, and a phone that
        // asks for it after that is told unknown_image and asks again when the line scrolls near.
        internal Offered? Add(byte[] source, Encoder? encode = null)
        {
            if (Encode(source, encode) is not { } offered) return null;
            Hold(offered);
            return offered;
        }

        internal void Hold(Offered offered)
        {
            lock (_gate)
            {
                if (_byHash.ContainsKey(offered.Hash)) { Touch(offered.Hash); return; }
                _byHash[offered.Hash] = offered;
                _age.AddLast(offered.Hash);
                // The oldest unpinned goes first. A picture a held chat's line still names is pinned, so a long chat
                // full of pictures is not answered unknown_image for its own lines; what bounds that is the chat itself.
                while (_byHash.Count > _capacity && _age.FirstOrDefault(h => !_pins.ContainsKey(h)) is { } oldest)
                {
                    _age.Remove(oldest);
                    _byHash.Remove(oldest);
                }
            }
        }

        // Held against eviction until as many Unpin calls as Pin calls. A thread pins what its rows name and unpins on
        // its last release.
        internal void Pin(string hash)
        {
            lock (_gate) _pins[hash] = _pins.GetValueOrDefault(hash) + 1;
        }

        internal void Unpin(string hash)
        {
            lock (_gate)
            {
                if (!_pins.TryGetValue(hash, out var n)) return;
                if (n <= 1) _pins.Remove(hash); else _pins[hash] = n - 1;
            }
        }

        // Only a hash offered on a line is answered, from the bytes offered under it.
        internal Offered? ByHash(string hash)
        {
            lock (_gate)
            {
                if (!_byHash.TryGetValue(hash, out var o)) return null;
                Touch(hash);
                return o;
            }
        }

        private void Touch(string hash)
        {
            _age.Remove(hash);
            _age.AddLast(hash);
        }
    }

    // frames-v21 chat_image windows, pure: {"t":"chat_image","hash","mime","bytes_total","from_byte","data"}, `data` the
    // bytes as base64url without padding, each window's whole JSON at most 48,000 bytes (the same measure v5 holds a
    // window to), in order, the last carrying whatever is left.
    internal static class MusePictureFrames
    {
        internal const string Ck = "cimg:";
        internal static string CkFor(string hash) => Ck + hash;

        // Greedy and maximal, as v5's window chunker is: each window takes as many bytes as keep its whole JSON, with its
        // own from_byte and bytes_total at their real widths, within the budget, so every window but the last is full.
        internal static IReadOnlyList<string> Windows(string hash, string mime, byte[] bytes)
        {
            var windows = new List<string>();
            var from = 0;
            do
            {
                var empty = new CanonicalJson().Str("t", "chat_image").Str("hash", hash).Str("mime", mime)
                    .Num("bytes_total", bytes.Length).Num("from_byte", from).Str("data", "").ToString();
                // Characters of data that fit; n bytes encode to 4 * (n / 3) + (0, 2 or 3) characters unpadded.
                var room = TranscriptWatch.MaxWindowBytes - System.Text.Encoding.UTF8.GetByteCount(empty);
                var fit = room / 4 * 3 + (room % 4) switch { 2 => 1, 3 => 2, _ => 0 };
                var take = Math.Min(Math.Max(1, fit), bytes.Length - from);
                windows.Add(new CanonicalJson().Str("t", "chat_image").Str("hash", hash).Str("mime", mime)
                    .Num("bytes_total", bytes.Length).Num("from_byte", from)
                    .Str("data", Base64Url(bytes.AsSpan(from, take))).ToString());
                from += take;
            } while (from < bytes.Length);
            return windows;
        }

        internal static string Base64Url(ReadOnlySpan<byte> data) =>
            Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
