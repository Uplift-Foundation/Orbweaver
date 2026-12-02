using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-315 surface B: the whole desktop loop — watcher, gate, press, recapture,
/// resolved — against a fake pane, so every outcome is asserted on the keys that
/// reached the "terminal" and the frames that reached the "relay".
/// </summary>
public class PromptPipelineTests
{
    private const string PhoneId = "ph_a1b2c3d4e5f60718";
    private static readonly KeyPair Phone = KeyPairFromPrivate(SHA256.HashData("pipeline-phone"u8.ToArray()));
    private static readonly KeyPair Other = KeyPairFromPrivate(SHA256.HashData("pipeline-other"u8.ToArray()));
    private static readonly string Dialog = PromptVectorsShim.FramesV3Screen;
    private const string Cleared = "⏺ Running…\n\n> \n";

    private sealed class Pane
    {
        public string? Screen = Dialog;
        public readonly List<string> Keys = new();
        public readonly List<string> Typed = new();
        public bool Stuck;                 // a press changes nothing
        public bool PressFails;            // the press itself fails
        public int ClearAfterPolls;        // tell: the dialog clears on this capture after the press
        public int CapturesSincePress = -1;
        public TaskCompletionSource? Hold; // a capture that waits

        public async Task<string?> Capture(SessionStatus _)
        {
            if (Hold is not null) await Hold.Task;
            if (CapturesSincePress >= 0 && ++CapturesSincePress >= ClearAfterPolls && !Stuck) Screen = Cleared;
            return Screen;
        }

        public Task<bool> Press(SessionStatus _, string key)
        {
            Keys.Add(key);
            if (PressFails) return Task.FromResult(false);
            if (key != "Enter" && ClearAfterPolls == 0 && !Stuck) Screen = Cleared;
            if (key != "Enter" && ClearAfterPolls > 0) CapturesSincePress = 0;
            return Task.FromResult(true);
        }

        public Task<bool> Type(SessionStatus _, string text) { Typed.Add(text); return Task.FromResult(true); }
    }

    private class Sender : IPromptSender
    {
        public readonly List<(string Rid, string Sid, string Prompt, string? Push)> Prompts = new();
        public readonly List<(string Rid, string Sid, string By)> Resolved = new();
        public readonly List<(string Phone, string Rid, string Code)> Refusals = new();
        public bool Online = true;   // false: the relay is down and no frame is produced
        bool IPromptSender.Prompt(string r, string s, string p, string? push) { Prompts.Add((r, s, p, push)); return Online; }
        public readonly List<string?> ResolvedPushes = new();
        public readonly List<string> QuietPrompts = new(), QuietResolved = new();
        // CB-400: the quiet calls record a prompt with no push, and which were quiet.
        bool IPromptSender.PromptQuiet(string r, string s, string p) { QuietPrompts.Add(r); Prompts.Add((r, s, p, null)); return Online; }
        void IPromptSender.ResolvedQuiet(string r, string s, string by) { QuietResolved.Add(r); Resolved.Add((r, s, by)); ResolvedPushes.Add(null); }
        void IPromptSender.Resolved(string r, string s, string by, string? push) { Resolved.Add((r, s, by)); ResolvedPushes.Add(push); }
        void IPromptSender.Refusal(string ph, string r, string s, string code) => Refusals.Add((ph, r, code));
        public readonly List<(string Phone, string Rid, string Sid, string Prompt)> PromptsTo = new();
        bool IPromptSender.PromptTo(string ph, string r, string s, string p) { PromptsTo.Add((ph, r, s, p)); return Online; }
    }

    // CB-321 addendum 2: a sender whose roster gives each session a persona.
    private sealed class PersonaSender(Func<string, PushPersona?> persona) : Sender, IPromptSender
    {
        public readonly List<string> Asked = new();
        PushPersona? IPromptSender.PersonaFor(string sessionId) { Asked.Add(sessionId); return persona(sessionId); }
    }

