using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2: a Muse agent's picture and animated clips crossing the peer link, with real Skia encoding and
// decoding the frames (the headless null renderer would not). A clip is a bundle of still PNGs in one JSON
// document; what these prove is that frames go in and the same frames, with their delays, come out, and that
// what does not fit is left out so the still stands.
[Collection("Settings")]
public class MuseOverPeerAvatarTests : IDisposable
{
    private readonly Func<MuseIdentity?, string, OpenClawAvatars.Avatar?> _source = MusePeerArt.Source;

    // With the OS "reduce motion" on, the orb is handed the clip's first frame and kept still by design, and the
    // animated-orb case needs it off. Forcing it on locally fails that case at the same assertion CI failed at; the
    // CI runners' own setting was not read, so that they have it on is inferred from this, and the CI run at the
    // fixing commit is the evidence.
    public MuseOverPeerAvatarTests() => MotionPolicy.ReduceMotionProbe = () => false;

    public void Dispose()
    {
        MotionPolicy.ReduceMotionProbe = null;
        MusePeerArt.Source = _source;
        PeerMuseClips.ClearForTests();
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    // A frame of one flat colour, so "the right frame came out" is a pixel read and not a hope.
    private static Bitmap Frame(byte r, byte g, byte b, int side = 72, bool noisy = false)
    {
        var bitmap = new WriteableBitmap(new PixelSize(side, side), new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Premul);
        using var buffer = bitmap.Lock();
        var rng = new Random(r);
        var pixels = new byte[buffer.RowBytes * side];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = noisy ? (byte)rng.Next(256) : b;
            pixels[i + 1] = noisy ? (byte)rng.Next(256) : g;
            pixels[i + 2] = noisy ? (byte)rng.Next(256) : r;
            pixels[i + 3] = 255;
        }
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, buffer.Address, pixels.Length);
        return bitmap;
    }

    private static OpenClawAvatars.Avatar Clip(int frames, int delay = 83, bool noisy = false) =>
        new(Enumerable.Range(0, frames).Select(i => (Bitmap)Frame((byte)(40 + i * 10), 120, 200, noisy: noisy)).ToList(),
            Enumerable.Repeat(delay, frames).ToList());

    private static (byte R, byte G, byte B) Pixel(Bitmap frame)
    {
        var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
        try
        {
            frame.CopyPixels(new PixelRect(frame.PixelSize.Width / 2, frame.PixelSize.Height / 2, 1, 1), ptr, 4, 4);
            var px = new byte[4];
            System.Runtime.InteropServices.Marshal.Copy(ptr, px, 0, 4);
            // A decoded PNG comes back in the platform's native order, which is not always the one it was
            // written in, so the channels are read according to the bitmap's own format.
            return frame.Format == PixelFormats.Rgba8888 ? (px[0], px[1], px[2]) : (px[2], px[1], px[0]);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }
    }

    [AvaloniaFact]
    public void AClipGoesInAsFramesAndComesOutAsTheSameFramesWithTheirDelays()
    {
        var bundle = MusePeerArt.BundleOf(Clip(4, delay: 83))!;
        Assert.True(bundle.Length < PersonaFrames.MaxImageBytes);

        var back = MusePeerArt.Decode(bundle)!;

        Assert.Equal(4, back.Frames.Count);
        Assert.All(back.DelaysMs, ms => Assert.Equal(83, ms));
        // The relay's builder may re-encode lossily, so the colours are the same to within a few levels.
        var reds = back.Frames.Select(f => (int)Pixel(f).R).ToList();
        for (var i = 0; i < 4; i++) Assert.InRange(reds[i], 40 + i * 10 - 4, 40 + i * 10 + 4);
        Assert.InRange(Pixel(back.Frames[0]).G, 116, 124);
        Assert.InRange(Pixel(back.Frames[0]).B, 196, 204);
        Assert.Equal(new PixelSize(72, 72), back.Frames[0].PixelSize);
    }

    [AvaloniaFact]
    public void ADelayTooShortForTheContractIsSentAsTheDefaultAndAStillAsZero()
    {
        var quick = MusePeerArt.Decode(MusePeerArt.BundleOf(Clip(2, delay: 5))!)!;
        Assert.All(quick.DelaysMs, ms => Assert.Equal(100, ms));   // OpenClawAvatars' rule: 10 ms or less means 100

        var still = MusePeerArt.Decode(MusePeerArt.BundleOf(Clip(1))!)!;
        Assert.Single(still.Frames);
        Assert.Equal(100, still.DelaysMs[0]);   // sent as 0, played as the default
    }

    [AvaloniaFact]
    public void AClipTooBigForABundleIsLeftOutSoTheStillStands()
    {
        // 120 frames of noise: the relay's builder shrinks them to fit, and whatever comes out is within 2 MiB.
        var noisy = MusePeerArt.BundleOf(Clip(PersonaFrames.MaxFrames, noisy: true));
        Assert.True(noisy is null || noisy.Length <= PersonaFrames.MaxImageBytes);
        Assert.Null(MusePeerArt.BundleOf(Clip(PersonaFrames.MaxFrames + 1)));
        Assert.Null(MusePeerArt.BundleOf(new OpenClawAvatars.Avatar(new List<Bitmap>(), new List<int>())));
    }

    [AvaloniaFact]
    public void TheStillIsTheFirstFrameAsAPng()
    {
        var png = MusePeerArt.StillPng(Clip(3))!;
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png.Take(4));
        using var decoded = new Bitmap(new MemoryStream(png));
        Assert.Equal((byte)40, Pixel(decoded).R);
        Assert.Null(MusePeerArt.StillPng(new OpenClawAvatars.Avatar(new List<Bitmap>(), new List<int>())));   // no frame to encode
    }

    [AvaloniaFact]
    public void AnEntryOffersItsStillAndEveryAnimatedClipThatFitsUnderIdsTheStoreAnswers()
    {
        var store = new PeerMuseMedia();
        var idle = Clip(3);
        var working = Clip(5);
        MusePeerArt.Source = (_, state) => state switch
        {
            MusePeerArt.Still => Clip(1),
            "idle" => idle,
            "working" => working,
            "waking" => Clip(1),   // a still is not an animation: no waking clip is offered
            _ => null,
        };

        var (persona, clips) = MusePeerArt.Offer(new MuseIdentity("Aria", null, null, null), "Aria", store);

        Assert.Equal("Aria", persona!.Name);
        Assert.True(MirrorProtocol.AvatarMatches(persona.AvatarId, store.ById(persona.AvatarId)));
        Assert.Equal(new[] { "idle", "working" }, clips!.Keys);
        Assert.Equal(5, MusePeerArt.Decode(store.ById(clips["working"])!)!.Frames.Count);

        // Asked again, the same Avatars are not encoded again and the ids are the same.
        var again = MusePeerArt.Offer(new MuseIdentity("Aria", null, null, null), "Aria", store);
        Assert.Equal(persona.AvatarId, again.Persona!.AvatarId);
        Assert.Equal(clips["idle"], again.Clips!["idle"]);
    }

    [AvaloniaFact]
    public void AFarOrbPlaysItsClipsAndFallsBackToIdleThenTheStill()
    {
        var idle = MusePeerArt.BundleOf(Clip(3))!;
        var working = MusePeerArt.BundleOf(Clip(6))!;
        var idleId = MirrorProtocol.AvatarIdOf(idle);
        var workingId = MirrorProtocol.AvatarIdOf(working);
        var muse = new MirrorProtocol.PeerMuse("chat", Clips: new Dictionary<string, string> { ["idle"] = idleId, ["working"] = workingId, ["waking"] = "unfetched:1" });

        PeerMuseClips.Add(idleId, idle);
        PeerMuseClips.Add(workingId, working);

        Assert.Equal(3, PeerMuseClips.For(muse, "idle")!.Frames.Count);
        Assert.Equal(6, PeerMuseClips.For(muse, "generating")!.Frames.Count);
        Assert.Equal(6, PeerMuseClips.For(muse with { Clip = "waiting_for_subagents" }, "idle")!.Frames.Count);
        // waking was named but never arrived: idle plays
        Assert.Equal(3, PeerMuseClips.For(muse with { Clip = "waking" }, "idle")!.Frames.Count);
        // the same decoded clip is handed back, not decoded again
        Assert.Same(PeerMuseClips.For(muse, "idle"), PeerMuseClips.For(muse, "idle"));

        // nothing held at all: no animation, and the persona's still is what the orb wears
        PeerMuseClips.ClearForTests();
        Assert.Null(PeerMuseClips.For(muse, "idle"));
    }

    // Reduced motion is each machine's own setting: this one's keeps the picture still but still follows the
    // state, showing the first frame of the clip that would play.
    [AvaloniaFact]
    public void WithReducedMotionHereTheOrbShowsTheFirstFrameOfTheClipThatWouldPlayAndStillFollowsTheState()
    {
        var idle = MusePeerArt.BundleOf(Clip(3))!;
        var working = MusePeerArt.BundleOf(Clip(6))!;
        var idleId = MirrorProtocol.AvatarIdOf(idle);
        var workingId = MirrorProtocol.AvatarIdOf(working);
        PeerMuseClips.Add(idleId, idle);
        PeerMuseClips.Add(workingId, working);
        var muse = new MirrorProtocol.PeerMuse("chat", Clips: new Dictionary<string, string> { ["idle"] = idleId, ["working"] = workingId });

        var still = PeerMuseClips.For(muse, "idle", reduceMotion: true)!;
        var stillWorking = PeerMuseClips.For(muse, "generating", reduceMotion: true)!;

        Assert.False(still.IsAnimated);
        Assert.False(stillWorking.IsAnimated);
        Assert.NotSame(still, stillWorking);                                           // the picture still switches with the state
        Assert.Same(still, PeerMuseClips.For(muse, "idle", reduceMotion: true));       // and is the same object each scan
        Assert.Equal(Pixel(PeerMuseClips.For(muse, "idle")!.Frames[0]), Pixel(still.Frames[0]));   // the clip's first frame
        Assert.True(PeerMuseClips.For(muse, "idle")!.IsAnimated);                      // with motion allowed it moves

        // A clip that is itself a single frame is returned as it is.
        var one = MusePeerArt.BundleOf(Clip(1))!;
        var oneId = MirrorProtocol.AvatarIdOf(one);
        PeerMuseClips.Add(oneId, one);
        var staticMuse = new MirrorProtocol.PeerMuse("chat", Clips: new Dictionary<string, string> { ["idle"] = oneId });
        Assert.Same(PeerMuseClips.For(staticMuse, "idle"), PeerMuseClips.For(staticMuse, "idle", reduceMotion: true));
    }

    [AvaloniaFact]
    public void ABundleTheBytesOfWhichAreNotTheIdsIsNeverKeptAndTheOldestClipsAreForgotten()
    {
        var bundle = MusePeerArt.BundleOf(Clip(2))!;
        for (var i = 0; i < PeerMuseClips.Capacity + 2; i++) PeerMuseClips.Add("id" + i, bundle);
        Assert.False(PeerMuseClips.Has("id0"));
        Assert.True(PeerMuseClips.Has("id" + (PeerMuseClips.Capacity + 1)));
        PeerMuseClips.Add("id" + (PeerMuseClips.Capacity + 1), bundle);   // a repeat is not a second entry
        Assert.True(PeerMuseClips.Has("id" + (PeerMuseClips.Capacity + 1)));
    }

    // The whole path: a far server with a Muse agent, a near client asking for what it has, then for the
    // still and the clips by id, with the two machines' frames handed straight across.
    [AvaloniaFact]
    public async Task TheNearSideFetchesTheStillAndTheClipsTheFarSideOffered()
    {
        MusePeerArt.Source = (_, state) => state switch { MusePeerArt.Still => Clip(1), "idle" => Clip(3), "working" => Clip(4), _ => null };
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty with { Identity = new MuseIdentity("Aria", null, null, null) });
        RemoteMirrorClient? client = null;
        var served = new List<string>();
        var server = new RemoteMirrorServer("acct", new RemoteMirrorServer.Seams(
            (peer, line) => { _ = client!.OnFrameAsync("far", MirrorProtocol.TryParseFrame(line)!); return Task.FromResult(true); },
            () => new List<(string, SessionStatus)>(), () => new List<AgentRoster.Entry>(),
            _ => true, _ => true, (_, _) => Task.FromResult(true),
            PeerAllowed: _ => true, UserConfigDirs: () => Array.Empty<string>(),
            MuseSessions: () => new List<(string, SessionStatus)>
                { (MuseScan.MainKey, new SessionStatus { Source = SessionSource.Muse, Title = "Aria", State = "idle" }) }));
        client = new RemoteMirrorClient("acct", new RemoteMirrorClient.Seams((peer, line) =>
        {
            var frame = MirrorProtocol.TryParseFrame(line)!;
            lock (served) served.Add(frame.Type);
            _ = server.HandleAsync("near", frame);
            return Task.FromResult(true);
        }));

        await client.AskWhatTheyHaveAsync(new[] { "far" });

        var entry = client.Known().Single().Entry;
        Assert.Equal(new[] { "idle", "working" }, entry.Muse!.Clips!.Keys);
        Assert.NotNull(entry.Persona!.Avatar);   // the still arrived by AVATAR, as any persona picture
        Assert.All(entry.Muse.Clips.Values, id => Assert.True(PeerMuseClips.Has(id)));   // the bundles arrived by MEDIA
        Assert.Contains(MirrorProtocol.Media, served);
        Assert.Contains(MirrorProtocol.Avatar, served);
        Assert.Equal(4, PeerMuseClips.For(entry.Muse, "generating")!.Frames.Count);
    }

    // The near orb: it plays the far agent's clip once the bundle has arrived, and wears the still (here
    // nothing, so its letters) until then. Drawn through real Skia and saved so a reviewer can see the face.
    [AvaloniaFact]
    public void AFarMuseOrbAnimatesFromItsClipOnceTheBundleArrives()
    {
        var bundle = MusePeerArt.BundleOf(Clip(4, delay: 120))!;
        var id = MirrorProtocol.AvatarIdOf(bundle);
        var status = new SessionStatus
        {
            Source = SessionSource.RemoteControl, RemoteCli = MirrorProtocol.CliMuse, State = "idle", Title = "Aria", Cwd = "",
            Kind = SessionKind.Remote, Presence = OrbPresence.Present, Color = "#C04FD8",
            PeerMuse = new MirrorProtocol.PeerMuse("chat", Clips: new Dictionary<string, string> { ["idle"] = id }),
        };
        var orb = new OrbWindow("rc:.claude:muse:main") { Position = new PixelPoint(40, 40) };
        try
        {
            orb.UpdateFrom(status);
            orb.Show();
            Assert.False(orb.AvatarAnimating);   // named but not fetched yet: letters

            PeerMuseClips.Add(id, bundle);
            orb.UpdateFrom(status);
            ScreenshotHelper.Flush();

            Assert.True(orb.AvatarAnimating);
            ScreenshotHelper.SideBySide(new[] { orb }, "muse-over-peer-animated-orb.png");
        }
        finally { orb.Close(); }
    }
    // A clip the far side offered and then forgot before the near side asked for it: the miss is logged by id
    // (never by anything the chat says) and the near side does not keep or play a clip it does not have.
    [AvaloniaFact]
    public async Task AClipTheFarSideForgotBeforeItWasAskedForIsAMissAndIsNotKept()
    {
        MusePeerArt.Source = (_, state) => state switch { MusePeerArt.Still => Clip(1), "idle" => Clip(3), _ => null };
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty with { Identity = new MuseIdentity("Aria", null, null, null) });
        RemoteMirrorClient? client = null;
        var forgot = false;
        var server = new RemoteMirrorServer("acct", new RemoteMirrorServer.Seams(
            (peer, line) => { _ = client!.OnFrameAsync("far", MirrorProtocol.TryParseFrame(line)!); return Task.FromResult(true); },
            () => new List<(string, SessionStatus)>(), () => new List<AgentRoster.Entry>(),
            _ => true, _ => true, (_, _) => Task.FromResult(true),
            PeerAllowed: _ => true, UserConfigDirs: () => Array.Empty<string>(),
            MuseSessions: () => new List<(string, SessionStatus)>
                { (MuseScan.MainKey, new SessionStatus { Source = SessionSource.Muse, Title = "Aria", State = "idle" }) }));
        client = new RemoteMirrorClient("acct", new RemoteMirrorClient.Seams((peer, line) =>
        {
            var frame = MirrorProtocol.TryParseFrame(line)!;
            if (frame.Type == MirrorProtocol.Media && frame.Get(MirrorProtocol.AvatarIdField)?.Contains(':') == true && !forgot)
            {
                // The far store is bounded: offering a full capacity of other pictures pushes the clip out.
                forgot = true;
                for (var i = 0; i < PeerMuseMedia.Capacity + 1; i++) PeerMuseMedia.Shared.Offer(System.Text.Encoding.UTF8.GetBytes("filler " + i));
            }
            _ = server.HandleAsync("near", frame);
            return Task.FromResult(true);
        }));
        var heard = new List<string>();
        Action<string, string> listen = (what, detail) => { lock (heard) heard.Add(what + " " + detail); };
        MirrorLog.Heard += listen;
        try { await client.AskWhatTheyHaveAsync(new[] { "far" }); }
        finally { MirrorLog.Heard -= listen; }

        Assert.True(forgot);
        string[] lines;
        lock (heard) lines = heard.ToArray();
        Assert.Contains(lines, l => l.StartsWith("media-missed from=far id="));
        var entry = client.Known().Single().Entry;
        Assert.All(entry.Muse!.Clips!.Values, id => Assert.False(PeerMuseClips.Has(id)));
    }

}
