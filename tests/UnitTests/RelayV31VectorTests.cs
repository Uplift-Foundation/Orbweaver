using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-584: the desktop's half of frames-v31 (pictures sent from the phone to a session), pinned against the committed
/// frames-v31-vectors.json, whose independent check is Orbweaver-Mobile's check_v31_vectors.py. The caps, the roster key, the
/// header's shape, the screening, the replies, every reassembly case, every delivery case and every sealed box are replayed
/// through the shipped code. The composer table is the phones' to prove and is not read.
/// </summary>
public class RelayV31VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v31-vectors.json"))).RootElement;

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static readonly JsonElement In = V.GetProperty("inputs");
    private static readonly byte[] Key = Convert.FromHexString(Str(In, "session_key_epoch0"));
    private static readonly string Sid = Str(In, "session_id");
    private static readonly JsonElement Pic = V.GetProperty("picture");
    private static readonly string Ref = Str(Pic, "ref");

    private static IEnumerable<JsonElement> Cases(string section) => V.GetProperty(section).GetProperty("cases").EnumerateArray();

    public static TheoryData<string> Names(string section)
    {
        var data = new TheoryData<string>();
        foreach (var c in Cases(section)) data.Add(Str(c, "name"));
        return data;
    }

    public static TheoryData<string> ReassemblyCases => Names("reassembly");
    public static TheoryData<string> DeliveryCases => Names("delivery");
    public static TheoryData<string> HeaderCases => Names("headers");
    public static TheoryData<string> ScreeningCases => Names("screening");
    public static TheoryData<string> RowCases => Names("rows");

    private static JsonElement Case(string section, string name) => Cases(section).First(c => Str(c, "name") == name);

    [Fact]
    public void The_vectors_are_version_31()
    {
        Assert.Equal(31, V.GetProperty("version").GetInt32());
        Assert.Equal(PicFrames.MaxPictures, 8);
        Assert.Equal(PicFrames.MaxPictureBytes, In.GetProperty("max_picture_bytes").GetInt64());
        Assert.Equal(PicFrames.PartTimeout, TimeSpan.FromSeconds(30));
        Assert.Equal(PicFrames.RepeatWindow, TimeSpan.FromSeconds(600));
    }

    [Fact]
    public void The_cap_is_named_when_the_desk_runs_the_reader_and_not_otherwise()
    {
        var caps = V.GetProperty("caps");
        Assert.Equal(Str(caps, "name"), PicFrames.Cap);
        Assert.Equal(Str(caps, "with"), BrowseFrames.CapsFor(false, openFile: true, sendPictures: true));
        Assert.Equal(Str(caps, "without"), BrowseFrames.CapsFor(false, openFile: true));
        Assert.Equal(Str(caps, "without"), BrowseFrames.CapsFor(false, openFile: true, sendPictures: false));
    }

    // ---- the roster key -------------------------------------------------------------------------

    private static SessionStatus StatusOf(string cli, bool desktopHosted) => new()
    {
        Source = cli switch
        {
            "claude" => SessionSource.ClaudeCode, "codex" => SessionSource.Codex, "grok" => SessionSource.Grok,
            "paperclip" => SessionSource.Paperclip, _ => SessionSource.Muse,
        },
        Entrypoint = desktopHosted ? SessionStatus.DesktopEntrypoint : "",
        Cwd = "/work",
    };

    [Theory, MemberData(nameof(RowCases))]
    public void A_row_carries_pics_exactly_where_the_contract_says(string name)
    {
        var c = Case("rows", name);
        if (c.GetProperty("pics").ValueKind != JsonValueKind.True && c.GetProperty("pics").ValueKind != JsonValueKind.False) return;   // a row only a phone reads
        var want = c.GetProperty("pics").GetBoolean();

        var status = StatusOf(Str(c, "cli"), c.GetProperty("desktop_hosted").GetBoolean());
        Assert.Equal(want, PictureSendHandler.TakesPictures(status));
        Assert.Equal(want, RelayRoster.Project([("claude:s1", status)]).Single().Pics);

        // The bytes the desk writes for a row, key order included.
        var row = c.GetProperty("row");
        var session = new RelaySession(Str(row, "session_id"), Str(row, "cli"), Str(row, "title"), Str(row, "cwd"), Str(row, "state"),
            row.TryGetProperty("parent_session_id", out var p) ? p.GetString() : null, null,
            Host: row.TryGetProperty("host", out var h) ? h.GetString() : null,
            Warn: row.TryGetProperty("warn", out var w) ? w.GetString() : null,
            Color: row.TryGetProperty("color", out var col) ? col.GetString() : null,
            Pics: want)
        { Since = DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("since").GetInt64()) };
        var written = JsonDocument.Parse(RelayRoster.RosterJson(1, [session])).RootElement.GetProperty("sessions")[0].GetRawText();
        Assert.Equal(JsonSerializer.Serialize(row), written);
    }

    [Fact]
    public void A_change_of_pics_is_a_change_of_shape_and_so_re_sends_the_roster()
    {
        var a = new RelaySession("s", "claude", "t", "/w", "idle", null, null, Pics: true);
        Assert.True(a.SameShape(a with { }));
        Assert.False(a.SameShape(a with { Pics = false }));
    }

    // ---- the header ----------------------------------------------------------------------------

    [Theory, MemberData(nameof(HeaderCases))]
    public void A_header_is_read_when_valid_and_is_bad_frame_when_not(string name)
    {
        var c = Case("headers", name);
        var request = RelayRequests.Parse(JsonDocument.Parse(Str(c, "frame")).RootElement, "r1");
        if (c.GetProperty("valid").GetBoolean())
        {
            var header = Assert.IsType<PicSendRequest>(request);
            Assert.Equal(Sid, header.SessionId);
            Assert.NotEmpty(header.Pics);
        }
        else Assert.IsType<BadFrameRequest>(request);
    }

    [Fact]
    public void A_header_keeps_the_caption_the_pictures_and_their_order()
    {
        var c = Case("headers", "two_pictures_empty_caption");
        var h = Assert.IsType<PicSendRequest>(RelayRequests.Parse(JsonDocument.Parse(Str(c, "frame")).RootElement, "r1"));
        Assert.Equal(("r1", ""), (h.Ref, h.Text));
        Assert.Equal([Str(Pic, "hash"), Str(Pic.GetProperty("png"), "hash")], h.Pics.Select(x => x.Hash));
        Assert.Equal(["image/jpeg", "image/png"], h.Pics.Select(x => x.Mime));
        Assert.Equal([85206L, 268L], h.Pics.Select(x => x.BytesTotal));
    }

    [Fact]
    public void A_bad_header_names_the_session_when_it_named_one()
    {
        var some = (BadFrameRequest)RelayRequests.Parse(JsonDocument.Parse("{\"t\":\"pic_send\",\"session_id\":\"s\",\"text\":\"\",\"pics\":[]}").RootElement, "r");
        var none = (BadFrameRequest)RelayRequests.Parse(JsonDocument.Parse("{\"t\":\"pic_send\",\"session_id\":\"\",\"text\":\"\",\"pics\":[]}").RootElement, "r");
        Assert.Equal(("s", null), (some.SessionId, none.SessionId));
    }

    [Theory]
    [InlineData("{\"t\":\"pic_send\",\"session_id\":\"s\",\"text\":\"\\u001b\",\"pics\":[{\"hash\":\"HASH\",\"mime\":\"image/png\",\"bytes_total\":1}]}")]
    [InlineData("{\"t\":\"pic_send\",\"session_id\":\"s\",\"text\":\"a\",\"pics\":[{\"hash\":\"HASH\",\"bytes_total\":1}]}")]
    [InlineData("{\"t\":\"pic_send\",\"session_id\":\"s\",\"text\":\"a\",\"pics\":[7]}")]
    [InlineData("{\"t\":\"pic_send\",\"session_id\":\"s\",\"text\":\"a\",\"pics\":[{\"hash\":\"HASH\",\"mime\":\"image/png\"}]}")]
    [InlineData("{\"t\":\"pic_send\",\"session_id\":\"s\",\"pics\":[{\"hash\":\"HASH\",\"mime\":\"image/png\",\"bytes_total\":1}]}")]
    public void Other_shapes_of_a_bad_header_are_bad_frame(string json)
    {
        var hash = Str(Pic, "hash");
        Assert.IsType<BadFrameRequest>(RelayRequests.Parse(JsonDocument.Parse(json.Replace("HASH", hash)).RootElement, "r"));
    }

    [Fact]
    public void A_part_is_read_with_whatever_it_carries_because_its_verdict_is_the_pictures()
    {
        var full = (PicPartRequest)RelayRequests.Parse(JsonDocument.Parse(
            "{\"t\":\"pic_part\",\"ref\":\"R\",\"hash\":\"H\",\"bytes_total\":9,\"from_byte\":3,\"data\":\"AAAA\"}").RootElement, "e1");
        Assert.Equal(("e1", "R", "H", 9L, 3L, "AAAA"), (full.Ref, full.PicRef, full.Hash, full.BytesTotal, full.FromByte, full.Data));

        var odd = (PicPartRequest)RelayRequests.Parse(JsonDocument.Parse(
            "{\"t\":\"pic_part\",\"ref\":7,\"hash\":null,\"bytes_total\":\"9\",\"from_byte\":1.5,\"data\":[]}").RootElement, "e2");
        Assert.Equal((null, null, null, null, null), (odd.PicRef, odd.Hash, odd.BytesTotal, odd.FromByte, odd.Data));
    }

    // ---- screening and the replies ------------------------------------------------------------------

    [Theory, MemberData(nameof(ScreeningCases))]
    public void Screening_gives_each_picture_the_first_code_that_fits(string name)
    {
        var c = Case("screening", name);
        var pics = c.GetProperty("pics").EnumerateArray().Select(p => new PicHeader("h", Str(p, "mime"), p.GetProperty("bytes_total").GetInt64())).ToList();
        var want = c.GetProperty("codes").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(want, PicFrames.Screen(pics, c.GetProperty("row_pics").GetBoolean()));
    }

    [Fact]
    public void The_ready_reply_is_the_contracts_bytes()
    {
        foreach (var c in Cases("ready"))
            Assert.Equal(Str(c, "frame"), PicFrames.ReadyReply(Str(c, "ref"), Sid, c.GetProperty("want").EnumerateArray().Select(x => x.GetString()!)));
    }

    // ---- reassembly ---------------------------------------------------------------------------------

    private static JsonElement PictureOf(string which) => which == "jpeg" ? Pic : Pic.GetProperty("png");

    private static string B64Url(byte[] raw) => Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static PicPartRequest PartOf(JsonElement e)
    {
        var pic = PictureOf(Str(e, "pic"));
        var part = pic.GetProperty("parts")[e.GetProperty("part").GetInt32()];
        var hash = e.TryGetProperty("hash", out var h) ? h.GetString()! : Str(pic, "hash");
        string data;
        if (e.TryGetProperty("data", out var d)) data = d.GetString()!;
        else
        {
            var whole = Convert.FromBase64String(Str(pic, "bytes_b64"));
            var from = part.GetProperty("from_byte").GetInt32();
            data = B64Url(whole[from..(from + part.GetProperty("bytes").GetInt32())]);
            if (e.TryGetProperty("data_append", out var append)) data += append.GetString();
            if (e.TryGetProperty("flip", out var flip) && flip.GetBoolean()) data = (data[0] != 'A' ? "A" : "B") + data[1..];
        }
        long At(string n, long dflt) => e.TryGetProperty(n, out var v) ? v.GetInt64() : dflt;
        return new PicPartRequest("env", Ref, hash, At("bytes_total", pic.GetProperty("bytes_total").GetInt64()), At("from_byte", part.GetProperty("from_byte").GetInt64()), data);
    }

    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Theory, MemberData(nameof(ReassemblyCases))]
    public void Reassembly_gives_the_contracts_pictures_and_failures(string name)
    {
        var c = Case("reassembly", name);
        var wanted = c.GetProperty("wanted").EnumerateArray().Select(w => new PicHeader(Str(w, "hash"), "image/jpeg", w.GetProperty("bytes_total").GetInt64())).ToList();
        var pics = new PhonePictures();
        var header = new PicSendRequest(Ref, Sid, "", wanted);
        Assert.Equal(PhonePictures.Begun.Started, pics.Begin("ph", header, wanted.Select(_ => (string?)null).ToList(), "ready", T0).Kind);

        foreach (var e in c.GetProperty("events").EnumerateArray()) pics.Part("ph", PartOf(e), T0);

        // A message that ends `done` is done with no clock; one that ends `timeout` is done at the latest 30 s on.
        var early = pics.TakeFinished(T0 + TimeSpan.FromSeconds(29.9));
        var done = Str(c, "end") == "done" ? early : early.Concat(pics.TakeFinished(T0 + TimeSpan.FromSeconds(30))).ToList();
        var f = Assert.Single(done);

        Assert.Equal(c.GetProperty("complete").EnumerateArray().Select(x => x.GetString()),
            wanted.Where((_, i) => f.Bytes[i] is not null).Select(w => w.Hash));
        var failed = wanted.Select((w, i) => (w.Hash, Code: f.Reassembly[i])).Where(x => x.Code is not null).Select(x => (x.Hash, x.Code!)).Concat(f.Strays).ToList();
        Assert.Equal(c.GetProperty("failed").EnumerateArray().Select(x => (Str(x, "hash"), Str(x, "code"))), failed);

        // A picture that arrived is exactly the bytes sent.
        for (var i = 0; i < wanted.Count; i++)
            if (f.Bytes[i] is { } bytes) Assert.Equal(wanted[i].Hash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());
    }

    // ---- delivery ------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(DeliveryCases))]
    public void The_final_reply_is_the_contracts_bytes(string name)
    {
        var c = Case("delivery", name);
        var pics = c.GetProperty("pics").EnumerateArray().Select(p => (Str(p, "hash"), Str(p, "state"))).ToList();
        var route = c.GetProperty("route");
        (string, string?)? err = route.ValueKind == JsonValueKind.Object
            ? (Str(route, "code"), route.TryGetProperty("why", out var why) ? why.GetString() : null)
            : null;
        Assert.Equal(Str(c, "reply"), PicFrames.Final(Ref, Sid, Str(c, "text"), pics, [], err));
    }

    [Fact]
    public void A_stray_part_is_named_in_failed_after_the_header_s_pictures()
    {
        var reply = JsonDocument.Parse(PicFrames.Final(Ref, Sid, "x", [("a", "saved"), ("b", PicFrames.MissingPart)], [("z", PicFrames.BadPart)], null)).RootElement;
        Assert.Equal([("b", "missing_part"), ("z", "bad_part")], reply.GetProperty("failed").EnumerateArray().Select(x => (Str(x, "hash"), Str(x, "code"))));
    }

    [Theory]
    [InlineData(MirrorProtocol.ErrBadPicture, "bad_picture")]
    [InlineData(MirrorProtocol.ErrNoPane, "untypeable")]
    [InlineData(MirrorProtocol.ErrNotAtPrompt, "not_at_prompt")]
    [InlineData(MirrorProtocol.ErrTypeFailed, "typing_failed")]
    [InlineData(MirrorProtocol.ErrDeliverFailed, "typing_failed")]
    [InlineData(MirrorProtocol.ErrNotRegistered, "typing_failed")]
    [InlineData("untypeable", "untypeable")]
    [InlineData("typing_failed", "typing_failed")]
    [InlineData("something-new", "typing_failed")]
    public void A_code_from_the_receiving_side_is_said_in_frames_v4_words(string code, string said) => Assert.Equal(said, PicFrames.CodeOf(code));

    [Fact]
    public void Busy_carries_its_sentence_and_a_code_without_one_does_not()
    {
        var busy = JsonDocument.Parse(PicFrames.ErrReply("r", PicFrames.Busy, "s", PicFrames.BusyWhy, [])).RootElement;
        Assert.Equal("Still sending the last pictures.", Str(busy, "why"));
        var untypeable = JsonDocument.Parse(PicFrames.ErrReply("r", "untypeable", "s", "ignored", [])).RootElement;
        Assert.False(untypeable.TryGetProperty("why", out _));
    }

    // ---- the sealed boxes -----------------------------------------------------------------------------

    private static IReadOnlyList<(string, string)> FailedOf(JsonElement f) => f.TryGetProperty("failed", out var l)
        ? l.EnumerateArray().Select(x => (Str(x, "hash"), Str(x, "code"))).ToList() : [];

    [Fact]
    public void Every_sealed_box_opens_the_phones_are_read_as_requests_and_the_desks_are_what_the_desktop_writes()
    {
        var sealedBoxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToList();
        Assert.Equal(7, sealedBoxes.Count);
        foreach (var box in sealedBoxes)
        {
            var name = Str(box, "name");
            var fromPhone = Str(box, "from").StartsWith("ph_", StringComparison.Ordinal);
            var plaintext = Str(box, "plaintext");
            var aad = Convert.FromHexString(Str(box, "aad"));
            Assert.Equal(Aad(Str(box, "from"), Str(box, "to"), Str(box, "class")), aad);
            Assert.Equal(plaintext, Encoding.UTF8.GetString(Open(Key, Str(box, "ct"), aad, fromPhone ? PhoneToDesktop : DesktopToPhone)!));
            Assert.Equal(Str(box, "ct"), Seal(Key, Convert.FromHexString(Str(box, "nonce")), Encoding.UTF8.GetBytes(plaintext), aad));
            if (box.GetProperty("envelope_bytes").ValueKind == JsonValueKind.Object)   // measured for the phone's boxes only
                Assert.True(box.GetProperty("envelope_bytes").GetProperty("escaped").GetInt32() < 65_536);

            var body = JsonDocument.Parse(plaintext).RootElement;
            if (fromPhone)
            {
                var request = RelayRequests.Parse(body, Str(box, "envelope_id"));
                if (name.StartsWith("pic_send", StringComparison.Ordinal)) Assert.IsType<PicSendRequest>(request);
                else Assert.IsType<PicPartRequest>(request);
                continue;
            }

            // What the desk writes, rebuilt from the fields the box carries.
            var reference = Str(body, "ref");
            var written = name switch
            {
                "pic_ready.partial_want" => PicFrames.ReadyReply(reference, Str(body, "session_id"), body.GetProperty("want").EnumerateArray().Select(x => x.GetString()!)),
                "pic_sent.with_failed" => PicFrames.SentReply(reference, Str(body, "session_id"), FailedOf(body)),
                _ => PicFrames.ErrReply(reference, Str(body, "code"), Str(body, "session_id"),
                    body.TryGetProperty("why", out var why) ? why.GetString() : null, FailedOf(body)),
            };
            Assert.Equal(plaintext, written);
        }
    }
}
