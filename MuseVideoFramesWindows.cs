using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Orbweaver
{
    // The Windows half of IVideoFrameDecoder: Media Foundation's source reader, declared by
    // hand (ComImport) so no wrapper library is added. It reads the clip once, front to
    // back, asking for RGB32 with the reader's own video processing doing the H.264 to RGB
    // conversion, and keeps the frames nearest the evenly spaced times, shrunk to maxSide.
    // Reading straight through costs a few dozen decodes of a short clip and avoids seeking,
    // which Media Foundation only does to the key frame before the time asked for.
    [SupportedOSPlatform("windows")]
    internal sealed class WindowsVideoFrames : IVideoFrameDecoder
    {
        private const uint MfVersion = 0x00020070;
        private const uint FirstVideoStream = 0xFFFFFFFC;
        private const uint MediaSource = 0xFFFFFFFF;
        private const uint EndOfStream = 2;

        private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid VideoMajor = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid Rgb32 = new("00000016-0000-0010-8000-00AA00389B71");
        private static readonly Guid FrameSizeKey = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid DefaultStrideKey = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid VideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
        private static readonly Guid DurationKey = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

        [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
        [DllImport("mfplat.dll")] private static extern int MFShutdown();
        [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IMFAttributes attributes, uint initialSize);
        [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IMFMediaType type);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
        private static extern int MFCreateSourceReaderFromURL(string url, IMFAttributes? attributes, out IMFSourceReader reader);

        // PROPVARIANT is 24 bytes on 64-bit Windows; only a VT_UI8 duration is read from it.
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant { [FieldOffset(0)] public ushort Vt; [FieldOffset(8)] public long Value; }

        // Only the slots used have a real signature; the rest are placeholders so the
        // vtable order is exactly Media Foundation's.
        [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFAttributes
        {
            void GetItem(); void GetItemType(); void CompareItem(); void Compare();
            void GetUINT32(ref Guid key, out uint value);
            void GetUINT64(ref Guid key, out ulong value);
            void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
            void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
            void SetUINT32(ref Guid key, uint value);
            void SetUINT64(); void SetDouble();
            void SetGUID(ref Guid key, ref Guid value);
            void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        }

        [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaType : IMFAttributes
        {
            // No members of its own are called: the attribute calls are made through the
            // IMFAttributes this derives from.
        }

        [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSample
        {
            // The 30 IMFAttributes slots, redeclared: a ComImport interface's vtable holds only
            // its own methods, so deriving from IMFAttributes would put the ones below at slot 3.
            void A0(); void A1(); void A2(); void A3(); void A4(); void A5(); void A6(); void A7(); void A8(); void A9();
            void A10(); void A11(); void A12(); void A13(); void A14(); void A15(); void A16(); void A17(); void A18(); void A19();
            void A20(); void A21(); void A22(); void A23(); void A24(); void A25(); void A26(); void A27(); void A28(); void A29();
            void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime(); void SetSampleTime(); void GetSampleDuration(); void SetSampleDuration();
            void GetBufferCount(); void GetBufferByIndex();
            void ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
        }

        [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaBuffer
        {
            void Lock(out IntPtr data, out uint maxLength, out uint currentLength);
            void Unlock();
        }

        [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSourceReader
        {
            void GetStreamSelection(); void SetStreamSelection();
            void GetNativeMediaType();
            void GetCurrentMediaType(uint stream, out IMFMediaType type);
            void SetCurrentMediaType(uint stream, IntPtr reserved, IMFMediaType type);
            void SetCurrentPosition();
            void ReadSample(uint stream, uint flags, out uint actualStream, out uint streamFlags, out long timestamp, out IMFSample? sample);
            void Flush();
            void GetServiceForStream();
            void GetPresentationAttribute(uint stream, ref Guid key, out PropVariant value);
        }

        public VideoFrames? Decode(string path, int maxFrames, int maxSide, int fps)
        {
            if (!File.Exists(path)) return null;
            var started = false;
            var step = "startup";
            try
            {
                if (MFStartup(MfVersion, 0) < 0) return null;
                started = true;

                step = "attributes";
                if (MFCreateAttributes(out var attributes, 1) < 0) return null;
                step = "processing flag";
                var processing = VideoProcessing;
                attributes.SetUINT32(ref processing, 1);
                step = "open reader";
                if (MFCreateSourceReaderFromURL(path, attributes, out var reader) < 0) return null;

                step = "output type";
                if (MFCreateMediaType(out var wanted) < 0) return null;
                var (major, sub, video, rgb) = (MajorType, Subtype, VideoMajor, Rgb32);
                wanted.SetGUID(ref major, ref video);
                wanted.SetGUID(ref sub, ref rgb);
                reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, wanted);

                step = "read size";
                reader.GetCurrentMediaType(FirstVideoStream, out var actual);
                var sizeKey = FrameSizeKey;
                actual.GetUINT64(ref sizeKey, out var packed);
                var w = (int)(packed >> 32);
                var h = (int)(packed & 0xFFFFFFFF);
                if (w <= 0 || h <= 0) return null;

                step = "stride";
                var stride = w * 4;
                var bottomUp = false;
                try
                {
                    var strideKey = DefaultStrideKey;
                    actual.GetUINT32(ref strideKey, out var raw);
                    var signed = unchecked((int)raw);
                    if (signed != 0) { stride = Math.Abs(signed); bottomUp = signed < 0; }
                }
                catch (COMException) { /* no default stride: tightly packed, top-down */ }

                step = "duration";
                var durationKey = DurationKey;
                reader.GetPresentationAttribute(MediaSource, ref durationKey, out var pv);
                var seconds = pv.Vt == 21 ? pv.Value / 1e7 : 0;
                if (!(seconds > 0)) return null;

                step = "read frames";
                var n = VideoFrameDecoders.FrameCountFor(seconds, maxFrames, fps);
                var (outW, outH) = Fit(w, h, maxSide);
                var frames = new List<byte[]>(n);
                var next = 0;
                while (next < n)
                {
                    step = "read sample";
                    reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out var timestamp, out var sample);
                    if (sample != null)
                    {
                        // The first frame at or past each target time stands for that time; one
                        // frame can satisfy several targets of a clip with fewer frames than asked.
                        while (next < n && timestamp / 1e7 >= VideoFrameDecoders.TimeOfFrame(next, n, seconds) - 1e-6)
                        {
                            step = "copy frame";
                            var frame = Copy(sample, w, h, stride, bottomUp, outW, outH);
                            if (frame != null) frames.Add(frame);
                            next++;
                        }
                        Marshal.ReleaseComObject(sample);
                    }
                    if ((flags & EndOfStream) != 0) break;
                }
                // A last target past the final frame's own time (frames are stamped at their
                // start) is that final frame.
                while (next < n && frames.Count > 0) { frames.Add(frames[^1]); next++; }
                return frames.Count == 0 ? null : new VideoFrames(outW, outH, frames, VideoFrameDecoders.DelayFor(seconds, frames.Count));
            }
            catch (Exception e) when (e is COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException or IOException or ArgumentException)
            {
                VideoFrameDecoders.Failed(e, step + " " + DiagStep);
                return null;
            }
            finally
            {
                if (started) MFShutdown();
            }
        }

        [ThreadStatic] internal static string? DiagStep;

        internal static (int W, int H) Fit(int w, int h, int maxSide)
        {
            if (Math.Max(w, h) <= maxSide) return (w, h);
            var scale = (double)maxSide / Math.Max(w, h);
            return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
        }

        // One sample to BGRA at the output size, opaque (an RGB32 alpha byte is not meaningful),
        // flipped when the rows come bottom-up, shrunk by averaging the source pixels under each
        // output pixel.
        private static byte[]? Copy(IMFSample sample, int w, int h, int stride, bool bottomUp, int outW, int outH)
        {
            DiagStep = "buffer";
            sample.ConvertToContiguousBuffer(out var buffer);
            DiagStep = "lock";
            buffer.Lock(out var data, out _, out var length);
            try
            {
                if (length < (uint)(stride * (h - 1) + w * 4)) return null;
                var source = new byte[stride * h];
                Marshal.Copy(data, source, 0, Math.Min(source.Length, (int)length));
                return Scale(source, w, h, stride, bottomUp, outW, outH);
            }
            finally
            {
                buffer.Unlock();
                Marshal.ReleaseComObject(buffer);
            }
        }

        internal static byte[] Scale(byte[] source, int w, int h, int stride, bool bottomUp, int outW, int outH)
        {
            var result = new byte[outW * outH * 4];
            for (var oy = 0; oy < outH; oy++)
            {
                var y0 = oy * h / outH;
                var y1 = Math.Max(y0 + 1, (oy + 1) * h / outH);
                for (var ox = 0; ox < outW; ox++)
                {
                    var x0 = ox * w / outW;
                    var x1 = Math.Max(x0 + 1, (ox + 1) * w / outW);
                    long b = 0, g = 0, r = 0;
                    for (var y = y0; y < y1; y++)
                    {
                        var row = (bottomUp ? h - 1 - y : y) * stride;
                        for (var x = x0; x < x1; x++)
                        {
                            var p = row + x * 4;
                            b += source[p]; g += source[p + 1]; r += source[p + 2];
                        }
                    }
                    var count = (y1 - y0) * (x1 - x0);
                    var o = (oy * outW + ox) * 4;
                    result[o] = (byte)(b / count);
                    result[o + 1] = (byte)(g / count);
                    result[o + 2] = (byte)(r / count);
                    result[o + 3] = 255;
                }
            }
            return result;
        }
    }
}
