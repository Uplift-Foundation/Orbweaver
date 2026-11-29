using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace Orbweaver
{
    // CB-521 round 2 (frames-v21): the Muse agent's face as a phone is offered it. The idle picture is the persona's
    // image_hash (a clip when it is decoded and the desktop would draw it, else the still); the waking and working
    // clips are two more hashes in persona.clips; the theme colour is the tint. Each is a v5 persona_image bundle, so
    // an animated avatar animates on the phone under v5's budget (120 frames, 256 px, 2 MiB) and its reduction
    // ladder, and a clip that does not fit is left out with the still standing.
    //
    // What is offered is what the desktop is drawing: the same variant (light or dark) it uses. The desktop's Reduce Motion
    // does not strip a clip from a phone, which has its own setting. A clip that has not been decoded yet is the still for
    // now, and the roster re-sends when its hash arrives.
    internal sealed partial class MuseAvatarOffer
    {
        [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
        private static partial Regex HexColour();

        internal sealed record Seams(
            Func<MuseIdentity?> Identity,
            Func<bool> Dark,
            // The decoded avatar for a state, or null while it is still loading (asking starts the load).
            Func<MuseClips, string, bool, OpenClawAvatars.Avatar?> Clip,
            // The hash a still picture file is offered under, or null while it builds.
            Func<string, string?> OfferStill,
            // The frames of a decoded clip as a v5 bundle; null when no frame fits.
            Func<OpenClawAvatars.Avatar, PersonaImageBundle?> BundleOf);

        private readonly PersonaImageStore _store;
        private readonly Seams _s;

        internal MuseAvatarOffer(PersonaImageStore store, Seams seams)
        {
            _store = store;
            _s = seams;
        }

        // The persona for the main chat or a side chat: the identity's name (else the chat's title), the orb's two
        // letters, the id the contract names, and whichever of the picture, the two clips and the tint are ready.
        internal RelayPersona? For(string title)
        {
            var identity = _s.Identity();
            var name = identity is { Name: { } n } && !string.IsNullOrWhiteSpace(n) ? n : title;
            if (string.IsNullOrWhiteSpace(name)) return null;

            var dark = _s.Dark();
            // Whatever the desktop's own Reduce Motion says: that is each device's own setting, and the phone applies its own.
            var motion = identity?.Clips is not null;
            OpenClawAvatars.Avatar? idle = motion ? _s.Clip(identity!.Clips!, "idle", dark) : null;

            string? image = idle is { IsAnimated: true } ? Computed(identity!.Clips!, "idle", dark, idle) : null;
            if (image is null && identity is not null && MuseAvatars.Pick(identity.ImageFile, identity.DarkImageFile, dark) is { } still)
                image = _s.OfferStill(still);

            string? waking = null, working = null;
            if (motion)
            {
                waking = Distinct(identity!.Clips!, "waking", dark, idle);
                working = Distinct(identity.Clips!, "working", dark, idle);
            }

            var tint = identity?.ThemeColor is { } c && HexColour().IsMatch(c) ? c.ToLowerInvariant() : null;
            return new RelayPersona(name, OrbGlyph.For(name, twoLetter: true), null,
                PersonaFrames.PersonaId("muse:identity:" + name, name), image, waking, working, tint);
        }

        // A state's clip, unless it is the idle one again (a state with no clip of its own plays idle, and offering
        // the same bytes under a second hash would be a second transfer for nothing).
        private string? Distinct(MuseClips clips, string state, bool dark, OpenClawAvatars.Avatar? idle)
        {
            var avatar = _s.Clip(clips, state, dark);
            if (avatar is not { IsAnimated: true } || ReferenceEquals(avatar, idle)) return null;
            return Computed(clips, state, dark, avatar);
        }

        private string? Computed(MuseClips clips, string state, bool dark, OpenClawAvatars.Avatar avatar) =>
            _store.OfferComputed($"muse:{clips.Revision}|{clips.UpdatedMs}|{state}|{(dark ? "dark" : "light")}", () => _s.BundleOf(avatar));
    }

    // A decoded clip's frames as a v5 bundle, pure: PNG bytes and delays in, the bundle out. This is the one builder
    // the relay and the peer link both send a clip's frames from. A clip is decoded at 144 px and the orb draws a 72 px
    // copy; both are held (Avatar.Source), and MuseClipFrames.BundleOf offers the 144 px frames.
    internal static class MuseClipBundle
    {
        // The bundle's hash is over the frames and their delays as held, since there is no file to hash.
        internal static PersonaImageBundle? Build(IReadOnlyList<byte[]> pngFrames, IReadOnlyList<int> delaysMs,
            PersonaImageBundle.Encoder? encode = null)
        {
            if (pngFrames.Count == 0 || pngFrames.Count > PersonaFrames.MaxFrames || pngFrames.Count != delaysMs.Count) return null;
            var bitmaps = new List<SKBitmap>();
            try
            {
                foreach (var png in pngFrames)
                {
                    // Skia throws, rather than answering null, for bytes it has no codec for.
                    var bitmap = DecodeOrNull(png);
                    if (bitmap is null) return null;
                    bitmaps.Add(bitmap);
                }
                if (bitmaps.Select(b => (b.Width, b.Height)).Distinct().Count() != 1) return null;
                if (!PersonaFrames.SideAllowed(bitmaps[0].Width, bitmaps[0].Height)) return null;
                var ms = delaysMs.Select(d => PersonaFrames.SentMs(d, bitmaps.Count)).ToList();
                return PersonaImageBundle.Fit(HashOf(pngFrames, delaysMs), bitmaps, ms, encode ?? PersonaImageBundle.SkiaEncode);
            }
            finally { foreach (var b in bitmaps) b.Dispose(); }
        }

        private static SKBitmap? DecodeOrNull(byte[] png)
        {
            try { return SKBitmap.Decode(png); }
            catch (ArgumentNullException) { return null; }
        }

        internal static string HashOf(IReadOnlyList<byte[]> frames, IReadOnlyList<int> delays)
        {
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (var i = 0; i < frames.Count; i++)
            {
                h.AppendData(Encoding.ASCII.GetBytes(delays[i] + ":" + frames[i].Length + "\n"));
                h.AppendData(frames[i]);
            }
            return Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant();
        }
    }
}

namespace Orbweaver
{
    // The one step that needs Avalonia: a decoded frame as PNG bytes, which the pure builder takes from there.
    internal static class MuseClipFrames
    {
        // The best bundle that fits for a decoded clip: the 144 px frames it was decoded at when they are held, else the 72
        // px copy the orb draws. PersonaImageBundle.Fit is what makes the 144 px offer per clip rather than all or nothing:
        // at 144 px it tries each frame at quality 80, 60 and 40, drops every other frame if the total is over 2 MiB, and
        // when a frame fits no quality (32,768 bytes) halves the side for the whole clip, so a clip that does not fit at
        // 144 comes back at 72 and another agent's clip is unaffected. Null only when nothing fits at any side.
        internal static PersonaImageBundle? BundleOf(OpenClawAvatars.Avatar avatar, PersonaImageBundle.Encoder? encode = null)
        {
            if (avatar.Source is { } video && video.Bgra.Count > 0 && video.Bgra.Count == avatar.DelaysMs.Count
                && Pngs(video) is { } sharp
                && MuseClipBundle.Build(sharp, avatar.DelaysMs, encode) is { } bundle)
                return bundle;
            return BundleOfBitmaps(avatar);
        }

        // The decoded BGRA frames as PNG bytes, which the pure builder takes from there. Null when a frame is not a picture.
        internal static List<byte[]>? Pngs(VideoFrames video)
        {
            if (video.Width <= 0 || video.Height <= 0) return null;
            var pngs = new List<byte[]>(video.Bgra.Count);
            var info = new SkiaSharp.SKImageInfo(video.Width, video.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
            foreach (var pixels in video.Bgra)
            {
                using var bitmap = new SkiaSharp.SKBitmap(info);
                System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), Math.Min(pixels.Length, info.BytesSize));
                using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                if (data is null) return null;
                pngs.Add(data.ToArray());
            }
            return pngs;
        }

        // The orb's own 72 px frames, saved through Avalonia's encoder: what is offered when the decoded frames are not held.
        internal static PersonaImageBundle? BundleOfBitmaps(OpenClawAvatars.Avatar avatar)
        {
            var pngs = new List<byte[]>();
            foreach (var frame in avatar.Frames)
            {
                using var ms = new System.IO.MemoryStream();
                frame.Save(ms);
                pngs.Add(ms.ToArray());
            }
            return MuseClipBundle.Build(pngs, avatar.DelaysMs);
        }
    }
}
