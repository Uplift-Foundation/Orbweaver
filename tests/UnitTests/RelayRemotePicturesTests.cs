using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-584: a phone's pictures through RelayRemote against a fake desk: the header, the parts, the typed line and the final reply.
/// The vectors' own pictures are used, so the bytes are real images (SaveBytes re-encodes them). Every refusal proves the caption
/// still arrived where a caption can, and every positive has its negative beside it.
/// </summary>
public class RelayRemotePicturesTests : IDisposable
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v31-vectors.json"))).RootElement;
    private static readonly JsonElement Jpeg = V.GetProperty("picture");
    private static readonly JsonElement Png = V.GetProperty("picture").GetProperty("png");
    private static readonly string Ref = Jpeg.GetProperty("ref").GetString()!;
    private const string Sid = "s1";

    private readonly string _dir = Directory.CreateTempSubdirectory("cb584-pictures-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private static PicHeader HeaderOf(JsonElement p) => new(p.GetProperty("hash").GetString()!, p.GetProperty("mime").GetString()!, p.GetProperty("bytes_total").GetInt64());
    private static readonly PicHeader JpegHeader = HeaderOf(Jpeg), PngHeader = HeaderOf(Png);
    private static readonly PicHeader JunkHeader = HeaderOf(Jpeg.GetProperty("junk"));

    private static IEnumerable<PicPartRequest> PartsOf(JsonElement picture) =>
        picture.GetProperty("parts").EnumerateArray().Select(p => (PicPartRequest)RelayRequests.Parse(
            JsonDocument.Parse(p.GetProperty("plaintext").GetString()!).RootElement, "env"));

    private static IEnumerable<PicPartRequest> JpegParts => PartsOf(Jpeg);
    private static IEnumerable<PicPartRequest> PngParts => PartsOf(Png);

    // The junk "picture": text bytes the phone declared as a PNG, sent as one part.
    private static PicPartRequest JunkPart()
    {
        var bytes = Convert.FromBase64String(Jpeg.GetProperty("junk").GetProperty("bytes_b64").GetString()!);
        return new PicPartRequest("env", Ref, JunkHeader.Hash, bytes.Length, 0, Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
    }

    private sealed class Sent : IRemoteSender
    {
        public readonly List<(string Phone, string? Session, JsonElement Body)> Replies = [];
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add((phoneId, sessionId, JsonDocument.Parse(plaintext).RootElement)); }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public void Run(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => true;
        public IEnumerable<string> Codes => Replies.Select(r => r.Body.GetProperty("code").GetString()!);
        public JsonElement Last => Replies.Last().Body;
        public IEnumerable<(string, string)> Failed(JsonElement body) => body.TryGetProperty("failed", out var f)
            ? f.EnumerateArray().Select(x => (x.GetProperty("hash").GetString()!, x.GetProperty("code").GetString()!)) : [];
    }

    private sealed class Rig
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        public readonly Sent Sent = new();
        public readonly List<string> Typed = [], Delivered = [], Log = [];
        public TerminalTyping.Route Route = TerminalTyping.Route.Tmux;
        public string? Screen = PaneFixtures.MacPromptAfterEsc;
        public bool CanDeliver, DeliverAccepts = true, Throws;
        public SessionStatus Status = new() { Source = SessionSource.ClaudeCode, Cwd = "/w", SessionId = Sid };
        public RelayRemote Remote = null!;
        public string Dir = "";

        public static Rig Make(string dir, bool saves = true, Action<Rig>? tweak = null)
        {
            var rig = new Rig { Dir = dir };
            tweak?.Invoke(rig);
            var input = new RelayInput(new RelayInput.Seams(
                _ => rig.Throws ? throw new InvalidOperationException("boom") : rig.Route,
                _ => Task.FromResult(rig.Screen),
                (_, text) => { rig.Typed.Add(text); return Task.FromResult(true); },
                _ => Task.CompletedTask,
                null,
                _ => rig.CanDeliver,
                (_, text) =>
                {
                    rig.Delivered.Add(text);
                    return Task.FromResult(new DeliveryReceipt(rig.DeliverAccepts ? DeliveryResult.Accepted : DeliveryResult.SocketRefused, null));
                },
                rig.Log.Add));
            rig.Remote = new RelayRemote(new RelayRemote.Seams(
                () => rig.Now, _ => Task.CompletedTask,
                _ => new TranscriptWatcher.Seams(() => null, _ => null, _ => null),
                input,
                new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/zsh", (_, _) => (null, null), _ => null),
                rig.Log.Add)
            {
                SavePicture = saves ? (bytes, kind) => ChatAttachments.SaveBytes(dir, bytes, kind) : null,
            }, rig.Sent, new NonceWindow());
            rig.Remote.OnStatuses([(Sid, rig.Status)]);
            return rig;
        }

        public async Task SendAsync(string caption, PicHeader[] pics, params PicPartRequest[] parts)
        {
            await Remote.HandleAsync("ph", [], new PicSendRequest(Ref, Sid, caption, pics));
            foreach (var part in parts) await Remote.HandleAsync("ph", [], part);
        }
    }

    private Rig Local(Action<Rig>? tweak = null) => Rig.Make(_dir, tweak: tweak);

    // ---- delivery ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_picture_is_saved_and_its_path_is_typed_after_the_caption_in_one_line()
    {
        var rig = Local();
        await rig.SendAsync("look at this", [JpegHeader], JpegParts.ToArray());

        Assert.Equal(["pic_ready", "pic_sent"], rig.Sent.Codes);
        Assert.Equal([JpegHeader.Hash], rig.Sent.Replies[0].Body.GetProperty("want").EnumerateArray().Select(x => x.GetString()));
        Assert.False(rig.Sent.Last.TryGetProperty("failed", out _));

        var line = Assert.Single(rig.Typed);
        Assert.StartsWith("look at this ", line);
        var path = line["look at this ".Length..];
        Assert.True(File.Exists(path));
        Assert.StartsWith(_dir, path);
        Assert.Empty(rig.Delivered);
        // Replies travel under the session's ck.
        Assert.All(rig.Sent.Replies, r => Assert.Equal(Sid, r.Session));
    }

    [Fact]
    public async Task Two_pictures_are_two_paths_in_header_order()
    {
        var rig = Local();
        await rig.SendAsync("two", [JpegHeader, PngHeader], JpegParts.Concat(PngParts).ToArray());
        var words = Assert.Single(rig.Typed).Split(' ');
        Assert.Equal(3, words.Length);
        Assert.All(words.Skip(1), w => Assert.True(File.Exists(w)));
        Assert.EndsWith(".png", words[1]);   // every picture is re-encoded to a PNG
        Assert.Equal("pic_sent", rig.Sent.Last.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Pictures_alone_with_no_caption_are_typed_as_their_paths()
    {
        var rig = Local();
        await rig.SendAsync("", [PngHeader], PngParts.ToArray());
        Assert.True(File.Exists(Assert.Single(rig.Typed)));
        Assert.Equal("pic_sent", rig.Sent.Last.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_picture_that_is_not_one_fails_alone_and_the_caption_and_the_other_pictures_still_arrive()
    {
        var rig = Local();
        await rig.SendAsync("look", [PngHeader, JunkHeader], PngParts.Append(JunkPart()).ToArray());

        var line = Assert.Single(rig.Typed);
        Assert.Equal(2, line.Split(' ').Length);                       // the caption and the one good path
        Assert.Equal("pic_sent", rig.Sent.Last.GetProperty("code").GetString());
        Assert.Equal([(JunkHeader.Hash, "not_picture")], rig.Sent.Failed(rig.Sent.Last));
    }

    [Fact]
    public async Task Every_picture_failing_with_a_caption_still_delivers_the_caption_and_is_pic_sent()
    {
        var rig = Local();
        await rig.SendAsync("look", [JunkHeader], JunkPart());
        Assert.Equal(["look"], rig.Typed);
        Assert.Equal("pic_sent", rig.Sent.Last.GetProperty("code").GetString());
        Assert.Equal([(JunkHeader.Hash, "not_picture")], rig.Sent.Failed(rig.Sent.Last));
    }

    [Fact]
    public async Task Every_picture_failing_with_no_caption_has_nothing_to_deliver_and_is_bad_picture()
    {
        var rig = Local();
        await rig.SendAsync("", [JunkHeader], JunkPart());
        Assert.Empty(rig.Typed);
        Assert.Empty(rig.Delivered);
        Assert.Equal(("err", "bad_picture"), (rig.Sent.Last.GetProperty("t").GetString(), rig.Sent.Last.GetProperty("code").GetString()));
        Assert.Equal([(JunkHeader.Hash, "not_picture")], rig.Sent.Failed(rig.Sent.Last));
    }

    // ---- the header's screening ----------------------------------------------------------------

    [Fact]
    public async Task A_picture_refused_at_the_header_is_never_asked_for_and_is_failed_with_its_code()
    {
        var rig = Local();
        var gif = new PicHeader(new string('c', 64), "image/gif", 100);
        var huge = new PicHeader(new string('d', 64), "image/png", 2_097_153);
        await rig.SendAsync("hi", [gif, PngHeader, huge], PngParts.ToArray());

        Assert.Equal([PngHeader.Hash], rig.Sent.Replies[0].Body.GetProperty("want").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([(gif.Hash, "not_picture"), (huge.Hash, "too_large")], rig.Sent.Failed(rig.Sent.Last));
        Assert.Equal("pic_sent", rig.Sent.Last.GetProperty("code").GetString());
        Assert.Equal(2, Assert.Single(rig.Typed).Split(' ').Length);
    }

    [Fact]
    public async Task A_ninth_picture_is_too_many()
    {
        var rig = Local();
        var nine = Enumerable.Range(0, 9).Select(i => new PicHeader(new string((char)('a' + i), 64), "image/png", 10)).ToArray();
        await rig.Remote.HandleAsync("ph", [], new PicSendRequest(Ref, Sid, "hi", nine));
        Assert.Equal(8, rig.Sent.Last.GetProperty("want").GetArrayLength());
        await rig.Remote.FinishDueAsync(rig.Now.AddSeconds(31));
        Assert.Equal([(nine[8].Hash, "too_many")], rig.Sent.Failed(rig.Sent.Last).Where(f => f.Item2 == "too_many"));
    }

    [Fact]
    public async Task A_session_that_takes_no_pictures_gets_the_caption_and_no_pictures_for_each()
    {
        var rig = Local(r => r.Status = new SessionStatus { Source = SessionSource.ClaudeCode, Cwd = "/w", Entrypoint = SessionStatus.DesktopEntrypoint });
        await rig.Remote.HandleAsync("ph", [], new PicSendRequest(Ref, Sid, "hello", [JpegHeader, PngHeader]));

        Assert.Equal(["pic_ready", "pic_sent"], rig.Sent.Codes);
        Assert.Empty(rig.Sent.Replies[0].Body.GetProperty("want").EnumerateArray());
        Assert.Equal(["hello"], rig.Typed);
        Assert.Equal([(JpegHeader.Hash, "no_pictures"), (PngHeader.Hash, "no_pictures")], rig.Sent.Failed(rig.Sent.Last));
        Assert.Empty(Directory.GetFiles(_dir));                  // nothing was saved
    }

    [Fact]
    public async Task A_desk_with_no_place_to_keep_pictures_treats_every_session_so_and_never_saves()
    {
        var rig = Rig.Make(_dir, saves: false);
        await rig.Remote.HandleAsync("ph", [], new PicSendRequest(Ref, Sid, "hello", [PngHeader]));
        Assert.Equal(["hello"], rig.Typed);
        Assert.Equal([(PngHeader.Hash, "no_pictures")], rig.Sent.Failed(rig.Sent.Last));
    }

    [Fact]
    public async Task A_session_the_desk_does_not_have_is_unknown_and_nothing_is_sent()
    {
        var rig = Local();
        await rig.Remote.HandleAsync("ph", [], new PicSendRequest(Ref, "gone", "hi", [PngHeader]));
        Assert.Equal(["unknown_session"], rig.Sent.Codes);
        Assert.Equal("gone", rig.Sent.Last.GetProperty("session_id").GetString());
        Assert.Null(rig.Sent.Replies.Single().Session);          // a session the desk has not got is not named in the ck
        Assert.Empty(rig.Typed);

        // Nor is a row that is not a local CLI session one it can type a picture into.
        var paperclip = Local();
        paperclip.Remote.OnStatuses([("paperclip:a", new SessionStatus { Source = SessionSource.Paperclip })]);
        await paperclip.Remote.HandleAsync("ph", [], new PicSendRequest(Ref, "paperclip:a", "hi", [PngHeader]));
        Assert.Equal(["unknown_session"], paperclip.Sent.Codes);
    }

    [Fact]
    public async Task A_session_that_ended_while_the_pictures_came_is_unknown_and_nothing_is_typed()
    {
        var rig = Local();
        await rig.Remote.HandleAsync("ph", [], new PicSendRequest(Ref, Sid, "hi", [PngHeader]));
        rig.Remote.OnStatuses([]);
        await rig.Remote.HandleAsync("ph", [], PngParts.Single());
        Assert.Equal(["pic_ready", "unknown_session"], rig.Sent.Codes);
        Assert.Equal(Sid, rig.Sent.Last.GetProperty("session_id").GetString());
        Assert.Null(rig.Sent.Replies.Last().Session);            // the session is gone, so it is not named in the ck
        Assert.Empty(rig.Typed);
    }

    // ---- the routes: a message always gets through -------------------------------------------------------

    [Fact]
    public async Task When_the_terminal_will_not_take_the_line_the_messaging_socket_does()
    {
        var rig = Local(r => { r.Screen = PaneFixtures.MiniExitDialog; r.CanDeliver = true; });
        await rig.SendAsync("look", [PngHeader], PngParts.ToArray());

        Assert.Empty(rig.Typed);                                  // a dialog is not typed into
        var line = Assert.Single(rig.Delivered);                  // the line went by the second route, with its path
        Assert.StartsWith("look ", line);
        Assert.True(File.Exists(line["look ".Length..]));
        Assert.Equal("pic_sent", rig.Sent.Last.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_session_with_no_silent_terminal_takes_the_line_by_its_socket()
    {
        var rig = Local(r => { r.Route = TerminalTyping.Route.None; r.CanDeliver = true; });
        await rig.SendAsync("look", [PngHeader], PngParts.ToArray());
        Assert.Empty(rig.Typed);
        Assert.Single(rig.Delivered);
        Assert.Equal("pic_sent", rig.Sent.Last.GetProperty("code").GetString());
    }

    [Fact]
    public async Task When_no_route_takes_the_line_the_reply_is_that_routes_code_with_its_sentence_and_the_failed_list()
    {
        var rig = Local(r => r.Screen = PaneFixtures.MiniExitDialog);
        await rig.SendAsync("look", [PngHeader, JunkHeader], PngParts.Append(JunkPart()).ToArray());

        Assert.Equal(("err", "not_at_prompt"), (rig.Sent.Last.GetProperty("t").GetString(), rig.Sent.Last.GetProperty("code").GetString()));
        Assert.StartsWith("it is showing a dialog: ", rig.Sent.Last.GetProperty("why").GetString());
        Assert.Equal([(JunkHeader.Hash, "not_picture")], rig.Sent.Failed(rig.Sent.Last));
        Assert.Empty(rig.Typed);
    }

    [Fact]
    public async Task A_refused_socket_after_a_refused_terminal_is_the_terminals_refusal()
    {
        var rig = Local(r => { r.Screen = PaneFixtures.MiniExitDialog; r.CanDeliver = true; r.DeliverAccepts = false; });
        await rig.SendAsync("look", [PngHeader], PngParts.ToArray());
        Assert.Equal("not_at_prompt", rig.Sent.Last.GetProperty("code").GetString());     // the first refusal is the one told
        Assert.Single(rig.Delivered);                                                      // and the socket was tried
    }

    [Fact]
    public async Task A_session_with_no_route_at_all_is_untypeable_and_names_what_failed()
    {
        var rig = Local(r => r.Route = TerminalTyping.Route.None);
        await rig.SendAsync("look", [PngHeader, JunkHeader], PngParts.Append(JunkPart()).ToArray());
        Assert.Equal("untypeable", rig.Sent.Last.GetProperty("code").GetString());
        Assert.False(rig.Sent.Last.TryGetProperty("why", out _));
        Assert.Equal([(JunkHeader.Hash, "not_picture")], rig.Sent.Failed(rig.Sent.Last));
    }

    [Fact]
    public async Task A_failure_nothing_foresaw_still_answers_typing_failed()
    {
        var rig = Local();
        await rig.Remote.HandleAsync("ph", [], new PicSendRequest(Ref, Sid, "hi", [PngHeader]));
        rig.Throws = true;                                                                  // the route table throws mid-delivery
        await rig.Remote.HandleAsync("ph", [], PngParts.Single());
        Assert.Equal(("err", "typing_failed"), (rig.Sent.Last.GetProperty("t").GetString(), rig.Sent.Last.GetProperty("code").GetString()));
        Assert.Contains(rig.Log, l => l.Contains("threw InvalidOperationException"));
    }

    // ---- the message in flight ------------------------------------------------------------------------------

    [Fact]
    public async Task A_part_that_never_comes_is_missing_part_after_thirty_seconds_and_the_caption_still_goes()
    {
        var rig = Local();
        var parts = JpegParts.ToArray();
        await rig.SendAsync("look", [JpegHeader], parts[0], parts[1]);                       // the last part never came
        Assert.Equal(["pic_ready"], rig.Sent.Codes);

        await rig.Remote.FinishDueAsync(rig.Now.AddSeconds(29));
        Assert.Equal(["pic_ready"], rig.Sent.Codes);                                         // not yet
        await rig.Remote.FinishDueAsync(rig.Now.AddSeconds(31));

        Assert.Equal(["look"], rig.Typed);
        Assert.Equal("pic_sent", rig.Sent.Last.GetProperty("code").GetString());
        Assert.Equal([(JpegHeader.Hash, "missing_part")], rig.Sent.Failed(rig.Sent.Last));
    }

    [Fact]
    public async Task A_gap_fails_its_picture_at_once_and_the_message_is_done_without_waiting()
    {
        var rig = Local();
        var parts = JpegParts.ToArray();
        await rig.SendAsync("look", [JpegHeader], parts[0], parts[2]);                       // part 2 of 3 was lost
        Assert.Equal(["pic_ready", "pic_sent"], rig.Sent.Codes);
        Assert.Equal([(JpegHeader.Hash, "missing_part")], rig.Sent.Failed(rig.Sent.Last));
        Assert.Equal(["look"], rig.Typed);
    }

    [Fact]
    public async Task The_tick_finishes_a_message_that_has_waited_out_its_clock()
    {
        var rig = Local();
        await rig.SendAsync("look", [JpegHeader], JpegParts.First());
        rig.Remote.Tick(rig.Now.AddSeconds(31));
        for (var i = 0; i < 200 && rig.Sent.Replies.Count < 2; i++) await Task.Delay(10);
        Assert.Equal("missing_part", Assert.Single(rig.Sent.Failed(rig.Sent.Last)).Item2);
        Assert.Equal(["look"], rig.Typed);
    }

    [Fact]
    public async Task A_second_header_before_the_first_is_done_is_busy_and_sends_nothing()
    {
        var rig = Local();
        await rig.SendAsync("one", [PngHeader]);
        await rig.Remote.HandleAsync("ph", [], new PicSendRequest("another", Sid, "two", [PngHeader]));
        var busy = rig.Sent.Last;
        Assert.Equal(("err", "busy", "Still sending the last pictures."), (busy.GetProperty("t").GetString(), busy.GetProperty("code").GetString(), busy.GetProperty("why").GetString()));
        Assert.Empty(rig.Typed);

        await rig.Remote.HandleAsync("ph", [], PngParts.Single());                         // the first finishes…
        await rig.Remote.HandleAsync("ph", [], new PicSendRequest("third", Sid, "three", [PngHeader]));
        Assert.Equal("pic_ready", rig.Sent.Last.GetProperty("code").GetString());          // …and the phone may send again
    }

    [Fact]
    public async Task A_repeated_ref_is_answered_as_before_and_never_typed_twice()
    {
        var rig = Local();
        await rig.SendAsync("look", [PngHeader], PngParts.ToArray());
        var typedBefore = rig.Typed.Count;
        var final = rig.Sent.Last.GetRawText();

        await rig.Remote.HandleAsync("ph", [], new PicSendRequest(Ref, Sid, "look", [PngHeader]));
        Assert.Equal(final, rig.Sent.Last.GetRawText());
        Assert.Equal(typedBefore, rig.Typed.Count);
        Assert.Equal(1, typedBefore);
    }

    [Fact]
    public async Task A_part_for_nothing_in_flight_is_dropped_with_no_reply()
    {
        var rig = Local();
        await rig.Remote.HandleAsync("ph", [], PngParts.Single());
        Assert.Empty(rig.Sent.Replies);
        Assert.Empty(rig.Typed);
    }

    [Fact]
    public async Task A_picture_that_fails_its_hash_is_bad_hash_and_the_caption_goes()
    {
        var rig = Local();
        var wrong = PngHeader with { Hash = new string('e', 64) };
        await rig.SendAsync("look", [wrong], PngParts.Select(p => p with { Hash = wrong.Hash }).ToArray());
        Assert.Equal([(wrong.Hash, "bad_hash")], rig.Sent.Failed(rig.Sent.Last));
        Assert.Equal(["look"], rig.Typed);
    }

    // ---- the log --------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_log_holds_counts_and_codes_and_never_a_caption_or_a_path()
    {
        var rig = Local();
        await rig.SendAsync("my secret caption", [PngHeader, JunkHeader], PngParts.Append(JunkPart()).ToArray());
        var all = string.Join("\n", rig.Log);
        Assert.Contains("pic_send", all);
        Assert.Contains("pic_done", all);
        Assert.Contains($"{JunkHeader.Hash[..8]}:not_picture", all);
        Assert.DoesNotContain("secret", all);
        Assert.DoesNotContain(_dir, all);
        Assert.DoesNotContain(JunkHeader.Hash, all);     // a prefix, not the hash
    }
}
