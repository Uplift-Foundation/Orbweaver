using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avalonia.Media.Imaging;

namespace Orbweaver
{
    // CB-521 round 2: a Muse agent's picture and animated clips over the peer link. The far desktop decoded
    // the clip from video to frames already; what crosses is a bundle of still images (PNG) in one JSON
    // document, never the video and never a decoder's input. The near side builds its frame list from the
    // bundle, so no video decoder runs on another machine's bytes.
    //
    //   {"w":72,"h":72,"frames":[{"ms":83,"data":"<base64 PNG>"}, ...]}
    //
    // The far side offers each picture and bundle under an id (hash:length, the AvatarIdOf form) from this
    // bounded store; the near side asks for an id with AVATAR (the still) or MEDIA (a bundle) and is
    // answered only for an id that was offered.
    internal sealed class PeerMuseMedia
    {
        internal const int Capacity = 32;

        // CB-552: chat pictures are no longer only a Muse turn's. A Claude Code, Codex or Grok reply naming ten
        // image paths offers ten, so a session that has shown a few dozen would push its own earlier pictures
        // out at 32. 64 renditions of at most 600,000 bytes each is a 38.4 MB worst case on the serving side.
        internal const int PictureCapacity = 64;

        internal static PeerMuseMedia Shared { get; } = new();

        // Chat pictures, offered on a turn, kept apart from avatars and clip bundles so a busy chat cannot push
        // a clip out of the store (and the other way round).
        internal static PeerMuseMedia Pictures { get; } = new(PictureCapacity);

        private readonly int _capacity;

        internal PeerMuseMedia(int capacity = Capacity) => _capacity = capacity;

        internal int Holds => _capacity;

        private readonly object _gate = new();
        private readonly Dictionary<string, LinkedListNode<(string Id, byte[] Bytes)>> _byId = new(StringComparer.Ordinal);
        private readonly LinkedList<(string Id, byte[] Bytes)> _order = new();

        // Least recently offered goes first, and offering an id it already holds makes it the newest. CB-552: a
        // session with more pictures than the store holds re-offers every one of them on each open, oldest first,
        // and with first-in-first-out each re-offer evicted the very next id about to be re-offered, a cascade that
        // left the near side missing more than the one picture that genuinely did not fit.
        internal string Offer(byte[] bytes)
        {
            var id = MirrorProtocol.AvatarIdOf(bytes);
            lock (_gate)
            {
                if (_byId.TryGetValue(id, out var held))
                {
                    _order.Remove(held);
                    _order.AddLast(held);
                }
                else
                {
                    _byId[id] = _order.AddLast((id, bytes));
                    while (_order.Count > _capacity && _order.First is { } oldest)
                    {
                        _order.RemoveFirst();
                        _byId.Remove(oldest.Value.Id);
                        Evicted++;
                    }
                }
            }

            return id;
        }

        // How many pictures have been pushed out, for the test that a reopen pushes out only what cannot fit.
        internal int Evicted { get; private set; }

        internal byte[]? ById(string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (_gate) return _byId.TryGetValue(id, out var node) ? node.Value.Bytes : null;
        }
    }

    internal static class MusePeerArt
    {
        internal const string Still = "still";
        internal static readonly string[] ClipStates = { "idle", "working", "waking" };

        // The far desktop's picture for a state: "still" is the agent's picture, the others its clips.
        // Replaced by tests, which have no Muse gateway to download a clip from.
        //
        // Runs on the peer link's thread, never the UI thread, so it must not read anything with thread
        // affinity: the theme comes from MuseAvatars.DarkSnapshot, which the UI thread keeps current. And it
        // does not consult this desktop's Reduce Motion setting: reduced motion is each machine's own, so the
        // clips are offered whatever it is here and the near desktop applies its own when it plays one.
        internal static Func<MuseIdentity?, string, OpenClawAvatars.Avatar?> Source { get; set; } = (identity, state) =>
            identity is null ? null
            : state == Still ? MuseAvatars.For(identity.ImageFile, identity.DarkImageFile, MuseAvatars.DarkSnapshot)
            : identity.Clips is { } clips ? MuseAvatars.Clips.Get(clips, state, MuseAvatars.DarkSnapshot) : null;

