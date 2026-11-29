using System.Net.Http;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// CB-521 addendum: the agent's name, theme colour and still avatar. The parse, the cache's
// name and cap and atomic write, the once-per-connection-then-slowly read, the scan rows and
// the picture the orb and header draw.
[Collection("MuseSessions")]
public sealed class MuseIdentityTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb521-avatar-" + Guid.NewGuid().ToString("N"));

    public MuseIdentityTests() { MuseSessions.Stop(); MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty); }

    public void Dispose()
    {
        MuseAvatars.IsDark = () => false;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    internal static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAYAAADED76LAAAAEklEQVR4nGP438DwHx9mGBkKAFPWn4ETg8N3AAAAAElFTkSuQmCC");

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Identity(string name = "Juno", string rev = "r_1", double updated = 100, string color = "#DBC6F1",
        bool image = true, string light = "workspace/avatars/a.webp", string dark = "workspace/avatars/a-darkmode.webp") =>
        "{\"name\":\"" + name + "\",\"name_set\":true,\"path\":\"IDENTITY.md\",\"updated_ms\":" + updated + ",\"avatar\":{" +
        "\"image_exists\":" + (image ? "true" : "false") + ",\"chat_theme_color\":\"" + color + "\",\"image_path\":\"" + light + "\"," +
        "\"darkmode_image_path\":\"" + dark + "\",\"assets_revision\":\"" + rev + "\"}}";

    // ── the parse ────────────────────────────────────────────────────────────

    [Fact]
    public void A_full_identity_parses_every_field()
    {
        var i = MuseIdentityParse.Parse(J(Identity()))!;
        Assert.Equal(("Juno", "#DBC6F1", "workspace/avatars/a.webp", "workspace/avatars/a-darkmode.webp", "r_1", 100d),
            (i.Name, i.ThemeColor, i.ImagePath, i.DarkImagePath, i.Revision, i.UpdatedMs));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public void A_result_that_is_not_an_object_is_nothing(string json) => Assert.Null(MuseIdentityParse.Parse(J(json)));

    [Fact]
    public void An_empty_object_is_an_identity_with_nothing_in_it()
    {
        var i = MuseIdentityParse.Parse(J("{}"))!;
        Assert.Equal(("", null, null, null, "", null), (i.Name, i.ThemeColor, i.ImagePath, i.DarkImagePath, i.Revision, i.UpdatedMs));
    }

    [Theory]
    [InlineData("{\"name\":\"Juno\",\"name_set\":false}")]
    [InlineData("{\"name\":\"Juno\"}")]
    [InlineData("{\"name\":\"Juno\",\"name_set\":\"true\"}")]
    [InlineData("{\"name\":5,\"name_set\":true}")]
    [InlineData("{\"name\":\"  \",\"name_set\":true}")]
    public void A_name_counts_only_when_it_is_set_a_string_and_not_blank(string json) =>
        Assert.Equal("", MuseIdentityParse.Parse(J(json))!.Name);

    [Fact]
    public void A_name_is_trimmed() =>
        Assert.Equal("Juno", MuseIdentityParse.Parse(J("{\"name\":\" Juno \",\"name_set\":true}"))!.Name);

    [Theory]
    [InlineData("{\"avatar\":5}")]
    [InlineData("{\"avatar\":[]}")]
    [InlineData("{\"avatar\":null}")]
    public void An_avatar_that_is_not_an_object_leaves_no_picture(string json)
    {
        var i = MuseIdentityParse.Parse(J(json))!;
        Assert.Equal((null, null, null, ""), (i.ThemeColor, i.ImagePath, i.DarkImagePath, i.Revision));
    }

    [Theory]
    [InlineData("\"DBC6F1\"")]
    [InlineData("\"#DBC6F\"")]
    [InlineData("\"#GGGGGG\"")]
    [InlineData("\"red\"")]
    [InlineData("5")]
    public void A_theme_colour_that_is_not_hex_is_dropped(string value) =>
        Assert.Null(MuseIdentityParse.Parse(J("{\"avatar\":{\"chat_theme_color\":" + value + "}}"))!.ThemeColor);

    [Theory]
    [InlineData("false")]
    [InlineData("\"true\"")]
    [InlineData("1")]
    public void Picture_paths_count_only_when_image_exists_is_true(string exists)
    {
        var i = MuseIdentityParse.Parse(J("{\"avatar\":{\"image_exists\":" + exists + ",\"image_path\":\"workspace/a.png\",\"darkmode_image_path\":\"workspace/b.png\"}}"))!;
        Assert.Equal((null, null), (i.ImagePath, i.DarkImagePath));
    }

    [Fact]
    public void An_empty_or_mistyped_picture_path_is_none_and_a_missing_dark_one_leaves_the_light()
    {
        var empty = MuseIdentityParse.Parse(J("{\"avatar\":{\"image_exists\":true,\"image_path\":\"\",\"darkmode_image_path\":7}}"))!;
        Assert.Equal((null, null), (empty.ImagePath, empty.DarkImagePath));
        var light = MuseIdentityParse.Parse(J("{\"avatar\":{\"image_exists\":true,\"image_path\":\"workspace/a.png\"}}"))!;
        Assert.Equal(("workspace/a.png", null), (light.ImagePath, light.DarkImagePath));
    }

    [Theory]
    [InlineData("\"soon\"")]
    [InlineData("null")]
    public void A_mistyped_updated_ms_is_none(string value) =>
        Assert.Null(MuseIdentityParse.Parse(J("{\"updated_ms\":" + value + "}"))!.UpdatedMs);

    [Fact]
    public void A_mistyped_revision_is_empty() =>
        Assert.Equal("", MuseIdentityParse.Parse(J("{\"avatar\":{\"assets_revision\":3}}"))!.Revision);

    [Fact]
    public void The_route_is_a_plain_get()
    {
        var r = MuseRoutes.Identity();
        Assert.Equal(("GET", "/identity"), (r.Verb, r.Path));
    }

    // ── the cache ────────────────────────────────────────────────────────────

    [Fact]
    public void The_file_name_is_a_hash_that_changes_with_the_path_the_revision_and_the_update()
    {
        var a = MuseAvatarCache.FileNameFor("workspace/a.webp", "r1", 1);
        Assert.Matches("^[0-9a-f]{32}\\.webp$", a);
        Assert.NotEqual(a, MuseAvatarCache.FileNameFor("workspace/b.webp", "r1", 1));
        Assert.NotEqual(a, MuseAvatarCache.FileNameFor("workspace/a.webp", "r2", 1));
        Assert.NotEqual(a, MuseAvatarCache.FileNameFor("workspace/a.webp", "r1", 2));
        Assert.NotEqual(a, MuseAvatarCache.FileNameFor("workspace/a.webp", "r1", null));
        Assert.DoesNotContain("workspace", a);
    }

    [Theory]
    [InlineData("a.png", ".png")]
    [InlineData("a.PNG", ".png")]
    [InlineData("a.jpg", ".jpg")]
    [InlineData("a.jpeg", ".jpg")]
    [InlineData("a.gif", ".gif")]
    [InlineData("a.webp", ".webp")]
    [InlineData("a.mp4", ".mp4")]
    [InlineData("a.exe", ".bin")]
    [InlineData("a", ".bin")]
    public void The_extension_is_one_of_six_whatever_the_path_says(string path, string ext) =>
        Assert.EndsWith(ext, MuseAvatarCache.FileNameFor("workspace/" + path, "r", 1));

    private sealed class Gw(Func<MuseRequest, MuseReply> answer) : IMuseGateway
    {
        public readonly List<MuseRequest> Requests = [];
        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (Requests) Requests.Add(request);
            return Task.FromResult(answer(request));
        }
        public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => throw new NotSupportedException();
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static MuseReply Ok(string result) => new(200, [], Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":" + result + "}"));

    [Fact]
    public async Task A_fetch_writes_the_file_once_under_the_cap_and_a_second_call_asks_nothing()
    {
        var gw = new Gw(_ => new MuseReply(200, [], Png));
        var cache = new MuseAvatarCache(_dir);

        var file = await cache.FetchAsync(gw, "workspace/avatars/a.webp", "r1", 1, default);

        Assert.Equal(Png, File.ReadAllBytes(file!));
        Assert.Equal(Path.Combine(_dir, MuseAvatarCache.FileNameFor("workspace/avatars/a.webp", "r1", 1)), file);
        var request = Assert.Single(gw.Requests);
        Assert.Equal("/media/raw/workspace/avatars/a.webp", request.Path);
        Assert.Equal(1024L * 1024, request.MaxBodyBytes);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        Assert.Equal(file, await cache.FetchAsync(gw, "workspace/avatars/a.webp", "r1", 1, default));
        Assert.Single(gw.Requests);
    }

    [Fact]
    public async Task A_new_revision_is_fetched_again()
    {
        var gw = new Gw(_ => new MuseReply(200, [], Png));
        var cache = new MuseAvatarCache(_dir);
        var one = await cache.FetchAsync(gw, "workspace/a.webp", "r1", 1, default);
        var two = await cache.FetchAsync(gw, "workspace/a.webp", "r2", 1, default);
        Assert.NotEqual(one, two);
        Assert.Equal(2, gw.Requests.Count);
    }

    [Fact]
    public async Task A_body_over_the_cap_an_empty_one_and_an_error_reply_are_no_file()
    {
        var cache = new MuseAvatarCache(_dir);
        Assert.Null(await cache.FetchAsync(new Gw(_ => new MuseReply(200, [], new byte[1024 * 1024 + 1])), "workspace/a.webp", "r", 1, default));
        Assert.Null(await cache.FetchAsync(new Gw(_ => new MuseReply(200, [], [])), "workspace/a.webp", "r", 1, default));
        Assert.Null(await cache.FetchAsync(new Gw(_ => new MuseReply(404, [], Png)), "workspace/a.webp", "r", 1, default));
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task A_body_of_exactly_the_cap_is_kept()
    {
        var cache = new MuseAvatarCache(_dir);
        Assert.NotNull(await cache.FetchAsync(new Gw(_ => new MuseReply(200, [], new byte[1024 * 1024])), "workspace/a.webp", "r", 1, default));
    }

    [Theory]
    [InlineData("")]
    [InlineData("workspace/../secret.webp")]
    public async Task A_path_that_leaves_the_media_folder_is_refused_without_a_request(string path)
    {
        var gw = new Gw(_ => new MuseReply(200, [], Png));
        Assert.Null(await new MuseAvatarCache(_dir).FetchAsync(gw, path, "r", 1, default));
        Assert.Empty(gw.Requests);
    }

    [Fact]
    public async Task A_cancel_propagates_and_a_failing_request_does_not()
    {
        var cache = new MuseAvatarCache(_dir);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.FetchAsync(new Gw(_ => new MuseReply(200, [], Png)), "workspace/a.webp", "r", 1, cts.Token));
        Assert.Null(await cache.FetchAsync(new Gw(_ => throw new InvalidOperationException("reset")), "workspace/a.webp", "r", 1, default));
    }

    [Fact]
    public void Prune_keeps_what_is_named_and_removes_the_rest()
    {
        Directory.CreateDirectory(_dir);
        var keep = Path.Combine(_dir, "keep.webp");
        File.WriteAllBytes(keep, Png);
        File.WriteAllBytes(Path.Combine(_dir, "old.webp"), Png);
        new MuseAvatarCache(_dir).Prune(keep, null);
        Assert.Equal([keep], Directory.GetFiles(_dir));
    }

    [Fact]
    public void Prune_with_no_folder_or_an_unusable_name_does_nothing_and_does_not_throw()
    {
        var cache = new MuseAvatarCache(_dir);
        cache.Prune();                       // no folder yet
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "x.webp"), Png);
        cache.Prune("bad\0name");            // GetFullPath throws; swallowed
        Assert.Single(Directory.GetFiles(_dir));
    }

    // ── the read, in a step ──────────────────────────────────────────────────

    private static MuseReply Reply(MuseRequest r, string identity) => r.Path switch
    {
        "/identity" => Ok(identity),
        "/api/session/list" => Ok("{\"sessions\":[]}"),
        "/tasks" => Ok("{\"schedules\":[]}"),
        _ when r.Path.StartsWith("/tasks/runs") => Ok("{\"runs\":[]}"),
        _ => new MuseReply(200, [], Png),
    };

    [Fact]
    public async Task The_first_read_gives_the_name_colour_and_both_files()
    {
        var gw = new Gw(r => Reply(r, Identity()));
        var st = new MuseStepState();

        var id = await MuseSessions.ReadIdentityAsync(gw, st, new MuseAvatarCache(_dir), Now, default, null);

        Assert.Equal(("Juno", "#DBC6F1"), (id!.Name, id.ThemeColor));
        Assert.True(File.Exists(id.ImageFile));
        Assert.True(File.Exists(id.DarkImageFile));
        Assert.NotEqual(id.ImageFile, id.DarkImageFile);
        Assert.Same(id, st.Identity);
    }

    [Fact]
    public async Task It_is_not_read_again_inside_a_minute_and_is_after()
    {
        var gw = new Gw(r => Reply(r, Identity()));
        var st = new MuseStepState();
        var cache = new MuseAvatarCache(_dir);
        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now, default, null);
        var asked = gw.Requests.Count;

        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddSeconds(59), default, null);
        Assert.Equal(asked, gw.Requests.Count);

        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(1), default, null);
        // /identity again, and the unchanged pictures cost no download.
        Assert.Equal(asked + 1, gw.Requests.Count);
        Assert.Equal("/identity", gw.Requests[^1].Path);
    }

    [Fact]
    public async Task A_changed_revision_fetches_the_new_picture_and_prunes_the_old()
    {
        var identity = Identity(rev: "r_1");
        var gw = new Gw(r => Reply(r, identity));
        var st = new MuseStepState();
        var cache = new MuseAvatarCache(_dir);
        var first = await MuseSessions.ReadIdentityAsync(gw, st, cache, Now, default, null);

        identity = Identity(rev: "r_2");
        var second = await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(6), default, null);

        Assert.NotEqual(first!.ImageFile, second!.ImageFile);
        Assert.False(File.Exists(first.ImageFile));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public async Task A_failed_read_keeps_the_last_identity_and_tries_again_in_half_a_minute()
    {
        var fail = false;
        var logged = new List<string>();
        var gw = new Gw(r => fail ? new MuseReply(500, [], []) : Reply(r, Identity()));
        var st = new MuseStepState();
        var cache = new MuseAvatarCache(_dir);
        var good = await MuseSessions.ReadIdentityAsync(gw, st, cache, Now, default, logged.Add);

        fail = true;
        var kept = await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(5), default, logged.Add);
        Assert.Same(good, kept);
        Assert.Contains("MuseGatewayException", Assert.Single(logged));

        var asked = gw.Requests.Count;
        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(5).AddSeconds(10), default, logged.Add);
        Assert.Equal(asked, gw.Requests.Count);
        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(5).AddSeconds(30), default, logged.Add);
        Assert.Equal(asked + 1, gw.Requests.Count);
    }

    [Fact]
    public async Task A_reply_that_is_not_an_object_keeps_what_was_known_and_retries_in_half_a_minute()
    {
        var gw = new Gw(r => Reply(r, "[]"));
        var st = new MuseStepState();
        Assert.Null(await MuseSessions.ReadIdentityAsync(gw, st, new MuseAvatarCache(_dir), Now, default, null));
        var asked = gw.Requests.Count;
        await MuseSessions.ReadIdentityAsync(gw, st, new MuseAvatarCache(_dir), Now.AddSeconds(30), default, null);
        Assert.Equal(asked + 1, gw.Requests.Count);
    }

    [Fact]
    public async Task With_no_cache_only_the_name_and_colour_are_read()
    {
        var gw = new Gw(r => Reply(r, Identity()));
        var id = await MuseSessions.ReadIdentityAsync(gw, new MuseStepState(), null, Now, default, null);
        Assert.Equal(("Juno", "#DBC6F1", null, null), (id!.Name, id.ThemeColor, id.ImageFile, id.DarkImageFile));
        Assert.Single(gw.Requests);
    }

    [Fact]
    public async Task No_picture_on_the_agent_means_no_download_and_a_missing_dark_one_leaves_the_light()
    {
        var gw = new Gw(r => Reply(r, Identity(image: false)));
        var none = await MuseSessions.ReadIdentityAsync(gw, new MuseStepState(), new MuseAvatarCache(_dir), Now, default, null);
        Assert.Equal((null, null), (none!.ImageFile, none.DarkImageFile));
        Assert.Single(gw.Requests);

        var lightOnly = "{\"name\":\"J\",\"name_set\":true,\"avatar\":{\"image_exists\":true,\"image_path\":\"workspace/a.png\",\"assets_revision\":\"r\"}}";
        var gw2 = new Gw(r => Reply(r, lightOnly));
        var one = await MuseSessions.ReadIdentityAsync(gw2, new MuseStepState(), new MuseAvatarCache(_dir), Now, default, null);
        Assert.NotNull(one!.ImageFile);
        Assert.Null(one.DarkImageFile);
    }

    [Fact]
    public async Task A_light_picture_that_fails_to_download_leaves_neither_file()
    {
        var gw = new Gw(r => r.Path.StartsWith("/media/") ? new MuseReply(404, [], []) : Reply(r, Identity()));
        var id = await MuseSessions.ReadIdentityAsync(gw, new MuseStepState(), new MuseAvatarCache(_dir), Now, default, null);
        Assert.Equal(("Juno", null, null), (id!.Name, id.ImageFile, id.DarkImageFile));
        Assert.Equal(2, gw.Requests.Count);   // /identity and the light picture; the dark one is not tried
    }

    [Fact]
    public async Task A_cancel_during_the_read_propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MuseSessions.ReadIdentityAsync(new Gw(r => Reply(r, Identity())), new MuseStepState(), null, Now, cts.Token, null));
    }

    private sealed class Rig(IMuseGateway gw, MuseAvatarCache? cache)
    {
        public readonly MuseStepState St = new();
        public readonly MuseLiveState Live = new();
        public Task<MuseStepResult> Step(DateTime at, bool enabled = true) =>
            MuseSessions.StepAsync(enabled, _ => Task.FromResult<(IMuseGateway?, MuseLinkState)>((gw, MuseLinkState.Connected)),
                () => "stamp", St, Live, at, default, null, cache);
    }

    [Fact]
    public async Task A_step_publishes_the_identity_and_reads_it_once_across_five_second_polls()
    {
        var gw = new Gw(r => Reply(r, Identity()));
        var rig = new Rig(gw, new MuseAvatarCache(_dir));

        var first = await rig.Step(Now);
        await rig.Step(Now.AddSeconds(5));
        await rig.Step(Now.AddSeconds(10));

        Assert.Equal("Juno", first.Snapshot.Identity!.Name);
        Assert.Equal(1, gw.Requests.Count(r => r.Path == "/identity"));
    }

    [Fact]
    public async Task A_new_connection_reads_it_again_and_switching_off_forgets_it()
    {
        var gw = new Gw(r => Reply(r, Identity()));
        var rig = new Rig(gw, new MuseAvatarCache(_dir));
        await rig.Step(Now);

        var off = await rig.Step(Now.AddSeconds(5), enabled: false);
        Assert.Null(off.Snapshot.Identity);
        Assert.Null(rig.St.Identity);

        await rig.Step(Now.AddSeconds(10));
        Assert.Equal(2, gw.Requests.Count(r => r.Path == "/identity"));
    }

    [Fact]
    public async Task A_step_with_an_identity_that_fails_still_publishes_the_lists()
    {
        var gw = new Gw(r => r.Path == "/identity" ? new MuseReply(500, [], []) : Reply(r, ""));
        var step = await new Rig(gw, new MuseAvatarCache(_dir)).Step(Now);
        Assert.Equal(MuseLinkState.Connected, step.Snapshot.Link);
        Assert.Null(step.Snapshot.Identity);
    }

    [Fact]
    public void An_identity_change_alone_is_a_published_change()
    {
        var changes = 0;
        void On() => changes++;
        MuseSessions.Changed += On;
        try
        {
            var plain = new MuseSnapshot(MuseLinkState.Connected, "Connected", [], []);
            MuseSessions.Publish(plain);
            MuseSessions.Publish(plain with { Identity = new MuseIdentity("Juno", null, "/a.webp", null) });
            MuseSessions.Publish(plain with { Identity = new MuseIdentity("Juno", null, "/a.webp", null) });
            MuseSessions.Publish(plain with { Identity = new MuseIdentity("Juno", "#DBC6F1", "/a.webp", "/b.webp") });
            Assert.Equal(3, changes);
        }
        finally { MuseSessions.Changed -= On; }
    }

    [Fact]
    public void The_real_runtime_carries_the_avatar_cache()
    {
        var cache = new MuseAvatarCache(_dir);
        var rt = MuseSessions.Build(new FakeHttp(), new FakeStore(), (_, _) => throw new NotSupportedException(), null,
            () => Now, (_, _) => Task.CompletedTask, () => true, null, cache);
        Assert.Same(cache, rt.Avatars);
    }

    private sealed class FakeHttp : IMuseHttp
    {
        public Task<MuseHttpResponse> SendAsync(HttpMethod method, string path, string cookieHeader, string? bearer,
            byte[]? jsonBody, CancellationToken ct, IReadOnlyDictionary<string, string>? extraHeaders = null) =>
            throw new NotSupportedException();
    }

    private sealed class FakeStore : IMuseCookieStore
    {
        public MuseSignIn? Load() => null;
        public MuseSaveOutcome Save(MuseSignIn candidate) => throw new NotSupportedException();
        public void Clear() { }
    }

    // ── the scan ─────────────────────────────────────────────────────────────

    private static MuseSnapshot Snap(MuseIdentity? identity, string mainTitle = "Main", MuseLinkState link = MuseLinkState.Connected) => new(
        link, "", [
            new MuseChat("p", mainTitle, true, false, false, "idle", "", 0, Now),
            new MuseChat("s1", "Side", false, true, false, "idle", "", 0, Now),
        ], [], identity);

    private static SessionStatus Main(MuseSnapshot s) =>
        MuseScan.Entries(s, true, ClusterMode.Hidden, Now).First(e => e.SessionId == MuseScan.MainKey).Status;

    [Fact]
    public void The_main_orb_takes_the_agents_name_and_plays_its_idle_clip()
    {
        var main = Main(Snap(new MuseIdentity("Juno", "#DBC6F1", "/l.webp", "/d.webp")));
        Assert.Equal(("Juno", "idle"), (main.Title, main.MuseClipState));
    }

    [Fact]
    public void With_no_name_the_title_is_what_it_was()
    {
        Assert.Equal("Home", Main(Snap(new MuseIdentity("", null, null, null), "Home")).Title);
        Assert.Equal("Muse", Main(Snap(new MuseIdentity("", null, null, null), " ")).Title);
        Assert.Equal("Home", Main(Snap(null, "Home")).Title);
    }

    [Fact]
    public void A_side_chat_wears_the_same_face_so_it_has_a_clip_state_and_a_task_has_none()
    {
        var snap = Snap(new MuseIdentity("Juno", null, "/l.webp", null)) with
        {
            Tasks = [new MuseTask("t", "Digest", true, false, "daily", null, null, null, null)],
        };
        var rows = MuseScan.Entries(snap, true, ClusterMode.WithChats, Now);
        Assert.Equal("idle", rows.First(e => e.SessionId == MuseScan.KeyFor("s1")).Status.MuseClipState);
        Assert.Null(rows.First(e => e.SessionId == MuseScan.TaskKeyFor("t")).Status.MuseClipState);

        var standIn = new MuseSnapshot(MuseLinkState.Unreachable, "", [], [], snap.Identity);
        Assert.Equal(("Juno", "idle"), (Main(standIn).Title, Main(standIn).MuseClipState));
    }

    private static MuseChat C(string id, bool primary, string state = "idle", bool archived = false) =>
        new(id, id, primary, false, archived, state, "", 0, Now);

    [Fact]
    public void The_clip_state_follows_waking_working_and_helpers_and_falls_back_to_idle()
    {
        var main = C("p", true);
        MuseSnapshot Snapshot(MuseLinkState link, params MuseChat[] chats) => new(link, "", chats, []);

        Assert.Equal("waking", MuseScan.ClipState(Snapshot(MuseLinkState.Waking, main), main));
        var working = C("p", true, "generating");
        Assert.Equal("working", MuseScan.ClipState(Snapshot(MuseLinkState.Connected, working), working));
        var helper = C("s", false, "generating");
        Assert.Equal("waiting_for_subagents", MuseScan.ClipState(Snapshot(MuseLinkState.Connected, main, helper), main));
        Assert.Equal("idle", MuseScan.ClipState(Snapshot(MuseLinkState.Connected, main, C("s", false, "generating", archived: true)), main));
        Assert.Equal("idle", MuseScan.ClipState(Snapshot(MuseLinkState.Connected, main, C("s", false)), main));
        Assert.Equal("working", MuseScan.ClipState(Snapshot(MuseLinkState.Connected, main, helper), helper));
        Assert.Equal("idle", MuseScan.ClipState(Snapshot(MuseLinkState.Connected, main, C("s", false)), C("s", false)));
    }

    [Fact]
    public void The_clip_state_is_not_serialised_for_a_phone()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new SessionStatus { MuseClipState = "working-private-marker" });
        Assert.DoesNotContain("private-marker", json);
    }

    // ── which picture, and the face ──────────────────────────────────────────

    [Theory]
    [InlineData("l", "d", false, "l")]
    [InlineData("l", "d", true, "d")]
    [InlineData("l", null, true, "l")]
    [InlineData("l", "", true, "l")]
    [InlineData(null, "d", true, "d")]
    [InlineData(null, "d", false, null)]
    [InlineData("", null, false, null)]
    [InlineData(null, null, true, null)]
    public void Pick_prefers_the_dark_picture_only_in_dark_mode(string? light, string? dark, bool isDark, string? expected) =>
        Assert.Equal(expected, MuseAvatars.Pick(light, dark, isDark));

    // ── the video clips: parse, which path, the frame arithmetic ─────────────

    private const string WithVideos =
        "{\"name\":\"J\",\"name_set\":true,\"avatar\":{\"image_exists\":true,\"video_exists\":true,\"image_path\":\"workspace/a.webp\",\"assets_revision\":\"r1\"," +
        "\"video_variants\":{\"idle\":\"workspace/i.mp4\",\"working\":\"workspace/w.mp4\",\"waking\":\"workspace/k.mp4\",\"waiting_for_subagents\":\"workspace/s.mp4\",\"milestone_level_up\":\"workspace/m.mp4\",\"connecting\":\"workspace/c.mp4\"}," +
        "\"darkmode_video_variants\":{\"idle\":\"workspace/di.mp4\",\"working\":7}}}";

    [Fact]
    public void The_four_orb_states_are_read_from_the_video_variants_and_the_other_clips_are_ignored()
    {
        var i = MuseIdentityParse.Parse(J(WithVideos))!;
        Assert.Equal(["idle", "waiting_for_subagents", "waking", "working"], i.Videos!.Keys.Order().ToArray());
        Assert.Equal("workspace/w.mp4", i.Videos["working"]);
        Assert.Equal(["idle"], i.DarkVideos!.Keys.ToArray());   // the mistyped dark working clip is dropped
    }

    [Theory]
    [InlineData("{\"avatar\":{\"video_exists\":false,\"video_variants\":{\"idle\":\"workspace/i.mp4\"}}}")]
    [InlineData("{\"avatar\":{\"video_exists\":true}}")]
    [InlineData("{\"avatar\":{\"video_exists\":true,\"video_variants\":[]}}")]
    [InlineData("{\"avatar\":{\"video_exists\":true,\"video_variants\":{\"idle\":\"\",\"connecting\":\"workspace/c.mp4\"}}}")]
    public void No_video_flag_no_map_or_no_usable_state_is_no_clips(string json)
    {
        var i = MuseIdentityParse.Parse(J(json))!;
        Assert.Null(i.Videos);
        Assert.Null(i.DarkVideos);
    }

    [Fact]
    public async Task The_clips_reach_the_published_identity_with_their_revision()
    {
        var gw = new Gw(r => Reply(r, WithVideos));
        var id = await MuseSessions.ReadIdentityAsync(gw, new MuseStepState(), new MuseAvatarCache(_dir), Now, default, null);
        Assert.Equal("r1", id!.Clips!.Revision);
        Assert.Equal("workspace/i.mp4", id.Clips.Light["idle"]);
        Assert.Equal("workspace/di.mp4", id.Clips.Dark["idle"]);
        // No clip is fetched until something asks for one: /identity and the light still only.
        Assert.DoesNotContain(gw.Requests, r => r.Path.EndsWith(".mp4"));
    }

    [Fact]
    public async Task An_identity_with_only_dark_or_only_light_clips_gets_an_empty_map_for_the_other()
    {
        var onlyLight = "{\"avatar\":{\"video_exists\":true,\"video_variants\":{\"idle\":\"workspace/i.mp4\"}}}";
        var id = await MuseSessions.ReadIdentityAsync(new Gw(r => Reply(r, onlyLight)), new MuseStepState(), null, Now, default, null);
        Assert.Empty(id!.Clips!.Dark);
        var onlyDark = "{\"avatar\":{\"video_exists\":true,\"darkmode_video_variants\":{\"idle\":\"workspace/d.mp4\"}}}";
        var id2 = await MuseSessions.ReadIdentityAsync(new Gw(r => Reply(r, onlyDark)), new MuseStepState(), null, Now, default, null);
        Assert.Empty(id2!.Clips!.Light);
    }

    private static MuseClips Clips(IReadOnlyDictionary<string, string> light, IReadOnlyDictionary<string, string> dark) => new("r", 1, light, dark);

    [Fact]
    public void The_dark_clip_is_used_in_dark_mode_where_there_is_one_else_the_light_one_else_idle()
    {
        var c = Clips(new Dictionary<string, string> { ["idle"] = "li", ["working"] = "lw" }, new Dictionary<string, string> { ["idle"] = "di" });
        Assert.Equal("lw", MuseClipCache.PathFor(c, "working", dark: false));
        Assert.Equal("lw", MuseClipCache.PathFor(c, "working", dark: true));    // no dark working clip: the light one
        Assert.Equal("di", MuseClipCache.PathFor(c, "idle", dark: true));
        Assert.Equal("li", MuseClipCache.PathFor(c, "waking", dark: false));    // no waking clip: idle
        Assert.Equal("di", MuseClipCache.PathFor(c, "waking", dark: true));
        Assert.Null(MuseClipCache.PathFor(Clips(new Dictionary<string, string>(), new Dictionary<string, string>()), "idle", true));
    }

    [Theory]
    [InlineData(5.0, 48, 12, 48)]   // 60 wanted, the cap holds it to 48
    [InlineData(1.0, 40, 12, 12)]
    [InlineData(0.01, 40, 12, 1)]   // never fewer than one
    [InlineData(2.0, 0, 12, 1)]     // a nonsense cap still gives one
    public void The_frame_count_is_fps_times_seconds_within_the_cap(double seconds, int cap, int fps, int expected) =>
        Assert.Equal(expected, VideoFrameDecoders.FrameCountFor(seconds, cap, fps));

    [Fact]
    public void Frames_are_taken_from_the_middle_of_their_slice_and_the_delay_spreads_the_clip()
    {
        Assert.Equal(0.125, VideoFrameDecoders.TimeOfFrame(0, 4, 1.0), 6);
        Assert.Equal(0.875, VideoFrameDecoders.TimeOfFrame(3, 4, 1.0), 6);
        Assert.Equal(104, VideoFrameDecoders.DelayFor(5.0, 48));
        Assert.Equal(20, VideoFrameDecoders.DelayFor(0.01, 40));   // never faster than 50 per second
    }

    [Fact]
    public void A_failure_is_logged_with_its_type_and_step_and_never_a_path()
    {
        var lines = new List<string>();
        var before = VideoFrameDecoders.Log;
        VideoFrameDecoders.Log = lines.Add;
        try
        {
            VideoFrameDecoders.Failed(new InvalidOperationException("secret /Users/x/clip.mp4"), "read frames");
            VideoFrameDecoders.Failed(new InvalidOperationException("secret"));
        }
        finally { VideoFrameDecoders.Log = before; }
        Assert.Contains("failed at read frames: InvalidOperationException", lines[0]);
        Assert.DoesNotContain("secret", lines[0] + lines[1]);
        Assert.DoesNotContain(" at ", lines[1]);
    }

    // ── the Windows frame arithmetic, which is plain code ────────────────────

    [Theory]
    [InlineData(720, 720, 144, 144, 144)]
    [InlineData(64, 64, 144, 64, 64)]
    [InlineData(1280, 720, 144, 144, 81)]
    [InlineData(720, 1280, 144, 81, 144)]
    [InlineData(10000, 1, 144, 144, 1)]
    public void A_clip_is_shrunk_to_fit_and_never_enlarged(int w, int h, int max, int ew, int eh) =>
        Assert.Equal((ew, eh), WindowsVideoFrames.Fit(w, h, max));

    [Fact]
    public void Scaling_averages_the_pixels_under_each_output_pixel_makes_them_opaque_and_can_flip()
    {
        // 2x2 source, stride 8, BGRA: top row black and white, bottom row red and blue.
        byte[] src =
        [
            0, 0, 0, 0,        255, 255, 255, 0,
            0, 0, 255, 0,      255, 0, 0, 0,
        ];
        var one = WindowsVideoFrames.Scale(src, 2, 2, 8, false, 1, 1);
        Assert.Equal([(byte)127, (byte)63, (byte)127, (byte)255], one);

        var same = WindowsVideoFrames.Scale(src, 2, 2, 8, false, 2, 2);
        Assert.Equal([(byte)0, (byte)0, (byte)255, (byte)255], same[8..12]);   // bottom-left stays red

        var flipped = WindowsVideoFrames.Scale(src, 2, 2, 8, true, 2, 2);
        Assert.Equal([(byte)0, (byte)0, (byte)255, (byte)255], flipped[0..4]); // bottom-up: red row comes first
    }

    // ── the tint ─────────────────────────────────────────────────────────────

    [Fact]
    public void A_pale_theme_colour_is_kept_and_a_dark_one_is_lightened_until_it_reads()
    {
        var pale = MuseTint.Readable("#DBC6F1")!.Value;
        Assert.Equal((0xDB, 0xC6, 0xF1), (pale.R, pale.G, pale.B));
        var dark = MuseTint.Readable("#102030")!.Value;
        Assert.True(MuseTint.Luminance(dark) >= MuseTint.MinLuminance);
        Assert.True(dark.B > 0x30);
        Assert.Null(MuseTint.Readable(null));
        Assert.Null(MuseTint.Readable("not a colour"));
    }

    [Fact]
    public void Only_a_main_or_side_muse_chat_takes_the_tint_and_a_task_or_other_session_does_not()
    {
        MuseSessions.SetSnapshotForTests(new MuseSnapshot(MuseLinkState.Connected, "", [], [], new MuseIdentity("J", "#DBC6F1", null, null)));
        Assert.NotNull(MuseTint.For(MuseScan.MainKey));
        Assert.NotNull(MuseTint.For(MuseScan.KeyFor("s1")));
        Assert.Null(MuseTint.For(MuseScan.TaskKeyFor("t")));
        Assert.Null(MuseTint.For("openclaw:x"));
        Assert.Null(MuseTint.For(null));
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        Assert.Null(MuseTint.For(MuseScan.MainKey));
    }
}
