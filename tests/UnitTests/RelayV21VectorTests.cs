using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-521 round 2: the desk's half of frames-v21 (Muse on the phone), replayed against the committed
/// frames-v21-vectors.json, copied from Orbweaver-Mobile feature/muse-agent whose independent check is
/// check_v21_vectors.py. The caps, the prefs gate, every roster (the Muse rows and the roster a phone without the
/// pref is sent), the detail deltas, the persona ids, the paging windows, the tail rule, the chat_image windows and
/// the input replies are rebuilt by the desk's own code and compared byte for byte; every sealed box is opened and
/// written again; and the planted strings are looked for in every field the relay reads. The phone's tables (draw,
/// avatar play, task_lines wording, composer, the wait rule) are the phone's to prove and are not read, except
/// task_lines, whose lines the desktop hover also produces and so is cross-checked here.
/// </summary>
public class RelayV21VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v21-vectors.json"))).RootElement;

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static string? Opt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static long? OptNum(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    // The element compact, in the file's order, and the same for a string the desk wrote, so two spellings of one escape
    // (\u00b7 and \u00B7) are one thing while key order and values are compared exactly. Byte-for-byte equality is held
    // by the sealed boxes below, which compare the desk's bytes with the vectors' own plaintext strings.
    private static string Compact(JsonElement e) => JsonSerializer.Serialize(e);
    private static string Norm(string json) => Compact(JsonDocument.Parse(json).RootElement);

    private static readonly JsonElement In = V.GetProperty("inputs");
    private static readonly string Session = Str(In, "side");

    [Fact]
    public void The_file_is_the_one_this_replay_was_written_for()
    {
        foreach (var section in new[] { "caps", "prefs", "rosters", "roster_to_a_phone_without_the_pref", "deltas", "task_lines", "persona_ids",
                     "threads", "tails", "chat_image", "input", "sealed" })
            Assert.True(V.TryGetProperty(section, out _), section);
        Assert.Equal(15, V.GetProperty("sealed").GetProperty("boxes").GetArrayLength());
    }

    // ---- caps and prefs -----------------------------------------------------------------------

    [Fact]
    public void Every_caps_case_is_the_frame_the_desk_writes_for_that_chat_and_send_state()
    {
        foreach (var c in V.GetProperty("caps").GetProperty("cases").EnumerateArray())
        {
            var name = Str(c, "name");
            var written = BrowseFrames.CapsFor(false, interrupt: true, museChat: c.GetProperty("muse_chat").GetBoolean(), museSend: c.GetProperty("muse_send").GetBoolean());
            Assert.Equal(Str(V.GetProperty("caps").GetProperty("plaintexts"), name), written);
            Assert.Equal(c.GetProperty("names").EnumerateArray().Select(n => n.GetString()),
                JsonDocument.Parse(written).RootElement.GetProperty("caps").EnumerateArray().Select(n => n.GetString()));
        }
    }

    [Fact]
    public void Every_prefs_case_reads_muse_rows_as_the_contract_says_and_only_the_json_true_turns_it_on()
    {
        foreach (var p in V.GetProperty("prefs").EnumerateArray())
        {
            var parsed = AlertPrefs.Parse(JsonDocument.Parse(Str(p, "plaintext")).RootElement);
            Assert.NotNull(parsed);
            Assert.True(p.GetProperty("muse_rows").GetBoolean() == parsed!.Value.MuseRows, Str(p, "name"));
        }
    }

    // ---- rosters and deltas -------------------------------------------------------------------

    private static RelaySession RowOf(JsonElement s)
    {
        RelayPersona? persona = null;
        if (s.TryGetProperty("persona", out var p))
        {
            var clips = p.TryGetProperty("clips", out var c) ? c : default;
            persona = new RelayPersona(Str(p, "name"), Str(p, "initials"), Opt(p, "color"), Opt(p, "id"), Opt(p, "image_hash"),
                clips.ValueKind == JsonValueKind.Object ? Opt(clips, "waking") : null,
                clips.ValueKind == JsonValueKind.Object ? Opt(clips, "working") : null, Opt(p, "tint"));
        }
        return new RelaySession(Str(s, "session_id"), Str(s, "cli"), Str(s, "title"), Str(s, "cwd"), Str(s, "state"),
            Opt(s, "parent_session_id"), persona,
            MuseKind: Opt(s, "kind"), MuseDim: s.TryGetProperty("dim", out var d) && d.ValueKind == JsonValueKind.True,
            MuseDetail: Opt(s, "detail"), MuseClip: Opt(s, "clip"), MuseNextRun: OptNum(s, "next_run"), MuseLastRun: OptNum(s, "last_run"),
            MuseLastStatus: Opt(s, "last_status"), MuseLastSummary: Opt(s, "last_summary"))
        { Since = DateTimeOffset.FromUnixTimeSeconds(s.GetProperty("since").GetInt64()) };
    }

    [Fact]
    public void Every_roster_in_the_file_is_written_byte_for_byte_by_the_desk_from_its_rows()
    {
        foreach (var r in V.GetProperty("rosters").EnumerateArray())
        {
            var frame = r.GetProperty("frame");
            var rows = frame.GetProperty("sessions").EnumerateArray().Select(RowOf).ToList();
            Assert.Equal(Compact(frame), Norm(Encoding.UTF8.GetString(RelayRoster.RosterJson(frame.GetProperty("seq").GetInt64(), rows))));
        }
    }

    [Fact]
    public void A_phone_without_the_pref_is_sent_the_desks_roster_with_every_muse_row_removed_byte_for_byte()
    {
        var all = V.GetProperty("rosters")[0].GetProperty("frame").GetProperty("sessions").EnumerateArray().Select(RowOf).ToList();
        Assert.Contains(all, r => r.Cli == "muse");
        var without = V.GetProperty("roster_to_a_phone_without_the_pref").GetProperty("frame");
        var gated = RelayRoster.ForPhone(all, paperclipPersonas: false, museRows: false);
        Assert.Equal(Compact(without), Norm(Encoding.UTF8.GetString(RelayRoster.RosterJson(without.GetProperty("seq").GetInt64(), gated))));
        // And a phone that asked is sent every row.
        Assert.Equal(all, RelayRoster.ForPhone(all, false, museRows: true));
    }

    [Fact]
    public void Every_detail_delta_is_written_byte_for_byte_by_the_desk()
    {
        foreach (var d in V.GetProperty("deltas").EnumerateArray())
        {
            var f = d.GetProperty("frame");
            var delta = new RelayDelta(Str(f, "session_id"), Opt(f, "state"), Opt(f, "title"),
                OptNum(f, "since") is { } s ? DateTimeOffset.FromUnixTimeSeconds(s) : null, false, Detail: Opt(f, "detail"));
            Assert.Equal(Compact(f), Norm(Encoding.UTF8.GetString(RelayRoster.DeltaJson(f.GetProperty("seq").GetInt64(), delta))));
        }
    }

    // ---- ids and the desktop's own hover lines ------------------------------------------------

    [Fact]
    public void Every_persona_id_is_the_first_sixteen_hex_of_the_sha_of_muse_identity_and_the_name()
    {
        foreach (var p in V.GetProperty("persona_ids").EnumerateArray())
        {
            var name = Str(p, "name");
            Assert.Equal(Str(p, "id"), PersonaFrames.PersonaId("muse:identity:" + name, name));
            Assert.Equal(Str(p, "id"), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("muse:identity:" + name)))[..16].ToLowerInvariant());
        }
    }

    [Fact]
    public void The_task_lines_the_phone_words_are_the_ones_the_desktop_hover_words()
    {
        foreach (var c in V.GetProperty("task_lines").GetProperty("cases").EnumerateArray())
        {
            var now = DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(c.GetProperty("now").GetInt64())).UtcDateTime;
            DateTime? Utc(string key) => OptNum(c, key) is { } n ? DateTimeOffset.FromUnixTimeSeconds(n).UtcDateTime : null;
            var task = new MuseTask("x", "t", true, false, "", Utc("next_run"), Opt(c, "last_status"), null, Utc("last_run"));
            Assert.True(c.GetProperty("lines").EnumerateArray().Select(l => l.GetString()).SequenceEqual(MuseScan.TaskLines(task, now)), Str(c, "name"));
        }
    }

    // ---- the thread: windows and the tail rule ------------------------------------------------

    private static TranscriptWatch.WireLine LineOf(JsonElement l) =>
        new(Str(l, "role"), Str(l, "text"), l.GetProperty("at").GetInt64(), l.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.True,
            false, Img: Opt(l, "img"));

    private static List<TranscriptWatch.WireLine> LinesOf(JsonElement frame) => frame.GetProperty("lines").EnumerateArray().Select(LineOf).ToList();

    [Fact]
    public void Every_paging_window_is_written_byte_for_byte_by_the_desk_and_its_ok_carries_the_total()
    {
        var t = V.GetProperty("threads");
        foreach (var step in t.GetProperty("steps").EnumerateArray())
        {
            Assert.Contains($"\"total\":{step.GetProperty("ok_total").GetInt64()}", RelayReplies.Ok("r", RelayReplies.Watching, Session, step.GetProperty("ok_total").GetInt64()));
            var f = step.GetProperty("frame");
            // A step with no frame is a `before` with nothing older: the same total, and no window (v18's settle rule).
            if (f.ValueKind == JsonValueKind.Null) continue;
            var written = TranscriptWatch.Chunk(Str(f, "session_id"), f.GetProperty("from_line").GetInt64(), f.GetProperty("total").GetInt64(), false,
                LinesOf(f), reset: f.TryGetProperty("reset", out var r) && r.ValueKind == JsonValueKind.True);
            Assert.Equal(Compact(f), Norm(Assert.Single(written)));
        }
        foreach (var f in new[] { t.GetProperty("first_read_no_more").GetProperty("frame"), t.GetProperty("task_rows").GetProperty("frame") })
            Assert.Equal(Compact(f), Norm(Assert.Single(TranscriptWatch.Chunk(Str(f, "session_id"), f.GetProperty("from_line").GetInt64(), f.GetProperty("total").GetInt64(), false, LinesOf(f)))));
    }

    [Fact]
    public void Every_tail_case_is_the_windows_the_watchs_rule_writes()
    {
        foreach (var c in V.GetProperty("tails").EnumerateArray())
        {
            var previous = c.GetProperty("previous").EnumerateArray().Select(LineOf).ToList();
            var rows = c.GetProperty("rows").EnumerateArray().Select(LineOf).ToList();
            var written = MuseRelayWatcher.TailWindows(Session, c.GetProperty("base").GetInt32(), previous, rows, c.GetProperty("base").GetInt32() + rows.Count);
            Assert.Equal(c.GetProperty("windows").EnumerateArray().Select(Compact), written.Select(Norm));
        }
    }

    // ---- pictures and the input replies -------------------------------------------------------

    [Fact]
    public void The_chat_image_request_parses_and_its_windows_and_refusals_are_written_byte_for_byte()
    {
        var ci = V.GetProperty("chat_image");
        var request = RelayRequests.Parse(JsonDocument.Parse(Str(ci, "request")).RootElement, "r");
        var bytes = Enumerable.Range(0, 1250).SelectMany(i => SHA256.HashData(Encoding.UTF8.GetBytes($"cb521-muse-picture-{i}"))).ToArray();
        var hash = Str(ci.GetProperty("bytes"), "sha256");
        Assert.Equal(ci.GetProperty("bytes").GetProperty("count").GetInt32(), bytes.Length);
        Assert.Equal(hash, MusePictureOffer.HashOf(bytes));
        Assert.Equal(new ChatImageRequest("r", hash), request);
        var windows = MusePictureFrames.Windows(hash, "image/jpeg", bytes);
        Assert.Equal(ci.GetProperty("windows").EnumerateArray().Select(Compact), windows.Select(Norm));
        foreach (var e in ci.GetProperty("errors").EnumerateArray())
        {
            var p = JsonDocument.Parse(Str(e, "plaintext")).RootElement;
            Assert.Equal(Str(e, "plaintext"), RelayReplies.Err(Str(p, "ref"), Str(p, "code")));
        }
    }

    [Fact]
    public void The_input_request_parses_and_every_reply_is_written_byte_for_byte_with_the_desks_own_sentences()
    {
        var input = V.GetProperty("input");
        Assert.Equal(new InputRequest("r", Session, "Send this"), RelayRequests.Parse(JsonDocument.Parse(Str(input, "frame")).RootElement, "r"));
        var ok = JsonDocument.Parse(Str(input, "ok")).RootElement;
        Assert.Equal(Str(input, "ok"), RelayReplies.Ok(Str(ok, "ref"), Str(ok, "code"), Str(ok, "session_id")));
        foreach (var f in input.GetProperty("send_failed").EnumerateArray())
        {
            var p = JsonDocument.Parse(Str(f, "plaintext")).RootElement;
            Assert.Equal(Str(f, "plaintext"), RelayReplies.Err(Str(p, "ref"), Str(p, "code"), Str(p, "session_id"), Str(p, "why")));
            Assert.Equal(Str(f, "why"), Str(p, "why"));
            Assert.Equal(Str(f, "why") + " Nothing was sent.", Str(f, "phone_copy"));
        }
        // The three sentences are the ones the desk says, not a restatement.
        var whys = input.GetProperty("send_failed").EnumerateArray().Select(f => Str(f, "why")).ToList();
        Assert.Equal([MuseSend.OffNote, MuseSend.NotConnectedNote, MuseRemoteThread.StillSendingNote], whys);
        var u = input.GetProperty("send_unconfirmed");
        var up = JsonDocument.Parse(Str(u, "plaintext")).RootElement;
        Assert.Equal(Str(u, "plaintext"), RelayReplies.Err(Str(up, "ref"), Str(up, "code"), Str(up, "session_id"), Str(up, "why")));
        Assert.Equal(MuseSend.UnconfirmedNote, Str(u, "why"));
        Assert.Equal(MuseSend.UnconfirmedNote, Str(u, "phone_copy"));
        var task = JsonDocument.Parse(Str(input, "task_row")).RootElement;
        Assert.Equal(Str(input, "task_row"), RelayReplies.Err(Str(task, "ref"), Str(task, "code"), Str(task, "session_id")));
        Assert.Equal("untypeable", Str(task, "code"));
        Assert.True(Str(up, "why").Length <= RelayReplies.SendFailedWhyLimit);
    }

    // ---- the sealed boxes ---------------------------------------------------------------------

    private static readonly JsonElement SealedIn = V.GetProperty("sealed").GetProperty("inputs");
    private static readonly byte[] Key = Convert.FromHexString(Str(SealedIn, "session_key_epoch0"));
    private static readonly byte[] CkKey = Convert.FromHexString(Str(SealedIn, "ck_key"));

    // Boxes whose ck the vectors state differently from what the desk sends; reported to the contract's owners.
    private static readonly HashSet<string> KnownDeviations = ["roster.active", "delta.detail"];

    [Fact]
    public void Every_sealed_box_opens_and_is_written_again_by_the_desk_and_each_ck_is_the_one_the_desk_uses()
    {
        var desk = Str(SealedIn, "desktop_id");
        foreach (var box in V.GetProperty("sealed").GetProperty("boxes").EnumerateArray())
        {
            var name = Str(box, "name");
            var plaintext = Str(box, "plaintext");
            var direction = Str(box, "from") == desk ? DesktopToPhone : PhoneToDesktop;
            var aad = Convert.FromHexString(Str(box, "aad"));
            Assert.Equal(Aad(Str(box, "from"), Str(box, "to"), Str(box, "class")), aad);
            Assert.Equal(plaintext, Encoding.UTF8.GetString(Open(Key, Str(box, "ct"), aad, direction)!));
            Assert.Equal(Str(box, "ct"), Seal(Key, Convert.FromHexString(Str(box, "nonce")), Encoding.UTF8.GetBytes(plaintext), aad));

            var p = JsonDocument.Parse(plaintext).RootElement;
            var t = Str(p, "t");
            // What the desk would seal it under: a state frame under its own name (a roster under none), a window under
            // its session, a picture window under its hash, a request or a prefs frame under none, a reply under the
            // session it names.
            var expected = t switch
            {
                "caps" => Ck(CkKey, "caps"),
                "roster" => "",
                "delta" => Ck(CkKey, Str(p, "session_id")),
                "chat_image" when p.TryGetProperty("data", out _) => Ck(CkKey, MusePictureFrames.CkFor(Str(p, "hash"))),
                "prefs" or "watch" or "input" or "chat_image" => "",
                _ => Opt(p, "session_id") is { } sid ? Ck(CkKey, sid) : "",
            };
            if (KnownDeviations.Contains(name))
            {
                // The vector seals both under Ck("roster"). The desk sends a roster under the empty ck (CB-314 addendum 6, which
                // RelayLinkTests asserts) and a delta under its session's ck (RelayLink's delta loop). Pinned both ways so it
                // fails the day the vector is corrected.
                Assert.NotEqual(expected, Str(box, "ck"));
                Assert.Equal(Ck(CkKey, "roster"), Str(box, "ck"));
            }
            else Assert.True(expected == Str(box, "ck"), $"{name}: ck");
            if (t == "ok") Assert.Equal(plaintext, RelayReplies.Ok(Str(p, "ref"), Str(p, "code"), Str(p, "session_id")));
            else if (t == "err") Assert.Equal(plaintext, RelayReplies.Err(Str(p, "ref"), Str(p, "code"), Opt(p, "session_id"), Opt(p, "why")));
            else if (t == "caps") Assert.Contains(plaintext, V.GetProperty("caps").GetProperty("plaintexts").EnumerateObject().Select(o => o.Value.GetString()));
            else if (t == "prefs") Assert.True(AlertPrefs.Parse(p)!.Value.MuseRows);
            else if (t is "watch" or "input" or "chat_image" && !p.TryGetProperty("data", out _)) Assert.IsAssignableFrom<RelayRequest>(RelayRequests.Parse(p, "r"));
        }
    }

    // The relay is blind: every planted string is in a sealed plaintext and in none of the fields the relay reads.
    [Fact]
    public void The_relay_reads_none_of_the_planted_strings_in_any_envelope_field()
    {
        var planted = V.GetProperty("sealed").GetProperty("planted").EnumerateArray().Select(p => p.GetString()!).ToList();
        Assert.NotEmpty(planted);
        var boxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToList();
        foreach (var s in planted)
        {
            Assert.Contains(boxes, b => Str(b, "plaintext").Contains(s, StringComparison.Ordinal));      // the positive control
            foreach (var b in boxes)
                foreach (var field in new[] { "from", "to", "class", "push", "ck", "aad", "nonce" })
                {
                    var seen = b.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                    Assert.DoesNotContain(s, seen, StringComparison.Ordinal);
                    Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(s)), seen, StringComparison.Ordinal);
                }
        }
    }
}
