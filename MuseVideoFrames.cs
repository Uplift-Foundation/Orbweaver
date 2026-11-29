using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Orbweaver
{
    // One decoded clip as straight rows of BGRA premultiplied pixels, every frame the same
    // size, ready to hand to OpenClawAvatars as an animated avatar (CB-521 addendum).
    internal sealed record VideoFrames(int Width, int Height, IReadOnlyList<byte[]> Bgra, int DelayMs);

    // Turns an MP4 (H.264) into a short, bounded frame list using the operating system's own
    // decoder: AVFoundation on macOS and Media Foundation on Windows. Neither adds a native
    // library or touches an installer, and Skia cannot read H.264, which is why the animated
    // GIF/WebP route does not apply to what Muse serves.
    internal interface IVideoFrameDecoder
    {
        // At most maxFrames frames spread evenly over the clip, at about `fps` per second of
        // video, each no larger than maxSide on its longer edge where the decoder can scale.
        // Null for anything that cannot be read: a bad file, an unsupported codec, no decoder.
        VideoFrames? Decode(string path, int maxFrames, int maxSide, int fps);
    }

    internal static class VideoFrameDecoders
    {
        // Frames kept per clip. 40 frames at 144 px is 3.3 MB resident per clip.
        internal const int MaxFrames = 40;
        internal const int FramesPerSecond = 12;

        // The OS one; replaced by a fake in the headless tests. Null where there is none (Linux).
        // Where a decode failure is said, as the exception type and HRESULT and never a path.
        internal static Action<string> Log { get; set; } = DiagnosticsLog.Write;

        internal static void Failed(Exception e, string step = "") =>
            Log($"muse: a video decode failed{(step.Length > 0 ? " at " + step : "")}: {e.GetType().Name} 0x{e.HResult:X8}");

        internal static IVideoFrameDecoder? Current { get; set; } = ForThisOs();

        [ExcludeFromCodeCoverage] // the OS choice itself; each branch is covered on its own runner
        private static IVideoFrameDecoder? ForThisOs() =>
            OperatingSystem.IsMacOS() ? new MacVideoFrames()
            : OperatingSystem.IsWindows() ? new WindowsVideoFrames()
            : null;

        // How many frames a clip of this length yields: fps per second, never more than the cap
        // and never fewer than one.
        internal static int FrameCountFor(double seconds, int maxFrames, int fps) =>
            Math.Clamp((int)Math.Round(seconds * fps), 1, Math.Max(1, maxFrames));

        // The time of frame i of n, in the middle of its slice so the first frame is not the
        // black one many encoders open with and the last is not past the end.
        internal static double TimeOfFrame(int i, int n, double seconds) => (i + 0.5) * seconds / n;

        internal static int DelayFor(double seconds, int n) => Math.Max(20, (int)Math.Round(seconds * 1000 / n));
    }

    // AVAssetImageGenerator through the Objective-C runtime, no wrapper library: the same
    // approach as MacOSWindowList. Everything that crosses the boundary is checked for null,
    // and the whole decode runs inside its own autorelease pool because it runs on a worker.
    [SupportedOSPlatform("macos")]
    internal sealed class MacVideoFrames : IVideoFrameDecoder
    {
        private const string Objc = "/usr/lib/libobjc.A.dylib";
        private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        private const string AvFoundation = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";

        [StructLayout(LayoutKind.Sequential)]
        private struct CMTime { public long Value; public int Timescale; public uint Flags; public long Epoch; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CGSize { public double Width, Height; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CGRect { public double X, Y, Width, Height; }

        [DllImport(Objc)] private static extern IntPtr objc_getClass(string name);
        [DllImport(Objc)] private static extern IntPtr sel_registerName(string name);
        [DllImport(Objc)] private static extern IntPtr objc_autoreleasePoolPush();
        [DllImport(Objc)] private static extern void objc_autoreleasePoolPop(IntPtr pool);

        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s, IntPtr a);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s, IntPtr a, IntPtr b);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern void Msg(IntPtr r, IntPtr s, byte a);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern void Msg(IntPtr r, IntPtr s, CGSize a);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern void Msg(IntPtr r, IntPtr s, CMTime a);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern CMTime MsgTime(IntPtr r, IntPtr s);
        [DllImport(Objc, EntryPoint = "objc_msgSend_stret")] private static extern void MsgTimeStret(out CMTime ret, IntPtr r, IntPtr s);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgImage(IntPtr r, IntPtr s, CMTime t, IntPtr actual, ref IntPtr error);

        [DllImport(CoreGraphics)] private static extern nuint CGImageGetWidth(IntPtr image);
        [DllImport(CoreGraphics)] private static extern nuint CGImageGetHeight(IntPtr image);
        [DllImport(CoreGraphics)] private static extern void CGImageRelease(IntPtr image);
        [DllImport(CoreGraphics)] private static extern IntPtr CGColorSpaceCreateDeviceRGB();
        [DllImport(CoreGraphics)] private static extern void CGColorSpaceRelease(IntPtr cs);
        [DllImport(CoreGraphics)] private static extern IntPtr CGBitmapContextCreate(IntPtr data, nuint w, nuint h, nuint bpc, nuint bpr, IntPtr cs, uint info);
        [DllImport(CoreGraphics)] private static extern void CGContextDrawImage(IntPtr ctx, CGRect rect, IntPtr image);
        [DllImport(CoreGraphics)] private static extern void CGContextRelease(IntPtr ctx);

        // kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little: B, G, R, A in memory.
        private const uint BgraPremultiplied = 2 | (2 << 12);

        public VideoFrames? Decode(string path, int maxFrames, int maxSide, int fps)
        {
            if (!File.Exists(path)) return null;
            var pool = objc_autoreleasePoolPush();
            try
            {
                NativeLibrary.Load(AvFoundation);
                var pathPtr = Marshal.StringToCoTaskMemUTF8(path);
                IntPtr url, asset, generator;
                try
                {
                    var str = Msg(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), pathPtr);
                    url = Msg(objc_getClass("NSURL"), sel_registerName("fileURLWithPath:"), str);
                }
                finally { Marshal.FreeCoTaskMem(pathPtr); }
                if (url == IntPtr.Zero) return null;
                asset = Msg(objc_getClass("AVURLAsset"), sel_registerName("URLAssetWithURL:options:"), url, IntPtr.Zero);
                if (asset == IntPtr.Zero) return null;

                var duration = Duration(asset);
                if (!(duration > 0)) return null;

                generator = Msg(objc_getClass("AVAssetImageGenerator"), sel_registerName("assetImageGeneratorWithAsset:"), asset);
                if (generator == IntPtr.Zero) return null;
                Msg(generator, sel_registerName("setAppliesPreferredTrackTransform:"), (byte)1);
                Msg(generator, sel_registerName("setMaximumSize:"), new CGSize { Width = maxSide, Height = maxSide });
                // Exact frames, not the nearest keyframe: a 5 s clip has few keyframes and
                // would otherwise come back as a handful of repeated pictures.
                var zero = new CMTime { Value = 0, Timescale = 1, Flags = 1 };
                Msg(generator, sel_registerName("setRequestedTimeToleranceBefore:"), zero);
                Msg(generator, sel_registerName("setRequestedTimeToleranceAfter:"), zero);

                var n = VideoFrameDecoders.FrameCountFor(duration, maxFrames, fps);
                var frames = new List<byte[]>(n);
                int width = 0, height = 0;
                for (var i = 0; i < n; i++)
                {
                    var at = new CMTime { Value = (long)(VideoFrameDecoders.TimeOfFrame(i, n, duration) * 6000), Timescale = 6000, Flags = 1 };
                    IntPtr error = IntPtr.Zero;
                    var image = MsgImage(generator, sel_registerName("copyCGImageAtTime:actualTime:error:"), at, IntPtr.Zero, ref error);
                    if (image == IntPtr.Zero) continue;   // one bad frame costs a frame, not the clip
                    try
                    {
                        var bytes = Draw(image, ref width, ref height);
                        if (bytes != null) frames.Add(bytes);
                    }
                    finally { CGImageRelease(image); }
                }
                return frames.Count == 0 ? null : new VideoFrames(width, height, frames, VideoFrameDecoders.DelayFor(duration, frames.Count));
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or ArgumentException or IOException)
            {
                VideoFrameDecoders.Failed(e);
                return null;
            }
            finally { objc_autoreleasePoolPop(pool); }
        }

        private static double Duration(IntPtr asset)
        {
            var sel = sel_registerName("duration");
            CMTime t;
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64) MsgTimeStret(out t, asset, sel);
            else t = MsgTime(asset, sel);
            return t.Timescale > 0 ? (double)t.Value / t.Timescale : 0;
        }

        // The image drawn into a BGRA premultiplied buffer of its own size. The first frame
        // fixes the size and a frame of any other size is dropped, so the list is uniform.
        private static byte[]? Draw(IntPtr image, ref int width, ref int height)
        {
            var w = (int)CGImageGetWidth(image);
            var h = (int)CGImageGetHeight(image);
            if (w <= 0 || h <= 0) return null;
            if (width == 0) { width = w; height = h; }
            else if (w != width || h != height) return null;

            // A managed array, pinned for the call: zeroed by the runtime, so a frame with
            // transparent edges starts from nothing rather than from whatever was in memory.
            var bytes = new byte[w * h * 4];
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            var space = CGColorSpaceCreateDeviceRGB();
            try
            {
                var ctx = CGBitmapContextCreate(pin.AddrOfPinnedObject(), (nuint)w, (nuint)h, 8, (nuint)(w * 4), space, BgraPremultiplied);
                if (ctx == IntPtr.Zero) return null;
                try { CGContextDrawImage(ctx, new CGRect { Width = w, Height = h }, image); }
                finally { CGContextRelease(ctx); }
                return bytes;
            }
            finally
            {
                CGColorSpaceRelease(space);
                pin.Free();
            }
        }
    }
}
