using Xunit;

namespace Orbweaver.Tests.Muse;

// CB-521 addendum: the real operating-system decoder against a real H.264 file. Each CI leg
// runs its own OS, so macOS drives AVFoundation and Windows drives Media Foundation; on any
// other OS there is no decoder and the test has nothing to say.
//
// The fixture was made with:
//   ffmpeg -f lavfi -i testsrc=size=64x64:rate=12:duration=1 -frames:v 12 -c:v libx264 \
//          -profile:v high -pix_fmt yuv420p -movflags +faststart -an tiny-h264.mp4
// testsrc draws a moving counter, so consecutive frames differ.
public sealed class MuseVideoDecodeTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "VideoFixtures", "tiny-h264.mp4");

    private static bool HasDecoder => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();

    // The decoder's own failure line, so a null names its cause in the assertion message.
    private static VideoFrames? Decode(string path, int maxFrames, out string said)
    {
        var lines = new List<string>();
        var before = VideoFrameDecoders.Log;
        VideoFrameDecoders.Log = lines.Add;
        try { return VideoFrameDecoders.Current!.Decode(path, maxFrames, maxSide: 144, fps: 12); }
        finally { VideoFrameDecoders.Log = before; said = string.Join(" | ", lines); }
    }

    [Fact]
    public void The_real_decoder_returns_every_frame_at_the_clips_size_and_they_differ()
    {
        if (!HasDecoder) return;
        var frames = Decode(Fixture, 40, out var said);

        Assert.True(frames != null, said);
        Assert.Equal(12, frames!.Bgra.Count);
        Assert.Equal((64, 64), (frames.Width, frames.Height));
        Assert.All(frames.Bgra, f => Assert.Equal(64 * 64 * 4, f.Length));
        Assert.InRange(frames.DelayMs, 70, 100);
        Assert.Contains(frames.Bgra[0], b => b != 0);
        Assert.NotEqual(frames.Bgra[0], frames.Bgra[6]);
    }

    [Fact]
    public void The_cap_thins_the_frames_and_stretches_each_ones_delay()
    {
        if (!HasDecoder) return;
        var frames = Decode(Fixture, 4, out var said);

        Assert.True(frames != null, said);
        Assert.Equal(4, frames!.Bgra.Count);
        Assert.InRange(frames.DelayMs, 230, 270);
    }

    [Fact]
    public void A_file_that_is_not_a_video_and_a_missing_one_are_null_not_an_exception()
    {
        if (!HasDecoder) return;
        var junk = Path.Combine(Path.GetTempPath(), "cb521-junk-" + Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllBytes(junk, new byte[200]);
        try
        {
            Assert.Null(VideoFrameDecoders.Current!.Decode(junk, 40, 144, 12));
            Assert.Null(VideoFrameDecoders.Current!.Decode(junk + ".gone", 40, 144, 12));
        }
        finally { File.Delete(junk); }
    }
}
