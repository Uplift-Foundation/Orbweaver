using Avalonia.Media.Imaging;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2 (frames-v21): the Muse agent's face as a phone is offered it, and the one frame-bundle builder the
// relay and the peer link both send a clip's frames from.
public class MuseAvatarOfferTests
{
    private static byte[] Png(int w, int h, int seed)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor((byte)(seed * 5), (byte)(255 - seed * 3), (byte)(seed * 2)));
            using var paint = new SKPaint { Color = SKColors.White };
            canvas.DrawCircle(w / 2f + seed % 7, h / 2f, Math.Min(w, h) / 3f, paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static List<byte[]> Frames(int n, int side = 72) => Enumerable.Range(0, n).Select(i => Png(side, side, i)).ToList();

    // ---- the bundle ------------------------------------------------------------------------

    [Fact]
    public void A_clip_becomes_a_v5_bundle_whose_frames_are_the_clips_and_whose_hash_is_over_them_and_their_delays()
    {
        var png = Frames(12);
        var delays = Enumerable.Repeat(83, 12).ToList();
        var bundle = MuseClipBundle.Build(png, delays)!;
        Assert.Equal((72, 72, 12), (bundle.W, bundle.H, bundle.Frames.Count));
        Assert.True(PersonaFrames.IsHash(bundle.Hash));
        Assert.Equal(MuseClipBundle.HashOf(png, delays), bundle.Hash);
        Assert.All(bundle.Frames, f => Assert.Equal(83, f.Ms));
        Assert.True(bundle.Bytes <= PersonaFrames.MaxImageBytes);
        Assert.All(bundle.Frames, f => Assert.True(PersonaFrames.FrameAllowed(f.Data.Length)));
        // Same frames at other speeds are another clip; the same frames again are the same one.
        Assert.NotEqual(bundle.Hash, MuseClipBundle.HashOf(png, Enumerable.Repeat(100, 12).ToList()));
        Assert.Equal(bundle.Hash, MuseClipBundle.Build(png, delays)!.Hash);
        // Its windows are the v5 ones, so the phone's existing transfer carries it.
        Assert.NotEmpty(bundle.Windows);
    }

    [Fact]
    public void A_gif_style_delay_of_ten_ms_or_less_is_sent_as_a_hundred_and_a_single_frame_as_zero()
    {
        var two = MuseClipBundle.Build(Frames(2), [0, 10])!;
        Assert.Equal([100, 100], two.Frames.Select(f => f.Ms));
        var one = MuseClipBundle.Build(Frames(1), [500])!;
        Assert.Equal(0, one.Frames[0].Ms);
    }

    [Fact]
    public void Anything_that_is_not_a_clean_clip_is_not_a_bundle()
    {
        Assert.Null(MuseClipBundle.Build([], []));
        Assert.Null(MuseClipBundle.Build(Frames(2), [100]));                               // frames and delays disagree
        Assert.Null(MuseClipBundle.Build(Frames(PersonaFrames.MaxFrames + 1, 16), Enumerable.Repeat(50, PersonaFrames.MaxFrames + 1).ToList()));
        Assert.Null(MuseClipBundle.Build([Png(72, 72, 1), "not a png"u8.ToArray()], [100, 100]));
        Assert.Null(MuseClipBundle.Build([Png(72, 72, 1), Png(64, 64, 2)], [100, 100]));  // frames of two sizes
        Assert.Null(MuseClipBundle.Build([Png(8, 8, 1), Png(8, 8, 2)], [100, 100]));      // a side v5 does not allow
    }

    [Fact]
    public void A_clip_the_ladder_cannot_fit_is_not_offered_and_one_that_fits_only_when_halved_is_sent_smaller()
    {
        var encoded = 0;
        // Every encode too big for a frame at every rung: nothing fits, so no bundle (the still stands).
        Assert.Null(MuseClipBundle.Build(Frames(3), [100, 100, 100], (_, _, _) => { encoded++; return new byte[PersonaFrames.MaxFrameBytes + 1]; }));
        Assert.True(encoded > 3);
        // Too big at 72 px, fine once halved.
        var halved = MuseClipBundle.Build(Frames(3), [100, 100, 100], (bitmap, _, _) =>
            new byte[bitmap.Width >= 72 ? PersonaFrames.MaxFrameBytes + 1 : 500]);
        Assert.Equal((36, 36), (halved!.W, halved.H));
    }

    // Measured on synthetic frames, not on a real clip: a clip held as 48 frames at 72 px is far under v5's budget.
    [Fact]
    public void Forty_eight_frames_at_72_px_sit_far_under_the_two_mebibyte_budget_with_no_reduction()
    {
        var bundle = MuseClipBundle.Build(Frames(48), Enumerable.Repeat(83, 48).ToList())!;
        Assert.Equal((72, 72, 48), (bundle.W, bundle.H, bundle.Frames.Count));
        Assert.True(bundle.Bytes < PersonaFrames.MaxImageBytes / 4, $"{bundle.Bytes} bytes");
    }

    // ---- the offer -------------------------------------------------------------------------

    private sealed class World
    {
        public MuseIdentity? Identity;
        public bool Dark, Reduce;
        public readonly Dictionary<string, OpenClawAvatars.Avatar?> Clips = new();
        public readonly Dictionary<string, string?> Stills = new();
        public readonly List<string> Asked = new();
        public readonly List<string> Built = new();
        public bool BuildFails;
        public readonly PersonaImageStore Store;
        public readonly MuseAvatarOffer Offer;
        public readonly List<Action> Workers = new();
        public bool RunInline = true;

        public World()
        {
            Store = new PersonaImageStore(_ => null, _ => null, _ => null, a => { if (RunInline) a(); else Workers.Add(a); }, _ => { });
            Offer = new MuseAvatarOffer(Store, new MuseAvatarOffer.Seams(
                () => Identity, () => Dark, () => Reduce,
                (_, state, dark) => { Asked.Add(state + (dark ? "/dark" : "")); return Clips.GetValueOrDefault(state); },
                path => Stills.GetValueOrDefault(path),
                avatar =>
                {
                    Built.Add("bundle");
                    if (BuildFails) return null;
                    return MuseClipBundle.Build(Frames(avatar.Frames.Count), avatar.DelaysMs.ToList());
                }));
        }

        public static OpenClawAvatars.Avatar Clip(int frames) => new(new Bitmap[frames], Enumerable.Repeat(100, frames).ToList());
        public static MuseClips Clips2() => new("r1", 5, new Dictionary<string, string>(), new Dictionary<string, string>());
    }

    private static MuseIdentity Id(string name = "Aria", string? colour = "#AABBCC", MuseClips? clips = null) =>
        new(name, colour, "/img/light.png", "/img/dark.png", clips);

    [Fact]
    public void The_persona_is_the_identity_name_the_orbs_letters_the_contracts_id_and_the_tint_lowercased()
    {
        var w = new World { Identity = Id("Aria") };
        var p = w.Offer.For("Main chat")!;
        Assert.Equal(("Aria", OrbGlyph.For("Aria", twoLetter: true), null, "#aabbcc"), (p.Name, p.Initials, p.Color, p.Tint));
        Assert.Equal(PersonaFrames.PersonaId("muse:identity:Aria", "Aria"), p.Id);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("muse:identity:Aria")).Select(b => b.ToString("x2")).Aggregate((a, b) => a + b)[..16], p.Id);
        Assert.NotEqual(PersonaFrames.PersonaId("muse:identity:Bo", "Bo"), p.Id);     // another identity is another id
    }

    [Fact]
    public void Without_an_identity_name_the_title_is_the_name_and_with_neither_there_is_no_persona()
    {
        var w = new World();
        Assert.Equal("Side chat", w.Offer.For("Side chat")!.Name);
        w.Identity = Id("  ");
        Assert.Equal("Side chat", w.Offer.For("Side chat")!.Name);
        Assert.Null(w.Offer.For(" "));
        Assert.Null(w.Offer.For(""));
    }

    [Theory]
    [InlineData("#AABBCC", "#aabbcc")]
    [InlineData("#a1b2c3", "#a1b2c3")]
    [InlineData("AABBCC", null)]
    [InlineData("#abc", null)]
    [InlineData("#GGGGGG", null)]
    [InlineData("red", null)]
    [InlineData(null, null)]
    public void The_tint_is_the_theme_colour_only_when_it_is_a_six_digit_hex(string? colour, string? expected) =>
        Assert.Equal(expected, new World { Identity = Id("A", colour) }.Offer.For("t")!.Tint);

    [Fact]
    public void The_still_is_offered_in_the_variant_the_desktop_draws()
    {
        var w = new World { Identity = Id() };
        w.Stills["/img/light.png"] = new string('1', 64);
        w.Stills["/img/dark.png"] = new string('2', 64);
        Assert.Equal(new string('1', 64), w.Offer.For("t")!.ImageHash);
        w.Dark = true;
        Assert.Equal(new string('2', 64), w.Offer.For("t")!.ImageHash);
        w.Stills.Clear();   // still building: no hash yet
        Assert.Null(w.Offer.For("t")!.ImageHash);
    }

    [Fact]
    public void An_animated_idle_clip_is_the_image_and_a_clip_not_yet_decoded_is_the_still_for_now()
    {
        var w = new World { Identity = Id(clips: World.Clips2()) };
        w.Stills["/img/light.png"] = new string('1', 64);
        Assert.Equal(new string('1', 64), w.Offer.For("t")!.ImageHash);     // idle not decoded yet
        w.Clips["idle"] = World.Clip(6);
        w.Offer.For("t");                                                    // the first ask starts the build
        var clip = w.Offer.For("t")!.ImageHash;
        Assert.NotNull(clip);
        Assert.NotEqual(new string('1', 64), clip);
        Assert.NotNull(w.Store.ById(clip!));                                  // and it is the one a phone can fetch
        Assert.Equal(clip, w.Offer.For("t")!.ImageHash);                     // asked again: the same, built once
        Assert.Single(w.Built);
    }

    [Fact]
    public void A_one_frame_idle_clip_is_not_a_clip_and_the_still_stands()
    {
        var w = new World { Identity = Id(clips: World.Clips2()) };
        w.Stills["/img/light.png"] = new string('1', 64);
        w.Clips["idle"] = World.Clip(1);
        Assert.Equal(new string('1', 64), w.Offer.For("t")!.ImageHash);
        Assert.Empty(w.Built);
    }

    [Fact]
    public void The_waking_and_working_clips_are_their_own_hashes_and_a_state_that_plays_idle_again_is_left_out()
    {
        var w = new World { Identity = Id(clips: World.Clips2()) };
        var idle = World.Clip(4);
        w.Clips["idle"] = idle;
        w.Clips["working"] = World.Clip(5);
        w.Clips["waking"] = idle;                 // no clip of its own: the cache hands back idle's
        w.Offer.For("t");                         // the first ask starts the builds
        var p = w.Offer.For("t")!;
        Assert.NotNull(p.ImageHash);
        Assert.NotNull(p.ClipWorking);
        Assert.Null(p.ClipWaking);
        Assert.NotEqual(p.ImageHash, p.ClipWorking);

        w.Clips["waking"] = World.Clip(3);
        w.Offer.For("t");
        var both = w.Offer.For("t")!;
        Assert.NotNull(both.ClipWaking);
        Assert.Equal(new[] { both.ImageHash, both.ClipWaking, both.ClipWorking }.Distinct().Count(), 3);
    }

    [Fact]
    public void While_the_desktop_reduces_motion_the_phone_is_offered_the_still_and_no_clip_and_none_is_even_asked_for()
    {
        var w = new World { Identity = Id(clips: World.Clips2()), Reduce = true };
        w.Stills["/img/light.png"] = new string('1', 64);
        w.Clips["idle"] = World.Clip(4);
        w.Clips["working"] = World.Clip(4);
        var p = w.Offer.For("t")!;
        Assert.Equal((new string('1', 64), null, null), (p.ImageHash, p.ClipWaking, p.ClipWorking));
        Assert.Empty(w.Asked);
    }

    [Fact]
    public void The_dark_variant_is_asked_for_when_the_desktop_is_dark_and_a_clip_that_cannot_be_built_is_left_out()
    {
        var w = new World { Identity = Id(clips: World.Clips2()), Dark = true };
        w.Clips["idle"] = World.Clip(4);
        w.Offer.For("t");
        Assert.Contains("idle/dark", w.Asked);
        w.BuildFails = true;
        var failing = new World { Identity = Id(clips: World.Clips2()), BuildFails = true };
        failing.Stills["/img/light.png"] = new string('1', 64);
        failing.Clips["idle"] = World.Clip(4);
        Assert.Equal(new string('1', 64), failing.Offer.For("t")!.ImageHash);   // building, then nothing fit: the still stands
        Assert.Equal(new string('1', 64), failing.Offer.For("t")!.ImageHash);   // and it is not rebuilt every scan
        Assert.Single(failing.Built);
    }

    [Fact]
    public void A_clip_still_building_is_not_offered_until_it_lands_and_a_new_revision_is_a_new_clip()
    {
        var w = new World { Identity = Id(clips: World.Clips2()), RunInline = false };
        w.Clips["idle"] = World.Clip(4);
        w.Stills["/img/light.png"] = new string('1', 64);
        Assert.Equal(new string('1', 64), w.Offer.For("t")!.ImageHash);     // building: the still
        Assert.Single(w.Workers);
        w.Workers[0]();
        var hash = w.Offer.For("t")!.ImageHash;
        Assert.NotEqual(new string('1', 64), hash);
        // The agent's avatar changed (a new revision): another key, so another build.
        w.Identity = Id(clips: new MuseClips("r2", 9, new Dictionary<string, string>(), new Dictionary<string, string>()));
        w.Offer.For("t");
        Assert.Equal(2, w.Workers.Count);
    }

    // ---- the store's computed offers -------------------------------------------------------

    [Fact]
    public void A_computed_bundle_is_built_once_forgotten_when_evicted_and_built_again_and_a_throwing_build_is_a_failure()
    {
        var workers = new List<Action>();
        var logs = new List<string>();
        var store = new PersonaImageStore(_ => null, _ => null, _ => null, workers.Add, logs.Add, capacity: 1);
        var builds = 0;
        PersonaImageBundle? Make(int seed) { builds++; return MuseClipBundle.Build(Frames(2), [seed, seed]); }

        Assert.Null(store.OfferComputed("a", () => Make(100)));       // building
        Assert.Null(store.OfferComputed("a", () => Make(100)));       // still building: no second worker
        Assert.Single(workers);
        workers[0]();
        var a = store.OfferComputed("a", () => Make(100));
        Assert.NotNull(a);
        Assert.Equal(1, builds);
        Assert.Equal(1, store.Count);

        store.OfferComputed("b", () => Make(200));
        workers[1]();                                                  // b fits only by letting a go
        Assert.Null(store.ById(a!));
        Assert.Null(store.OfferComputed("a", () => Make(100)));       // evicted: built again, not offered from nothing
        Assert.Equal(3, workers.Count);

        Assert.Null(store.OfferComputed("boom", () => throw new InvalidOperationException()));
        workers[3]();
        Assert.Contains(logs, l => l.Contains("threw InvalidOperationException"));
        Assert.Null(store.OfferComputed("boom", () => Make(1)));       // failed: left alone until its key changes
        Assert.Null(store.OfferComputed("none", () => null));
        workers[4]();
        Assert.Contains(logs, l => l.Contains("no frames fit"));
        var built = 0;
        store.Built += () => built++;
        store.OfferComputed("c", () => Make(300));
        workers[5]();
        Assert.Equal(1, built);
    }

    [Fact]
    public void Muse_clips_live_in_a_store_of_their_own_that_a_phones_request_looks_in()
    {
        var persona = PersonaImageStore.Shared;
        var accounts = PersonaImageStore.Accounts;
        Assert.NotSame(persona, PersonaImageStore.Muse);
        Assert.Null(PersonaImageStore.Find(new string('f', 64), persona, accounts, PersonaImageStore.Muse));
    }
}

