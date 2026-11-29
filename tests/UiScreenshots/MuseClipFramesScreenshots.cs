using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2: the one step of the Muse clip bundle that needs Avalonia, a decoded frame as PNG bytes. It lives here
// because this suite draws through real Skia, which the null renderer in tests/UiTests does not, so the encoder Avalonia
// uses to save a bitmap is the real one.
public class MuseClipFramesScreenshots
{
    private static Bitmap Frame(byte shade)
    {
        using var skia = new SKBitmap(new SKImageInfo(72, 72, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(skia)) canvas.Clear(new SKColor(shade, (byte)(255 - shade), 90));
        using var data = skia.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream(data.ToArray());
        return new Bitmap(stream);
    }

    [AvaloniaFact]
    public void A_decoded_clip_becomes_a_v5_bundle_of_its_own_frames_at_its_own_delays()
    {
        var avatar = new OpenClawAvatars.Avatar([Frame(10), Frame(80), Frame(160)], [83, 83, 250]);
        var bundle = MuseClipFrames.BundleOf(avatar);

        Assert.NotNull(bundle);
        Assert.Equal((72, 72, 3), (bundle!.W, bundle.H, bundle.Frames.Count));
        Assert.Equal([83, 83, 250], bundle.Frames.Select(f => f.Ms));
        Assert.True(PersonaFrames.IsHash(bundle.Hash));
        Assert.All(bundle.Frames, f => Assert.True(PersonaFrames.FrameAllowed(f.Data.Length)));
        // Each frame is a picture a phone can draw, and they are not all the same one.
        var decoded = bundle.Frames.Select(f => SKBitmap.Decode(f.Data)).ToList();
        Assert.All(decoded, d => Assert.Equal((72, 72), (d.Width, d.Height)));
        Assert.Equal(3, decoded.Select(d => d.GetPixel(36, 36).ToString()).Distinct().Count());
        // The same clip is the same bundle: the hash is over the frames and delays as held.
        Assert.Equal(bundle.Hash, MuseClipFrames.BundleOf(avatar)!.Hash);
        foreach (var d in decoded) d.Dispose();
    }

    [AvaloniaFact]
    public void A_clip_with_no_decoded_frames_held_or_a_mismatched_count_is_offered_from_the_orbs_own_frames()
    {
        var plain = new OpenClawAvatars.Avatar([Frame(10), Frame(80)], [83, 83]);
        Assert.Equal(72, MuseClipFrames.BundleOf(plain)!.W);                          // nothing held: the 72 px frames

        var video = new VideoFrames(144, 144, [new byte[144 * 144 * 4]], 83);         // held, but one frame against two
        var mismatched = new OpenClawAvatars.Avatar([Frame(10), Frame(80)], [83, 83]) { Source = video };
        Assert.Equal(72, MuseClipFrames.BundleOf(mismatched)!.W);

        var good = new VideoFrames(144, 144, [new byte[144 * 144 * 4], new byte[144 * 144 * 4]], 83);
        Assert.Equal(144, MuseClipFrames.BundleOf(new OpenClawAvatars.Avatar([Frame(10), Frame(80)], [83, 83]) { Source = good })!.W);
    }
}
