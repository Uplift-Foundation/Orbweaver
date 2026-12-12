using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-437: the arms of the phone's End handler the contract's vectors do not reach (a second phone racing the
/// first, a core that throws or answers a code the contract does not have, a desk with no End core, a long or
/// control-laden sentence, a Muse row) and the log's promise that it never carries a session, a folder, a nonce or
/// a sentence. Requests are signed with a real generated phone key; every refusal proves nothing was ended, and
/// every positive has its negative beside it.
/// </summary>
public class RelayEndHandlerTests
{
    private const string Phone = "ph_a1b2c3d4e5f60718";
    private const string Other = "ph_0b1c2d3e4f5a6978";
    private const string Sid = "0f6c4f2a-9b1d-4e2a-8c3f-5d7e9a1b2c3d";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1795000000);
    private static readonly RelayCrypto.KeyPair Key = RelayCrypto.GenerateKeyPair();

    private sealed class Sent : IRemoteSender
    {
        public readonly List<(string Phone, string? Session, string Plain)> Replies = [];
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add((phoneId, sessionId, plaintext)); }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => false;
        public void Run(string phoneId, string sessionId, string plaintext) { }
    }

    private sealed class Desk
    {
        public readonly Sent Sent = new();
        public readonly List<string> Log = [];
        public readonly List<string> Asked = [];
        public RelayRemote Remote = null!;
        public Func<string, Task<EndReport>>? Core;

        public Desk(Func<string, Task<EndReport>>? core = null, bool withCore = true, SessionSource row = SessionSource.ClaudeCode)
        {
            Core = core ?? (_ => Task.FromResult(new EndReport(EndFrames.Ok)));
            Remote = new RelayRemote(new RelayRemote.Seams(
                () => Now,
                _ => Task.CompletedTask,
                _ => new TranscriptWatcher.Seams(() => null, _ => null, _ => null),
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null),
                    (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/zsh", (_, _) => (null, null), _ => null),
                Log.Add)
            {
                End = withCore ? sid => { lock (Asked) Asked.Add(sid); return Core!(sid); } : null,
            }, Sent, new NonceWindow());
            Remote.OnStatuses([(Sid, new SessionStatus { Source = row, State = "idle", Cwd = "/secret/folder", SessionPid = 9 })]);
        }

        public Task End(string phone, string reference, string sid = Sid, string? nonce = null, long? expires = null) =>
            Remote.HandleAsync(phone, Key.Public, Signed(reference, sid, nonce ?? "nonce-" + reference, expires ?? Now.ToUnixTimeSeconds() + 120));

        public JsonElement Last => JsonDocument.Parse(Sent.Replies[^1].Plain).RootElement;
    }

    private static EndSessionRequest Signed(string reference, string sid, string nonce, long expires)
    {
        var body = EndFrames.Body(sid, nonce, expires);
        return new EndSessionRequest(reference, sid, nonce, expires, RelayCrypto.Sign(Key, EndFrames.Message(body)));
    }

    private static string Code(Desk d) => d.Last.GetProperty("code").GetString()!;

    // ---- the positive, and each check's negative -------------------------------------------------

    [Fact]
    public async Task A_good_end_asks_the_core_once_and_says_ended_under_the_sessions_ck()
    {
        var d = new Desk();
        await d.End(Phone, "r1");

        Assert.Equal([Sid], d.Asked);
        var (phone, session, plain) = Assert.Single(d.Sent.Replies);
        Assert.Equal(Phone, phone);
        Assert.Equal(Sid, session);
        Assert.Equal(RelayReplies.Ok("r1", "ended", Sid), plain);
    }

    [Fact]
    public async Task A_replayed_nonce_is_refused_and_the_core_is_not_asked_twice()
    {
        var d = new Desk();
        await d.End(Phone, "r1", nonce: "same");
        await d.End(Phone, "r2", nonce: "same");

        Assert.Single(d.Asked);
        Assert.Equal("replayed", Code(d));
        Assert.Null(d.Sent.Replies[^1].Session);
    }

    // Another phone's nonce window is its own: the same nonce from a second phone is a fresh request.
    [Fact]
    public async Task A_nonce_a_different_phone_used_is_not_replayed()
    {
        var d = new Desk();
        await d.End(Phone, "r1", nonce: "same");
        await d.End(Other, "r2", nonce: "same");

        Assert.Equal(2, d.Asked.Count);
        Assert.Equal("ended", Code(d));
    }

    [Fact]
    public async Task An_expired_request_does_not_spend_its_nonce()
    {
        var d = new Desk();
        await d.End(Phone, "r1", nonce: "n", expires: Now.ToUnixTimeSeconds());
        Assert.Equal("expired", Code(d));

        // The control: the nonce is still free, so a request carrying it with a good expiry goes through.
        await d.End(Phone, "r2", nonce: "n");
        Assert.Equal("ended", Code(d));
    }

    [Fact]
    public async Task A_forged_signature_never_spends_a_nonce_or_asks_the_core()
    {
        var d = new Desk();
        var forged = Signed("r1", Sid, "n", Now.ToUnixTimeSeconds() + 120) with { SessionId = "other-session" };
        await d.Remote.HandleAsync(Phone, Key.Public, forged);

        Assert.Equal("bad_signature", Code(d));
        Assert.Empty(d.Asked);

        await d.End(Phone, "r2", nonce: "n");
        Assert.Equal("ended", Code(d));
    }

    // ---- which rows are ended --------------------------------------------------------------------

    [Fact]
    public async Task A_muse_row_is_not_a_process_and_is_never_handed_to_the_core()
    {
        var d = new Desk(row: SessionSource.Muse);
        await d.End(Phone, "r1");

        Assert.Equal("not_endable", Code(d));
        Assert.Equal(EndFrames.NotAProcessWhy, d.Last.GetProperty("why").GetString());
        Assert.Empty(d.Asked);
    }

    [Fact]
    public async Task A_desk_with_no_end_core_answers_not_endable_and_ends_nothing()
    {
        var d = new Desk(withCore: false);
        await d.End(Phone, "r1");

        Assert.Equal("not_endable", Code(d));
        Assert.Empty(d.Asked);
    }

    // ---- what the core says ----------------------------------------------------------------------

    [Fact]
    public async Task A_core_that_throws_is_end_failed_with_the_fixed_sentence_and_the_next_end_is_a_new_one()
    {
        var calls = 0;
        var d = new Desk(_ => ++calls == 1 ? throw new InvalidOperationException("boom: /secret/folder") : Task.FromResult(new EndReport(EndFrames.Ok)));

        await d.End(Phone, "r1");
        Assert.Equal("end_failed", Code(d));
        Assert.Equal(EndFrames.EndFailedSentence, d.Last.GetProperty("why").GetString());

        // The in-flight entry was removed: ending again asks the core again, and succeeds.
        await d.End(Phone, "r2");
        Assert.Equal("ended", Code(d));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_code_the_contract_does_not_have_is_end_failed_never_put_on_the_wire()
    {
        var d = new Desk(_ => Task.FromResult(new EndReport("something_invented", "a sentence")));
        await d.End(Phone, "r1");

        Assert.Equal("end_failed", Code(d));
    }

    [Theory]
    [InlineData("not_endable")]
    [InlineData("hosting_daemon")]
    [InlineData("end_failed")]
    public async Task A_refusal_the_core_gave_no_sentence_for_still_carries_one(string code)
    {
        var d = new Desk(_ => Task.FromResult(new EndReport(code)));
        await d.End(Phone, "r1");

        Assert.Equal(code, Code(d));
        Assert.False(string.IsNullOrWhiteSpace(d.Last.GetProperty("why").GetString()));
    }

    [Fact]
    public async Task The_cores_unknown_session_is_passed_through_without_a_sentence()
    {
        var d = new Desk(_ => Task.FromResult(new EndReport("unknown_session", "ignored")));
        await d.End(Phone, "r1");

        Assert.Equal("unknown_session", Code(d));
        Assert.False(d.Last.TryGetProperty("why", out _));
    }

    [Fact]
    public async Task A_long_sentence_is_cut_to_the_contracts_limit_and_control_characters_become_spaces()
    {
        var d = new Desk(_ => Task.FromResult(new EndReport("hosting_daemon", "line one\nline two\t" + new string('x', 400))));
        await d.End(Phone, "r1");

        var why = d.Last.GetProperty("why").GetString()!;
        Assert.True(why.Length <= EndFrames.MaxReason);
        Assert.StartsWith("line one line two ", why);
    }

    // ---- two phones, one session -----------------------------------------------------------------

    [Fact]
    public async Task Two_phones_ending_one_session_together_end_it_once_and_both_get_the_one_outcome()
    {
        var release = new TaskCompletionSource<EndReport>();
        var d = new Desk(_ => release.Task);

        var first = d.End(Phone, "r1");
        while (d.Asked.Count == 0) await Task.Yield();
        var second = d.End(Other, "r2");
        // The second joined the first's end rather than asking the core again; the log says when it has.
        while (!d.Log.Any(l => l == "end r2 joined")) await Task.Yield();
        release.SetResult(new EndReport("hosting_daemon", "Ending it would end 2 background jobs."));
        await Task.WhenAll(first, second);

        Assert.Single(d.Asked);
        Assert.Equal(2, d.Sent.Replies.Count);
        Assert.All(d.Sent.Replies, r => Assert.Contains("hosting_daemon", r.Plain));
        Assert.Contains(d.Sent.Replies, r => r.Phone == Phone && r.Plain.Contains("\"ref\":\"r1\""));
        Assert.Contains(d.Sent.Replies, r => r.Phone == Other && r.Plain.Contains("\"ref\":\"r2\""));
    }

    // ---- the log ---------------------------------------------------------------------------------

    [Fact]
    public async Task The_log_carries_the_ref_and_the_code_and_nothing_a_person_wrote()
    {
        var d = new Desk(_ => Task.FromResult(new EndReport("hosting_daemon", "A sentence naming /secret/folder")));
        await d.End(Phone, "r1", nonce: "secret-nonce");
        await d.End(Phone, "r2");   // a second, ended one: the same core answers hosting_daemon again

        var log = string.Join("\n", d.Log);
        Assert.Contains("err r1 hosting_daemon", log);
        Assert.DoesNotContain("secret", log);
        Assert.DoesNotContain(Sid, log);
        Assert.DoesNotContain("sentence", log);

        var ok = new Desk();
        await ok.End(Phone, "r3");
        Assert.Contains("ok r3 ended", string.Join("\n", ok.Log));
        Assert.DoesNotContain(Sid, string.Join("\n", ok.Log));
    }

    [Fact]
    public async Task A_core_that_throws_logs_the_exception_type_never_its_message()
    {
        var d = new Desk(_ => throw new InvalidOperationException("boom: /secret/folder"));
        await d.End(Phone, "r1");

        var log = string.Join("\n", d.Log);
        Assert.Contains("end-threw InvalidOperationException", log);
        Assert.DoesNotContain("secret", log);
    }

    [Fact]
    public void The_end_cores_outcome_becomes_the_contracts_report_sentence_and_all()
    {
        Assert.Equal(new EndReport("ended"), RelayRemote.ReportOf(new SessionEnder.EndOutcome("ended", null, 2)));
        Assert.Equal(new EndReport("hosting_daemon", "It hosts jobs."),
            RelayRemote.ReportOf(new SessionEnder.EndOutcome("hosting_daemon", "It hosts jobs.", 0)));
    }

    // ---- relay-probe's end verb: the bytes it sends are the desk's own gate's ----------------------

    [Fact]
    public async Task The_probes_end_frame_is_accepted_by_the_desk_and_its_bad_sig_twin_is_refused_with_nothing_ended()
    {
        var d = new Desk();
        var good = RelayRequests.Parse(JsonDocument.Parse(PhoneEndFrame.Build(Key, Sid, now: Now)).RootElement, "r1")!;
        await d.Remote.HandleAsync(Phone, Key.Public, good);
        Assert.Equal("ended", Code(d));
        Assert.Equal([Sid], d.Asked);

        var bad = RelayRequests.Parse(JsonDocument.Parse(PhoneEndFrame.Build(Key, Sid, badSig: true, now: Now)).RootElement, "r2")!;
        await d.Remote.HandleAsync(Phone, Key.Public, bad);
        Assert.Equal("bad_signature", Code(d));
        Assert.Single(d.Asked);   // the control: still only the first
    }

    [Fact]
    public void The_probes_frame_expires_a_couple_of_minutes_out_and_names_the_session()
    {
        var frame = JsonDocument.Parse(PhoneEndFrame.Build(Key, Sid, now: Now)).RootElement;
        Assert.Equal("end_session", frame.GetProperty("t").GetString());
        Assert.Equal(Sid, frame.GetProperty("session_id").GetString());
        Assert.Equal(Now.ToUnixTimeSeconds() + 120, frame.GetProperty("expires_at").GetInt64());
    }

    // ---- the pure parts --------------------------------------------------------------------------

    [Theory]
    [InlineData("a", true)]
    [InlineData("0f6c4f2a-9b1d-4e2a-8c3f-5d7e9a1b2c3d", true)]
    [InlineData("pc-7e41", true)]
    [InlineData("", false)]
    [InlineData("has a space", false)]
    [InlineData("../etc", false)]
    [InlineData("under_score", false)]
    public void A_session_id_is_one_to_128_of_letters_digits_and_hyphens(string id, bool ok) =>
        Assert.Equal(ok, EndFrames.SessionIdOk(id));

    [Fact]
    public void The_longest_id_is_accepted_and_one_more_is_not()
    {
        Assert.True(EndFrames.SessionIdOk(new string('a', 128)));
        Assert.False(EndFrames.SessionIdOk(new string('a', 129)));
    }

    [Theory]
    [InlineData("ended", "ended")]
    [InlineData("unknown_session", "unknown_session")]
    [InlineData("not_endable", "not_endable")]
    [InlineData("hosting_daemon", "hosting_daemon")]
    [InlineData("end_failed", "end_failed")]
    [InlineData("link_lost", "end_failed")]
    [InlineData("", "end_failed")]
    public void Only_the_contracts_codes_survive_the_core(string code, string expected) =>
        Assert.Equal(expected, EndFrames.CodeFor(code));
}
