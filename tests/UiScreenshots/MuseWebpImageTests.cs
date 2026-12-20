using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Xunit;

namespace Orbweaver.Tests;

// Muse's generated pictures are .webp (measured 2026-11-29). The panel decodes a turn's ImageBytes
// with Avalonia's Bitmap, so this pins that a real WebP file decodes in real Skia (this suite renders through it; the headless UiTests runtime hands back a 1x1 stub)
// the panel draws with, rather than assuming the codec is present.
public class MuseWebpImageTests
{
    // A 32x32 solid-colour WebP made with PIL.
    private const string TinyWebp = "UklGRkgAAABXRUJQVlA4IDwAAACQAwCdASogACAAPm00lkekIyIhKAgAgA2JZQDLWoB+AABiSggAAPuO//npmvMH+Tn/8lNf4249nqNQAAA=";

    [AvaloniaFact]
    public void A_webp_picture_decodes_to_a_bitmap()
    {
        using var stream = new MemoryStream(Convert.FromBase64String(TinyWebp));
        using var bmp = new Bitmap(stream);
        Assert.Equal(32, bmp.PixelSize.Width);
        Assert.Equal(32, bmp.PixelSize.Height);
    }
}
