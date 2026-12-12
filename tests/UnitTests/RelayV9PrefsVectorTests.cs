using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-399: the desk's half of frames-v9's prefs addendum (the team-session alert choice CB-358 shipped), replayed
/// against the committed frames-v9-prefs-vectors.json, whose independent check is Orbweaver-Mobile's
/// check_v9_prefs_vectors.py. The vectors were written from this code, so every case here is the code held to
/// its own contract: AlertPrefs.Parse, IsMember, PushDone, PushAmber and WithMembersSince in isolation, and the
/// replies, the push decisions and the members-since count through a real RelayLink (RelayV9PrefsLinkTests, in
/// the RelayLinkTests partial below, which has the paired phone). Nothing here changes behaviour; a vector that
/// disagrees with the code is reported, never edited to match.
/// </summary>
public class RelayV9PrefsVectorTests
{
    internal static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v9-prefs-vectors.json"))).RootElement;

    internal static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static JsonElement Body(string plaintext) => JsonDocument.Parse(plaintext).RootElement;

    // ---- the reading rule --------------------------------------------------------------------------------

    [Fact]
    public void Every_prefs_case_that_is_a_prefs_frame_parses_as_the_vectors_say()
    {
        var accepted = 0;
        var refused = 0;
        foreach (var c in V.GetProperty("prefs_cases").EnumerateArray())
        {
            var expect = Str(c, "expect");
            if (expect == "ignored") continue;                       // not a prefs frame: the link never offers it to Parse
            var parsed = AlertPrefs.Parse(Body(Str(c, "plaintext")));
            if (expect == "malformed") { Assert.Null(parsed); refused++; continue; }
            var want = c.GetProperty("prefs");
            Assert.NotNull(parsed);
            Assert.Equal(Str(want, "done_alerts"), parsed!.Value.DoneAlertsName);
            Assert.Equal(want.GetProperty("amber_members").GetBoolean(), parsed.Value.AmberMembers);
            accepted++;
        }
        Assert.Equal((11, 10), (accepted, refused));                 // a case added to the vectors has to be read, not slipped in
    }

    [Fact]
    public void The_defaults_are_all_and_amber_members_true()
    {
        var d = V.GetProperty("inputs").GetProperty("defaults");
        Assert.Equal(Str(d, "done_alerts"), AlertPrefs.Default.DoneAlertsName);
        Assert.Equal(d.GetProperty("amber_members").GetBoolean(), AlertPrefs.Default.AmberMembers);
    }

    // ---- the phone's own encoding ------------------------------------------------------------------------

    // The phone's half is the phone's to prove (iOS AlertPrefs.frame); what the desk owes is that each frame the
    // phone would write reads back as the same two values.
    [Fact]
    public void Every_frame_the_phone_encodes_reads_back_as_the_two_values_it_meant()
    {
        var rows = V.GetProperty("phone_encoding").EnumerateArray().ToList();
        foreach (var r in rows)
        {
            var frame = $"{{\"t\":\"prefs\",\"done_alerts\":\"{Str(r, "done_alerts")}\",\"amber_members\":{(r.GetProperty("amber_members_out").GetBoolean() ? "true" : "false")}}}";
            var parsed = AlertPrefs.Parse(Body(frame))!.Value;
            Assert.Equal(Str(r, "done_alerts"), parsed.DoneAlertsName);
            Assert.Equal(r.GetProperty("amber_members_out").GetBoolean(), parsed.AmberMembers);
            // a muted done is sent as off, whatever the leads-only switch says
            if (r.GetProperty("done_muted").GetBoolean()) Assert.Equal(DoneAlerts.Off, parsed.DoneAlerts);
        }
        Assert.NotEmpty(rows);
    }

    // ---- the push rules ----------------------------------------------------------------------------------

