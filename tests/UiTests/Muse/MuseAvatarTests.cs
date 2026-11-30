using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests.Muse;

// CB-521 addendum: the picture a Muse main orb and its panel header wear. Decoding needs
// Avalonia's bitmap, so these run headless here rather than in UnitTests.
[Collection("Settings")]
public class MuseAvatarTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb521-av-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAYAAADED76LAAAAEklEQVR4nGP438DwHx9mGBkKAFPWn4ETg8N3AAAAAElFTkSuQmCC");
    private static readonly byte[] Png2 = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==");

    // The CI runners have the OS "reduce motion" setting on, which correctly keeps the clips
    // off; these tests are about the clips, so the setting is pinned off for them.
    public MuseAvatarTests() => MotionPolicy.ReduceMotionProbe = () => false;

    public void Dispose()
    {
        MotionPolicy.ReduceMotionProbe = null;
        MuseAvatars.IsDark = () => false;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    private string File2(string name, byte[]? bytes = null)
    {
        Directory.CreateDirectory(_dir);
        var f = Path.Combine(_dir, name);
        File.WriteAllBytes(f, bytes ?? Png);
        return f;
    }

    private static SessionStatus Status(string state = "idle", string title = "Juno", SessionKind kind = SessionKind.Unknown) => new()
    {
        Source = SessionSource.Muse, State = "idle", Title = title, Cwd = "", Presence = OrbPresence.Present,
        MuseClipState = state, Kind = kind,
    };

    private static OrbWindow Orb(SessionStatus s, string key = "muse:main")
    {
        var orb = new OrbWindow(key);
        orb.UpdateFrom(s);
        return orb;
    }

    private void Identity(string? light, string? dark, MuseClips? clips = null, string name = "Juno", string? color = null) =>
        MuseSessions.SetSnapshotForTests(new MuseSnapshot(MuseLinkState.Connected, "", [], [], new MuseIdentity(name, color, light, dark, clips)));

    // A clip decoder that answers three small frames, and a gateway that serves a file for any path.
    private sealed class FakeDecoder(Func<VideoFrames?> answer) : IVideoFrameDecoder
    {
        public int Calls;
        public VideoFrames? Decode(string path, int maxFrames, int maxSide, int fps) { Calls++; return answer(); }
    }

    private static VideoFrames Frames(int n = 3)
    {
        var frames = Enumerable.Range(0, n).Select(i => Enumerable.Range(0, 4 * 4 * 4).Select(_ => (byte)(40 + i * 60)).ToArray()).ToList();
        return new VideoFrames(4, 4, frames, 90);
    }

    private sealed class Gw(Func<MuseRequest, MuseReply> answer) : IMuseGateway
    {
        public readonly List<MuseRequest> Requests = [];
        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct) { lock (Requests) Requests.Add(request); return Task.FromResult(answer(request)); }
        public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => throw new NotSupportedException();
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static MuseClips Clips(string revision = "r1") => new(revision, 1,
        new Dictionary<string, string> { ["idle"] = "workspace/i.mp4", ["working"] = "workspace/w.mp4" },
        new Dictionary<string, string> { ["idle"] = "workspace/di.mp4" });

    private sealed class Rig
    {
        public readonly List<Action> Queued = [];
        public int Notified;
        public DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        public IMuseGateway? Gateway = new Gw(_ => new MuseReply(200, [], [1, 2, 3, 4]));
        public IVideoFrameDecoder? Decoder = new FakeDecoder(() => Frames());
        public MuseClipCache Cache(string dir) => new(dir, () => Gateway, () => Decoder, Queued.Add, () => Notified++, () => Now);
        public void RunQueued() { var q = Queued.ToArray(); Queued.Clear(); foreach (var a in q) a(); }
    }

    private MuseClipCache Ready(Rig rig, string state = "idle", bool dark = false, string revision = "r1")
    {
        var cache = rig.Cache(Path.Combine(_dir, "clips"));
        Assert.Null(cache.Get(Clips(revision), state, dark));
        rig.RunQueued();
        return cache;
    }

    [AvaloniaFact]
    public void A_clip_that_is_not_ready_answers_null_loads_once_and_nudges_the_scan_when_done()
    {
        var rig = new Rig();
        var cache = rig.Cache(Path.Combine(_dir, "clips"));
        Assert.Null(cache.Get(Clips(), "idle", false));
        Assert.Null(cache.Get(Clips(), "idle", false));       // still loading: not started twice
        Assert.Single(rig.Queued);
        Assert.Equal(0, rig.Notified);

        rig.RunQueued();

        Assert.Equal(1, rig.Notified);
        var clip = cache.Get(Clips(), "idle", false)!;
        Assert.True(clip.IsAnimated);
        Assert.Equal(3, clip.Frames.Count);
        Assert.All(clip.DelaysMs, d => Assert.Equal(90, d));
        var request = Assert.Single(((Gw)rig.Gateway!).Requests);
        Assert.Equal("/media/raw/workspace/i.mp4", request.Path);
        Assert.Equal(4L * 1024 * 1024, request.MaxBodyBytes);
        Assert.Empty(rig.Queued);
        Assert.Same(clip, cache.Get(Clips(), "idle", false));  // cached: no more work
    }

    [AvaloniaFact]
    public void Each_state_and_each_theme_is_its_own_clip_loaded_on_first_use()
    {
        var rig = new Rig();
        var cache = Ready(rig);
        Assert.Null(cache.Get(Clips(), "working", false));
        Assert.Null(cache.Get(Clips(), "idle", true));
        Assert.Equal(2, rig.Queued.Count);
        rig.RunQueued();
        Assert.NotSame(cache.Get(Clips(), "working", false), cache.Get(Clips(), "idle", false));
        Assert.NotSame(cache.Get(Clips(), "idle", true), cache.Get(Clips(), "idle", false));
        Assert.Equal(3, ((Gw)rig.Gateway!).Requests.Count);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(_dir, "clips")).Length);
    }

    [AvaloniaFact]
    public void A_state_with_no_clip_of_its_own_plays_idle_without_a_second_load()
    {
        var rig = new Rig();
        var cache = Ready(rig);
        var idle = cache.Get(Clips(), "idle", false);
        Assert.Same(idle, cache.Get(Clips(), "waking", false));
        Assert.Empty(rig.Queued);
    }

    [AvaloniaFact]
    public void A_failed_clip_is_not_retried_for_a_minute_and_is_after()
    {
        var rig = new Rig { Gateway = null };
        var cache = rig.Cache(Path.Combine(_dir, "clips"));
        Assert.Null(cache.Get(Clips(), "idle", false));
        rig.RunQueued();                                         // no gateway: failed
        Assert.Equal(0, rig.Notified);

        rig.Now = rig.Now.AddSeconds(30);
        Assert.Null(cache.Get(Clips(), "idle", false));
        Assert.Empty(rig.Queued);

        rig.Gateway = new Gw(_ => new MuseReply(200, [], [1, 2, 3, 4]));
        rig.Now = rig.Now.AddSeconds(31);
        Assert.Null(cache.Get(Clips(), "idle", false));
        Assert.Single(rig.Queued);
        rig.RunQueued();
        Assert.NotNull(cache.Get(Clips(), "idle", false));
    }

    [AvaloniaFact]
    public void A_missing_decoder_a_decoder_that_finds_nothing_one_that_throws_and_a_refused_download_all_leave_no_clip()
    {
        var rig = new Rig { Decoder = null };
        var cache = rig.Cache(Path.Combine(_dir, "a"));
        cache.Get(Clips(), "idle", false); rig.RunQueued();
        Assert.Equal(0, rig.Notified);

        rig = new Rig { Decoder = new FakeDecoder(() => null) };
        cache = rig.Cache(Path.Combine(_dir, "b"));
        cache.Get(Clips(), "idle", false); rig.RunQueued();
        Assert.Null(cache.Get(Clips(), "idle", false));
        Assert.Equal(0, rig.Notified);

        var lines = new List<string>();
        var before = VideoFrameDecoders.Log;
        VideoFrameDecoders.Log = lines.Add;
        try
        {
            rig = new Rig { Decoder = new FakeDecoder(() => throw new InvalidOperationException("boom")) };
            cache = rig.Cache(Path.Combine(_dir, "c"));
            cache.Get(Clips(), "idle", false); rig.RunQueued();
        }
        finally { VideoFrameDecoders.Log = before; }
        Assert.Contains("failed at load", Assert.Single(lines));

        rig = new Rig { Gateway = new Gw(_ => new MuseReply(404, [], [])) };
        var decoder = (FakeDecoder)rig.Decoder!;
        cache = rig.Cache(Path.Combine(_dir, "d"));
        cache.Get(Clips(), "idle", false); rig.RunQueued();
        Assert.Equal(0, decoder.Calls);
    }

    [AvaloniaFact]
    public void A_new_revision_drops_the_old_clips_and_their_files_and_loads_afresh()
    {
        var rig = new Rig();
        var cache = Ready(rig, revision: "r1");
        var first = cache.Get(Clips("r1"), "idle", false);
        var dir = Path.Combine(_dir, "clips");
        var oldFile = Directory.GetFiles(dir).Single();

        Assert.Null(cache.Get(Clips("r2"), "idle", false));
        rig.RunQueued();
        var second = cache.Get(Clips("r2"), "idle", false);

        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.False(File.Exists(oldFile));
        Assert.Single(Directory.GetFiles(dir));
    }

    [AvaloniaFact]
    public void The_shared_cache_is_built_on_the_real_gateway_decoder_and_scan_nudge()
    {
        Assert.NotNull(MuseClipCache.Shared);
        Assert.Same(MuseClipCache.Shared, MuseAvatars.Clips);
    }

    // ── which face, in order: clip, still, nothing ───────────────────────────

    [AvaloniaFact]
    public void The_face_is_the_clip_when_it_is_ready_else_the_still_else_nothing_and_reduced_motion_means_the_still()
    {
        var rig = new Rig();
        var clips = Clips();
        var cache = Ready(rig);
        var saved = MuseAvatars.Clips;
        MuseAvatars.Clips = cache;
        MuseAvatars.IsDark = () => false;
        var still = File2("s.png");
        var id = new MuseIdentity("Juno", null, still, null, clips);
        try
        {
            Assert.True(MuseAvatars.ForState(id, "idle")!.IsAnimated);

            Assert.False(MuseAvatars.ForState(id with { Clips = Clips("r9") }, "idle")!.IsAnimated);   // not loaded yet: the still
            Assert.Null(MuseAvatars.ForState(new MuseIdentity("Juno", null, null, null, Clips("r10")), "idle"));
            Assert.Null(MuseAvatars.ForState(null, "idle"));

            MotionPolicy.ReduceMotionProbe = () => true;
            Assert.False(MuseAvatars.ForState(id, "idle")!.IsAnimated);
        }
        finally { MotionPolicy.ReduceMotionProbe = () => false; MuseAvatars.Clips = saved; }
    }

    // CB-521: the peer link builds its roster off the UI thread. IsDark reads an Avalonia property, which
    // throws there ("the calling thread cannot access this object") and took the whole roster down on a desk
    // with an identity. The UI thread keeps DarkSnapshot, the peer art reads that, and a desk's own Reduce
    // Motion does not strip the clips it offers (the near desktop applies its own).
    [AvaloniaFact]
    public async Task The_peer_art_is_read_off_the_ui_thread_and_ignores_this_desks_reduce_motion()
    {
        var rig = new Rig();
        var cache = Ready(rig);
        var saved = MuseAvatars.Clips;
        MuseAvatars.Clips = cache;
        // The real, thread-affine reading, which other tests in this file replace.
        MuseAvatars.IsDark = () => Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        MotionPolicy.ReduceMotionProbe = () => true;
        var id = new MuseIdentity("Juno", null, File2("s.png"), null, Clips());
        try
        {
            MuseAvatars.ForState(id, "idle");   // the orb drawing on the UI thread is what keeps the snapshot

            var (still, clip) = await Task.Run(() => (MusePeerArt.Source(id, MusePeerArt.Still), MusePeerArt.Source(id, "idle")));

            Assert.NotNull(still);
            Assert.True(clip!.IsAnimated);   // offered although THIS desk has reduced motion on
            // And the whole offer, as the roster builds it, from a pool thread.
            var offered = await Task.Run(() => MusePeerArt.Offer(id, "Juno", new PeerMuseMedia()));
            Assert.NotNull(offered.Persona);
        }
        finally { MotionPolicy.ReduceMotionProbe = () => false; MuseAvatars.Clips = saved; MuseAvatars.IsDark = () => false; }
    }

    // The relay builds a phone's roster on its own thread too, and used to hand MuseAvatars.IsDark (the
    // thread-affine reading) to the avatar offer. Run through the real relay entry from a pool thread.
    [AvaloniaFact]
    public async Task The_relay_builds_the_muse_persona_off_the_ui_thread_without_reading_the_theme_there()
    {
        MuseAvatars.IsDark = () => Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        Identity(File2("relay.png"), null, null, name: "Juno");
        MuseAvatars.ForState(MuseSessions.Snapshot().Identity, "idle");   // the UI thread keeps the snapshot
        var live = typeof(RelayService).GetMethod("LiveMusePersona", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        try
        {
            var persona = await Task.Run(() => live.Invoke(null, new object[] { "Juno" }));
            Assert.NotNull(persona);
        }
        finally { MuseAvatars.IsDark = () => false; }
    }

    [AvaloniaFact]
    public void The_dark_snapshot_follows_what_the_ui_thread_last_saw()
    {
        var id = new MuseIdentity("Juno", null, File2("l.png"), File2("d.png"), null);
        try
        {
            MuseAvatars.IsDark = () => true;
            MuseAvatars.ForState(id, "idle");
            Assert.True(MuseAvatars.DarkSnapshot);

            MuseAvatars.IsDark = () => false;
            MuseAvatars.ForState(id, "idle");
            Assert.False(MuseAvatars.DarkSnapshot);
        }
        finally { MuseAvatars.IsDark = () => false; }
    }

    [AvaloniaFact]
    public void A_theme_switch_nudges_the_scan_so_open_faces_redraw()
    {
        MuseAvatars.IsDark = () => false;
        MuseAvatars.ForState(null, "idle");   // attaches the theme hook
        var nudged = 0;
        void On() => nudged++;
        MuseSessions.Changed += On;
        try
        {
            Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Avalonia.Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.True(nudged >= 1);
        }
        finally { MuseSessions.Changed -= On; Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default; }
    }

    [AvaloniaFact]
    public void A_picture_decodes_from_its_file_and_none_or_an_unreadable_one_is_null()
    {
        MuseAvatars.IsDark = () => false;
        Assert.NotNull(MuseAvatars.For(File2("l.png"), null));
        Assert.Null(MuseAvatars.For(null, null));
        Assert.Null(MuseAvatars.For(File2("junk.png", [1, 2, 3]), null));
        Assert.Null(MuseAvatars.For(Path.Combine(_dir, "absent.png"), null));
        Assert.StartsWith("muse:", MuseAvatars.Key("/x"));
    }

    [AvaloniaFact]
    public void Dark_mode_draws_the_dark_picture_and_falls_back_to_the_light_one_when_it_will_not_decode()
    {
        var light = File2("l2.png");
        var dark = File2("d2.png", Png2);
        MuseAvatars.IsDark = () => true;
        Assert.Same(OpenClawAvatars.ForFile(MuseAvatars.Key(dark), dark), MuseAvatars.For(light, dark));

        var bad = File2("bad.png", [9, 9, 9]);
        Assert.Same(OpenClawAvatars.ForFile(MuseAvatars.Key(light), light), MuseAvatars.For(light, bad));
        Assert.Null(MuseAvatars.For(null, bad));
    }

    [AvaloniaFact]
    public void The_header_face_is_the_agents_for_main_and_side_chats_and_a_task_keeps_its_letters()
    {
        MuseAvatars.IsDark = () => false;
        var light = File2("l3.png");
        Identity(light, null);

        var face = SessionIdentity.For(MuseScan.MainKey);
        Assert.Equal("Juno", face.Name);
        Assert.NotNull(face.Avatar);
        Assert.True(face.DrawsItsOwnCircle);
        Assert.NotNull(SessionIdentity.For(MuseScan.KeyFor("s1")).Avatar);                 // a side chat is the same agent
        Assert.Same(SessionIdentity.Unknown, SessionIdentity.For(MuseScan.TaskKeyFor("t")));  // a task keeps its glyph

        Identity(null, null);
        Assert.Same(SessionIdentity.Unknown, SessionIdentity.For(MuseScan.MainKey));
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        Assert.Same(SessionIdentity.Unknown, SessionIdentity.For(MuseScan.MainKey));
    }

    [AvaloniaFact]
    public void An_orb_with_an_avatar_shows_the_picture_and_one_without_shows_initials()
    {
        MuseAvatars.IsDark = () => false;
        Identity(File2("o.png"), null);
        var withPicture = Orb(Status());
        Assert.False(withPicture.Glyph.IsVisible);
        Assert.True(withPicture.AvatarImage.IsVisible && withPicture.AvatarImage.Source is not null);

        Identity(null, null);
        var without = Orb(Status());
        Assert.True(without.Glyph.IsVisible);
        Assert.False(without.AvatarImage.IsVisible);

        Identity(Path.Combine(_dir, "gone.png"), null);
        Assert.True(Orb(Status()).Glyph.IsVisible);
    }

    [AvaloniaFact]
    public void A_ready_clip_animates_the_orb_and_a_task_orb_keeps_its_glyph()
    {
        var rig = new Rig();
        var cache = Ready(rig);
        var saved = MuseAvatars.Clips;
        MuseAvatars.Clips = cache;
        MuseAvatars.IsDark = () => false;
        try
        {
            Identity(File2("still.png"), null, Clips());
            var orb = Orb(Status());
            orb.Show();
            Assert.True(orb.AvatarImage.IsVisible);
            Assert.True(orb.AvatarAnimating);
            Assert.Same(cache.Get(Clips(), "idle", false)!.Frames[0], orb.AvatarImage.Source);

            var task = Orb(Status(kind: SessionKind.Cron), "muse:task:t");
            Assert.True(task.Glyph.IsVisible);
            Assert.False(task.AvatarImage.IsVisible);

            // a side chat is the same agent, so it wears the same face
            var side = Orb(Status(title: "Side"), "muse:s1");
            Assert.True(side.AvatarImage.IsVisible);
            orb.Close();
        }
        finally { MuseAvatars.Clips = saved; }
    }

    [AvaloniaFact]
    public void The_working_state_plays_the_working_clip()
    {
        var rig = new Rig();
        var cache = rig.Cache(Path.Combine(_dir, "clips"));
        var saved = MuseAvatars.Clips;
        MuseAvatars.Clips = cache;
        MuseAvatars.IsDark = () => false;
        try
        {
            Identity(File2("still2.png"), null, Clips());
            var orb = Orb(Status("working"));                    // asks for the working clip: not ready, shows the still
            Assert.False(orb.AvatarAnimating);
            rig.RunQueued();
            orb.UpdateFrom(Status("working"));
            Assert.Same(cache.Get(Clips(), "working", false)!.Frames[0], orb.AvatarImage.Source);
            Assert.Equal("/media/raw/workspace/w.mp4", ((Gw)rig.Gateway!).Requests.Single().Path);
        }
        finally { MuseAvatars.Clips = saved; }
    }

    [AvaloniaFact]
    public void The_orb_swaps_to_the_dark_picture_when_the_theme_goes_dark()
    {
        var light = File2("ol.png");
        var dark = File2("od.png", Png2);
        Identity(light, dark);
        MuseAvatars.IsDark = () => false;
        var orb = Orb(Status());
        Assert.Same(OpenClawAvatars.ForFile(MuseAvatars.Key(light), light)!.Frames[0], orb.AvatarImage.Source);

        MuseAvatars.IsDark = () => true;
        orb.UpdateFrom(Status());
        Assert.Same(OpenClawAvatars.ForFile(MuseAvatars.Key(dark), dark)!.Frames[0], orb.AvatarImage.Source);
    }

    // ── the panel header ─────────────────────────────────────────────────────

    private static FakeChatSession Fake(string id, string title) => new() { SessionId = id, DisplayName = title };

    [AvaloniaFact]
    public void The_header_wears_the_agents_picture_and_swaps_to_the_clip_when_it_arrives()
    {
        var rig = new Rig();
        var cache = rig.Cache(Path.Combine(_dir, "clips"));
        var saved = MuseAvatars.Clips;
        MuseAvatars.Clips = cache;
        MuseAvatars.IsDark = () => false;
        Identity(File2("h.png"), null, Clips(), color: "#DBC6F1");
        try
        {
            ChatPanel.OpenFor(new OrbWindow("muse:main"), Fake("muse:main", "Juno"));
            Dispatcher.UIThread.RunJobs();
            var panel = ChatPanelTestAccess.Instance!;
            Assert.IsType<ImageBrush>(panel.Avatar.Fill);
            Assert.False(panel.AvatarEmoji.IsVisible);
            var stillSource = ((ImageBrush)panel.Avatar.Fill!).Source;

            rig.RunQueued();     // the clip decodes, and the scan is nudged by the cache's notify
            MuseSessions.NotifyChanged();
            Dispatcher.UIThread.RunJobs();
            Assert.NotSame(stillSource, ((ImageBrush)panel.Avatar.Fill!).Source);
            Assert.Same(cache.Get(Clips(), "idle", false)!.Frames[0], ((ImageBrush)panel.Avatar.Fill!).Source);

            // nothing visible changed: the header is not rebuilt
            var settled = panel.Avatar.Fill;
            MuseSessions.NotifyChanged();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(settled, panel.Avatar.Fill);
        }
        finally { ChatPanel.HideFor("muse:main"); MuseAvatars.Clips = saved; }
    }

    [AvaloniaFact]
    public void The_header_of_a_non_muse_chat_ignores_a_muse_change()
    {
        MuseAvatars.IsDark = () => false;
        Identity(File2("h2.png"), null);
        try
        {
            ChatPanel.OpenFor(new OrbWindow("x"), Fake("fake-session", "Fake"));
            Dispatcher.UIThread.RunJobs();
            var panel = ChatPanelTestAccess.Instance!;
            var before = panel.Avatar.Fill;
            MuseSessions.NotifyChanged();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(before, panel.Avatar.Fill);
            Assert.False(panel.Avatar.Fill is ImageBrush);
        }
        finally { ChatPanel.HideFor("fake-session"); }
    }

    [AvaloniaFact]
    public void A_muse_chat_with_no_picture_keeps_the_orbs_letters_in_the_header()
    {
        Identity(null, null);
        try
        {
            ChatPanel.OpenFor(new OrbWindow("muse:main"), Fake("muse:main", "Juno"));
            Dispatcher.UIThread.RunJobs();
            Assert.False(ChatPanelTestAccess.Instance!.Avatar.Fill is ImageBrush);
            Assert.True(ChatPanelTestAccess.Instance.AvatarEmoji.IsVisible);
        }
        finally { ChatPanel.HideFor("muse:main"); }
    }

    [AvaloniaFact]
    public void A_side_chat_orb_keeps_its_initials()
    {
        Identity(null, null);
        var side = Orb(Status(title: "Side"), "muse:s1");
        Assert.True(side.Glyph.IsVisible);
    }
}