    private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1794111792);
    private readonly Pane _pane = new();
    private readonly Sender _sent = new();
    private readonly List<string> _log = new();
    private readonly PromptPipeline _p;

    public PromptPipelineTests()
    {
        _p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add),
            _sent, "Test Mac");
    }

    private static SessionStatus Status(string state = "waiting", SessionSource source = SessionSource.ClaudeCode, string title = "orbweaver") =>
        new() { State = state, Source = source, Title = title };

    private static (string, SessionStatus)[] Snap(string state = "waiting", string sid = "s1") => [(sid, Status(state))];

    private PhoneAnswer AnswerTo(int prompt = 0, string action = "approve", string scope = "", string note = "", KeyPair? signer = null, string? nonce = null)
    {
        var p = JsonDocument.Parse(_sent.Prompts[prompt].Prompt).RootElement;
        var rid = p.GetProperty("request_id").GetString()!;
        var sid = p.GetProperty("session_id").GetString()!;
        var exp = p.GetProperty("expires_at").GetInt64();
        var hash = p.GetProperty("screen_hash").GetString()!;
        nonce ??= Base64Url(RandomNumberGenerator.GetBytes(16));
        var sig = Base64Url(Sign(signer ?? Phone, AnswerSigning.Message(AnswerSigning.Body(rid, sid, action, scope, nonce, exp))));
        return new PhoneAnswer(rid, sid, action, scope, note, nonce, exp, hash, sig);
    }

    // ---- the watcher ---------------------------------------------------------

    [Fact]
    public async Task A_waiting_session_on_a_dialog_sends_one_prompt_with_its_push()
    {
        await _p.OnScannedAsync(Snap());
        var (rid, sid, prompt, push) = Assert.Single(_sent.Prompts);
        var j = JsonDocument.Parse(prompt).RootElement;
        Assert.Equal(("prompt", "s1", "claude", "Bash", PromptFingerprint.Of(Dialog)!.Hash),
            (j.GetProperty("t").GetString(), sid, j.GetProperty("cli").GetString(), j.GetProperty("tool").GetString(), j.GetProperty("screen_hash").GetString()));
        Assert.Equal(_now.ToUnixTimeSeconds() + 1800, j.GetProperty("expires_at").GetInt64());
        var e = JsonDocument.Parse(push!).RootElement;
        Assert.Equal(("orbweaver on Test Mac", "Wants to run a command"), (e.GetProperty("label").GetString(), e.GetProperty("summary").GetString()));
        Assert.Equal(rid, j.GetProperty("request_id").GetString());
        Assert.Contains($"prompt {rid} {PromptFingerprint.Of(Dialog)!.Hash} persona=none", _log);
        Assert.False(e.TryGetProperty("persona", out _));               // a sender with no roster names no persona

        await _p.OnScannedAsync(Snap());   // the same dialog: nothing new
        Assert.Single(_sent.Prompts);
    }

    [Theory]
    [InlineData("generating", SessionSource.ClaudeCode, "dialog")]
    [InlineData("waiting", SessionSource.RemoteControl, "dialog")]
    [InlineData("waiting", SessionSource.ClaudeCode, "none")]
    [InlineData("waiting", SessionSource.ClaudeCode, "null")]
    // An AskUserQuestion form did belong here until CB-323 (it went to no
    // phone); it is now a question prompt, pinned further down.
    public async Task No_prompt_without_a_waiting_local_session_showing_a_dialog(string state, SessionSource source, string screen)
    {
        _pane.Screen = screen switch
        {
            "dialog" => Dialog,
            "none" => Cleared,
            _ => null,
        };
        await _p.OnScannedAsync([("s1", Status(state, source))]);
        Assert.Empty(_sent.Prompts);
    }

    [Theory]
    [InlineData("idle", null, "desk")]
    [InlineData(null, null, "gone")]
    [InlineData("waiting", Cleared, "desk")]
    public async Task A_pending_prompt_settled_elsewhere_resolves_on_every_phone(string? state, string? screen, string by)
    {
        await _p.OnScannedAsync(Snap());
        if (screen is not null) _pane.Screen = screen;
        await _p.OnScannedAsync(state is null ? [] : Snap(state));
        var r = Assert.Single(_sent.Resolved);
        Assert.Equal((_sent.Prompts[0].Rid, "s1", by), r);
        Assert.Equal(0, _p.PendingCount);
        Assert.Null(_p.PendingFor("s1"));
    }

    [Fact]
    public async Task A_new_dialog_while_still_waiting_resolves_the_old_as_gone_and_prompts_the_new()
    {
        await _p.OnScannedAsync(Snap());
        _pane.Screen = Dialog.Replace("tests/UnitTests", "tests/IntegrationTests");
        _now = _now.AddSeconds(2);
        await _p.OnScannedAsync(Snap());
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Equal((_sent.Prompts[0].Rid, "gone"), (_sent.Resolved.Single().Rid, _sent.Resolved.Single().By));
        Assert.NotEqual(_sent.Prompts[0].Rid, _sent.Prompts[1].Rid);
    }

    [Fact]
    public async Task A_scan_arriving_while_one_is_capturing_is_dropped()
    {
        _pane.Hold = new TaskCompletionSource();
        var first = _p.OnScannedAsync(Snap());
        await _p.OnScannedAsync(Snap());   // returns at once
        _pane.Hold.SetResult();
        await first;
        Assert.Single(_sent.Prompts);
    }

    [Fact]
    public async Task A_prompt_whose_push_cannot_fit_still_goes_without_e()
    {
        _pane.Screen = "────────────────────────────────────────\n Do you want to proceed?\n ❯ 1. Yes\n   2. Yes, and don't ask again for commands that start with "
                       + new string('s', 3000) + "\n   3. No\n";
        await _p.OnScannedAsync(Snap());
        Assert.Null(Assert.Single(_sent.Prompts).Push);
        Assert.Contains(_log, l => l.EndsWith(" no-e persona=none"));
    }

    // ---- answers -------------------------------------------------------------

    [Fact]
    public async Task A_valid_approve_presses_once_and_resolves_on_every_phone()
    {
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo();
        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(["1"], _pane.Keys);
        Assert.Equal((a.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
        Assert.Empty(_sent.Refusals);
        Assert.Contains($"press {a.RequestId} 1", _log);
        Assert.Equal(0, _p.PendingCount);
    }

    [Fact]
    public async Task A_refused_answer_presses_nothing_and_tells_only_that_phone()
    {
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo(signer: Other);
        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Empty(_pane.Keys);
        Assert.Equal((PhoneId, a.RequestId, AnswerGate.BadSignature), Assert.Single(_sent.Refusals));
        Assert.Contains($"refuse {a.RequestId} bad_signature", _log);
        Assert.Empty(_sent.Resolved);
    }

    [Fact]
    public async Task An_answer_to_nothing_pending_is_not_pending()
    {
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo() with { RequestId = "01JC9R0A5N2Q7W8X3E4T6Y9ZZZ" };
        var sig = Base64Url(Sign(Phone, AnswerSigning.Message(AnswerSigning.Body(a.RequestId, a.SessionId, a.Action, a.Scope, a.Nonce, a.ExpiresAt))));
        await _p.OnAnswerAsync(PhoneId, Phone.Public, a with { Sig = sig });
        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.NotPending, Assert.Single(_sent.Refusals).Code);
        // CB-406: and the phones are told it is over, quietly, so the card goes.
        Assert.Equal((a.RequestId, a.SessionId, "gone"), Assert.Single(_sent.Resolved));
        Assert.Equal([a.RequestId], _sent.QuietResolved);
    }

    // CB-406, what clears the two cards already on Warren's phone: the fixed
    // build restarts with nothing pending, so nothing will ever settle them,
    // and his next tap on either is answered with resolved gone.
    // CB-406, QA round 1 item 5, on the real captures: a team lead's form, then
    // the same form with an answer typed into its free-text row (a phone's
    // typed answer that failed its read-back left it so). The first prompt is
    // resolved gone, and no prompt is minted for the edited form — so no phone
    // can press a digit into the field, which is what "1" did at 21:49:12.
    [Fact]
    public async Task A_form_with_text_in_its_free_text_field_is_not_offered_to_a_phone()
    {
        _pane.Screen = PaneFixtures.TeamLeadNarrowForm;
        await _p.OnScannedAsync(Snap());
        var first = Assert.Single(_sent.Prompts);

        _pane.Screen = PaneFixtures.TeamLeadNarrowFreeTextTyped;
        await _p.OnScannedAsync(Snap());

        Assert.Single(_sent.Prompts);
        Assert.Equal("gone", Assert.Single(_sent.Resolved).By);
        Assert.Equal(0, _p.PendingCount);
        Assert.Empty(_pane.Keys);

        // And QA's own 35x23 capture of the same state, which the installed
        // (pre-fix) build minted a prompt for at 23:03:17.550.
        _pane.Screen = PaneFixtures.QaTeamLeadShortPaneTyped;
        await _p.OnScannedAsync(Snap());
        Assert.Single(_sent.Prompts);
    }

    [Fact]
    public async Task A_tap_on_a_prompt_minted_before_a_restart_resolves_it_gone()
    {
        await _p.OnScannedAsync(Snap());
        var stale = AnswerTo();
        var restarted = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add),
            _sent, "Test Mac");

        await restarted.OnAnswerAsync(PhoneId, Phone.Public, stale);

        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.NotPending, Assert.Single(_sent.Refusals).Code);
        Assert.Equal((stale.RequestId, "s1", "gone"), Assert.Single(_sent.Resolved));
    }

    // Only past the signature: an unknown id with a bad signature resolves
    // nothing, so nobody unpaired can clear a phone's cards.
    [Fact]
    public async Task An_unsigned_answer_to_an_unknown_id_resolves_nothing()
    {
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo(signer: Other) with { RequestId = "01JC9R0A5N2Q7W8X3E4T6Y9ZZZ" };
        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(AnswerGate.BadSignature, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_sent.Resolved);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_press_that_changes_nothing_is_stale_and_resolved_when_the_desk_answers(bool stuck, bool pressFails)
    {
        await _p.OnScannedAsync(Snap());
        _pane.Stuck = stuck;
        _pane.PressFails = pressFails;
        var a = AnswerTo();
        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(["1"], _pane.Keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Contains($"press-no-effect {a.RequestId}", _log);
        Assert.False(_p.PendingFor("s1")!.Answered);

        // The same dialog on the next scan is not prompted again; when the desk
        // answers it, every phone is told (CB-406 — the stale refusal reached
        // only the one that tapped, and the card stayed on Warren's phone).
        await _p.OnScannedAsync(Snap());
        Assert.Single(_sent.Prompts);
        await _p.OnScannedAsync(Snap("generating"));
        Assert.Equal((a.RequestId, "s1", "desk"), Assert.Single(_sent.Resolved));
        Assert.Equal(0, _p.PendingCount);
    }

    // CB-406, the other half of what Warren saw: after a press with no effect
    // the screen moved to a different dialog (the field now held text, a new
    // fingerprint), and the relay minted a second prompt for it. The first
    // must be resolved gone, not dropped silently, and the second resolved too
    // when the question leaves the screen — no prompt minted for it left over.
    [Fact]
    public async Task Every_prompt_minted_for_a_question_is_resolved_when_it_leaves_the_screen()
    {
        await _p.OnScannedAsync(Snap());
        _pane.Stuck = true;
        var first = AnswerTo();
        await _p.OnAnswerAsync(PhoneId, Phone.Public, first);

        _pane.Screen = DialogB;
        await _p.OnScannedAsync(Snap());
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Contains((first.RequestId, "s1", "gone"), _sent.Resolved);

        var second = AnswerTo(prompt: 1);
        await _p.OnAnswerAsync(PhoneId, Phone.Public, second);
        await _p.OnScannedAsync(Snap("generating"));
        Assert.Contains((second.RequestId, "s1", "desk"), _sent.Resolved);
        Assert.Equal(2, _sent.Resolved.Count);
        Assert.Equal(0, _p.PendingCount);
    }

    [Fact]
    public async Task Two_answers_racing_press_exactly_once()
    {
        // A real race: the first press is held in its settle wait until the
        // second answer has arrived and queued behind it. (With the default
        // instant seams the first finishes before the second starts, and the
        // second is then a retry — see the next test.)
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => hold.Task, _log.Add),
            _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        _pane.Stuck = true;   // even with the dialog still up, the second must not press
        var one = p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        var two = p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        hold.SetResult();
        await Task.WhenAll(one, two);
        Assert.Equal(["1"], _pane.Keys);
        Assert.Contains(_sent.Refusals, r => r.Code == AnswerGate.NotPending);
        // A held prompt refused for a race is not resolved: it is still up.
        Assert.Empty(_sent.Resolved);
    }

    // CB-406: an answer that came AFTER a press with no effect is a retry, and
    // is pressed — the dialog is still the one the prompt was sent for, which
    // the gate checks as for any answer. It used to be refused not_pending for
    // ever, which is what Warren's phone got six times.
    [Fact]
    public async Task An_answer_after_a_press_with_no_effect_is_a_retry_and_is_pressed()
    {
        await _p.OnScannedAsync(Snap());
        _pane.Stuck = true;
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.False(_p.PendingFor("s1")!.Answered);

        _pane.Stuck = false;
        var retry = AnswerTo();
        await _p.OnAnswerAsync(PhoneId, Phone.Public, retry);
        Assert.Equal(["1", "1"], _pane.Keys);
        Assert.DoesNotContain(_sent.Refusals, r => r.Code == AnswerGate.NotPending);
        Assert.Equal((retry.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
    }

    [Fact]
    public async Task Tell_presses_waits_for_the_dialog_to_clear_then_types_the_note()
    {
        await _p.OnScannedAsync(Snap());
        _pane.ClearAfterPolls = 3;
        const string note = "Use the integration tests";
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "tell", scope: AnswerSigning.TellScope(note), note: note));
        Assert.Equal(["3", "Enter"], _pane.Keys);
        Assert.Equal([note], _pane.Typed);
        Assert.Equal("phone:" + PhoneId, Assert.Single(_sent.Resolved).By);
    }

    [Fact]
    public async Task Tell_with_an_empty_note_types_nothing()
    {
        await _p.OnScannedAsync(Snap());
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "tell", scope: AnswerSigning.TellScope(""), note: ""));
        Assert.Equal(["3"], _pane.Keys);
        Assert.Empty(_pane.Typed);
    }

    [Fact]
    public async Task Tell_whose_dialog_never_clears_types_nothing_and_is_stale()
    {
        await _p.OnScannedAsync(Snap());
        _pane.Stuck = true;
        const string note = "x";
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "tell", scope: AnswerSigning.TellScope(note), note: note));
        Assert.Equal(["3"], _pane.Keys);
        Assert.Empty(_pane.Typed);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task Tell_whose_press_fails_types_nothing()
    {
        await _p.OnScannedAsync(Snap());
        _pane.PressFails = true;
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "tell", scope: AnswerSigning.TellScope(""), note: ""));
        Assert.Empty(_pane.Typed);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
    }

    // ---- tool, summary, label ------------------------------------------------

    [Theory]
    [InlineData("Bash command", "Bash")]
    [InlineData("Edit file", "Edit")]
    [InlineData("Would you like to run the following command?", "Bash")]
    [InlineData("Do you want to proceed?", "")]
    public void ToolOf(string line, string tool) => Assert.Equal(tool, PromptPipeline.ToolOf([line]));

    [Theory]
    [InlineData("Bash", "Wants to run a command")]
    [InlineData("Edit", "Wants to edit a file")]
    [InlineData("Write", "Wants to edit a file")]
    [InlineData("", "Needs an answer")]
    public void SummaryOf(string tool, string summary) => Assert.Equal(summary, PromptPipeline.SummaryOf(tool));

    [Fact]
    public async Task A_session_with_no_title_is_labelled_by_the_machine_alone()
    {
        await _p.OnScannedAsync([("s1", Status(title: ""))]);
        Assert.Equal("Test Mac", JsonDocument.Parse(_sent.Prompts[0].Push!).RootElement.GetProperty("label").GetString());
    }

    // ---- reconnect -----------------------------------------------------------

    [Fact]
    public async Task A_prompt_minted_while_the_relay_was_down_is_sent_on_the_welcome()
    {
        _sent.Online = false;
        await _p.OnScannedAsync(Snap());
        var minted = Assert.Single(_sent.Prompts);

        await _p.ResendPendingAsync();            // still down
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Contains($"prompt-resent {minted.Rid} (still not sent)", _log);

        _sent.Online = true;
        await _p.ResendPendingAsync();            // the welcome
        Assert.Equal(3, _sent.Prompts.Count);
        Assert.Equal(minted, _sent.Prompts[2]);   // same request id, same plaintext
        Assert.Contains($"prompt-resent {minted.Rid}", _log);
    }

    // Lead's decision: a frame lost as the socket dropped looks delivered, so
    // every pending prompt goes out again on every welcome.
    [Fact]
    public async Task A_prompt_that_went_out_is_sent_again_on_every_welcome()
    {
        await _p.OnScannedAsync(Snap());
        await _p.ResendPendingAsync();
        await _p.ResendPendingAsync();
        Assert.Equal(3, _sent.Prompts.Count);
        Assert.Single(_sent.Prompts.Distinct());   // the same frame each time
    }

    [Fact]
    public async Task An_expired_or_answered_prompt_is_not_resent()
    {
        _sent.Online = false;
        await _p.OnScannedAsync(Snap());
        _now = _now.AddSeconds(1800);
        _sent.Online = true;
        await _p.ResendPendingAsync();
        Assert.Single(_sent.Prompts);

        // A press with no effect leaves it unanswered and answerable (CB-406),
        // so a phone that reconnects is sent it again.
        _now = _now.AddSeconds(-1800);
        _pane.Stuck = true;
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.False(_p.PendingFor("s1")!.Answered);
        await _p.ResendPendingAsync();
        Assert.Equal(2, _sent.Prompts.Count);
    }

    // ---- CB-401: a phone that comes online later ------------------------------

    [Fact]
    public async Task A_pending_prompt_is_resent_to_the_named_phone_only_and_without_a_push()
    {
        await _p.OnScannedAsync(Snap());
        var minted = Assert.Single(_sent.Prompts);

        await _p.ResendPendingToAsync("phone-b");

        var again = Assert.Single(_sent.PromptsTo);
        Assert.Equal(("phone-b", minted.Rid, minted.Sid, minted.Prompt), again);   // same id, same plaintext
        Assert.Single(_sent.Prompts);                                              // nobody else, and no push path
        Assert.Contains($"prompt-resent {minted.Rid} to phone-b", _log);
    }

    [Fact]
    public async Task A_resend_to_a_phone_says_when_the_frame_was_not_sent()
    {
        await _p.OnScannedAsync(Snap());
        _sent.Online = false;
        await _p.ResendPendingToAsync("phone-b");
        Assert.Contains(_log, l => l.EndsWith("to phone-b (not sent)"));
    }

    [Fact]
    public async Task An_expired_or_answered_prompt_is_not_resent_to_a_phone()
    {
        await _p.OnScannedAsync(Snap());
        _now = _now.AddSeconds(1800);                                  // expired
        await _p.ResendPendingToAsync("phone-b");
        Assert.Empty(_sent.PromptsTo);

        // A press with no effect leaves it unanswered and answerable (CB-406).
        _now = _now.AddSeconds(-1800);
        _pane.Stuck = true;
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.False(_p.PendingFor("s1")!.Answered);
        await _p.ResendPendingToAsync("phone-b");
        Assert.Single(_sent.PromptsTo);
    }

    [Fact]
    public async Task Every_pending_session_is_replayed_with_its_own_request_id()
    {
        await _p.OnScannedAsync([("s1", Status()), ("s2", Status())]);
        Assert.Equal(2, _sent.Prompts.Count);

        await _p.ResendPendingToAsync("phone-b");

        Assert.Equal(2, _sent.PromptsTo.Count);
        Assert.Equal(["s1", "s2"], _sent.PromptsTo.Select(x => x.Sid).Order());
        Assert.Equal(2, _sent.PromptsTo.Select(x => x.Rid).Distinct().Count());
    }

    [Fact]
    public async Task A_replay_changes_nothing_about_the_pending_prompt()
    {
        await _p.OnScannedAsync(Snap());
        var before = _p.PendingFor("s1")!;
        await _p.ResendPendingToAsync("phone-b");
        var after = _p.PendingFor("s1")!;
        Assert.Equal((before.RequestId, before.ExpiresAt, false), (after.RequestId, after.ExpiresAt, after.Answered));
        await _p.OnScannedAsync(Snap());                                   // same dialog: still no new prompt
        Assert.Single(_sent.Prompts);
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());         // and it is still answerable
        Assert.Equal(["1"], _pane.Keys);
    }

    // CB-401, accepted: after a desk reconnect an online phone gets each prompt
    // from the welcome replay and again from this one — the same request_id,
    // which its PromptBook replaces, so the second copy is harmless.
    [Fact]
    public async Task A_welcome_replay_and_a_phone_replay_carry_the_same_request_id()
    {
        await _p.OnScannedAsync(Snap());
        await _p.ResendPendingAsync();
        await _p.ResendPendingToAsync("phone-b");
        Assert.Equal(_sent.Prompts[1].Rid, _sent.PromptsTo.Single().Rid);
        Assert.Equal(_sent.Prompts[1].Prompt, _sent.PromptsTo.Single().Prompt);
        Assert.NotNull(_sent.Prompts[1].Push);                             // the welcome path still pushes
    }

    [Fact]
    public async Task A_resend_to_a_phone_with_nothing_pending_sends_nothing()
    {
        await _p.ResendPendingToAsync("phone-b");
        Assert.Empty(_sent.PromptsTo);
    }

    // ---- first-run screens -----------------------------------------------------

    [Theory]
    [InlineData("conhost-codex-updatedialog.txt")]
    [InlineData("wt-codex-hooksdialog.txt")]
    [InlineData("wt-codex-trustdialog.txt")]
    public async Task A_first_run_screen_goes_out_open_on_desk_and_nothing_presses_it(string fixture)
    {
        _pane.Screen = AnswerGateTests.Screenshot(fixture);
        await _p.OnScannedAsync([("s1", Status(source: SessionSource.Codex))]);
        var sent = Assert.Single(_sent.Prompts);
        Assert.Equal(0, JsonDocument.Parse(sent.Prompt).RootElement.GetProperty("options").GetArrayLength());
        Assert.Equal(0, JsonDocument.Parse(sent.Push!).RootElement.GetProperty("options").GetArrayLength());
        Assert.Contains(_log, l => l.StartsWith("prompt ") && l.Contains(" desk-only"));

        foreach (var action in new[] { "approve", "option:1", "deny" })
            await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: action));
        Assert.Empty(_pane.Keys);
        Assert.All(_sent.Refusals, r => Assert.Equal(AnswerGate.ForbiddenOption, r.Code));
        Assert.Equal(3, _sent.Refusals.Count);
    }

    [Fact]
    public async Task A_screen_that_can_be_read_but_not_pressed_goes_out_open_on_desk()
    {
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add,
            CanPress: _ => false), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        Assert.Equal(0, JsonDocument.Parse(Assert.Single(_sent.Prompts).Prompt).RootElement.GetProperty("options").GetArrayLength());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.ForbiddenOption, Assert.Single(_sent.Refusals).Code);
    }

    // Lead's rule: a route that cannot press without focus — Terminal.app first
    // of all — sends its prompts Open on desk, with no pressable option.
    [Fact]
    public async Task A_Terminal_app_prompt_carries_no_pressable_option()
    {
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add,
            CanPress: s => TerminalPress.Silent(TerminalTyping.RouteFor(s, onMacOS: true, onWindows: false, TerminalTyping.Tools.None))), _sent, "Test Mac");
        var terminal = new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, TermProgram = TerminalTyping.TerminalAppProgram, Tty = "/dev/ttys004" };
        await p.OnScannedAsync([("s1", terminal)]);
        var sent = JsonDocument.Parse(Assert.Single(_sent.Prompts).Prompt).RootElement;
        Assert.Equal(0, sent.GetProperty("options").GetArrayLength());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Empty(_pane.Keys);
    }

    // ---- rule 6 interleavings (Nadia's acceptance-4 try 1) ---------------------

    private static readonly string DialogB = Dialog.Replace("tests/UnitTests", "tests/IntegrationTests");

    // The screen is redrawn to another dialog AFTER the gate's fresh capture
    // (rule 6 passed against A) and BEFORE the key. On a route without a
    // single capture-and-press command, the last look before the key sees B,
    // so no key is sent at all: stale_prompt, and the watcher settles A as
    // gone for every phone on its next look.
    [Fact]
    public async Task A_redraw_between_the_gate_and_the_key_sends_no_key()
    {
        var captures = 0;
        var keys = new List<string>();
        // 1: the watcher's look; 2: the gate's fresh capture (rule 6 passes
        // against A); 3: the last look before the key, after the redraw.
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(++captures <= 2 ? Dialog : DialogB),
            (_, k) => { keys.Add(k); return Task.FromResult(true); }, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        var a = AnswerTo();
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(3, captures);
        Assert.Empty(keys);
        Assert.Equal((a.RequestId, AnswerGate.StalePrompt), (Assert.Single(_sent.Refusals).Rid, _sent.Refusals[0].Code));
        Assert.False(p.PendingFor("s1")!.Answered);
        Assert.Empty(_sent.Resolved);

        await p.OnScannedAsync(Snap());          // the watcher sees B: A is gone for every phone
        Assert.Equal((a.RequestId, "gone"), (Assert.Single(_sent.Resolved).Rid, _sent.Resolved[0].By));
    }

    // On tmux the capture and the key are one invocation, and tmux cannot make
    // the key conditional, so a redraw that lands after the gate but before
    // that invocation IS pressed. The in-invocation capture says so, and the
    // answer is then never reported as the phone's: resolved by unknown, with
    // a warning.
    [Fact]
    public async Task A_key_that_landed_on_another_dialog_is_never_reported_as_the_phones()
    {
        var keys = new List<string>();
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add,
            CaptureAndPress: (_, k, _) => { keys.Add(k); return Task.FromResult<(bool, string?)>((true, DialogB)); }), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        var a = AnswerTo();
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(["1"], keys);
        Assert.Equal((a.RequestId, "s1", "unknown"), Assert.Single(_sent.Resolved));
        Assert.Contains($"warning press-landed-elsewhere {a.RequestId} 1", _log);
        Assert.DoesNotContain(_log, l => l.Contains("phone:"));
        Assert.Equal(0, p.PendingCount);
    }

    // The same seam when the in-invocation capture IS the approved dialog: a
    // normal press, resolved by the phone.
    [Fact]
    public async Task A_key_that_landed_on_the_approved_dialog_is_the_phones()
    {
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add,
            CaptureAndPress: async (s, k, approved) => { var before = await _pane.Capture(s); return approved(before) ? (await _pane.Press(s, k), before) : (false, before); }),
            _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Equal(["1"], _pane.Keys);
        Assert.Equal("phone:" + PhoneId, Assert.Single(_sent.Resolved).By);
    }

    [Fact]
    public async Task A_failed_last_look_presses_nothing_and_is_no_effect()
    {
        var captures = 0;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(++captures <= 2 ? Dialog : null), _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());                     // capture 1
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());   // capture 2: the gate; 3: the last look fails
        Assert.Empty(_pane.Keys);
        Assert.Contains(_log, l => l.StartsWith("press-no-effect "));
    }

    [Theory]
    [InlineData("desk")]
    [InlineData("gone")]
    public async Task Every_resolve_carries_its_sealed_plaintext_with_the_ambers_label(string by)
    {
        await _p.OnScannedAsync(Snap());
        if (by == "gone") _pane.Screen = DialogB;
        await _p.OnScannedAsync(by == "gone" ? Snap() : Snap("idle"));
        var push = JsonDocument.Parse(Assert.Single(_sent.ResolvedPushes)!).RootElement;
        Assert.Equal((1, "resolved", _sent.Prompts[0].Rid, "s1", by, "orbweaver on Test Mac"),
            (push.GetProperty("v").GetInt32(), push.GetProperty("t").GetString(), push.GetProperty("request_id").GetString(),
             push.GetProperty("session_id").GetString(), push.GetProperty("by").GetString(), push.GetProperty("label").GetString()));
    }

    [Fact]
    public async Task A_phone_answer_resolve_and_an_unknown_one_carry_their_by_in_the_plaintext()
    {
        await _p.OnScannedAsync(Snap());
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Equal("phone:" + PhoneId, JsonDocument.Parse(_sent.ResolvedPushes.Single()!).RootElement.GetProperty("by").GetString());

        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add,
            CaptureAndPress: (_, _, _) => Task.FromResult<(bool, string?)>((true, DialogB))), _sent, "Test Mac");
        _pane.Screen = Dialog;
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(prompt: 1));
        Assert.Equal("unknown", JsonDocument.Parse(_sent.ResolvedPushes[^1]!).RootElement.GetProperty("by").GetString());
    }

    [Fact]
    public async Task A_cut_always_scope_goes_out_greyed_and_the_rest_stays_pressable()
    {
        _pane.Screen = AnswerGateTests.Screenshot("wt-grok-prompt.txt");
        await _p.OnScannedAsync([("s1", Status(source: SessionSource.Grok))]);
        var (_, _, prompt, push) = Assert.Single(_sent.Prompts);
        foreach (var json in new[] { prompt, push! })
        {
            var opts = JsonDocument.Parse(json).RootElement.GetProperty("options").EnumerateArray().ToList();
            var always = opts.Single(o => o.GetProperty("kind").GetString() == "always");
            Assert.True(always.GetProperty("scope_truncated").GetBoolean());
            Assert.All(opts.Where(o => o.GetProperty("kind").GetString() != "always"), o => Assert.False(o.TryGetProperty("scope_truncated", out _)));
        }
    }

    // ---- the settle check (lead's fix for QA's blank-gap rule-6 press) --------

    // The order that matters: the gate's capture, 150 ms, the second capture,
    // then the key with nothing in between.
    [Fact]
    public async Task The_key_follows_two_captures_150_ms_apart_with_nothing_between_the_second_and_it()
    {
        var events = new List<string>();
        var p = new PromptPipeline(new PromptPipeline.Seams(
            s => { events.Add("capture"); return _pane.Capture(s); },
            (s, k) => { events.Add("press " + k); return _pane.Press(s, k); },
            _pane.Type, () => _now, d => { events.Add($"delay {d.TotalMilliseconds}"); return Task.CompletedTask; }, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        events.Clear();
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Equal(["capture", "delay 150", "capture", "press 1", "delay 75", "capture", "delay 75", "capture"], events);
    }

    // Press to resolved used to cost a flat 500 ms. The recapture now looks every
    // 75 ms and resolves on the first look that shows the dialog gone.
    private PromptPipeline PipelineRecordingDelays(List<double> delays) =>
        new(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, d => { delays.Add(d.TotalMilliseconds); return Task.CompletedTask; }, _log.Add), _sent, "Test Mac");

    [Theory]
    [InlineData(0, 2)]   // gone at the first look, confirmed by the second
    [InlineData(1, 2)]
    [InlineData(3, 4)]   // gone from the third look: two more looks, no more
    [InlineData(7, 8)]   // gone from the last look inside the patience: it gets its confirming look
    public async Task A_press_is_resolved_on_the_second_consecutive_look_that_shows_the_dialog_gone(int clearAfterPolls, int polls)
    {
        var delays = new List<double>();
        var p = PipelineRecordingDelays(delays);
        await p.OnScannedAsync(Snap());
        _pane.ClearAfterPolls = clearAfterPolls;
        var a = AnswerTo();
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(Enumerable.Repeat(75d, polls).Prepend(150d), delays);
        Assert.Empty(_sent.Refusals);
        Assert.DoesNotContain(_log, l => l.StartsWith("press-no-effect"));
        Assert.Equal((a.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
    }

    // A look can land on a blank or half-drawn frame mid-redraw. One such frame
    // is not the dialog going away: here the pane blanks, shows the dialog again,
    // and only then clears, so the press resolves on the fourth look, not the first.
    [Fact]
    public async Task A_blank_frame_between_looks_is_not_the_dialog_going_away()
    {
        var delays = new List<double>();
        var looks = new Queue<string?>(["", Dialog, Cleared, Cleared]);
        var captures = 0;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(++captures <= 2 ? Dialog : looks.Dequeue()), _pane.Press, _pane.Type, () => _now,
            d => { delays.Add(d.TotalMilliseconds); return Task.CompletedTask; }, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        captures = 0;
        var a = AnswerTo();
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(Enumerable.Repeat(75d, 4).Prepend(150d), delays);
        Assert.Empty(_sent.Refusals);
        Assert.Equal((a.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
    }

    [Fact]
    public async Task A_dialog_still_up_after_the_patience_is_no_effect_after_exactly_seven_looks()
    {
        var delays = new List<double>();
        var p = PipelineRecordingDelays(delays);
        await p.OnScannedAsync(Snap());
        _pane.ClearAfterPolls = 8;   // one look past the patience
        var a = AnswerTo();
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(Enumerable.Repeat(75d, 7).Prepend(150d), delays);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Contains($"press-no-effect {a.RequestId}", _log);
        Assert.Empty(_sent.Resolved);
    }

    // QA's blank-gap case: the gate saw A, and 150 ms later the pane is being
    // respawned (blank) or already shows B. No key, stale_prompt.
    [Theory]
    [InlineData("blank")]
    [InlineData("other")]
    public async Task A_screen_that_did_not_settle_on_the_approved_dialog_gets_no_key(string second)
    {
        var captures = 0;
        var keys = new List<string>();
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(++captures <= 2 ? Dialog : second == "blank" ? "" : DialogB),
            (_, k) => { keys.Add(k); return Task.FromResult(true); }, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        var a = AnswerTo();
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Empty(keys);
        Assert.Equal((a.RequestId, AnswerGate.StalePrompt), (Assert.Single(_sent.Refusals).Rid, _sent.Refusals[0].Code));
        Assert.DoesNotContain(_sent.Resolved, r => r.By.StartsWith("phone:"));
    }

    [Fact]
    public async Task An_answer_that_throws_is_logged_and_does_not_block_the_next()
    {
        var fail = true;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            s => fail ? throw new InvalidOperationException("boom") : _pane.Capture(s), _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        fail = false;
        await p.OnScannedAsync(Snap());
        fail = true;
        var a = AnswerTo();
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Contains($"warning answer-failed {a.RequestId} InvalidOperationException", _log);
        fail = false;
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());   // the gate was released
        Assert.Equal(["1"], _pane.Keys);
    }

    [Fact]
    public async Task A_scan_that_throws_is_logged_and_the_next_scan_runs()
    {
        var fail = true;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            s => fail ? throw new InvalidOperationException("boom") : _pane.Capture(s), _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        Assert.Contains("warning scan-failed InvalidOperationException", _log);
        fail = false;
        await p.OnScannedAsync(Snap());
        Assert.Single(_sent.Prompts);
    }

    // A "press" line means a key went in. A settle refusal logs
    // settle-refused and no press line; a real press logs press after the key.
    [Fact]
    public async Task A_settle_refusal_logs_settle_refused_and_no_press_line()
    {
        var captures = 0;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(++captures <= 2 ? Dialog : DialogB), _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        var a = AnswerTo();
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Contains($"settle-refused {a.RequestId}", _log);
        Assert.DoesNotContain(_log, l => l.StartsWith("press "));
        Assert.Empty(_pane.Keys);
    }

    [Fact]
    public async Task The_press_line_comes_after_the_key()
    {
        var events = new List<string>();
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, (s, k) => { events.Add("key " + k); return _pane.Press(s, k); },
            _pane.Type, () => _now, _ => Task.CompletedTask, l => { if (l.StartsWith("press ")) events.Add("log press"); }), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Equal(["key 1", "log press"], events);
    }

    [Fact]
    public async Task An_answer_is_logged_the_moment_it_reaches_the_desk()
    {
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo();
        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);
        var at = _log.IndexOf($"answer {a.RequestId} from {PhoneId}");
        Assert.True(at >= 0);
        Assert.True(at < _log.FindIndex(l => l.StartsWith("press ")));
    }

    // Two sessions waiting on the same dialog text are two prompts: a device
    // run rotates sessions to stay under the relay's per-session throttle.
    [Fact]
    public async Task Two_sessions_on_identical_dialogs_mint_two_prompts()
    {
        await _p.OnScannedAsync([("s1", Status()), ("s2", Status())]);
        Assert.Equal(2, _sent.Prompts.Count);
        Assert.Equal(["s1", "s2"], _sent.Prompts.Select(p => p.Sid));
        Assert.NotEqual(_sent.Prompts[0].Rid, _sent.Prompts[1].Rid);
    }

    // ---- CB-321 addendum 2: the persona on the amber --------------------------

    private static readonly PushPersona Aurora =
        PushPersona.From("3f7a9c1e5b2d8046", "Aurora", "6a3f8c2d1e0b9a7f4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3")!;

    [Fact]
    public async Task An_amber_s_push_speaks_as_the_session_s_roster_persona()
    {
        var sender = new PersonaSender(sid => sid == "s1" ? Aurora : null);
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add),
            sender, "Test Mac");

        await p.OnScannedAsync([("s1", Status()), ("s2", Status())]);
        Assert.Equal(["s1", "s2"], sender.Asked.Order());
        var bySid = sender.Prompts.ToDictionary(x => x.Sid, x => x.Push!);
        var persona = JsonDocument.Parse(bySid["s1"]).RootElement.GetProperty("persona");
        Assert.Equal(("3f7a9c1e5b2d8046", "Aurora", Aurora.ImageHash),
            (persona.GetProperty("id").GetString(), persona.GetProperty("name").GetString(), persona.GetProperty("image_hash").GetString()));
        Assert.EndsWith(",\"persona\":" + Aurora.Json().ToJsonString() + "}", bySid["s1"]);   // the last key
        Assert.False(JsonDocument.Parse(bySid["s2"]).RootElement.TryGetProperty("persona", out _));
        var rid1 = sender.Prompts.Single(x => x.Sid == "s1").Rid;
        Assert.Contains(_log, l => l.StartsWith($"prompt {rid1} ", StringComparison.Ordinal) && l.EndsWith(" persona=3f7a9c avatar=yes", StringComparison.Ordinal));
        Assert.DoesNotContain(_log, l => l.Contains("Aurora", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_amber_whose_persona_had_to_go_still_goes_and_logs_dropped_and_one_with_no_e_logs_it_too()
    {
        // The session label carries the title, so a longer title eats the e
        // budget. Binary search for the shortest title at which the persona no
        // longer fits even with the detail and labels cut (frames-v6 amber
        // step 3): there the push must still go, without the persona.
        async Task<(string? Push, List<string> Log)> MintWith(int titleLength)
        {
            var log = new List<string>();
            var sender = new PersonaSender(_ => Aurora);
            var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, log.Add),
                sender, "Test Mac");
            await p.OnScannedAsync([("s1", Status(title: new string('y', titleLength)))]);
            return (Assert.Single(sender.Prompts).Push, log);
        }
        static bool HasPersona(string? push) => push is not null && JsonDocument.Parse(push).RootElement.TryGetProperty("persona", out _);

        int lo = 0, hi = 4000;
        Assert.True(HasPersona((await MintWith(lo)).Push));
        Assert.False(HasPersona((await MintWith(hi)).Push));
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) / 2;
            if (HasPersona((await MintWith(mid)).Push)) lo = mid; else hi = mid;
        }
        var (dropped, droppedLog) = await MintWith(hi);
        Assert.NotNull(dropped);                                             // e kept, persona gone
        Assert.Contains(droppedLog, l => l.StartsWith("prompt ", StringComparison.Ordinal) && !l.Contains(" no-e", StringComparison.Ordinal)
            && l.EndsWith(" persona=dropped", StringComparison.Ordinal));

        var (none, noneLog) = await MintWith(4000);                          // nothing fits: no e at all
        Assert.Null(none);
        Assert.Contains(noneLog, l => l.Contains(" no-e persona=dropped", StringComparison.Ordinal));
    }

    // ---- CB-323: what the activity frame is told about a minted prompt ---------

    // A sender that looks at the pipeline's activity view at the moment the
    // prompt goes, as RelayLink does when it writes the snapshot ahead of it.
    private sealed class PeekingSender : Sender, IPromptSender
    {
        public Func<string, ActivityPrompt?>? Peek;
        public readonly List<ActivityPrompt?> Seen = new();
        bool IPromptSender.Prompt(string r, string s, string p, string? push) { Seen.Add(Peek!(s)); return true; }
    }

    [Fact]
    public async Task A_minted_prompt_is_named_to_the_activity_frame_before_it_goes_and_until_it_settles()
    {
        var sender = new PeekingSender();
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), sender, "Test Mac");
        sender.Peek = p.ActivityFor;
        Assert.Null(p.ActivityFor("s1"));

        await p.OnScannedAsync(Snap());
        var seen = Assert.Single(sender.Seen)!;
        // The shim is frames-v3's pre-CB-313 layout, so its last line before
        // the question is the description (RelayActivityTests pins the rule
        // against every real capture).
        Assert.Equal(("Bash", RelayActivity.CommandOf(PromptFingerprint.Of(Dialog)!.Preview)), (seen.Tool, seen.Command));
        Assert.Equal("Run the unit tests", seen.Command);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{26}$", seen.RequestId);
        Assert.Equal(seen, p.ActivityFor("s1"));
        Assert.Null(p.ActivityFor("s2"));

        await p.OnScannedAsync(Snap("generating"));                    // answered at the desk
        Assert.Null(p.ActivityFor("s1"));
    }

    [Fact]
    public async Task A_prompt_the_phone_answered_is_no_longer_the_activity_frames()
    {
        await _p.OnScannedAsync(Snap());
        Assert.NotNull(_p.ActivityFor("s1"));
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Null(_p.ActivityFor("s1"));
    }

    [Fact]
    public async Task A_prompt_whose_key_landed_elsewhere_is_no_longer_the_activity_frames()
    {
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add,
            CaptureAndPress: (_, _, _) => Task.FromResult<(bool, string?)>((true, DialogB))), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        Assert.NotNull(p.ActivityFor("s1"));
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Null(p.ActivityFor("s1"));
    }

    // ---- CB-323: an AskUserQuestion form goes to the phone as a question --------

    private static JsonElement PromptJson(Sender sent, int i = 0) => JsonDocument.Parse(sent.Prompts[i].Prompt).RootElement;

    private static string[] Keys(JsonElement prompt) => prompt.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("key").GetString()!).ToArray();

    [Fact]
    public async Task A_question_goes_to_the_phone_with_its_own_choices_and_nothing_else()
    {
        _pane.Screen = PaneFixtures.MacColourQuestion;
        await _p.OnScannedAsync(Snap());
        var j = PromptJson(_sent);
        Assert.Equal(("question", "", "Which colour should the orb be?"),
            (j.GetProperty("kind").GetString(), j.GetProperty("tool").GetString(), j.GetProperty("preview").GetString()));
        Assert.Equal(["1", "2", "3"], Keys(j));
        Assert.All(j.GetProperty("options").EnumerateArray(), o => Assert.Equal("option", o.GetProperty("kind").GetString()));
        Assert.Equal(["Red", "Green", "Blue"], j.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("label").GetString()));
        var push = JsonDocument.Parse(_sent.Prompts[0].Push!).RootElement;
        Assert.Equal((PromptPipeline.AsksAQuestion, "Which colour should the orb be?"),
            (push.GetProperty("summary").GetString(), push.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task A_phones_choice_presses_its_digit_once_and_resolves_as_the_phones()
    {
        _pane.Screen = PaneFixtures.MacColourQuestion;
        await _p.OnScannedAsync(Snap());
        var a = AnswerTo(action: "option:2");
        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(["2"], _pane.Keys);
        Assert.Equal((a.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
        Assert.Empty(_sent.Refusals);
    }

    // The digit of "Type something." on an empty field declines the whole
    // form, and "Chat about this" leaves it: neither was offered, so neither
    // is pressed, whatever a phone sends.
    [Theory]
    [InlineData("option:4")]
    [InlineData("option:5")]
    [InlineData("approve")]
    public async Task Anything_the_question_did_not_offer_is_refused_and_presses_nothing(string action)
    {
        _pane.Screen = PaneFixtures.MacColourQuestion;
        await _p.OnScannedAsync(Snap());
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: action));
        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.ForbiddenOption, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task The_review_offers_Submit_answers_and_never_Cancel()
    {
        _pane.Screen = PaneFixtures.QaReview;
        await _p.OnScannedAsync(Snap());
        var j = PromptJson(_sent);
        var form = ChatTranscript.ParseAskForm(PaneFixtures.QaReview)!;
        Assert.Equal([form.SubmitAnswersKey!], Keys(j));
        Assert.Equal(PromptPipeline.QuestionPreview(form), j.GetProperty("preview").GetString());
        Assert.Contains("\u2192", j.GetProperty("preview").GetString()!);       // what is about to be sent is shown
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:" + form.CancelKey));
        Assert.Empty(_pane.Keys);
    }

    // ---- CB-323 frames-v7-questions: multi-select and typed answers ------------

    private static bool Flag(JsonElement prompt, string name) => prompt.TryGetProperty(name, out var f) && f.GetBoolean();

    [Fact]
    public async Task A_multi_select_question_goes_out_with_its_boxes_and_multi()
    {
        _pane.Screen = PaneFixtures.QaMultiSelect;
        await _p.OnScannedAsync(Snap());
        var j = PromptJson(_sent);
        Assert.Equal(["1", "2", "3"], Keys(j));                      // never "Type something" or "Chat about this"
        Assert.Equal((true, false), (Flag(j, "multi"), Flag(j, "text")));
        Assert.True(_p.PendingFor("s1")!.Multi);
    }

    // The live capture that found the "Next" row: a multi-select question
    // that is not the form's last goes out the same way, not as Open on desk.
    [Fact]
    public async Task A_live_multi_select_question_with_a_Next_row_goes_out_with_its_boxes()
    {
        _pane.Screen = PaneFixtures.MacMultiSelectNext;
        await _p.OnScannedAsync(Snap());
        var j = PromptJson(_sent);
        Assert.Equal(["1", "2", "3"], Keys(j));
        Assert.Equal((true, false), (Flag(j, "multi"), Flag(j, "text")));
    }

    [Theory]
    [InlineData("colour", true)]
    [InlineData("review", false)]
    [InlineData("permission", false)]
    public async Task Text_is_set_only_on_a_single_select_question_with_the_row(string screen, bool text)
    {
        _pane.Screen = screen switch { "colour" => PaneFixtures.QaFormQ1, "review" => PaneFixtures.QaReview, _ => Dialog };
        await _p.OnScannedAsync(Snap());
        var j = PromptJson(_sent);
        Assert.Equal((false, text), (Flag(j, "multi"), Flag(j, "text")));
        Assert.Equal(text, _p.PendingFor("s1")!.Text);
    }

    [Fact]
    public async Task Options_tick_the_boxes_read_them_back_and_commit()
    {
        var ticks = new List<string>();
        var p = WithPane(k =>
        {
            ticks.Add(k);
            if (k == "Right") return Cleared;
            return k == "1" ? PaneFixtures.QaMultiSelectOneTicked : PaneFixtures.QaMultiSelectDigitToggled;
        });
        await p.OnScannedAsync(Snap());
        var answer = AnswerToFrom(p, "options:1,2,3");
        await p.OnAnswerAsync(PhoneId, Phone.Public, answer);
        Assert.Equal(["1", "2", "3", "Right"], ticks);
        Assert.Equal((answer.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
        Assert.Contains($"press {answer.RequestId} commit", _log);
    }

    [Fact]
    public async Task Options_that_do_not_read_back_as_ticked_are_not_committed()
    {
        var keys = new List<string>();
        var p = WithPane(k => { keys.Add(k); return null; });      // nothing the keys do shows
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerToFrom(p, "options:2"));
        Assert.Equal(["2"], keys);                                  // no Right
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_sent.Resolved);
    }

    [Fact]
    public async Task Options_untick_a_box_that_was_ticked_and_is_not_wanted()
    {
        var keys = new List<string>();
        var p = WithPane(k => { keys.Add(k); return null; }, PaneFixtures.QaMultiSelectOneTicked);
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerToFrom(p, "options:2"));
        Assert.Equal(["1", "2"], keys);                             // 1 off, 2 on, in key order
    }

    [Fact]
    public async Task A_question_that_moved_on_before_the_press_presses_nothing()
    {
        var keys = new List<string>();
        var looks = 0;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(++looks <= 2 ? PaneFixtures.QaMultiSelect : PaneFixtures.QaReview),
            (_, k) => { keys.Add(k); return Task.FromResult(true); }, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerToFrom(p, "options:1"));
        Assert.Empty(keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task Other_goes_to_the_row_types_reads_back_and_enters()
    {
        var downs = 0;
        var keys = new List<string>();
        var typed = new List<string>();
        var screen = PaneFixtures.QaFormQ1;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen),
            (_, k) =>
            {
                keys.Add(k);
                if (k == "Down" && ++downs == 2) screen = PaneFixtures.QaCursorOnFreeText;
                if (k == "Enter") screen = Cleared;
                return Task.FromResult(true);
            },
            (_, t) => { typed.Add(t); screen = PaneFixtures.QaFreeTextTyped; return Task.FromResult(true); },
            () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        var a = AnswerToFrom(p, "other", "my own answer");
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.Equal(["Down", "Down", "Enter"], keys);
        Assert.Equal(["my own answer"], typed);
        Assert.Equal((a.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
        Assert.Contains($"press {a.RequestId} other", _log);
    }

    [Fact]
    public async Task Other_whose_text_never_shows_on_the_row_is_not_entered()
    {
        var keys = new List<string>();
        var downs = 0;
        var screen = PaneFixtures.QaFormQ1;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen),
            (_, k) => { keys.Add(k); if (k == "Down" && ++downs == 2) screen = PaneFixtures.QaCursorOnFreeText; return Task.FromResult(true); },
            (_, _) => Task.FromResult(true),                          // typed, but the row never shows it
            () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        var a = AnswerToFrom(p, "other", "my own answer");
        await p.OnAnswerAsync(PhoneId, Phone.Public, a);
        Assert.DoesNotContain("Enter", keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        // CB-406: the relay log says why, in numbers, and never the text.
        var why = Assert.Single(_log, l => l.StartsWith("readback ", StringComparison.Ordinal));
        Assert.Equal($"readback stage=typed read=form same-form=1 cursor=3 free=3 shown=15 wanted=13 prefix=0 rows=1 {a.RequestId}", why);
    }

    [Fact]
    public async Task Other_on_a_question_that_moved_on_presses_nothing()
    {
        var keys = new List<string>();
        var looks = 0;
        var p = new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(++looks <= 2 ? PaneFixtures.QaFormQ1 : PaneFixtures.QaMultiSelect),
            (_, k) => { keys.Add(k); return Task.FromResult(true); }, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerToFrom(p, "other", "x"));
        Assert.Empty(keys);
    }

    // A pipeline over the multi-select capture (or another start) whose key
    // presses move the screen as `after` says (null: the screen stays).
    private PromptPipeline WithPane(Func<string, string?> after, string? start = null)
    {
        var screen = start ?? PaneFixtures.QaMultiSelect;
        return new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screen),
            (_, k) => { if (after(k) is { } next) screen = next; return Task.FromResult(true); },
            _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), _sent, "Test Mac");
    }

    // A signed answer to the prompt the given pipeline just sent (the last one).
    private PhoneAnswer AnswerToFrom(PromptPipeline _, string action, string note = "")
    {
        var scope = action == AnswerGate.Other ? AnswerSigning.TellScope(note) : "";
        return AnswerTo(prompt: _sent.Prompts.Count - 1, action: action, scope: scope, note: note);
    }

    [Fact]
    public void Question_options_leave_out_free_text_chat_and_mode_and_a_review_without_Submit_offers_nothing()
    {
        var opts = new List<ChatPromptOption>
        {
            new("1", "Red"), new("2", "Auto mode", Mode: true), new("3", "Type something."), new("4", "Chat about this"),
        };
        var form = new AskForm(new ChatPrompt("Q?", opts), [], 0, "3", "4");
        Assert.Equal(["1"], PromptPipeline.QuestionOptions(form).Select(o => o.Key));
        Assert.Empty(PromptPipeline.QuestionOptions(form with { IsReview = true, SubmitAnswersKey = null }));
        Assert.Equal(["1"], PromptPipeline.QuestionOptions(form with { IsReview = true, SubmitAnswersKey = "1" }).Select(o => o.Key));
        Assert.Empty(PromptPipeline.QuestionOptions(form with { MultiSelect = true }));                       // no Submit row: no commit
        Assert.Equal(["1"], PromptPipeline.QuestionOptions(form with { MultiSelect = true, HasSubmitRow = true }).Select(o => o.Key));
    }

    [Fact]
    public void A_question_preview_leads_with_its_progress_when_the_form_says_which_question()
    {
        var withProgress = new[] { PaneFixtures.MiniAskForm, PaneFixtures.QaFormQ1, PaneFixtures.MacTwoQuestionsFirst, PaneFixtures.QaReview, PaneFixtures.MacColourQuestion }
            .Select(f => ChatTranscript.ParseAskForm(f)!).ToList();
        foreach (var form in withProgress)
        {
            var progress = AskFormView.ProgressOf(form);
            Assert.Equal(progress is null ? AskFormView.TitleOf(form) : progress + "\n" + AskFormView.TitleOf(form), PromptPipeline.QuestionPreview(form));
        }
        var synthetic = new AskForm(new ChatPrompt("Q?", [new ChatPromptOption("1", "A")]), [new AskTab("A", AskTabState.Open), new AskTab("B", AskTabState.Open)], 0, null, null);
        Assert.NotNull(AskFormView.ProgressOf(synthetic));
        Assert.Equal(AskFormView.ProgressOf(synthetic) + "\nQ?", PromptPipeline.QuestionPreview(synthetic));
    }

    // CB-323: the island names a question by the question, not by the form's
    // tab bar ("☐ Colour"), which is its preview's first line.
    [Fact]
    public async Task A_questions_activity_line_is_the_question()
    {
        _pane.Screen = PaneFixtures.MacColourQuestion;
        await _p.OnScannedAsync(Snap());
        var activity = _p.ActivityFor("s1")!;
        Assert.Equal(("", "Which colour should the orb be?"), (activity.Tool, activity.Command));
        Assert.Equal(JsonDocument.Parse(_sent.Prompts[0].Prompt).RootElement.GetProperty("request_id").GetString(), activity.RequestId);
    }

    // The press path's refusals, each from the screen it met: a pipeline whose
    // captures follow `screens` in order (the last repeats), with presses that
    // succeed or not as `pressWorks` says.
    private PromptPipeline Sequenced(string[] screens, List<string> keys, bool pressWorks = true)
    {
        var looks = 0;
        return new PromptPipeline(new PromptPipeline.Seams(
            _ => Task.FromResult<string?>(screens[Math.Min(looks++, screens.Length - 1)]),
            (_, k) => { keys.Add(k); return Task.FromResult(pressWorks); }, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add),
            _sent, "Test Mac");
    }

    // Mint (1 look), the gate's fresh capture (1), then what the press meets.
    [Theory]
    [InlineData("gone-before", "options:1")]      // the approved form is gone at the press: nothing pressed
    [InlineData("gone-in-formanswer", "options:1")]
    [InlineData("changed-in-formanswer", "options:1")]
    [InlineData("gone-after-a-tick", "options:1,2")]
    public async Task Options_meeting_another_screen_stop_and_say_stale(string when, string action)
    {
        var keys = new List<string>();
        string[] screens = when switch
        {
            "gone-before" => [PaneFixtures.QaMultiSelect, PaneFixtures.QaMultiSelect, Cleared],
            "gone-in-formanswer" => [PaneFixtures.QaMultiSelect, PaneFixtures.QaMultiSelect, PaneFixtures.QaMultiSelect, Cleared],
            "changed-in-formanswer" => [PaneFixtures.QaMultiSelect, PaneFixtures.QaMultiSelect, PaneFixtures.QaMultiSelect, PaneFixtures.QaReview],
            _ => [PaneFixtures.QaMultiSelect, PaneFixtures.QaMultiSelect, PaneFixtures.QaMultiSelect, PaneFixtures.QaMultiSelect, Cleared],
        };
        var p = Sequenced(screens, keys);
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerToFrom(p, action));
        Assert.Equal(when == "gone-after-a-tick" ? ["1"] : [], keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_sent.Resolved);
    }

    [Fact]
    public async Task A_tick_the_terminal_refuses_is_no_effect()
    {
        var keys = new List<string>();
        var p = Sequenced([PaneFixtures.QaMultiSelect], keys, pressWorks: false);
        await p.OnScannedAsync(Snap());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerToFrom(p, "options:1"));
        Assert.Equal(["1"], keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Contains(_log, l => l.StartsWith("press-no-effect", StringComparison.Ordinal));
    }

    // ---- CB-327 item 5: a form taller than the pane, minted from the transcript --

    // The session's real transcript rows, with the call still pending, beside a
    // real 23x30 capture whose question and first two options scrolled away.
    private static (string, SessionStatus)[] TallSnap() =>
        [("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "orbweaver",
            TranscriptPath = Cb327Captures.PathOf("ask-venue-pending.jsonl") })];

    [Fact]
    public async Task A_form_taller_than_the_pane_goes_out_with_the_transcripts_choices_and_its_digit_is_pressed()
    {
        _pane.Screen = Cb327Captures.Load("ask-venue-tall-w23h30");
        await _p.OnScannedAsync(TallSnap());
        var j = PromptJson(_sent);
        Assert.Equal("question", j.GetProperty("kind").GetString());
        Assert.Equal(["1", "2", "3", "4"], Keys(j));                      // never Type something or Chat about this
        Assert.Equal("Modern downtown hotel conference suite near restaurants and nightlife",
            j.GetProperty("options")[1].GetProperty("label").GetString());
        Assert.Equal("Question 1 of 4\nWhich venue style should we book for the team offsite?", j.GetProperty("preview").GetString());
        Assert.Equal((false, true), (Flag(j, "multi"), Flag(j, "text")));   // its free-text row reaches by digit (FormAnswer)

        // Option 2 is off screen; the digit still selects it (measured, see AskFormTranscript.Tall).
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:2"));
        Assert.Equal(["2"], _pane.Keys);
        Assert.Empty(_sent.Refusals);
        Assert.Single(_sent.Resolved);
    }

    [Fact]
    public async Task Without_its_transcript_a_form_taller_than_the_pane_sends_nothing()
    {
        _pane.Screen = Cb327Captures.Load("ask-venue-tall-w23h30");
        await _p.OnScannedAsync(Snap());
        Assert.Empty(_sent.Prompts);
    }

    [Fact]
    public async Task A_tall_form_that_moved_on_to_the_next_question_refuses_the_answer()
    {
        _pane.Screen = Cb327Captures.Load("ask-venue-tall-w23h30");
        await _p.OnScannedAsync(TallSnap());
        _pane.Screen = Cb327Captures.Load("ask-catering-tall-w23h30");
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:2"));
        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
    }

    // The real capture of the second question (Venue already answered by "2"),
    // its question and options 1-2 scrolled away. The prompt is that question,
    // matched by the labels still drawn, and a press goes to it; once the screen
    // shows another question the gate's fresh read refuses.
    [Fact]
    public async Task A_tall_form_on_its_second_question_is_minted_as_that_question_and_pressed_there()
    {
        _pane.Screen = Cb327Captures.Load("ask-catering-tall-w23h30");
        await _p.OnScannedAsync(TallSnap());
        var j = PromptJson(_sent);
        Assert.Equal("Question 2 of 4\nHow should we handle food and drinks during the offsite?", j.GetProperty("preview").GetString());
        Assert.Equal("Full-service catered buffet covering breakfast, lunch, and afternoon snacks",
            j.GetProperty("options")[0].GetProperty("label").GetString());

        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:1"));
        Assert.Equal(["1"], _pane.Keys);
        Assert.Empty(_sent.Refusals);
    }

    [Fact]
    public async Task A_tall_form_minted_on_its_second_question_refuses_once_the_screen_shows_another()
    {
        _pane.Screen = Cb327Captures.Load("ask-catering-tall-w23h30");
        await _p.OnScannedAsync(TallSnap());
        _pane.Screen = Cb327Captures.Load("ask-venue-tall-w23h30");
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:1"));
        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
    }

    // ---- CB-400: an overlay goes to the phone as a question with one Close -----

    private async Task ScanOverlay()
    {
        _pane.Screen = PaneFixtures.MobileOverlay80x50;
        await _p.OnScannedAsync(Snap());
    }

    [Fact]
    public async Task An_overlay_goes_out_as_one_question_frame_with_a_Close_option()
    {
        await ScanOverlay();

        var j = PromptJson(_sent);
        var fp = PromptFingerprint.Of(PaneFixtures.MobileOverlay80x50)!;
        Assert.Equal(("question", "", string.Join("\n", fp.Preview), fp.Hash),
            (j.GetProperty("kind").GetString(), j.GetProperty("tool").GetString(), j.GetProperty("preview").GetString(), j.GetProperty("screen_hash").GetString()));
        var option = Assert.Single(j.GetProperty("options").EnumerateArray());
        Assert.Equal(("Escape", "Close", "option"),
            (option.GetProperty("key").GetString(), option.GetProperty("label").GetString(), option.GetProperty("kind").GetString()));
        Assert.Equal("Get the Claude app on your phone", _p.ActivityFor("s1")!.Command);
    }

    [Fact]
    public async Task A_phones_Close_presses_Escape_once_and_resolves_as_the_phones()
    {
        await ScanOverlay();
        var a = AnswerTo(action: "option:Escape");

        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);

        Assert.Equal(["Escape"], _pane.Keys);
        Assert.Equal((a.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
        Assert.Empty(_sent.Refusals);
    }

    // Criterion 3's control: Esc at an idle prompt opens the rewind picker and
    // at a working session interrupts the turn, so an old Close must press nothing
    // once the overlay is gone.
    [Fact]
    public async Task A_Close_after_the_screen_went_back_to_the_prompt_is_stale_and_presses_nothing()
    {
        await ScanOverlay();
        var a = AnswerTo(action: "option:Escape");
        _pane.Screen = PaneFixtures.MobileAfterEsc;

        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);

        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_sent.Resolved);
    }

    [Fact]
    public async Task A_different_overlay_between_the_looks_presses_nothing()
    {
        await ScanOverlay();
        var a = AnswerTo(action: "option:Escape");
        _pane.Screen = PaneFixtures.MobileOverlay80x50.Replace("Get the Claude app on your phone", "Something else entirely");

        await _p.OnAnswerAsync(PhoneId, Phone.Public, a);

        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task The_state_leaving_waiting_resolves_the_overlay_at_the_desk()
    {
        await ScanOverlay();
        var rid = _sent.Prompts[0].Rid;

        await _p.OnScannedAsync(Snap("idle"));

        Assert.Equal((rid, "s1", "desk"), Assert.Single(_sent.Resolved));
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("deny")]
    [InlineData("tell")]
    [InlineData("always")]
    [InlineData("option:1")]
    [InlineData("option:Enter")]
    public async Task Anything_but_Close_is_refused_on_an_overlay_and_presses_nothing(string action)
    {
        await ScanOverlay();

        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: action, scope: action == "tell" ? AnswerSigning.TellScope("no") : "", note: action == "tell" ? "no" : ""));

        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.ForbiddenOption, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task A_Close_signed_by_another_phone_is_refused_and_presses_nothing()
    {
        await ScanOverlay();

        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:Escape", signer: Other));

        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.BadSignature, Assert.Single(_sent.Refusals).Code);
    }

    [Fact]
    public async Task An_overlay_on_a_route_that_cannot_press_goes_out_open_on_desk()
    {
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add,
            CanPress: _ => false), _sent, "Test Mac");
        _pane.Screen = PaneFixtures.MobileOverlay80x50;

        await p.OnScannedAsync(Snap());
        Assert.Equal(0, JsonDocument.Parse(Assert.Single(_sent.Prompts).Prompt).RootElement.GetProperty("options").GetArrayLength());
        await p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:Escape"));

        Assert.Empty(_pane.Keys);
        Assert.Equal(AnswerGate.ForbiddenOption, Assert.Single(_sent.Refusals).Code);
    }

    // The lead's rule: a screen someone opened on purpose at the desk never
    // buzzes a phone. It is a pending prompt with Close in the app and resolves when
    // closed at the desk, both without a push. A dialog's push is untouched.
    [Fact]
    public async Task An_overlay_goes_out_and_resolves_with_no_push_while_a_dialog_keeps_its_push()
    {
        await ScanOverlay();
        var rid = _sent.Prompts[0].Rid;
        Assert.Equal([rid], _sent.QuietPrompts);
        Assert.Null(_sent.Prompts[0].Push);
        Assert.Contains($"prompt {rid} {PromptFingerprint.Of(PaneFixtures.MobileOverlay80x50)!.Hash} quiet ", _log.Single(l => l.StartsWith("prompt ")) + " ");

        await _p.OnScannedAsync(Snap("idle"));          // closed at the desk
        Assert.Equal([rid], _sent.QuietResolved);
        Assert.Null(_sent.ResolvedPushes[0]);

        // the control: a numbered dialog, same pipeline, push and resolve push as before
        var dialog = new Sender();
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), dialog, "Test Mac");
        _pane.Screen = Dialog;
        await p.OnScannedAsync(Snap());
        Assert.NotNull(Assert.Single(dialog.Prompts).Push);
        Assert.Empty(dialog.QuietPrompts);
        await p.OnScannedAsync(Snap("idle"));
        Assert.Empty(dialog.QuietResolved);
        Assert.NotNull(Assert.Single(dialog.ResolvedPushes));
    }

    [Fact]
    public async Task A_resent_overlay_and_a_phones_close_stay_quiet()
    {
        await ScanOverlay();
        await _p.ResendPendingAsync();
        Assert.Equal(2, _sent.QuietPrompts.Count);
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:Escape"));
        Assert.Single(_sent.QuietResolved);
    }

    // A sender that knows no quiet form (it implements only the alerting calls):
    // the default members fall back to them with no sealed push, so the overlay
    // still reaches the phone and its resolve still goes out, only without a
    // plaintext. RelayClient overrides both to send push none instead.
    private sealed class AlertOnlySender : IPromptSender
    {
        public readonly List<(string Rid, string? Push)> Prompts = new();
        public readonly List<(string Rid, string By, string? Push)> Resolved = new();
        bool IPromptSender.Prompt(string r, string s, string p, string? push) { Prompts.Add((r, push)); return true; }
        void IPromptSender.Resolved(string r, string s, string by, string? push) => Resolved.Add((r, by, push));
        void IPromptSender.Refusal(string ph, string r, string s, string code) { }
        bool IPromptSender.PromptTo(string ph, string r, string s, string p) => true;
    }

    [Fact]
    public async Task A_sender_with_no_quiet_form_gets_the_overlay_and_its_resolve_with_no_plaintext()
    {
        var sender = new AlertOnlySender();
        var p = new PromptPipeline(new PromptPipeline.Seams(_pane.Capture, _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), sender, "Test Mac");
        _pane.Screen = PaneFixtures.MobileOverlay80x50;

        await p.OnScannedAsync(Snap());
        var (rid, push) = Assert.Single(sender.Prompts);
        Assert.Null(push);

        await p.OnScannedAsync(Snap("idle"));
        Assert.Equal((rid, "desk", (string?)null), Assert.Single(sender.Resolved));
    }

    // Addendum 4: a press that changed nothing on an overlay is refused stale_prompt
    // but leaves the prompt answerable; the same on a permission prompt does not.
    [Fact]
    public async Task A_no_effect_close_leaves_the_overlay_answerable_for_a_second_try()
    {
        await ScanOverlay();
        _pane.Stuck = true;
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(action: "option:Escape"));
        Assert.Equal(AnswerGate.StalePrompt, Assert.Single(_sent.Refusals).Code);
        Assert.Equal(["Escape"], _pane.Keys);
        Assert.False(_p.PendingFor("s1")!.Answered);

        _pane.Stuck = false;
        var second = AnswerTo(action: "option:Escape");
        await _p.OnAnswerAsync(PhoneId, Phone.Public, second);

        Assert.Equal(["Escape", "Escape"], _pane.Keys);      // decided, not refused not_pending
        Assert.Equal((second.RequestId, "s1", "phone:" + PhoneId), Assert.Single(_sent.Resolved));
        Assert.Single(_sent.Refusals);
    }

    [Fact]
    // CB-400 pinned the opposite here, as a control for its overlay rule. CB-406
    // reversed it for every prompt: a permission prompt left answered after a
    // press with no effect could never be retried, and was never resolved for
    // the phones when the dialog left (two prompts stuck on Warren's phone).
    // A retry is decided against a fresh read like any answer; a racing
    // duplicate is still refused (Two_answers_racing_press_exactly_once).
    public async Task A_no_effect_press_on_a_permission_prompt_is_retried_like_an_overlay()
    {
        await _p.OnScannedAsync(Snap());
        _pane.Stuck = true;
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());
        Assert.Equal(AnswerGate.StalePrompt, _sent.Refusals[0].Code);
        Assert.False(_p.PendingFor("s1")!.Answered);

        _pane.Stuck = false;
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo());

        Assert.Single(_sent.Refusals);
        Assert.Equal(["1", "1"], _pane.Keys);
    }

    // ---- addendum 6: re-mint an expired overlay, resend to a phone on presence --

    [Fact]
    public async Task An_overlay_still_up_when_its_prompt_expires_is_settled_and_minted_again_quietly()
    {
        await ScanOverlay();
        var oldRid = _sent.Prompts[0].Rid;

        _now = _now.AddSeconds(1800);
        await _p.OnScannedAsync(Snap());

        Assert.Equal([oldRid], _sent.QuietResolved);
        Assert.Equal("gone", _sent.Resolved.Single().By);
        Assert.Equal(2, _sent.QuietPrompts.Count);
        var fresh = _sent.Prompts[1];
        Assert.NotEqual(oldRid, fresh.Rid);
        Assert.Equal(_now.ToUnixTimeSeconds() + 1800, JsonDocument.Parse(fresh.Prompt).RootElement.GetProperty("expires_at").GetInt64());
        Assert.Null(fresh.Push);
        Assert.Equal(fresh.Rid, _p.PendingFor("s1")!.RequestId);

        // An answer naming the old request is not pending; the new one presses.
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(prompt: 0, action: "option:Escape"));
        Assert.Equal(AnswerGate.NotPending, Assert.Single(_sent.Refusals).Code);
        Assert.Empty(_pane.Keys);
        await _p.OnAnswerAsync(PhoneId, Phone.Public, AnswerTo(prompt: 1, action: "option:Escape"));
        Assert.Equal(["Escape"], _pane.Keys);
    }

    [Fact]
    public async Task One_second_before_the_overlay_expires_nothing_is_sent()
    {
        await ScanOverlay();
        _now = _now.AddSeconds(1799);
        await _p.OnScannedAsync(Snap());
        Assert.Single(_sent.Prompts);
        Assert.Empty(_sent.Resolved);
    }

    [Fact]
    public async Task An_expired_overlay_whose_screen_is_gone_settles_at_the_desk_and_mints_nothing()
    {
        await ScanOverlay();
        _now = _now.AddSeconds(1800);
        _pane.Screen = PaneFixtures.MobileAfterEsc;       // the session still says waiting

        await _p.OnScannedAsync(Snap());

        Assert.Equal("desk", Assert.Single(_sent.Resolved).By);
        Assert.Single(_sent.Prompts);
        Assert.Null(_p.PendingFor("s1"));
    }

    [Fact]
    public async Task An_expired_overlay_whose_session_stopped_waiting_settles_at_the_desk()
    {
        await ScanOverlay();
        _now = _now.AddSeconds(1800);
        await _p.OnScannedAsync(Snap("idle"));
        Assert.Equal("desk", Assert.Single(_sent.Resolved).By);
        Assert.Single(_sent.Prompts);
    }

    [Theory]
    [InlineData("dialog")]
    [InlineData("question")]
    public async Task An_expired_permission_prompt_or_question_whose_screen_stands_keeps_its_id(string shape)
    {
        _pane.Screen = shape == "dialog" ? Dialog : PaneFixtures.MacColourQuestion;
        await _p.OnScannedAsync(Snap());
        var rid = _p.PendingFor("s1")!.RequestId;

        _now = _now.AddSeconds(3600);
        await _p.OnScannedAsync(Snap());

        Assert.Single(_sent.Prompts);
        Assert.Empty(_sent.Resolved);
        Assert.Equal(rid, _p.PendingFor("s1")!.RequestId);
    }

    private PromptPipeline TwoSessionPipeline(Sender sender)
    {
        string? Screen(SessionStatus s) => s.Title == "overlay" ? PaneFixtures.MobileOverlay80x50 : Dialog;
        return new PromptPipeline(new PromptPipeline.Seams(s => Task.FromResult(Screen(s)), _pane.Press, _pane.Type, () => _now, _ => Task.CompletedTask, _log.Add), sender, "Test Mac");
    }

    private static (string, SessionStatus)[] TwoSessions() =>
        [("so", Status(title: "overlay")), ("sd", Status(title: "dialog"))];

    // CB-401's replay (ResendPendingToAsync) is what carries a pending prompt to a phone that
    // comes online, and it carries an overlay's too: same request id, same bytes, to that phone
    // alone, through PromptTo, which sends with push none and no e.
    [Fact]
    public async Task An_overlay_prompt_rides_the_replay_to_a_returning_phone_with_its_own_request_id()
    {
        var sender = new Sender();
        var p = TwoSessionPipeline(sender);
        await p.OnScannedAsync(TwoSessions());
        var overlay = sender.Prompts.Single(x => x.Sid == "so");

        await p.ResendPendingToAsync("ph_a");

        Assert.Contains(("ph_a", overlay.Rid, "so", overlay.Prompt), sender.PromptsTo);
        Assert.Equal(2, sender.PromptsTo.Count);              // and the permission prompt, as CB-401 designed
        Assert.Equal(2, sender.Prompts.Count);                // nothing went out through the alerting or quiet mint again
    }

    // And the desk-welcome replay (ResendPendingAsync, which does send alerts) keeps an
    // overlay quiet: PromptQuiet, never the alerting call.
    [Fact]
    public async Task The_welcome_replay_keeps_an_overlay_quiet_and_a_permission_prompt_alerting()
    {
        var sender = new Sender();
        var p = TwoSessionPipeline(sender);
        await p.OnScannedAsync(TwoSessions());
        var quietBefore = sender.QuietPrompts.Count;
        sender.Prompts.Clear();

        await p.ResendPendingAsync();

        Assert.Equal(quietBefore + 1, sender.QuietPrompts.Count);          // the overlay, quiet again
        Assert.Equal(2, sender.Prompts.Count);
        Assert.Null(sender.Prompts.Single(x => x.Sid == "so").Push);
        Assert.NotNull(sender.Prompts.Single(x => x.Sid == "sd").Push);
    }

    // The frame says which prompts are silent: `quiet` is present and true on an overlay
    // and absent altogether on a permission prompt or a question, and a replay is the
    // minted plaintext byte for byte, so it carries the flag too.
    [Fact]
    public async Task Only_an_overlays_frame_carries_quiet_and_a_replay_carries_it_unchanged()
    {
        var sender = new Sender();
        var p = TwoSessionPipeline(sender);
        await p.OnScannedAsync(TwoSessions());
        var overlay = sender.Prompts.Single(x => x.Sid == "so");
        var dialog = sender.Prompts.Single(x => x.Sid == "sd");
        Assert.True(JsonDocument.Parse(overlay.Prompt).RootElement.GetProperty("quiet").GetBoolean());
        Assert.False(JsonDocument.Parse(dialog.Prompt).RootElement.TryGetProperty("quiet", out _));

        _pane.Screen = PaneFixtures.MacColourQuestion;
        await _p.OnScannedAsync(Snap());
        Assert.False(JsonDocument.Parse(_sent.Prompts[0].Prompt).RootElement.TryGetProperty("quiet", out _));

        await p.ResendPendingToAsync("ph_a");
        Assert.Equal(overlay.Prompt, sender.PromptsTo.Single(x => x.Sid == "so").Prompt);
        Assert.Contains("\"quiet\":true", sender.PromptsTo.Single(x => x.Sid == "so").Prompt);
    }

    // CB-429: the plan-approval dialog draws the plan above its rule, so the preview
    // held only the question and the phone could not approve knowingly. The plan is
    // the transcript's pending ExitPlanMode `input.plan`.
    private const string PlanPane =
        "────────────────────────────────────────────────────────────────────\n" +
        " Claude has written up a plan and is ready to execute. Would you like to proceed?\n\n" +
        " ❯ 1. Yes, and use auto mode\n   2. Yes, manually approve edits\n   3. Tell Claude what to change\n\n" +
        " ctrl+g to edit in nano · ~/.claude/plans/x.md\n";

    private static string PlanTranscript(bool answered)
    {
        var path = Path.Combine(Path.GetTempPath(), "cb429-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var rows = new List<string>
        {
            JsonSerializer.Serialize(new { message = new { content = new object[] { new { type = "tool_use", id = "tu1", name = "ExitPlanMode", input = new { plan = "1. Add the plan key\n2. Cover it with a test" } } } } })
        };
        if (answered)
            rows.Add(JsonSerializer.Serialize(new { message = new { content = new object[] { new { type = "tool_result", tool_use_id = "tu1" } } } }));
        File.WriteAllLines(path, rows);
        return path;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/nonexistent/cb429-missing.jsonl")]
    public async Task A_plan_approval_prompt_without_a_readable_transcript_keeps_the_screen_preview(string? path)
    {
        _pane.Screen = PlanPane;
        await _p.OnScannedAsync([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "orbweaver", TranscriptPath = path })]);
        var preview = JsonDocument.Parse(Assert.Single(_sent.Prompts).Prompt).RootElement.GetProperty("preview").GetString()!;
        Assert.Contains("Would you like to proceed?", preview);
        Assert.DoesNotContain("Add the plan key", preview);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_plan_approval_prompt_carries_the_pending_plan_in_its_preview(bool answered, bool carriesPlan)
    {
        var path = PlanTranscript(answered);
        try
        {
            _pane.Screen = PlanPane;
            await _p.OnScannedAsync([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "orbweaver", TranscriptPath = path })]);
            var preview = JsonDocument.Parse(Assert.Single(_sent.Prompts).Prompt).RootElement.GetProperty("preview").GetString()!;
            Assert.Contains("Would you like to proceed?", preview);
            Assert.Equal(carriesPlan, preview.Contains("1. Add the plan key\n2. Cover it with a test"));
        }
        finally { File.Delete(path); }
    }

    // The real ExitPlanMode row (Captures/cb429): pending, the phone's preview carries the plan;
    // answered, it does not.
    [Theory]
    [InlineData("plan-pending.jsonl", true)]
    [InlineData("plan-answered.jsonl", false)]
    public async Task A_plan_approval_prompt_over_a_real_ExitPlanMode_row_carries_the_plan_only_while_pending(string file, bool carriesPlan)
    {
        _pane.Screen = PlanPane;
        await _p.OnScannedAsync([("s1", new SessionStatus { State = "waiting", Source = SessionSource.ClaudeCode, Title = "orbweaver", TranscriptPath = Cb429Captures.PathOf(file) })]);
        var preview = JsonDocument.Parse(Assert.Single(_sent.Prompts).Prompt).RootElement.GetProperty("preview").GetString()!;
        // The real plan is 8641 chars and the phone frame's preview is bounded (PromptFrames.MaxPreview),
        // so the question leads, the frame cuts the plan's tail with an ellipsis, and the opening of the
        // plan is what is checked.
        var opening = Cb429Captures.Plan()[..1000];
        Assert.Equal(carriesPlan, preview.Contains(opening));
        Assert.Contains("Would you like to proceed?", preview);
        if (carriesPlan)
        {
            // Led by the question, a long plan loses its own tail and the card still asks.
            Assert.True(preview.IndexOf("Would you like to proceed?", StringComparison.Ordinal) < preview.IndexOf(opening, StringComparison.Ordinal));
            Assert.Equal(PromptFrames.MaxPreview, preview.Length);
            Assert.EndsWith("…", preview);
        }
    }

    // ---- CB-508: a waiting session that gets no prompt says why in the log ---------

    [Fact]
    public async Task A_waiting_session_whose_pane_cannot_be_read_logs_why_once()
    {
        _pane.Screen = null;
        await _p.OnScannedAsync(Snap());
        await _p.OnScannedAsync(Snap());
        Assert.Empty(_sent.Prompts);
        Assert.Equal("no-prompt s1 no-screen pane=none", Assert.Single(_log, l => l.StartsWith("no-prompt")));
    }

    [Fact]
    public async Task A_waiting_session_that_is_not_a_local_cli_logs_why()
    {
        await _p.OnScannedAsync([("s1", Status(source: SessionSource.Paperclip))]);
        Assert.Empty(_sent.Prompts);
        Assert.Equal("no-prompt s1 not-local-cli", Assert.Single(_log, l => l.StartsWith("no-prompt")));
    }

    [Fact]
    public async Task A_waiting_session_with_no_dialog_on_screen_logs_the_transcript_reason()
    {
        _pane.Screen = Cleared;
        await _p.OnScannedAsync(Snap());
        Assert.Empty(_sent.Prompts);
        Assert.Equal("no-prompt s1 no-dialog no-transcript-path", Assert.Single(_log, l => l.StartsWith("no-prompt")));
    }

    [Fact]
    public async Task A_form_with_text_typed_in_its_free_text_field_logs_why_it_was_not_offered()
    {
        _pane.Screen = PaneFixtures.TeamLeadNarrowFreeTextTyped;
        await _p.OnScannedAsync(Snap());
        Assert.Empty(_sent.Prompts);
        Assert.Equal("no-prompt s1 editing-free-text", Assert.Single(_log, l => l.StartsWith("no-prompt")));
    }

    [Fact]
    public async Task A_scan_that_finds_another_still_running_logs_scan_busy_once()
    {
        _pane.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _p.OnScannedAsync(Snap());
        await _p.OnScannedAsync(Snap());
        await _p.OnScannedAsync(Snap());
        _pane.Hold.SetResult();
        await first;
        Assert.Equal("no-prompt - scan-busy", Assert.Single(_log, l => l.StartsWith("no-prompt")));
    }

    [Fact]
    public async Task A_reason_is_logged_again_after_the_session_minted_a_prompt()
    {
        _pane.Screen = null;
        await _p.OnScannedAsync(Snap());
        _pane.Screen = PaneFixtures.MacColourQuestion;
        await _p.OnScannedAsync(Snap());
        Assert.Single(_sent.Prompts);
        _pane.Screen = null;
        await _p.OnScannedAsync(Snap("idle"));
        await _p.OnScannedAsync(Snap());
        Assert.Equal(2, _log.Count(l => l.StartsWith("no-prompt")));
    }
}