[Collection("Settings")]
public class RelayMusePersonaProjectionTests : IDisposable
{
    private readonly Func<string, RelayPersona?> _was = RelayService.MusePersona;
    public void Dispose() => RelayService.MusePersona = _was;

    [Fact]
    public void A_chat_row_wears_the_agents_persona_a_task_wears_none_and_no_muse_persona_is_a_row_in_the_personas_frame()
    {
        var asked = new List<string>();
        var persona = new RelayPersona("Aria", "Ar", null, "0123456789abcdef", new string('a', 64), null, new string('b', 64), "#aabbcc");
        RelayService.MusePersona = title => { asked.Add(title); return persona; };
        SessionStatus Muse(string title, SessionKind kind = SessionKind.Unknown) => new() { Source = SessionSource.Muse, Title = title, Kind = kind, Cwd = "" };
        var (rows, personas, _) = RelayService.Project([
            ("muse:main", Muse("Main")), ("muse:S1", Muse("Side")), ("muse:task:T1", Muse("Daily", SessionKind.Cron))]);
        var byId = rows.ToDictionary(r => r.SessionId);
        Assert.Equal(persona, byId["muse:main"].Persona);
        Assert.Equal(persona, byId["muse:S1"].Persona);
        Assert.Null(byId["muse:task:T1"].Persona);
        Assert.Equal(["Main", "Side"], asked.Order());
        Assert.DoesNotContain("0123456789abcdef", personas);     // never a row in the personas frame
        Assert.DoesNotContain("Aria", personas);
    }
}
