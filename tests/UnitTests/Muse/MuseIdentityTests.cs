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
    [InlineData("a.exe", ".bin")]
    [InlineData("a", ".bin")]
    public void The_extension_is_one_of_five_whatever_the_path_says(string path, string ext) =>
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
    public async Task It_is_not_read_again_inside_five_minutes_and_is_after()
    {
        var gw = new Gw(r => Reply(r, Identity()));
        var st = new MuseStepState();
        var cache = new MuseAvatarCache(_dir);
        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now, default, null);
        var asked = gw.Requests.Count;

        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(4), default, null);
        Assert.Equal(asked, gw.Requests.Count);

        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(5), default, null);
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
    public async Task A_failed_read_keeps_the_last_identity_and_tries_again_in_a_minute()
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
        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(5).AddSeconds(30), default, logged.Add);
        Assert.Equal(asked, gw.Requests.Count);
        await MuseSessions.ReadIdentityAsync(gw, st, cache, Now.AddMinutes(6), default, logged.Add);
        Assert.Equal(asked + 1, gw.Requests.Count);
    }

    [Fact]
    public async Task A_reply_that_is_not_an_object_keeps_what_was_known_and_retries_in_a_minute()
    {
        var gw = new Gw(r => Reply(r, "[]"));
        var st = new MuseStepState();
        Assert.Null(await MuseSessions.ReadIdentityAsync(gw, st, new MuseAvatarCache(_dir), Now, default, null));
        var asked = gw.Requests.Count;
        await MuseSessions.ReadIdentityAsync(gw, st, new MuseAvatarCache(_dir), Now.AddMinutes(1), default, null);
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
    public void The_main_orb_takes_the_agents_name_and_picture()
    {
        var main = Main(Snap(new MuseIdentity("Juno", "#DBC6F1", "/l.webp", "/d.webp")));
        Assert.Equal(("Juno", "/l.webp", "/d.webp"), (main.Title, main.MuseAvatarFile, main.MuseAvatarDarkFile));
    }

    [Fact]
    public void With_no_name_the_title_is_what_it_was_and_with_no_picture_there_is_none()
    {
        var named = Main(Snap(new MuseIdentity("", null, null, null), "Home"));
        Assert.Equal(("Home", null, null), (named.Title, named.MuseAvatarFile, named.MuseAvatarDarkFile));
        Assert.Equal("Muse", Main(Snap(new MuseIdentity("", null, null, null), " ")).Title);
        Assert.Equal("Home", Main(Snap(null, "Home")).Title);
    }

    [Fact]
    public void A_side_chat_carries_no_picture_and_the_stand_in_main_and_the_expired_one_do()
    {
        var snap = Snap(new MuseIdentity("Juno", null, "/l.webp", null));
        var side = MuseScan.Entries(snap, true, ClusterMode.Hidden, Now).First(e => e.SessionId == MuseScan.KeyFor("s1")).Status;
        Assert.Null(side.MuseAvatarFile);

        var standIn = new MuseSnapshot(MuseLinkState.Unreachable, "", [], [], snap.Identity);
        Assert.Equal("/l.webp", Main(standIn).MuseAvatarFile);
        Assert.Equal("Juno", Main(standIn).Title);

        var expired = Snap(snap.Identity, link: MuseLinkState.SignInExpired);
        Assert.Equal("/l.webp", Assert.Single(MuseScan.Entries(expired, true, ClusterMode.Hidden, Now)).Status.MuseAvatarFile);
    }

    [Fact]
    public void The_picture_paths_are_not_serialised_for_a_phone()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new SessionStatus { MuseAvatarFile = "/private/l.webp", MuseAvatarDarkFile = "/private/d.webp" });
        Assert.DoesNotContain("private", json);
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
}
