using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-437: the desk's half of frames-v26 (End a session from the phone), replayed against the committed
/// frames-v26-vectors.json, whose independent check is Orbweaver-Mobile's check_v26_vectors.py. The signed body,
/// message and every signature negative go through the shipped EndFrames; every shape row through the shipped
/// parser; every desk case through RelayRemote over the vectors' model desk with a fake End core (so the counts of
/// ends are the contract's); caps through BrowseFrames; every sealed box is opened and written again by the desk.
/// The phone's tables (offer, copy) are the phone's to prove and are not read.
/// </summary>
public class RelayV26VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v26-vectors.json"))).RootElement;

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static string? Opt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static readonly JsonElement In = V.GetProperty("inputs");
    private static readonly string Phone = Str(In, "phone_id");
    private static readonly byte[] PhoneKey = Convert.FromHexString(Str(In, "phone_identity_public"));
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(In.GetProperty("now").GetInt64());

    // ---- the model desk ----------------------------------------------------------------------

    private sealed class Sent : IRemoteSender
    {
        public readonly List<(string Phone, string? Session, string Plain)> Replies = [];
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add((phoneId, sessionId, plaintext)); }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => false;
        public void Run(string phoneId, string sessionId, string plaintext) { }
    }

    // The vectors' model, as a desk: its sessions as roster rows, and an End core that answers as the model says.
    private sealed class Desk
    {
        public readonly Sent Sent = new();
        public readonly List<string> Ended = [];
        public readonly List<string> Log = [];
        public readonly RelayRemote Remote;

        public Desk(JsonElement model)
        {
            var nonces = new NonceWindow();
            foreach (var n in model.GetProperty("seen_nonces").EnumerateArray()) nonces.TryAdd(Phone, n.GetString()!, Now);
            var sessions = model.GetProperty("sessions");
            var sentences = model.GetProperty("sentences");

            Remote = new RelayRemote(new RelayRemote.Seams(
                () => Now,
                _ => Task.CompletedTask,
                _ => new TranscriptWatcher.Seams(() => null, _ => null, _ => null),
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null),
                    (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/zsh", (_, _) => (null, null), _ => null),
                Log.Add)
            {
                End = sid =>
                {
                    var s = sessions.GetProperty(sid);
                    if (s.TryGetProperty("gone", out _))
                        return Task.FromResult(new EndReport(EndFrames.NotEndable, Str(sentences, "not_endable_gone")));
                    if (Opt(s, "hosting_daemon") is { } husk)
                        return Task.FromResult(new EndReport(EndFrames.HostingDaemon, husk));
                    if (s.TryGetProperty("still_running", out _))
                        return Task.FromResult(new EndReport(EndFrames.EndFailed, Str(sentences, "end_failed")));
                    lock (Ended) Ended.Add(sid);
                    return Task.FromResult(new EndReport(EndFrames.Ok));
                },
            }, Sent, nonces);

            Remote.OnStatuses([.. sessions.EnumerateObject().Select(p => (p.Name, Row(Str(p.Value, "kind"))))]);
        }

        private static SessionStatus Row(string kind) => new()
        {
            Source = kind switch { "codex" => SessionSource.Codex, "paperclip" => SessionSource.Paperclip, _ => SessionSource.ClaudeCode },
            State = "idle",
            Cwd = "/w",
            SessionPid = 123,
        };
    }

    private static RelayRequest Parsed(string frame, string reference) =>
        RelayRequests.Parse(JsonDocument.Parse(frame).RootElement, reference)!;

    // ---- the signed body ---------------------------------------------------------------------

    [Fact]
    public void Every_positive_body_message_and_signature_is_the_desks_own()
    {
        foreach (var p in V.GetProperty("signed_body").GetProperty("positives").EnumerateArray())
        {
            var f = p.GetProperty("fields");
            var body = EndFrames.Body(Str(f, "session_id"), Str(f, "nonce"), f.GetProperty("expires_at").GetInt64());
            Assert.Equal(Str(p, "body"), body);
            Assert.Equal(Str(p, "message"), Convert.ToHexString(EndFrames.Message(body)).ToLowerInvariant());

            var request = Assert.IsType<EndSessionRequest>(Parsed(Str(p, "frame"), "r1"));
            Assert.True(EndFrames.Verify(PhoneKey, request), Str(p, "name"));
        }
    }

    [Fact]
    public void Every_negative_fails_to_verify_against_the_body_the_desk_rebuilds()
    {
        foreach (var n in V.GetProperty("signed_body").GetProperty("negatives").EnumerateArray())
        {
            var name = Str(n, "name");
            var sig = FromBase64Url(Str(n, "sig"));
            var body = JsonDocument.Parse(Str(n, "body")).RootElement;
            var rebuilt = EndFrames.Body(Str(body, "session_id"), Str(body, "nonce"), body.GetProperty("expires_at").GetInt64());

            // verify_fails: the signature does not verify over the body as written. verify_fails_against_rebuilt:
            // it is a valid signature over the bytes it signed (the control: the key and domain are right), and
            // the desk refuses it anyway, because it verifies against the body it rebuilds, never the phone's.
            if (Str(n, "expect") == "verify_fails_against_rebuilt")
                Assert.True(Verify(PhoneKey, EndFrames.Message(Str(n, "body")), sig), name);
            else
                Assert.False(Verify(PhoneKey, EndFrames.Message(Str(n, "body")), sig), name);

            // And in both cases the body the desk rebuilds from the fields is not verified by it.
            var canonical = Verify(PhoneKey, EndFrames.Message(rebuilt), sig);
            Assert.Equal(Str(n, "name") == "keys-in-the-wrong-order", canonical);
        }
    }

    // ---- the shape of a request --------------------------------------------------------------

    [Fact]
    public void Every_shape_row_is_read_as_the_contract_says_and_a_bad_one_never_names_a_session()
    {
        foreach (var row in V.GetProperty("shapes").EnumerateArray())
        {
            var parsed = Parsed(Str(row, "frame"), "r1");
            if (row.GetProperty("valid").GetBoolean()) Assert.IsType<EndSessionRequest>(parsed);
            else Assert.Null(Assert.IsType<BadFrameRequest>(parsed).SessionId);
        }
    }

    // ---- caps --------------------------------------------------------------------------------

    [Fact]
    public void Every_caps_case_is_written_by_the_desk_and_end_session_sorts_first()
    {
        var frames = V.GetProperty("caps").GetProperty("cases").EnumerateArray().ToDictionary(c => Str(c, "name"), c => Str(c, "frame"));
        Assert.Equal(frames["every-name-with-end-session"],
            BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true, profileGen: true, endSession: true));
        Assert.Equal(frames["end-session-alone"], BrowseFrames.CapsFrame(EndFrames.Cap));
        Assert.Equal(frames["a-desk-without-the-build"],
            BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true, profileGen: true));
        Assert.Equal(frames["nothing"], BrowseFrames.CapsFrame());

        var offered = JsonDocument.Parse(RelayService.CapsFrame()).RootElement.GetProperty("caps").EnumerateArray().Select(n => n.GetString()).ToList();
        Assert.Equal(EndFrames.Cap, offered[0]);
    }

    [Fact]
    public void The_contracts_limits_and_sentences_are_the_constants_the_desk_uses()
    {
        var l = V.GetProperty("desk").GetProperty("model").GetProperty("sentences");
        Assert.Equal(Str(l, "end_failed"), EndFrames.EndFailedSentence);
        Assert.Equal(Str(l, "not_endable_paperclip"), EndFrames.NotAProcessWhy);
        Assert.Equal(200, EndFrames.MaxReason);
        Assert.Equal(300, EndFrames.FarFutureSeconds);
        Assert.Equal(128, EndFrames.MaxSessionIdLength);
        Assert.Equal("orbweaver-end-v1", EndFrames.Domain);
        Assert.Equal("ended", EndFrames.Ok);
    }

    // ---- the desk ----------------------------------------------------------------------------

    private static string ReplyName(string expect) => expect;

    [Fact]
    public async Task Every_desk_case_sends_the_contracts_reply_and_ends_only_what_the_contract_says()
    {
        var replies = V.GetProperty("replies").EnumerateArray().ToDictionary(r => Str(r, "name"));
        var model = V.GetProperty("desk").GetProperty("model");
        var cases = V.GetProperty("desk").GetProperty("cases").EnumerateArray().ToList();
        Assert.NotEmpty(cases);

        foreach (var c in cases)
        {
            var name = Str(c, "name");
            var expect = Str(c, "expect");
            var reply = replies[ReplyName(expect)];
            var d = new Desk(model);

            await d.Remote.HandleAsync(Phone, PhoneKey, Parsed(Str(c, "frame"), Str(reply, "ref")));

            var sent = Assert.Single(d.Sent.Replies);
            var got = JsonDocument.Parse(sent.Plain).RootElement;
            var want = JsonDocument.Parse(Str(reply, "frame")).RootElement;

            // The reply's bytes are the contract's, with the ref this request carried (it is the request's id) and
            // the session it named; the sentence of a refusal the model desk made up is checked for presence only.
            Assert.Equal(expect == "ended" ? "ok" : "err", Str(got, "t"));
            Assert.Equal(Str(reply, "ref"), Str(got, "ref"));
            Assert.Equal(expect == "ended" ? "ended" : expect, Str(got, "code"));
            Assert.Equal(want.TryGetProperty("session_id", out _), got.TryGetProperty("session_id", out _));
            Assert.Equal(want.TryGetProperty("why", out _), got.TryGetProperty("why", out _));
            // And its bytes are the desk's own builders' for those fields, which the vectors' reply frames pin.
            Assert.Equal(expect == "ended"
                ? RelayReplies.Ok(Str(got, "ref"), "ended", Str(got, "session_id"))
                : RelayReplies.Err(Str(got, "ref"), expect, Opt(got, "session_id"), Opt(got, "why")), sent.Plain);
            if (name == "a-paperclip-row") Assert.Equal(Str(reply, "frame"), sent.Plain);

            // The reply travels under the session's ck when it names one, else empty (null here).
            Assert.Equal(Opt(got, "session_id"), sent.Session);

            // Only a good end ends anything, and exactly the one session it named.
            Assert.Equal(expect == "ended" ? 1 : 0, d.Ended.Count);
            if (expect == "ended") Assert.Equal(Str(JsonDocument.Parse(Str(c, "frame")).RootElement, "session_id"), d.Ended.Single());
        }
    }

    // ---- the sealed boxes --------------------------------------------------------------------

    private static readonly byte[] Key = Convert.FromHexString(Str(In, "session_key_epoch0"));
    private static readonly byte[] CkKey = Convert.FromHexString(Str(In, "ck_key"));

    [Fact]
    public void Every_sealed_box_opens_and_is_written_again_by_the_desk_under_the_ck_the_contract_names()
    {
        var desk = Str(In, "desktop_id");
        var sealedBlock = V.GetProperty("sealed");
        foreach (var box in sealedBlock.GetProperty("boxes").EnumerateArray())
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
            var expectedCk = t switch
            {
                "caps" => Ck(CkKey, "caps"),
                "end_session" => "",
                _ => Opt(p, "session_id") is { } sid ? Ck(CkKey, sid) : "",
            };
            Assert.True(expectedCk == Str(box, "ck"), name);

            if (t == "end_session") Assert.IsType<EndSessionRequest>(RelayRequests.Parse(p, "r1"));
            else if (t == "ok") Assert.Equal(plaintext, RelayReplies.Ok(Str(p, "ref"), Str(p, "code"), Str(p, "session_id")));
            else if (t == "err") Assert.Equal(plaintext, RelayReplies.Err(Str(p, "ref"), Str(p, "code"), Opt(p, "session_id"), Opt(p, "why")));
            else if (t == "caps")
                Assert.Equal(plaintext, BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true, profileGen: true, endSession: true));
        }
    }

    // The relay is blind: every planted string is in a sealed plaintext and in none of the fields it reads.
    [Fact]
    public void The_relay_reads_none_of_the_planted_strings_in_any_envelope_field()
    {
        var planted = V.GetProperty("sealed").GetProperty("planted").EnumerateArray().Select(p => p.GetString()!).ToList();
        var boxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToList();
        foreach (var s in planted)
        {
            Assert.Contains(boxes, b => Str(b, "plaintext").Contains(s, StringComparison.Ordinal));
            foreach (var b in boxes)
                foreach (var field in new[] { "from", "to", "class", "push", "ck", "id", "nonce", "aad" })
                {
                    var seen = b.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                    Assert.DoesNotContain(s, seen, StringComparison.Ordinal);
                }
        }
    }
}