        // What one Avatar encodes to, kept for as long as the Avatar is, so a roster built every ten seconds
        // does not re-encode forty-eight frames each time.
        private sealed record Encoded(byte[]? Still, byte[]? Bundle);
        private static readonly ConditionalWeakTable<OpenClawAvatars.Avatar, Encoded> Cache = new();

        // The persona and clips an entry carries: the agent's first frame as a PNG (the still, offered
        // under an id AVATAR serves), and an id per animated clip that fits a bundle (MEDIA serves).
        internal static (MirrorProtocol.PeerPersona? Persona, SortedDictionary<string, string>? Clips) Offer(
            MuseIdentity? identity, string name, PeerMuseMedia store)
        {
            if (identity is null) return (null, null);

            string? stillId = null;
            if (Source(identity, Still) is { } still && EncodedOf(still).Still is { } png) stillId = store.Offer(png);

            var clips = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var state in ClipStates)
                if (Source(identity, state) is { IsAnimated: true } clip && EncodedOf(clip).Bundle is { } bundle)
                    clips[state] = store.Offer(bundle);

            var persona = stillId is null && string.IsNullOrWhiteSpace(name) ? null
                : new MirrorProtocol.PeerPersona(Name: string.IsNullOrWhiteSpace(name) ? null : name, AvatarId: stillId);
            return (persona, clips.Count == 0 ? null : clips);
        }

        private static Encoded EncodedOf(OpenClawAvatars.Avatar avatar) =>
            Cache.GetValue(avatar, a => new Encoded(StillPng(a), BundleOf(a)));

        // The first frame as a PNG, or null when it cannot be encoded.
        internal static byte[]? StillPng(OpenClawAvatars.Avatar avatar)
        {
            try { return PngOf(avatar.Frames[0]); }
            catch { return null; }
        }

        private static byte[] PngOf(Bitmap frame)
        {
            using var stream = new MemoryStream();
            frame.Save(stream);
            return stream.ToArray();
        }