    [Fact]
    public void IsMember_is_true_only_for_a_parent_that_is_still_in_the_roster()
    {
        var cases = V.GetProperty("is_member").EnumerateArray().ToList();
        foreach (var c in cases)
        {
            var parent = c.GetProperty("parent").ValueKind == JsonValueKind.Null ? null : Str(c, "parent");
            var inRoster = c.GetProperty("in_roster").GetBoolean();
            Assert.Equal(c.GetProperty("expect").GetBoolean(), RelayAlertRules.IsMember(parent, _ => inRoster));
        }
        Assert.Equal(6, cases.Count);

        // And over the vectors' own roster: the lead and the orphans are leads, the two children are members.
        var roster = V.GetProperty("inputs").GetProperty("roster").EnumerateArray().Select(r => Str(r, "session_id")).ToHashSet();
        var members = V.GetProperty("inputs").GetProperty("roster").EnumerateArray()
            .Where(r => RelayAlertRules.IsMember(r.GetProperty("parent_session_id").ValueKind == JsonValueKind.Null ? null : Str(r, "parent_session_id"), roster.Contains))
            .Select(r => Str(r, "session_id")).Order().ToList();
        Assert.Equal(["5e6f7a8b", "6a7b8c9d"], members);
    }

    [Fact]
    public void The_done_label_counts_members_only_when_there_are_some()
    {
        var baseLabel = Str(V.GetProperty("inputs"), "base_label");
        var cases = V.GetProperty("labels").EnumerateArray().ToList();
        foreach (var c in cases) Assert.Equal(Str(c, "expect"), RelayAlertRules.WithMembersSince(baseLabel, c.GetProperty("members_since").GetInt32()));
        Assert.Equal(5, cases.Count);
        Assert.Equal(baseLabel, RelayLink.DoneLabel(Str(V.GetProperty("inputs"), "title"), Str(V.GetProperty("inputs"), "machine")));
    }

    [Fact]
    public void PushDone_decides_every_done_matrix_case()
    {
        var cases = V.GetProperty("done_matrix").EnumerateArray().ToList();
        foreach (var c in cases)
        {
            var prefs = c.GetProperty("prefs_plaintext").ValueKind == JsonValueKind.Null ? AlertPrefs.Default : AlertPrefs.Parse(Body(Str(c, "prefs_plaintext")))!.Value;
            Assert.Equal(Str(c, "expect_push") == "done", RelayAlertRules.PushDone(prefs, c.GetProperty("member").GetBoolean()));
            Assert.Equal(Str(c, "expect_push"), Str(c.GetProperty("envelope"), "push"));
        }
        Assert.Equal(12, cases.Count);
    }

    // ---- the sealed boxes --------------------------------------------------------------------------------

    [Fact]
    public void Every_sealed_box_opens_under_the_epoch_zero_key_and_is_sealed_again_byte_for_byte()
    {
        var sealedBlock = V.GetProperty("sealed");
        var inputs = sealedBlock.GetProperty("inputs");
        var key = Convert.FromHexString(Str(inputs, "session_key_epoch0"));
        var ckKey = Convert.FromHexString(Str(inputs, "ck_key"));
        var boxes = sealedBlock.GetProperty("boxes").EnumerateArray().ToList();
        foreach (var box in boxes)
        {
            var aad = Convert.FromHexString(Str(box, "aad"));
            Assert.Equal(Aad(Str(box, "from"), Str(box, "to"), Str(box, "class")), aad);
            var direction = Str(box, "from").StartsWith("dsk_", StringComparison.Ordinal) ? DesktopToPhone : PhoneToDesktop;
            var plaintext = Str(box, "plaintext");
            Assert.Equal(plaintext, Encoding.UTF8.GetString(Open(key, Str(box, "ct"), aad, direction)!));
            Assert.Equal(Str(box, "ct"), Seal(key, Convert.FromHexString(Str(box, "nonce")), Encoding.UTF8.GetBytes(plaintext), aad));

            // The ck is what groups a session's frames; pair frames carry none.
            var ckSession = box.GetProperty("ck_session");
            Assert.Equal(ckSession.ValueKind == JsonValueKind.Null ? "" : Ck(ckKey, ckSession.GetString()!), Str(box, "ck"));
        }
        Assert.Equal(34, boxes.Count);
    }

