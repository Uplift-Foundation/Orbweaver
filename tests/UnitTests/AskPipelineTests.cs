using System.Security.Cryptography;
using System.Text.Json;
using Orbweaver.UnitTests;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

// CB-560: a session with a hook request open is minted and answered through the store, with no
// capture and no key press; one without keeps today's path. Every outcome is asserted on what
// reached the fake store, the fake pane and the fake relay.
public class AskPipelineTests
{
    private const string PhoneId = "ph_a1b2c3d4e5f60718";
    private static readonly KeyPair Phone = KeyPairFromPrivate(SHA256.HashData("ask-pipeline-phone"u8.ToArray()));

    private sealed class Sender : IPromptSender
    {
        public readonly List<(string Rid, string Sid, string Prompt, string? Push)> Prompts = new();
        public readonly List<(string Rid, string Sid, string By)> Resolved = new();
        public readonly List<(string Phone, string Rid, string Code)> Refusals = new();
        public readonly List<string> QuietPrompts = new(), QuietResolved = new();
        bool IPromptSender.Prompt(string r, string s, string p, string? push) { Prompts.Add((r, s, p, push)); return true; }
        bool IPromptSender.PromptQuiet(string r, string s, string p) { QuietPrompts.Add(r); Prompts.Add((r, s, p, null)); return true; }
        void IPromptSender.Resolved(string r, string s, string by, string? push) => Resolved.Add((r, s, by));
        void IPromptSender.ResolvedQuiet(string r, string s, string by) { QuietResolved.Add(r); Resolved.Add((r, s, by)); }
        void IPromptSender.Refusal(string ph, string r, string s, string code) => Refusals.Add((ph, r, code));
        public readonly List<string> Whys = new();
        void IPromptSender.RefusalWhy(string ph, string r, string s, string code, string why) { Refusals.Add((ph, r, code)); Whys.Add(why); }
        bool IPromptSender.PromptTo(string ph, string r, string s, string p) => true;
    }

