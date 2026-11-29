using System.Security.Cryptography;
using System.Text.Json;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2 (frames-v21 chat_image): the picture a phone is offered, the store that holds it by hash, and the
// windows it is sent in.
public class MusePictureOfferTests
{
    private static byte[] Png(int w, int h, SKColor? colour = null, bool alpha = false)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, alpha ? SKAlphaType.Premul : SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(alpha ? SKColors.Transparent : colour ?? new SKColor(200, 60, 40));
            using var paint = new SKPaint { Color = SKColors.Blue };
            canvas.DrawCircle(w / 2f, h / 2f, Math.Min(w, h) / 3f, paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static SKBitmap Decode(byte[] jpeg) => SKBitmap.Decode(jpeg);

    [Fact]
    public void A_small_picture_is_a_jpeg_at_its_own_size_and_the_hash_is_of_the_bytes_served()
    {
        var offered = MusePictureOffer.Encode(Png(300, 200))!;
        Assert.Equal("image/jpeg", offered.Mime);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(offered.Bytes)).ToLowerInvariant(), offered.Hash);
        Assert.True(PersonaFrames.IsHash(offered.Hash));
        using var back = Decode(offered.Bytes);
        Assert.Equal((300, 200), (back.Width, back.Height));
        Assert.True(offered.Bytes.Length <= MusePictureOffer.MaxBytes);
    }

    [Fact]
    public void A_large_picture_is_brought_down_to_1280_on_its_longer_side()
    {
        var offered = MusePictureOffer.Encode(Png(3000, 1500))!;
        using var back = Decode(offered.Bytes);
        Assert.Equal((1280, 640), (back.Width, back.Height));
    }

    [Fact]
    public void The_ladder_lowers_quality_then_halves_the_side_until_it_fits_and_stops_below_64()
    {
        var tried = new List<(int Side, int Quality)>();
        var fits = new Queue<bool>([false, false, false, true]);   // 1280/80, 1280/60, 640/80 too big; 640/60 fits
        var offered = MusePictureOffer.Encode(Png(2000, 1000), (bitmap, quality) =>
        {
            tried.Add((Math.Max(bitmap.Width, bitmap.Height), quality));
            return new byte[fits.Dequeue() ? 100 : MusePictureOffer.MaxBytes + 1];
        })!;
        Assert.Equal([(1280, 80), (1280, 60), (640, 80), (640, 60)], tried);
        Assert.Equal(100, offered.Bytes.Length);

        // Nothing ever fits: the side halves down past 64 and the picture is not offered.
        var sides = new List<int>();
        Assert.Null(MusePictureOffer.Encode(Png(2000, 1000), (bitmap, _) => { sides.Add(Math.Max(bitmap.Width, bitmap.Height)); return new byte[MusePictureOffer.MaxBytes + 1]; }));
        Assert.Equal([1280, 1280, 640, 640, 320, 320, 160, 160, 80, 80], sides);
    }

    [Fact]
    public void An_encoder_that_returns_nothing_is_a_picture_that_does_not_fit()
    {
        Assert.Null(MusePictureOffer.Encode(Png(100, 100), (_, _) => null));
        Assert.Null(MusePictureOffer.Encode(Png(100, 100), (_, _) => []));
    }

    [Fact]
    public void Bytes_that_are_not_a_picture_empty_or_over_the_source_cap_are_not_offered()
    {
        Assert.Null(MusePictureOffer.Encode("not a picture"u8.ToArray()));
        Assert.Null(MusePictureOffer.Encode([]));
        Assert.Null(MusePictureOffer.Encode(new byte[MusePictureOffer.MaxSourceBytes + 1]));
    }

    [Fact]
    public void A_transparent_picture_is_flattened_on_white_not_black()
    {
        var offered = MusePictureOffer.Encode(Png(64, 64, alpha: true))!;
        using var back = Decode(offered.Bytes);
        var corner = back.GetPixel(1, 1);
        Assert.True(corner.Red > 240 && corner.Green > 240 && corner.Blue > 240, $"corner was {corner}");
    }

    [Fact]
    public void A_gif_is_its_first_frame()
    {
        // The smallest valid GIF: Skia decodes frame 0 of any GIF, which is the only frame this ever takes.
        var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
        var offered = MusePictureOffer.Encode(gif);
        Assert.NotNull(offered);
        using var back = Decode(offered!.Bytes);
        Assert.Equal((1, 1), (back.Width, back.Height));
    }

    [Fact]
    public void The_store_holds_by_hash_answers_only_what_was_offered_and_lets_go_of_the_oldest()
    {
        var store = new MusePictureOffer(capacity: 2);
        var a = store.Add(Png(40, 40, new SKColor(10, 20, 30)))!;
        var b = store.Add(Png(50, 50, new SKColor(40, 50, 60)))!;
        Assert.Same(a, store.ByHash(a.Hash));
        Assert.Null(store.ByHash(new string('0', 64)));               // never offered
        store.Add(Png(60, 60, new SKColor(70, 80, 90)));              // a is the most recently used, so b goes
        Assert.Equal((2, false), (store.Count, store.ByHash(b.Hash) is not null));
        Assert.NotNull(store.ByHash(a.Hash));
        // The same bytes held again are not held twice.
        store.Hold(a);
        Assert.Equal(2, store.Count);
        Assert.Null(store.Add("junk"u8.ToArray()));
        Assert.NotNull(MusePictureOffer.Shared);
    }

    [Fact]
    public void A_pinned_picture_is_not_let_go_however_many_are_offered_after_it_until_it_is_unpinned()
    {
        var store = new MusePictureOffer(capacity: 2);
        var a = store.Add(Png(40, 40, new SKColor(10, 20, 30)))!;
        store.Pin(a.Hash);
        store.Pin(a.Hash);
        var others = Enumerable.Range(0, 6).Select(i => store.Add(Png(41 + i, 41 + i, new SKColor((byte)(60 + i), 9, 9)))!).ToList();
        Assert.NotNull(store.ByHash(a.Hash));                          // pinned: still answered
        Assert.Null(store.ByHash(others[0].Hash));                     // unpinned ones went in order
        store.Unpin(a.Hash);
        store.Add(Png(90, 90, new SKColor(1, 2, 3)));
        Assert.NotNull(store.ByHash(a.Hash));                          // one pin left
        store.Unpin(a.Hash);
        store.Unpin(a.Hash);                                           // an unpin with nothing pinned is nothing
        store.Unpin("never pinned");
        store.Add(Png(91, 91, new SKColor(3, 2, 1)));
        store.Add(Png(92, 92, new SKColor(5, 5, 5)));
        Assert.Null(store.ByHash(a.Hash));                             // now it ages out like any other
        Assert.True(store.Count <= 3);
    }

    [Fact]
    public void Windows_are_in_order_within_budget_and_reassemble_to_bytes_that_hash_to_the_hash()
    {
        var bytes = new byte[600_000];
        new Random(7).NextBytes(bytes);
        var hash = MusePictureOffer.HashOf(bytes);
        var windows = MusePictureFrames.Windows(hash, "image/jpeg", bytes);
        Assert.True(windows.Count > 12);
        var assembled = new List<byte>();
        long expectedFrom = 0;
        foreach (var json in windows)
        {
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) <= TranscriptWatch.MaxWindowBytes);
            var w = JsonDocument.Parse(json).RootElement;
            Assert.Equal(["t", "hash", "mime", "bytes_total", "from_byte", "data"], w.EnumerateObject().Select(p => p.Name));
            Assert.Equal((hash, 600_000L, expectedFrom), (w.GetProperty("hash").GetString(), w.GetProperty("bytes_total").GetInt64(), w.GetProperty("from_byte").GetInt64()));
            var data = w.GetProperty("data").GetString()!;
            Assert.DoesNotContain('=', data);
            Assert.DoesNotContain('+', data);
            Assert.DoesNotContain('/', data);
            var raw = Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/').PadRight((data.Length + 3) / 4 * 4, '='));
            assembled.AddRange(raw);
            expectedFrom += raw.Length;
        }
        // Maximal, as v5's chunker is: every window but the last is within one base64 group of the budget.
        Assert.All(windows.Take(windows.Count - 1), j => Assert.True(System.Text.Encoding.UTF8.GetByteCount(j) > TranscriptWatch.MaxWindowBytes - 4));
        Assert.Equal(bytes, assembled.ToArray());
        Assert.Equal(hash, MusePictureOffer.HashOf(assembled.ToArray()));
        Assert.Equal("cimg:" + hash, MusePictureFrames.CkFor(hash));
    }

    [Fact]
    public void An_empty_body_is_one_empty_window_and_a_small_one_is_one_window()
    {
        var hash = new string('a', 64);
        Assert.Single(MusePictureFrames.Windows(hash, "image/jpeg", []));
        Assert.Single(MusePictureFrames.Windows(hash, "image/jpeg", new byte[100]));
        Assert.Equal("AAAA", MusePictureFrames.Base64Url(new byte[3]));
        Assert.Equal("-_8", MusePictureFrames.Base64Url([0xfb, 0xff]));
    }
}