    // A box named for a matrix case seals that case's envelope plaintext, so the file's two halves cannot drift apart.
    [Fact]
    public void A_done_box_seals_the_plaintext_of_the_done_matrix_case_it_is_named_for()
    {
        var boxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToDictionary(b => Str(b, "name"));
        var count = 0;
        foreach (var c in V.GetProperty("done_matrix").EnumerateArray())
        {
            var box = boxes["done." + Str(c, "name")];
            Assert.Equal(Str(c.GetProperty("envelope"), "plaintext"), Str(box, "plaintext"));
            Assert.Equal(Str(c, "expect_push"), Str(box, "push"));
            Assert.Equal("state", Str(box, "class"));
            count++;
        }
        Assert.Equal(12, count);
    }

    [Fact]
    public void PushAmber_decides_whether_the_e_rides_every_amber_matrix_case()
    {
        var cases = V.GetProperty("amber_matrix").EnumerateArray().ToList();
        foreach (var c in cases)
        {
            var prefs = c.GetProperty("prefs_plaintext").ValueKind == JsonValueKind.Null ? AlertPrefs.Default : AlertPrefs.Parse(Body(Str(c, "prefs_plaintext")))!.Value;
            Assert.Equal(c.GetProperty("expect_e").GetBoolean(), RelayAlertRules.PushAmber(prefs, c.GetProperty("member").GetBoolean()));
            Assert.Equal("amber", Str(c, "expect_push"));            // the push is amber whatever the choice; only the e is withheld
            Assert.Equal("amber", Str(c.GetProperty("envelope"), "push"));
        }
        Assert.Equal(18, cases.Count);
    }

    [Fact]
    public void An_amber_box_seals_the_plaintext_of_the_amber_matrix_case_it_is_named_for()
    {
        var boxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToDictionary(b => Str(b, "name"));
        var count = 0;
        foreach (var c in V.GetProperty("amber_matrix").EnumerateArray())
        {
            var box = boxes["amber." + Str(c, "name")];
            Assert.Equal(Str(c.GetProperty("envelope"), "plaintext"), Str(box, "plaintext"));
            Assert.Equal(Str(c, "expect_push"), Str(box, "push"));
            Assert.Equal("action", Str(box, "class"));
            count++;
        }
        Assert.Equal(18, count);
    }
}

// The same vectors, through a real RelayLink and the paired phone RelayLinkTests already has: what the desk
// actually puts on the wire for a prefs frame, a finish and a prompt.
public partial class RelayLinkTests
{
    private static JsonElement V9 => RelayV9PrefsVectorTests.V;
    private static string V9Str(JsonElement e, string name) => RelayV9PrefsVectorTests.Str(e, name);

    // Each vector case starts from a desktop that has never met the phone: a loop that paired twice over one
    // directory would find the phone already paired and its second request refused.
    private void Fresh()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    // Paired(), with the machine name the vectors' labels say ("orbweaver on MacBook Pro").
    private (RelayLink Link, RelayIdentity Identity, FakePhone Phone) PairedOnMachine(string machine)
    {
        Fresh();
        var identity = Identity();
        var link = new RelayLink(identity, new RelaySessionBook(), () => _now, "mac", "1.0.4", "relay.example") { Machine = machine };
        link.OnFrame(Welcome());
        var phone = new FakePhone();
        var offer = link.BeginPairing("off_1", _now.AddMinutes(5));
        RelayLink.PairRequest? asked = null;
        link.PairRequested += r => asked = r;
        link.OnFrame(phone.Request(offer.QrText));
        link.Allow(asked!, machine);
        return (link, identity, phone);
    }

    // A frame the phone sealed, carrying the envelope id the vectors name (the reply's ref echoes it).
    private static string WithEnvelopeId(string frame, string id) => frame.Replace("\"id\":\"y\"", $"\"id\":\"{id}\"");

    private static (string Done, bool Amber) ChoiceOf(RelayIdentity identity, FakePhone phone)
    {
        var p = identity.PhoneById(phone.Id)!.Alerts ?? AlertPrefs.Default;
        return (p.DoneAlertsName, p.AmberMembers);
    }

    private static void AssertChoice(JsonElement want, (string Done, bool Amber) got) =>
        Assert.Equal((V9Str(want, "done_alerts"), want.GetProperty("amber_members").GetBoolean()), got);