    private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1797372478);
    private readonly InMemoryAskRequests _asks = new();
    private readonly Sender _sent = new();
    private readonly List<string> _log = new();
    private readonly List<string> _keys = new();
    private int _captures;
    private readonly PromptPipeline _p;

    public AskPipelineTests() { _p = Make(_asks); }

    private PromptPipeline Make(IAskRequests? asks) => new(new PromptPipeline.Seams(
        _ => { _captures++; return Task.FromResult<string?>(null); },
        (_, k) => { _keys.Add(k); return Task.FromResult(true); },
        (_, t) => { _keys.Add("typed:" + t); return Task.FromResult(true); },
        () => _now, _ => Task.CompletedTask, _log.Add, Asks: asks), _sent, "Test Mac");

    private static SessionStatus Status(string state = "idle", string title = "orbweaver") => new() { State = state, Title = title, Source = SessionSource.ClaudeCode };
    private static (string, SessionStatus)[] Snap(string state = "idle", string sid = "s1") => [(sid, Status(state))];

    private static AskRequest Question(string id = "r1", string session = "s1", int step = 0, bool multi = false, string title = "Which colour?")
    {
        var options = new List<ChatPromptOption> { new("1", "Red"), new("2", "Blue") };
        string? free = null;
        if (!multi) { free = "3"; options.Add(new ChatPromptOption("3", "Type something.", FreeText: true)); }
        var prompt = new ChatPrompt(title, options);
        var form = new AskForm(prompt, [new AskTab("Colour", AskTabState.Open)], 0, free, null, multi, new List<string>(), HasSubmitRow: multi);
        return new AskRequest(id, session, "AskUserQuestion", AskRequest.QuestionKind, form, prompt, [title, "• Red", "• Blue"], $"hash-{id}-{step}", null);
    }

    private static AskRequest Approval(string id = "a1", string session = "s1", string? plan = null)
    {
        var options = new List<ChatPromptOption>
        {
            new("1", "Yes"), new("2", "Yes, and don't ask again for ls (saved to this session)"), new("3", "No"),
            new("4", "No, and tell Claude what to do differently"),
        };
        var prompt = new ChatPrompt(plan is null ? "Allow Bash?" : AskPrompts.PlanTitle, options, PlanApproval: plan is not null, Plan: plan);
        return new AskRequest(id, session, plan is null ? "Bash" : "ExitPlanMode", AskRequest.PermissionKind, null, prompt,
            ["Bash", "command: rm -rf build", "description: Remove the build folder"], $"hash-{id}", plan);
    }

    private PhoneAnswer AnswerTo(int prompt = -1, string action = "approve", string scope = "", string note = "", string? nonce = null, string? hash = null)
    {
        var p = JsonDocument.Parse(_sent.Prompts[prompt < 0 ? _sent.Prompts.Count - 1 : prompt].Prompt).RootElement;
        var rid = p.GetProperty("request_id").GetString()!;
        var sid = p.GetProperty("session_id").GetString()!;
        var exp = p.GetProperty("expires_at").GetInt64();
        nonce ??= Base64Url(RandomNumberGenerator.GetBytes(16));
        var sig = Base64Url(Sign(Phone, AnswerSigning.Message(AnswerSigning.Body(rid, sid, action, scope, nonce, exp))));
        return new PhoneAnswer(rid, sid, action, scope, note, nonce, exp, hash ?? p.GetProperty("screen_hash").GetString()!, sig);
    }

    private Task Send(PhoneAnswer a, PromptPipeline? p = null) => (p ?? _p).OnAnswerAsync(PhoneId, Phone.Public, a);

    private JsonElement Wire(int i = -1) => JsonDocument.Parse(_sent.Prompts[i < 0 ? _sent.Prompts.Count - 1 : i].Prompt).RootElement;

    // ---- minting ------------------------------------------------------------------

    [Fact]
    public async Task An_open_question_is_minted_with_no_capture_even_when_the_session_says_idle()
    {
        _asks.Open(Question());
        await _p.OnScannedAsync(Snap("idle"));
        var (rid, sid, _, push) = Assert.Single(_sent.Prompts);
        var j = Wire();
        Assert.Equal(("question", "s1", "", "hash-r1-0"), (j.GetProperty("kind").GetString(), sid, j.GetProperty("tool").GetString(), j.GetProperty("screen_hash").GetString()));
        Assert.Equal(new[] { "1", "2" }, j.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("key").GetString()));   // never the typed row
        Assert.Equal(_now.ToUnixTimeSeconds() + 1800, j.GetProperty("expires_at").GetInt64());
        Assert.True(j.GetProperty("text").GetBoolean());
        Assert.False(j.TryGetProperty("multi", out _));
        Assert.Equal("Asks a question", JsonDocument.Parse(push!).RootElement.GetProperty("summary").GetString());
        Assert.Contains($"prompt {rid} hash-r1-0 ask", _log[0]);
        Assert.Equal(0, _captures);
        Assert.Equal(rid, _p.ActivityFor("s1")!.RequestId);
        Assert.Equal("Which colour?", _p.ActivityFor("s1")!.Command);
        Assert.Equal("r1", _p.PendingFor("s1")!.AskId);
    }

    [Fact]
    public async Task A_multi_select_question_goes_out_as_multi_with_its_boxes()
    {
        _asks.Open(Question(multi: true));
        await _p.OnScannedAsync(Snap());
        var j = Wire();
        Assert.True(j.GetProperty("multi").GetBoolean());
        Assert.False(j.TryGetProperty("text", out _));
        Assert.Equal(new[] { "1", "2" }, _p.PendingFor("s1")!.Keys);
    }

    // CB-568: a request with nothing to answer goes out with no options, the shape a first-run
    // dialog already has, which the phone draws as "Open on desk" with no buttons. An answer to
    // it, from whatever sent one, presses nothing and grants nothing.
    [Fact]
    public async Task A_request_with_no_options_goes_out_with_none_and_takes_no_answer()
    {
        _asks.Open(new AskRequest("tm-wait-s1", "s1", "", AskRequest.PermissionKind, null, new ChatPrompt("A teammate is waiting", []),
            ["A teammate is waiting", "May be: tina"], "hash-w", null) { KeyOnly = true, TerminalOnly = true });
        await _p.OnScannedAsync(Snap());
        var j = Wire();
        Assert.Equal(("permission", "", 0), (j.GetProperty("kind").GetString(), j.GetProperty("tool").GetString(), j.GetProperty("options").GetArrayLength()));
        Assert.Equal("A teammate is waiting\nMay be: tina", j.GetProperty("preview").GetString());
        Assert.Equal("Needs an answer", JsonDocument.Parse(_sent.Prompts[0].Push!).RootElement.GetProperty("summary").GetString());
        Assert.Equal("", _p.ActivityFor("s1")!.Command);

        foreach (var action in new[] { "approve", "deny" }) await Send(AnswerTo(action: action));
        Assert.Equal([AnswerGate.ForbiddenOption, AnswerGate.ForbiddenOption], _sent.Refusals.Select(r => r.Code));
        Assert.Empty(_asks.Answered);
        Assert.Empty(_keys);
        Assert.Equal(0, _captures);
        Assert.Single(_sent.Prompts);
    }

    [Fact]
    public async Task An_approval_goes_out_as_a_permission_with_the_tool_and_its_whole_input_and_all_four_kinds()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        var j = Wire();
        Assert.Equal(("permission", "Bash"), (j.GetProperty("kind").GetString(), j.GetProperty("tool").GetString()));
        Assert.Equal("Bash\ncommand: rm -rf build\ndescription: Remove the build folder", j.GetProperty("preview").GetString());
        Assert.Equal(new[] { "approve", "always", "deny", "tell" }, j.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
        Assert.Equal("Yes, and don't ask again for ls (saved to this session)", j.GetProperty("options")[1].GetProperty("scope").GetString());
        Assert.Equal("Wants to run a command", JsonDocument.Parse(_sent.Prompts[0].Push!).RootElement.GetProperty("summary").GetString());
        Assert.Equal("rm -rf build", _p.ActivityFor("s1")!.Command);
        Assert.Null(_p.PendingFor("s1")!.Keys);
        Assert.Equal(0, _captures);
    }

    [Fact]
    public async Task A_dont_ask_again_the_phone_would_have_to_cut_is_left_out_and_cannot_be_answered()
    {
        var longLabel = "Yes, and don't ask again for " + new string('c', 200) + " in this project, from now on";
        var req = Approval();
        req = req with { Prompt = req.Prompt with { Options = [new("1", "Yes"), new("2", longLabel), new("3", "No"), new("4", "No, and tell Claude what to do differently", FreeText: true)] } };
        _asks.Open(req);
        await _p.OnScannedAsync(Snap());
        Assert.Equal(new[] { "approve", "deny", "tell" }, Wire().GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
        Assert.DoesNotContain(longLabel, _sent.Prompts[0].Prompt);
        Assert.Contains(_log, l => l.StartsWith("ask-option-left-out"));
        // A hand-made answer that names the omitted option's whole label as its scope is refused.
        await Send(AnswerTo(action: "always", scope: longLabel));
        Assert.Empty(_asks.Answered);
        Assert.Equal(AnswerGate.ForbiddenOption, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task A_plan_approval_names_no_tool_and_shows_the_plan_after_its_question()
    {
        _asks.Open(Approval(plan: "Step one\nStep two"));
        await _p.OnScannedAsync(Snap());
        var j = Wire();
        Assert.Equal("", j.GetProperty("tool").GetString());
        Assert.Equal(AskPrompts.PlanTitle + "\n\nStep one\nStep two", j.GetProperty("preview").GetString());
    }

    [Fact]
    public async Task A_session_that_cannot_press_keys_is_answerable_because_nothing_is_pressed()
    {
        var p = new PromptPipeline(new PromptPipeline.Seams(_ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(false), (_, _) => Task.FromResult(false),
            () => _now, _ => Task.CompletedTask, _log.Add, CanPress: _ => false, Asks: _asks), _sent, "Test Mac");
        _asks.Open(Approval());
        await p.OnScannedAsync(Snap());
        Assert.DoesNotContain(" desk-only", _log[0]);
        await Send(AnswerTo(), p);
        Assert.Single(_asks.Answered);
    }

    [Fact]
    public async Task A_session_with_no_request_open_keeps_todays_path_and_reads_the_screen()
    {
        await _p.OnScannedAsync(Snap("waiting"));
        Assert.Equal(1, _captures);
        Assert.Empty(_sent.Prompts);
        Assert.Contains(_log, l => l.StartsWith("no-prompt"));
    }

    [Fact]
    public async Task A_pipeline_with_no_store_never_asks_one()
    {
        var p = Make(null);
        await p.OnScannedAsync(Snap("waiting"));
        Assert.Equal(1, _captures);
    }

    [Fact]
    public async Task A_request_opening_between_scans_is_minted_at_once_once_the_session_is_known()
    {
        await _p.OnScannedAsync(Snap());
        _asks.Open(Question());
        Assert.Single(_sent.Prompts);
        Assert.Equal(0, _captures);
    }

    [Fact]
    public async Task A_request_for_a_session_no_scan_has_seen_is_minted_by_the_next_scan()
    {
        _asks.Open(Question(session: "late"));
        Assert.Empty(_sent.Prompts);
        await _p.OnScannedAsync(Snap(sid: "late"));
        Assert.Single(_sent.Prompts);
    }

    [Fact]
    public async Task Two_sessions_asking_at_once_each_get_their_own_prompt_and_answer()
    {
        _asks.Open(Question("r1", "s1")); _asks.Open(Approval("a1", "s2"));
        await _p.OnScannedAsync([("s1", Status()), ("s2", Status())]);
        Assert.Equal(2, _sent.Prompts.Count);
        await Send(AnswerTo(1, "approve"));
        Assert.Equal(("a1", "1"), (_asks.Answered[0].RequestId, _asks.Answered[0].Answer.Key));
        Assert.NotNull(_p.PendingFor("s1"));
        Assert.Null(_p.PendingFor("s2"));
    }

    // ---- staying, replacing, settling ---------------------------------------------

    [Fact]
    public async Task The_same_request_at_the_same_step_is_not_sent_again_and_a_working_session_keeps_it()
    {
        _asks.Open(Question());
        await _p.OnScannedAsync(Snap("idle"));
        await _p.OnScannedAsync(Snap("working"));
        await _p.OnScannedAsync(Snap("waiting"));
        Assert.Single(_sent.Prompts);
        Assert.Empty(_sent.Resolved);
    }

    [Fact]
    public async Task A_request_closing_settles_its_prompt_for_every_phone_as_answered_at_the_desk()
    {
        _asks.Open(Question());
        await _p.OnScannedAsync(Snap());
        _asks.Close("r1");
        var (rid, _, by) = Assert.Single(_sent.Resolved);
        Assert.Equal(("desk", _sent.Prompts[0].Rid), (by, rid));
        Assert.Null(_p.PendingFor("s1"));
        await _p.OnScannedAsync(Snap());
        Assert.Single(_sent.Resolved);
    }

    [Fact]
    public async Task A_form_moving_a_step_replaces_the_old_card_with_the_new_one()
    {
        _asks.Open(Question(step: 0));
        await _p.OnScannedAsync(Snap());
        _asks.Step(Question(step: 1, title: "Which size?"));
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Equal("desk", Assert.Single(_sent.Resolved).By);
        Assert.Equal("hash-r1-1", Wire().GetProperty("screen_hash").GetString());
        Assert.Equal("hash-r1-1", _p.PendingFor("s1")!.ScreenHash);
    }

    [Fact]
    public async Task The_next_of_two_identical_questions_is_a_new_card_with_its_own_hash()
    {
        _asks.Open(Question("r1")); _asks.Open(Question("r2"));
        await _p.OnScannedAsync(Snap());
        Assert.Single(_sent.Prompts);
        var first = AnswerTo();
        _asks.Close("r1");
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Equal("hash-r2-0", Wire().GetProperty("screen_hash").GetString());
        // The answer signed for the first card cannot land on the second.
        await Send(first);
        Assert.Empty(_asks.Answered);
        Assert.Equal(AnswerGate.NotPending, _sent.Refusals.Last().Code);
    }

    [Fact]
    public async Task A_prompt_that_ran_out_of_time_while_its_request_stays_open_is_minted_again()
    {
        _asks.Open(Question());
        await _p.OnScannedAsync(Snap());
        _now = _now.AddSeconds(1801);
        await _p.OnScannedAsync(Snap());
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.NotEqual(_sent.Prompts[0].Rid, _sent.Prompts[1].Rid);
        Assert.Equal("hash-r1-0", Wire().GetProperty("screen_hash").GetString());
        // Quietly: no push on the new card, and the old one cleared without one, so a question
        // left overnight does not push the phone at every expiry.
        Assert.Null(_sent.Prompts[1].Push);
        Assert.Equal(new[] { _sent.Prompts[1].Rid }, _sent.QuietPrompts);
        Assert.Equal(new[] { _sent.Prompts[0].Rid }, _sent.QuietResolved);
        Assert.Contains(_log, l => l.Contains(" ask quiet"));
        // And it is answerable under its new id.
        await Send(AnswerTo(action: "option:1"));
        Assert.Single(_asks.Answered);
    }

    [Fact]
    public async Task A_session_that_goes_away_settles_its_prompt_gone()
    {
        _asks.Open(Question());
        await _p.OnScannedAsync(Snap());
        await _p.OnScannedAsync([]);
        Assert.Equal("gone", Assert.Single(_sent.Resolved).By);
    }

    [Fact]
    public async Task An_app_restart_with_a_question_open_mints_it_again_from_the_store()
    {
        _asks.Open(Question());
        await _p.OnScannedAsync(Snap());
        var restarted = Make(_asks);
        await restarted.OnScannedAsync(Snap());
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Equal(0, _captures);
    }

    [Fact]
    public async Task A_prompt_read_off_the_screen_gives_way_to_a_request_that_arrives_for_the_same_session()
    {
        var screen = PromptVectorsShim.FramesV3Screen;
        var p = new PromptPipeline(new PromptPipeline.Seams(_ => Task.FromResult<string?>(screen), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => _now, _ => Task.CompletedTask, _log.Add, Asks: _asks), _sent, "Test Mac");
        await p.OnScannedAsync(Snap("waiting"));
        Assert.Single(_sent.Prompts);
        _asks.Open(Approval());
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Equal("gone", Assert.Single(_sent.Resolved).By);
        Assert.Equal("a1", p.PendingFor("s1")!.AskId);
    }

    [Fact]
    public async Task A_failure_reading_the_store_on_a_change_is_logged_and_does_not_escape()
    {
        var p = Make(new Throwing());
        await p.OnScannedAsync(Snap());
        await p.OnAskChangedAsync("s1");
        Assert.Contains(_log, l => l.StartsWith("warning ask-changed-failed"));
    }

    private sealed class Throwing : IAskRequests
    {
        public AskRequest? OpenFor(string sessionId) => sessionId == "boom" ? throw new InvalidOperationException() : throw new InvalidOperationException();
        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => Array.Empty<AskRequest>();
        public void Withdraw(string requestId) { }
        public void Refresh() { }
        public bool JustLetGo(string sessionId) => false;
        public event Action<string>? Changed { add { } remove { } }
        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer) => throw new InvalidOperationException();
    }

    // ---- answering ----------------------------------------------------------------

    [Fact]
    public async Task Approve_answers_the_request_with_its_key_presses_nothing_and_resolves_for_the_phone()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "approve"));
        var (id, hash, answer) = Assert.Single(_asks.Answered);
        Assert.Equal(("a1", "hash-a1", "1"), (id, hash, answer.Key));
        Assert.Empty(_keys);
        Assert.Equal(0, _captures);
        Assert.Equal($"phone:{PhoneId}", Assert.Single(_sent.Resolved).By);
        Assert.Null(_p.PendingFor("s1"));
    }

    [Fact]
    public async Task Always_signs_the_whole_label_and_answers_the_dont_ask_again_option()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "always", scope: "Yes, and don't ask again for ls (saved to this session)"));
        Assert.Equal("2", Assert.Single(_asks.Answered).Answer.Key);
    }

    [Fact]
    public async Task An_always_whose_scope_is_not_the_one_offered_is_refused_and_nothing_is_answered()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "always", scope: "Yes, and don't ask again for rm (saved to this session)"));
        Assert.Empty(_asks.Answered);
        Assert.Equal(AnswerGate.ForbiddenOption, Assert.Single(_sent.Refusals).Code);
        Assert.NotNull(_p.PendingFor("s1"));
    }

    [Fact]
    public async Task Deny_and_tell_answer_their_options_and_tell_carries_the_note()
    {
        _asks.Open(Approval("a1")); _asks.Open(Approval("a2", "s2"));
        await _p.OnScannedAsync([("s1", Status()), ("s2", Status())]);
        await Send(AnswerTo(0, "deny"));
        await Send(AnswerTo(1, "tell", scope: AnswerSigning.TellScope("use a different name"), note: "use a different name"));
        Assert.Equal("3", _asks.Answered[0].Answer.Key);
        Assert.Equal(("4", "use a different name"), (_asks.Answered[1].Answer.Key, _asks.Answered[1].Answer.Note));
    }

    [Fact]
    public async Task A_question_option_is_answered_by_its_key_and_typed_text_by_text()
    {
        _asks.Open(Question("r1", "s1")); _asks.Open(Question("r2", "s2"));
        await _p.OnScannedAsync([("s1", Status()), ("s2", Status())]);
        await Send(AnswerTo(0, "option:2"));
        await Send(AnswerTo(1, "other", scope: AnswerSigning.TellScope("Green"), note: "Green"));
        Assert.Equal("2", _asks.Answered[0].Answer.Key);
        Assert.Equal("Green", _asks.Answered[1].Answer.Text);
        Assert.Empty(_keys);
    }

    [Fact]
    public async Task A_multi_select_is_answered_by_its_whole_selection()
    {
        _asks.Open(Question(multi: true));
        await _p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "options:1,2"));
        Assert.Equal(new[] { "1", "2" }, Assert.Single(_asks.Answered).Answer.Keys);
    }

    [Fact]
    public async Task A_question_does_not_take_a_key_it_did_not_offer()
    {
        _asks.Open(Question());
        await _p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "option:3"));   // the typed row's digit would answer nothing
        Assert.Empty(_asks.Answered);
        Assert.Equal(AnswerGate.ForbiddenOption, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task An_answer_for_a_step_the_store_moved_past_unheard_is_refused_stale_and_writes_nothing()
    {
        _asks.Open(Question(step: 0));
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo(action: "option:1");
        _asks.Step(Question(step: 1), notify: false);
        await Send(a);
        Assert.Empty(_asks.Answered);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Equal("r1", _p.PendingFor("s1")!.AskId);   // not answered: the change settles it
        Assert.False(_p.PendingFor("s1")!.Answered);
    }

    [Fact]
    public async Task An_answer_for_a_request_that_another_has_replaced_at_the_head_of_the_session_is_stale()
    {
        _asks.Open(Question("r1"));
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo(action: "option:1");
        // r1 closes and r2 opens without the pipeline hearing of either yet.
        _asks.Close("r1", notify: false);
        _asks.Open(Question("r2"), notify: false);
        await Send(a);
        Assert.Empty(_asks.Answered);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task An_answer_after_the_question_closed_is_not_pending_and_tells_the_phones_it_is_gone()
    {
        _asks.Open(Question());
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo(action: "option:1");
        _asks.Close("r1");
        await Send(a);
        Assert.Empty(_asks.Answered);
        Assert.Equal(AnswerGate.NotPending, _sent.Refusals.Last().Code);
        Assert.Contains(_sent.Resolved, r => r.By == "gone");
    }

    [Fact]
    public async Task An_answer_with_a_bad_signature_is_refused_before_the_store_is_asked()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo() with { Sig = Base64Url(new byte[64]) };
        await Send(a);
        Assert.Empty(_asks.Answered);
        Assert.Equal(AnswerGate.BadSignature, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task A_replayed_answer_is_refused_replayed()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        _asks.NextOutcome = AskOutcome.NoEffect;
        var a = AnswerTo();
        await Send(a);
        await Send(a);
        Assert.Equal(AnswerGate.Replayed, _sent.Refusals.Last().Code);
        Assert.Single(_asks.Answered);
    }

    [Fact]
    public async Task A_verdict_nobody_took_is_refused_stale_and_the_card_stays_for_a_retry()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        _asks.NextOutcome = AskOutcome.NoEffect;
        await Send(AnswerTo());
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_sent.Resolved);
        Assert.False(_p.PendingFor("s1")!.Answered);
        Assert.Contains(_log, l => l.StartsWith("press-no-effect"));
        _asks.NextOutcome = AskOutcome.Took;
        await Send(AnswerTo());
        Assert.Single(_sent.Resolved);
    }

    [Fact]
    public async Task A_refused_answer_from_the_store_is_forbidden_option()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        _asks.NextOutcome = AskOutcome.Refused;
        await Send(AnswerTo());
        Assert.Equal(AnswerGate.ForbiddenOption, Assert.Single(_sent.Refusals).Code);
        Assert.False(_p.PendingFor("s1")!.Answered);
    }

    [Fact]
    public async Task A_step_that_moves_on_the_answer_resolves_the_card_and_the_next_step_arrives_as_a_new_one()
    {
        _asks.Open(Question(step: 0));
        await _p.OnScannedAsync(Snap());
        _asks.NextOutcome = AskOutcome.Advanced;
        await Send(AnswerTo(action: "option:1"));
        Assert.Equal($"phone:{PhoneId}", Assert.Single(_sent.Resolved).By);
        _asks.Step(Question(step: 1, title: "Which size?"));
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Equal("hash-r1-1", Wire().GetProperty("screen_hash").GetString());
    }

    [Fact]
    public async Task A_store_that_reports_the_step_changed_under_an_answer_refuses_stale()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        _asks.NextOutcome = AskOutcome.Changed;
        await Send(AnswerTo());
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Contains(_log, l => l.StartsWith("settle-refused"));
        Assert.False(_p.PendingFor("s1")!.Answered);
    }

    [Fact]
    public async Task A_second_answer_racing_the_first_finds_it_settled()
    {
        _asks.Open(Approval());
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo(); var b = AnswerTo();
        await Send(a);
        await Send(b);
        Assert.Single(_asks.Answered);
        Assert.Equal(AnswerGate.NotPending, _sent.Refusals.Last().Code);
    }

    [Fact]
    public void The_activity_line_of_an_approval_is_its_first_input_value()
    {
        Assert.Equal("rm -rf build", PromptPipeline.AskCommand(Approval()));
        Assert.Equal("", PromptPipeline.AskCommand(Approval() with { Preview = ["Bash"] }));
        Assert.Equal("just a line", PromptPipeline.AskCommand(Approval() with { Preview = ["Bash", "just a line"] }));
    }

    // ---- the gate -----------------------------------------------------------------

    private static readonly NonceWindow Nonces = new();

    private static PendingPrompt Pending(string hash = "hash-a1", string kind = "permission", bool multi = false, bool text = false, IReadOnlyList<string>? keys = null) =>
        new("rid", "s1", kind, hash, 2_000_000_000, false, keys, multi, text, false, "a1");

    private PhoneAnswer Signed(string action = "approve", string scope = "", string note = "", string hash = "hash-a1", long expires = 2_000_000_000, string? nonce = null)
    {
        nonce ??= Base64Url(RandomNumberGenerator.GetBytes(16));
        return new PhoneAnswer("rid", "s1", action, scope, note, nonce, expires, hash,
            Base64Url(Sign(Phone, AnswerSigning.Message(AnswerSigning.Body("rid", "s1", action, scope, nonce, expires)))));
    }

    private AnswerGate.Decision Gate(PendingPrompt? pending, PhoneAnswer answer, AskRequest? current) =>
        AnswerGate.DecideAsk(pending, answer, current, PhoneId, Phone.Public, _now, new NonceWindow());

    [Fact]
    public void The_gate_runs_rules_1_to_5_and_then_asks_whether_the_request_is_still_at_that_step()
    {
        var req = Approval();
        Assert.Equal((8, (string?)null), (Gate(Pending(), Signed(), req).Rule, Gate(Pending(), Signed(), req).Code));
        Assert.Equal(AnswerGate.BadSignature, Gate(Pending(), Signed() with { Sig = Base64Url(new byte[64]) }, req).Code);
        Assert.Equal(AnswerGate.NotPending, Gate(null, Signed(), req).Code);
        Assert.Equal(AnswerGate.Expired, AnswerGate.DecideAsk(Pending(), Signed(expires: 1), req, PhoneId, Phone.Public, _now, new NonceWindow()).Code);
        Assert.Equal(AnswerGate.StalePrompt, Gate(Pending(), Signed(hash: "other"), req).Code);
        var stale = Gate(Pending("hash-old"), Signed(hash: "hash-old"), req);
        Assert.Equal((6, AnswerGate.StalePrompt), (stale.Rule, stale.Code));
        var gone = Gate(Pending(), Signed(), null);
        Assert.Equal((6, AnswerGate.StalePrompt), (gone.Rule, gone.Code));
    }

    [Fact]
    public void The_gate_refuses_a_nonce_seen_before()
    {
        var nonces = new NonceWindow();
        var a = Signed();
        Assert.True(AnswerGate.DecideAsk(Pending(), a, Approval(), PhoneId, Phone.Public, _now, nonces).Press);
        Assert.Equal(AnswerGate.Replayed, AnswerGate.DecideAsk(Pending(), a, Approval(), PhoneId, Phone.Public, _now, nonces).Code);
    }

    [Fact]
    public void Rule_7_weighs_an_answer_against_the_requests_own_options()
    {
        var q = Question();
        var pending = Pending("hash-r1-0", "question", false, true, ["1", "2"]);
        Assert.Equal("2", Gate(pending, Signed("option:2", hash: "hash-r1-0"), q).Key);
        Assert.Equal(AnswerGate.ForbiddenOption, Gate(pending, Signed("option:3", hash: "hash-r1-0"), q).Code);
        var typed = Gate(pending, Signed("other", AnswerSigning.TellScope("Green"), "Green", "hash-r1-0"), q);
        Assert.Equal(("3", "Green"), (typed.Key, typed.Text));
        Assert.Equal(AnswerGate.ForbiddenOption, Gate(with_(false), Signed("other", AnswerSigning.TellScope("Green"), "Green", "hash-r1-0"), q).Code);
        // A multi-select has no typed row and takes options:<keys> only.
        var m = Question(multi: true);
        var multiPending = Pending("hash-r1-0", "question", true, false, ["1", "2"]);
        Assert.Equal(new[] { "1", "2" }, Gate(multiPending, Signed("options:1,2", hash: "hash-r1-0"), m).Keys);
        Assert.Equal(AnswerGate.ForbiddenOption, Gate(multiPending, Signed("other", AnswerSigning.TellScope("x"), "x", "hash-r1-0"), m).Code);
    }

    private static PendingPrompt with_(bool text) => Pending("hash-r1-0", "question", false, text, ["1", "2"]);

    [Fact]
    public void The_classified_options_of_a_request_are_read_by_the_phones_own_rule()
    {
        var o = AnswerGate.ClassifiedOptions(Approval());
        Assert.Equal(new[] { OptionKinds.Approve, OptionKinds.Always, OptionKinds.Deny, OptionKinds.Tell }, o.Select(x => x.Kind));
        Assert.All(AnswerGate.ClassifiedOptions(Question()), x => Assert.Equal(OptionKinds.Option, x.Kind));
        Assert.Equal(OptionKinds.Mode, AnswerGate.ClassifiedOptions(Approval() with { Prompt = new ChatPrompt("t", [new ChatPromptOption("1", "Yes", Mode: true)]) })[0].Kind);
    }

    [Theory]
    [InlineData("Yes, and don't ask again for ls (saved to this session)")]
    [InlineData("Yes, and don\u2019t ask again for ls (saved to this session)")]
    [InlineData("Yes, and don\u2019t ask again")]
    [InlineData("Yes, and don't ask again")]
    public void A_standing_grant_is_never_a_plain_approve_in_either_apostrophe(string label)
    {
        var req = Approval() with { Prompt = new ChatPrompt("Allow Bash?", [new ChatPromptOption("1", "Yes"), new ChatPromptOption("2", label)]) };
        Assert.Equal(OptionKinds.Always, OptionKinds.Classify("permission", label).Kind);
        Assert.Equal(OptionKinds.Approve, AnswerGate.ClassifiedOptions(req)[0].Kind);
        Assert.Equal(OptionKinds.Always, AnswerGate.ClassifiedOptions(req)[1].Kind);
        Assert.True(AskKeyAnswer.IsAllow(req, "1"));
        Assert.False(AskKeyAnswer.IsAllow(req, "2"));
    }

    // ---- an always-ask approval: Allow is the terminal's own key, never a verdict ----

    private sealed class KeyPane(string screen)
    {
        public string Screen = screen;
        public readonly List<string> Keys = new();
        public bool EnterIgnored, AnyKeyEnds;
        public Task<string?> Capture(SessionStatus _) => Task.FromResult<string?>(Screen);
        public Task<bool> Press(SessionStatus _, string key)
        {
            Keys.Add(key);
            if ((key == "Enter" || AnyKeyEnds) && !EnterIgnored) Screen = "\n❯ \n";
            return Task.FromResult(true);
        }
        public AskKeyAnswer.Seams Seams => new(Capture, Press, _ => Task.FromResult<Func<Task>?>(() => Task.CompletedTask));
    }

    private static AskRequest AlwaysAsk(string id = "m1") =>
        new(id, "s1", "mcp__echo__shout", AskRequest.PermissionKind, null,
            new ChatPrompt("Allow mcp__echo__shout?", [new("1", "Yes"), new("2", "No"), new("3", "No, and tell Claude what to do differently", FreeText: true)]),
            ["mcp__echo__shout", "text: abc"], "hash-" + id, null)
        { TerminalOnly = true, McpServer = "echo", ToolInput = JsonDocument.Parse("{\"text\":\"abc\"}").RootElement.Clone() };

    private static string Dialog() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ask-dialog", "dialog-80x23-yes-preselected-mark-raw.txt")).Replace("\"abc\"", "\"abc\"");

    private PromptPipeline MakeKeyed(KeyPane? pane) => new(new PromptPipeline.Seams(
        _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
        () => _now, _ => Task.CompletedTask, _log.Add, Asks: _asks, AskKeys: pane?.Seams), _sent, "Test Mac");

    [Fact]
    public async Task An_always_ask_Yes_presses_the_terminals_key_then_ends_the_request_and_resolves_the_card()
    {
        var pane = new KeyPane(Dialog());
        var p = MakeKeyed(pane);
        _asks.Open(AlwaysAsk());
        await p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "approve"), p);
        Assert.Equal(new[] { "Enter" }, pane.Keys);
        Assert.Empty(_asks.Answered);                       // never a verdict
        Assert.Equal(new[] { "m1" }, _asks.Withdrawn);      // the helper is told to end
        Assert.Equal($"phone:{PhoneId}", Assert.Single(_sent.Resolved).By);
        Assert.Empty(_sent.Refusals);
    }

    // CB-568: on a teammate's approval the phone's No is a key as much as its Yes is.
    [Theory]
    [InlineData("approve", "Enter")]
    [InlineData("deny", "3")]
    public async Task A_teammates_Yes_and_No_are_both_the_terminals_keys(string action, string key)
    {
        var request = AskKeyAnswerTeammateTests.Request("bash-short") with { SessionId = "s1" };
        var pane = new KeyPane(TeammateDialogTests.Screen("bash-short-110x50")) { AnyKeyEnds = true };
        var p = MakeKeyed(pane);
        _asks.Open(request);
        await p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: action), p);
        Assert.Equal(new[] { key }, pane.Keys);
        Assert.Empty(_asks.Answered);                       // no verdict exists for a teammate
        Assert.Equal(new[] { request.Id }, _asks.Withdrawn);
        Assert.Single(_sent.Resolved);
        Assert.Empty(_sent.Refusals);
    }

    // CB-568: an Edit with replace_all goes to the phone with nothing to answer, and an answer sent anyway presses
    // nothing and ends nothing.
    [Fact]
    public async Task A_teammates_replace_all_Edit_reaches_the_phone_with_no_options_and_an_answer_presses_nothing()
    {
        var request = AskKeyAnswerTeammateTests.ReplaceAllRequest() with { SessionId = "s1" };
        var pane = new KeyPane(TeammateDialogTests.Screen("edit-110x50")) { AnyKeyEnds = true };
        var p = MakeKeyed(pane);
        _asks.Open(request);
        await p.OnScannedAsync(Snap());
        Assert.Equal(0, Wire().GetProperty("options").GetArrayLength());
        await Send(AnswerTo(action: "approve"), p);
        await Send(AnswerTo(action: "deny"), p);
        Assert.Empty(pane.Keys);
        Assert.Empty(_asks.Withdrawn);
        Assert.Empty(_sent.Resolved);
    }

    // CB-568: the scan read a teammate's dialog off the lead's pane before the store heard its mailbox. That is
    // one request, so one push: the store's card takes the screen card's place quietly. The control is a
    // dialog for another tool on the screen, which is not this request, and the store's card for it does buzz.
    [Theory]
    [InlineData("bash-short", 1)]
    [InlineData("edit", 2)]
    [InlineData("bash-short", 2, false)]
    public async Task A_teammates_request_the_scan_saw_first_is_one_push_when_the_store_hears_it(string onScreen, int pushes, bool teammate = true)
    {
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(TeammateDialogTests.Screen(onScreen + "-110x50")), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => _now, _ => Task.CompletedTask, _log.Add, Asks: _asks), _sent, "Test Mac");
        await p.OnScannedAsync(Snap("waiting"));
        var screenCard = Assert.Single(_sent.Prompts);
        Assert.NotNull(screenCard.Push);

        _asks.Open(teammate ? AskKeyAnswerTeammateTests.Request("bash-short") with { SessionId = "s1" } : Approval());   // a hook's is not a teammate's
        await p.OnAskChangedAsync("s1");

        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Equal(pushes, _sent.Prompts.Count(x => x.Push is not null));
        Assert.Equal(screenCard.Rid, Assert.Single(_sent.Resolved).Rid);
        Assert.Equal(pushes == 1, _sent.QuietResolved.Contains(screenCard.Rid));
        Assert.NotNull(p.PendingFor("s1")!.AskId);
    }

    // CB-568, Rafaela's kill sequence on the phone with no store card: tina's dialog stands on the lead's screen, the
    // store has nothing open (closed, not yet heard, or missed), and the card is the screen's. A Yes must name the
    // stopped teammate and press nothing; a live teammate's Yes still presses, and a No always does.
    [Theory]
    [InlineData(true, "approve", new string[0])]
    [InlineData(true, "deny", new[] { "3" })]
    [InlineData(false, "approve", new[] { "1" })]
    public async Task A_stopped_teammates_Yes_off_the_screen_with_no_card_presses_nothing_and_names_it(bool stopped, string action, string[] keys)
    {
        var pane = new KeyPane(TeammateDialogTests.Screen("bash-short-110x50")) { AnyKeyEnds = true };
        var p = new PromptPipeline(new PromptPipeline.Seams(pane.Capture, pane.Press, (_, _) => Task.FromResult(true),
            () => _now, _ => Task.CompletedTask, _log.Add, Asks: _asks), _sent, "Test Mac")
        {
            Teammates = new TeammateScreen.Seams(_ => false, lead => lead == "s1" ? ["tina", "omar"] : null,
                (lead, name) => stopped && lead == "s1" && name == "tina"),
        };
        await p.OnScannedAsync(Snap("waiting"));
        Assert.Null(p.PendingFor("s1")!.AskId);   // the screen's card, not the store's

        await Send(AnswerTo(action: action), p);

        Assert.Equal(keys, pane.Keys);
        if (keys.Length > 0) { Assert.Empty(_sent.Whys); return; }
        Assert.Equal("tina has stopped, so this can't run. Choose No to clear it.", Assert.Single(_sent.Whys));
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.False(p.PendingFor("s1")!.Answered);
        Assert.Contains(_log, l => l.Contains("screen-teammate " + AskKeyAnswer.HasStopped));
    }

    // CB-568 rule 2d: a stopped teammate's Yes says so by name, in the words the desk panel uses; its No still goes.
    [Theory]
    [InlineData("approve", new string[0])]
    [InlineData("deny", new[] { "3" })]
    public async Task A_stopped_teammates_Yes_presses_nothing_and_names_it_while_No_still_clears_it(string action, string[] keys)
    {
        var request = AskKeyAnswerTeammateTests.Request("bash-short") with { SessionId = "s1" };
        var pane = new KeyPane(TeammateDialogTests.Screen("bash-short-110x50")) { AnyKeyEnds = true };
        var p = MakeKeyed(pane);
        _asks.Open(request);
        _asks.Stopped = true;
        await p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: action), p);
        Assert.Equal(keys, pane.Keys);
        if (keys.Length > 0) { Assert.Equal(new[] { request.Id }, _asks.Withdrawn); return; }
        Assert.Empty(_asks.Withdrawn);
        Assert.Equal("tina has stopped, so this can't run. Choose No to clear it.", Assert.Single(_sent.Whys));
        Assert.Contains(_log, l => l.StartsWith("ask-key-refused") && l.EndsWith(AskKeyAnswer.HasStopped));
    }

    [Fact]
    public async Task A_teammates_No_whose_dialog_is_not_in_front_presses_nothing_and_says_who_is()
    {
        var pane = new KeyPane(TeammateDialogTests.Screen("queue-2of3-110x50"));      // omar's
        var p = MakeKeyed(pane);
        _asks.Open(AskKeyAnswerTeammateTests.Request("bash-short") with { SessionId = "s1" });     // tina's
        await p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "deny"), p);
        Assert.Empty(pane.Keys);
        Assert.Empty(_asks.Answered);
        Assert.Empty(_asks.Withdrawn);
        Assert.Contains("in front of this one", Assert.Single(_sent.Whys));
        Assert.False(p.PendingFor("s1")!.Answered);
    }

    [Fact]
    public async Task An_always_ask_Yes_the_terminal_did_not_take_keeps_the_card_for_a_retry()
    {
        var pane = new KeyPane(Dialog()) { EnterIgnored = true };
        var p = MakeKeyed(pane);
        _asks.Open(AlwaysAsk());
        await p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "approve"), p);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_asks.Withdrawn);
        Assert.Empty(_sent.Resolved);
        Assert.False(p.PendingFor("s1")!.Answered);
        Assert.Contains(_log, l => l.StartsWith("ask-key-refused") && l.EndsWith(AskKeyAnswer.DidNotTake));
        Assert.Contains("Check it there", Assert.Single(_sent.Whys));
    }

    [Fact]
    public async Task An_always_ask_Yes_the_procedure_refuses_presses_nothing_and_says_so_with_an_existing_code()
    {
        var pane = new KeyPane("\n❯ \n");   // the dialog is not on screen
        var p = MakeKeyed(pane);
        _asks.Open(AlwaysAsk());
        await p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "approve"), p);
        Assert.Empty(pane.Keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_asks.Withdrawn);
    }

    [Fact]
    public async Task An_always_ask_Yes_with_no_key_press_wired_is_refused_not_guessed()
    {
        var p = MakeKeyed(null);
        _asks.Open(AlwaysAsk());
        await p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "approve"), p);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Contains(_log, l => l.StartsWith("ask-key-unwired"));
        Assert.Empty(_asks.Answered);
        Assert.Contains("Answer it at the terminal", Assert.Single(_sent.Whys));
    }

    [Fact]
    public async Task An_always_ask_Yes_whose_key_procedure_throws_is_refused_and_does_not_escape()
    {
        var pane = new KeyPane(Dialog());
        var seams = pane.Seams with { Hold = _ => throw new InvalidOperationException("tmux gone") };
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            () => _now, _ => Task.CompletedTask, _log.Add, Asks: _asks, AskKeys: seams), _sent, "Test Mac");
        _asks.Open(AlwaysAsk());
        await p.OnScannedAsync(Snap());

        await Send(AnswerTo(action: "approve"), p);

        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_asks.Withdrawn);
        Assert.Empty(_sent.Resolved);
        Assert.False(p.PendingFor("s1")!.Answered);
    }

    [Fact]
    public async Task An_always_ask_Yes_that_is_taken_still_resolves_the_card_when_Withdraw_throws()
    {
        var pane = new KeyPane(Dialog());
        var p = MakeKeyed(pane);
        _asks.Open(AlwaysAsk());
        _asks.ThrowOnWithdraw = true;
        await p.OnScannedAsync(Snap());

        await Send(AnswerTo(action: "approve"), p);

        Assert.Equal(new[] { "Enter" }, pane.Keys);
        Assert.Equal($"phone:{PhoneId}", Assert.Single(_sent.Resolved).By);
        Assert.Empty(_sent.Refusals);
    }

    [Fact]
    public void A_refusal_frame_carries_a_why_only_when_it_has_one()
    {
        var plain = JsonDocument.Parse(PromptFrames.Refusal("r", "s", AnswerGate.StalePrompt)).RootElement;
        Assert.False(plain.TryGetProperty("why", out _));
        var said = JsonDocument.Parse(PromptFrames.Refusal("r", "s", AnswerGate.StalePrompt, "Answer it at the terminal.")).RootElement;
        Assert.Equal("Answer it at the terminal.", said.GetProperty("why").GetString());
        Assert.Equal(AnswerGate.StalePrompt, said.GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_always_ask_deny_is_an_ordinary_verdict_and_never_touches_the_terminal()
    {
        var pane = new KeyPane(Dialog());
        var p = MakeKeyed(pane);
        _asks.Open(AlwaysAsk());
        await p.OnScannedAsync(Snap());
        await Send(AnswerTo(action: "deny"), p);
        Assert.Empty(pane.Keys);
        Assert.Equal("2", Assert.Single(_asks.Answered).Answer.Key);
        Assert.Empty(_asks.Withdrawn);
    }
}