        // The whole clip as one document, or null when it has no frames, a frame that will not encode, or
        // does not fit the 2 MiB a bundle is allowed. The frames are the relay's own (MuseClipFrames, the
        // one builder both paths send a clip from, with its reduction ladder), so a phone and a near Buddy
        // are sent the same pictures at the same delays; only the wrapping differs.
        internal static byte[]? BundleOf(OpenClawAvatars.Avatar avatar)
        {
            try
            {
                if (MuseClipFrames.BundleOf(avatar) is not { } built) return null;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new Bundle(built.W, built.H,
                    built.Frames.Select(f => new BundleFrame(f.Ms, Convert.ToBase64String(f.Data))).ToList()));
                return bytes.Length > PersonaFrames.MaxImageBytes ? null : bytes;
            }
            catch { return null; }
        }

        private sealed record BundleFrame(
            [property: System.Text.Json.Serialization.JsonPropertyName("ms")] int Ms,
            [property: System.Text.Json.Serialization.JsonPropertyName("data")] string Data);

        private sealed record Bundle(
            [property: System.Text.Json.Serialization.JsonPropertyName("w")] int W,
            [property: System.Text.Json.Serialization.JsonPropertyName("h")] int H,
            [property: System.Text.Json.Serialization.JsonPropertyName("frames")] List<BundleFrame> Frames);

        // The near side's half: a bundle back to frames and delays, or null for anything that is not one.
        // Bounded as the relay bounds a persona picture (sides 16 to 256, at most 120 frames, each frame
        // at most 32 KiB), because these are another machine's bytes.
        internal static OpenClawAvatars.Avatar? Decode(byte[] bundle)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Bundle>(bundle);
                if (parsed is null || !PersonaFrames.SideAllowed(parsed.W, parsed.H)
                    || parsed.Frames is not { Count: > 0 and <= PersonaFrames.MaxFrames }) return null;

                var frames = new List<Bitmap>();
                var delays = new List<int>();
                foreach (var frame in parsed.Frames)
                {
                    var png = Convert.FromBase64String(frame.Data);
                    if (!PersonaFrames.FrameAllowed(png.Length)) return null;
                    frames.Add(new Bitmap(new MemoryStream(png)));
                    delays.Add(frame.Ms > 0 ? frame.Ms : 100);
                }

                return new OpenClawAvatars.Avatar(frames, delays);
            }
            catch { return null; }
        }
    }

    // The near side's decoded clips, by bundle id, so a bundle is decoded once however many scans ask.
    internal static class PeerMuseClips
    {
        internal const int Capacity = 24;
        private static readonly object Gate = new();
        private static readonly Dictionary<string, byte[]> Bytes = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, OpenClawAvatars.Avatar?> Decoded = new(StringComparer.Ordinal);
        private static readonly Queue<string> Order = new();

        internal static void Add(string id, byte[] bundle)
        {
            lock (Gate)
            {
                if (!Bytes.TryAdd(id, bundle)) return;
                Order.Enqueue(id);
                while (Order.Count > Capacity)
                {
                    var old = Order.Dequeue();
                    Bytes.Remove(old);
                    Decoded.Remove(old);
                    Decoded.Remove(old + "#first");
                }
            }
        }

        internal static bool Has(string id) { lock (Gate) return Bytes.ContainsKey(id); }

        internal static void ClearForTests() { lock (Gate) { Bytes.Clear(); Decoded.Clear(); Order.Clear(); } }

        // The animated picture for a far orb: the clip its far desktop is playing when it names one (waking
        // or waiting_for_subagents, the second being the working clip), else working while it generates,
        // else idle. A clip not held yet, or one that will not decode, falls back to idle, then to null (the
        // still the persona carries).
        //
        // With reduced motion on THIS machine the picture still follows the state but does not move: the
        // first frame of the clip that would play (reduced motion is each desktop's own setting, so the far
        // desktop's does not strip the animation and this one's does not need to hide the face).
        internal static OpenClawAvatars.Avatar? For(MirrorProtocol.PeerMuse? muse, string state, bool reduceMotion = false)
        {
            if (muse?.Clips is not { Count: > 0 } clips) return null;
            foreach (var want in Wanted(muse, state))
                if (clips.TryGetValue(want, out var id) && Avatar(id) is { } avatar)
                    return reduceMotion ? FirstFrame(id, avatar) : avatar;
            return null;
        }

        // The still of a clip, made once so the orb is handed the same object every scan and does not
        // restart its picture.
        private static OpenClawAvatars.Avatar FirstFrame(string id, OpenClawAvatars.Avatar clip)
        {
            if (!clip.IsAnimated) return clip;
            lock (Gate)
            {
                if (Decoded.TryGetValue(id + "#first", out var held) && held is not null) return held;
                var first = new OpenClawAvatars.Avatar(new[] { clip.Frames[0] }, new[] { clip.DelaysMs[0] });
                Decoded[id + "#first"] = first;
                return first;
            }
        }

        internal static IEnumerable<string> Wanted(MirrorProtocol.PeerMuse muse, string state)
        {
            var playing = muse.Clip == "waiting_for_subagents" ? "working"
                : !string.IsNullOrEmpty(muse.Clip) ? muse.Clip
                : state == "generating" ? "working" : "idle";
            yield return playing;
            if (playing != "idle") yield return "idle";
        }

        private static OpenClawAvatars.Avatar? Avatar(string id)
        {
            byte[]? bytes;
            lock (Gate)
            {
                if (Decoded.TryGetValue(id, out var done)) return done;
                bytes = Bytes.GetValueOrDefault(id);
            }

            if (bytes is null) return null;
            var avatar = MusePeerArt.Decode(bytes);
            lock (Gate) Decoded[id] = avatar;
            return avatar;
        }
    }
}