    [Fact]
    public void Every_prefs_case_is_answered_and_kept_as_the_vectors_say()
    {
        var cases = V9.GetProperty("prefs_cases").EnumerateArray().ToList();
        var replies = 0;
        foreach (var c in cases)
        {
            Fresh();
            var (link, identity, phone, _, _) = Paired();
            var expect = V9Str(c, "expect");
            var frames = link.OnFrame(phone.Sealed("pair", V9Str(c, "plaintext")));
            if (expect == "ignored")
            {
                Assert.Empty(frames);
                AssertChoice(V9.GetProperty("inputs").GetProperty("defaults"), ChoiceOf(identity, phone));
                continue;
            }
            var reply = phone.OpenFromDesktop(Assert.Single(frames, f => J(f).GetProperty("class").GetString() == "pair"));
            Assert.Equal(expect == "accepted" ? "prefs.ok" : "prefs.err", reply.GetProperty("t").GetString());
            AssertChoice(expect == "accepted" ? c.GetProperty("prefs") : V9.GetProperty("inputs").GetProperty("defaults"), ChoiceOf(identity, phone));
            replies++;
        }
        Assert.Equal((25, 21), (cases.Count, replies));
    }

    [Fact]
    public void Every_sequence_of_prefs_frames_leaves_the_choice_the_vectors_name_after_each_step()
    {
        var sequences = V9.GetProperty("sequences").EnumerateArray().ToList();
        foreach (var s in sequences)
        {
            Fresh();
            var (link, identity, phone, _, _) = Paired();
            foreach (var step in s.GetProperty("steps").EnumerateArray())
            {
                var reply = phone.OpenFromDesktop(Assert.Single(link.OnFrame(phone.Sealed("pair", V9Str(step, "plaintext")))));
                Assert.Equal(V9Str(step, "expect") == "accepted" ? "prefs.ok" : "prefs.err", reply.GetProperty("t").GetString());
                AssertChoice(step.GetProperty("choice_after"), ChoiceOf(identity, phone));
            }
            AssertChoice(s.GetProperty("final"), ChoiceOf(identity, phone));
        }
        Assert.Equal(5, sequences.Count);
    }

    // prefs.ok and prefs.err, byte for byte: key order t, ref, (code), and ref is the carrying envelope's id.
    [Fact]
    public void The_reply_bytes_are_the_vectors_with_the_carrying_envelope_id_as_ref()
    {
        var builds = V9.GetProperty("reply_builds").EnumerateArray().ToList();
        foreach (var b in builds)
        {
            Fresh();
            var (link, _, phone, _, _) = Paired();
            var body = V9Str(b, "kind").StartsWith("ok", StringComparison.Ordinal) ? """{"t":"prefs","done_alerts":"leads"}""" : """{"t":"prefs","done_alerts":"members"}""";
            var frame = WithEnvelopeId(phone.Sealed("pair", body), V9Str(b, "envelope_id"));
            var reply = Assert.Single(link.OnFrame(frame));
            var sent = J(reply);
            Assert.Equal(("pair", "none", ""), (sent.GetProperty("class").GetString(), sent.GetProperty("push").GetString(), sent.GetProperty("ck").GetString()));
            Assert.Equal(V9Str(b, "plaintext"), phone.OpenFromDesktop(reply).GetRawText());
        }
        Assert.Equal(4, builds.Count);
    }

    // The contract: prefs.ok is sent for every accepted frame, including when the choice cannot be saved. The
    // bytes are the vectors' prefs.ok for that envelope id, and the choice is in force until the restart.
    [Fact]
    public void A_failed_save_is_still_answered_with_the_vectors_prefs_ok_bytes()
    {
        var ok = V9.GetProperty("reply_builds").EnumerateArray().Single(b => V9Str(b, "name") == "ok");
        Fresh();
        var (link, identity, phone, notes, _) = Paired();
        var moved = Block();
        string reply;
        try
        {
            var frame = WithEnvelopeId(phone.Sealed("pair", """{"t":"prefs","done_alerts":"leads"}"""), V9Str(ok, "envelope_id"));
            reply = phone.OpenFromDesktop(Assert.Single(link.OnFrame(frame))).GetRawText();
        }
        finally { Unblock(moved); }
        Assert.Equal(V9Str(ok, "plaintext"), reply);
        Assert.Contains(notes, n => n.Contains("not saved"));
        Assert.Equal(DoneAlerts.Leads, identity.PhoneById(phone.Id)!.Alerts!.Value.DoneAlerts);   // in force now
        Assert.Null(new RelayIdentity(_dir, _store).PhoneById(phone.Id)!.Alerts);                 // control: nothing reached the disk
    }

    [Fact]
    public void A_prefs_reply_is_one_the_phone_reads_only_when_it_has_a_ref_and_the_right_code()
    {
        // The phone's decoder is the phone's to prove; what the desk owes is that the two replies it sends are
        // the vectors' two accepted/refused rows, and that no reply row the phone drops is something it sends.
        var reads = V9.GetProperty("reply_reads").EnumerateArray().ToList();
        var builds = V9.GetProperty("reply_builds").EnumerateArray().Select(b => V9Str(b, "plaintext")).ToHashSet();
        foreach (var r in reads.Where(r => V9Str(r, "expect") == "none")) Assert.DoesNotContain(V9Str(r, "plaintext"), builds);
        foreach (var r in reads.Where(r => V9Str(r, "expect") != "none" && builds.Contains(V9Str(r, "plaintext"))))
            Assert.Equal(V9Str(r, "expect") == "accepted", V9Str(r, "plaintext").Contains("prefs.ok"));
        Assert.Equal(4, reads.Count(r => builds.Contains(V9Str(r, "plaintext"))));
        Assert.Equal(17, reads.Count);
    }

    // ---- what a finish pushes ----------------------------------------------------------------------------

    private static RelaySession V9Row(string id, string state, string title, string? parent) => new(id, "claude", title, "/c", state, parent, null);

    // The vectors' roster, every session in the given state. Sessions in `generating` are the ones about to finish.
    private static List<RelaySession> V9Roster(string title, IReadOnlySet<string> generating) =>
        V9.GetProperty("inputs").GetProperty("roster").EnumerateArray().Select(r => V9Row(
            V9Str(r, "session_id"), generating.Contains(V9Str(r, "session_id")) ? "generating" : "idle", title,
            r.GetProperty("parent_session_id").ValueKind == JsonValueKind.Null ? null : V9Str(r, "parent_session_id"))).ToList();

    // The session goes generating, then idle; returns what the desk sent for the finish, as (push, e plaintext or null).
    private static (string Push, string? E) Finish(RelayLink link, FakePhone phone, string title, string session)
    {
        link.OnScan(V9Roster(title, new HashSet<string> { session }));
        var frame = Assert.Single(link.OnScan(V9Roster(title, new HashSet<string>())));
        var sent = J(frame);
        Assert.Equal("state", sent.GetProperty("class").GetString());
        Assert.Equal("delta", phone.OpenFromDesktop(frame).GetProperty("t").GetString());   // the orb always updates
        var e = sent.TryGetProperty("e", out var ev) ? Encoding.UTF8.GetString(PushSeal.Open(phone.KaKey, ev.GetString()!)!) : null;
        return (sent.GetProperty("push").GetString()!, e);
    }

    [Fact]
    public void Every_done_matrix_case_pushes_or_not_as_the_vectors_say_and_the_e_is_the_vectors_e()
    {
        var inputs = V9.GetProperty("inputs");
        var cases = V9.GetProperty("done_matrix").EnumerateArray().ToList();
        foreach (var c in cases)
        {
            var (link, _, phone) = PairedOnMachine(V9Str(inputs, "machine"));
            if (c.GetProperty("prefs_plaintext").ValueKind != JsonValueKind.Null) link.OnFrame(phone.Sealed("pair", V9Str(c, "prefs_plaintext")));
            link.OnScan(V9Roster(V9Str(inputs, "title"), new HashSet<string>()));          // the roster, before anything finishes
            var (push, e) = Finish(link, phone, V9Str(inputs, "title"), V9Str(c, "session_id"));
            Assert.Equal(V9Str(c, "expect_push"), push);
            if (push == "done") Assert.Equal(V9Str(c, "e_plaintext"), e);
            else Assert.Null(e);
        }
        Assert.Equal(12, cases.Count);
    }

    // Members finish, the lead's next alert counts them, the count restarts; a withheld finish drops its own count.
    [Fact]
    public void Every_finish_sequence_pushes_and_labels_as_the_vectors_say()
    {
        var inputs = V9.GetProperty("inputs");
        var title = V9Str(inputs, "title");
        var sequences = V9.GetProperty("finish_sequences").EnumerateArray().ToList();
        var events = 0;
        foreach (var s in sequences)
        {
            var (link, _, phone) = PairedOnMachine(V9Str(inputs, "machine"));
            if (s.GetProperty("prefs_plaintext").ValueKind != JsonValueKind.Null) link.OnFrame(phone.Sealed("pair", V9Str(s, "prefs_plaintext")));
            link.OnScan(V9Roster(title, new HashSet<string>()));
            // A sequence is either a list of sessions to finish under the one prefs frame, or steps: a prefs frame
            // (through the real PrefsReceived) or a finish, in order, with the lead's counts carried across them.
            var steps = s.TryGetProperty("steps", out var st)
                ? st.EnumerateArray().Select(x => x.TryGetProperty("prefs", out var pf) ? ("prefs", pf.GetString()!) : ("finish", V9Str(x, "finish"))).ToList()
                : s.GetProperty("order").EnumerateArray().Select(o => ("finish", o.GetString()!)).ToList();
            var expected = s.GetProperty("events").EnumerateArray().ToList();
            Assert.Equal(steps.Count(x => x.Item1 == "finish"), expected.Count);
            var i = 0;
            foreach (var (kind, value) in steps)
            {
                if (kind == "prefs")
                {
                    Assert.Equal("prefs.ok", phone.OpenFromDesktop(Assert.Single(link.OnFrame(phone.Sealed("pair", value)), f => J(f).GetProperty("class").GetString() == "pair")).GetProperty("t").GetString());
                    continue;
                }
                Assert.Equal(V9Str(expected[i], "session_id"), value);
                var (push, e) = Finish(link, phone, title, value);
                Assert.Equal(V9Str(expected[i], "push"), push);
                if (push == "done") Assert.Equal(V9Str(expected[i], "label"), JsonDocument.Parse(e!).RootElement.GetProperty("label").GetString());
                else Assert.Null(e);
                i++;
                events++;
            }
        }
        Assert.Equal((7, 23), (sequences.Count, events));
    }

    // The prompt always goes and always rides push amber; the phone's choice only decides whether the sealed e does.
    [Fact]
    public void Every_amber_matrix_case_sends_the_prompt_with_push_amber_and_the_e_only_where_the_vectors_say()
    {
        var inputs = V9.GetProperty("inputs");
        var cases = V9.GetProperty("amber_matrix").EnumerateArray().ToList();
        foreach (var c in cases)
        {
            var (link, _, phone) = PairedOnMachine(V9Str(inputs, "machine"));
            if (c.GetProperty("prefs_plaintext").ValueKind != JsonValueKind.Null) link.OnFrame(phone.Sealed("pair", V9Str(c, "prefs_plaintext")));
            link.OnScan(V9Roster(V9Str(inputs, "title"), new HashSet<string>()));
            var prompt = V9Str(c.GetProperty("envelope"), "plaintext");
            var requestId = JsonDocument.Parse(prompt).RootElement.GetProperty("request_id").GetString()!;
            var frame = Assert.Single(link.SendPrompt(requestId, V9Str(c, "session_id"), prompt, "alert"));
            var sent = J(frame);
            Assert.Equal(("action", "amber", requestId), (sent.GetProperty("class").GetString(), sent.GetProperty("push").GetString(), sent.GetProperty("id").GetString()));
            Assert.Equal(c.GetProperty("expect_e").GetBoolean(), sent.TryGetProperty("e", out _));
            Assert.Equal(prompt, phone.OpenFromDesktop(frame).GetRawText());
        }
        Assert.Equal(18, cases.Count);
    }
}
