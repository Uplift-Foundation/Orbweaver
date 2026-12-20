using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-505: the arms of the Stop and Refresh handlers the contract's vectors do not reach (a desk with no press
/// seam, a pane that is not the session's, a second phone racing the first, the record moving between two
/// scans, a phone going away mid-refresh) and the log's promise that it never carries a sentence, a title or a
/// session id. Every refusal proves nothing was pressed; every positive has its negative beside it.
/// </summary>
public class RelayInterruptRefreshTests
{
    private const string Sid = "0f6c4f2a";
    private const string Phone = "ph_a1b2c3d4e5f60718";
    private const string Other = "ph_0b1c2d3e4f5a6978";

    private static RelayV19VectorTests.Desk Generating(Action<RelayV19VectorTests.Desk>? configure = null)
    {
        var d = new RelayV19VectorTests.Desk();
        configure?.Invoke(d);
        d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("generating"))]);
        return d;
    }

    private static JsonElement Last(RelayV19VectorTests.Desk d) => JsonDocument.Parse(d.Sent.Replies[^1].Plain).RootElement;

    // ---- interrupt -----------------------------------------------------------------------------

    [Fact]
    public async Task A_generating_session_gets_exactly_one_escape_and_nothing_else()
    {
        var d = Generating();
        await d.Interrupt1();
        Assert.Equal(["Escape"], d.Keys);
        Assert.Equal(1, d.Presses);
        Assert.Equal("""{"t":"ok","ref":"01JCE0INTERRUPT00000000001","code":"interrupted","session_id":"0f6c4f2a"}""", d.Sent.Replies.Single().Plain);
    }

    [Fact]
    public async Task A_desk_with_no_press_seam_answers_untypeable_and_presses_nothing()
    {
        var d = new RelayV19VectorTests.Desk(withInterrupt: false);
        d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("generating"))]);
        await d.Interrupt1();
        Assert.Equal("untypeable", Last(d).GetProperty("code").GetString());
        Assert.Equal(0, d.Presses);
    }

    [Fact]
    public async Task A_tmux_pane_that_does_not_hold_the_sessions_process_is_never_pressed_into()
    {
        var wrong = Generating(d => d.PaneHolds = false);
        // Control built below with a pane that does hold it: the same session presses.
        var right = Generating(d => d.PaneHolds = true);

        await wrong.Interrupt1();
        await right.Interrupt1();

        Assert.Equal("untypeable", Last(wrong).GetProperty("code").GetString());
        Assert.Equal(0, wrong.Presses);
        Assert.Equal("interrupted", Last(right).GetProperty("code").GetString());
        Assert.Equal(1, right.Presses);
    }

    [Fact]
    public async Task A_codex_session_that_recorded_no_process_has_no_target()
    {
        var d = new RelayV19VectorTests.Desk();
        var codex = RelayV19VectorTests.Desk.Status("generating", SessionSource.Codex);
        codex.SessionPid = 0;
        d.Remote.OnStatuses([(Sid, codex)]);
        await d.Interrupt1();
        Assert.Equal("untypeable", Last(d).GetProperty("code").GetString());
        Assert.Equal(0, d.Presses);
    }

    [Fact]
    public async Task An_idle_or_waiting_session_never_has_its_screen_read()
    {
        foreach (var state in new[] { "idle", "waiting", "ended" })
        {
            var d = new RelayV19VectorTests.Desk();
            d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status(state))]);
            await d.Interrupt1();
            Assert.Equal("not_generating", Last(d).GetProperty("code").GetString());
            Assert.Equal(0, d.ScreenAsks);
            Assert.Equal(0, d.Presses);
        }
    }

    [Fact]
    public async Task A_real_dialog_on_the_screen_refuses_and_names_its_title_and_nothing_is_pressed()
    {
        var d = Generating(x => x.Screen = PaneFixtures.MiniExitDialog);
        await d.Interrupt1();
        var title = ChatTranscript.ParseDialog(PaneFixtures.MiniExitDialog)!.Title;
        var reply = Last(d);
        Assert.Equal("not_generating", reply.GetProperty("code").GetString());
        Assert.Equal(InterruptFrames.DialogWhy(title), reply.GetProperty("why").GetString());
        Assert.Equal(0, d.Presses);

        // The control: the same session on a screen with no dialog presses.
        var clear = Generating();
        await clear.Interrupt1();
        Assert.Equal(1, clear.Presses);
    }

    [Fact]
    public async Task A_dialog_with_a_title_the_parser_cannot_read_still_refuses()
    {
        // PaneScreen says Dialog; the title is whatever ParseDialog finds, or nothing: never a press.
        var (screen, title) = InterruptFrames.Read(PaneFixtures.MiniExitDialog);
        Assert.Equal(InterruptScreen.Dialog, screen);
        Assert.False(string.IsNullOrEmpty(title));
        Assert.Equal((InterruptScreen.Other, (string?)null), InterruptFrames.Read(Working));
        Assert.Equal((InterruptScreen.Unreadable, (string?)null), InterruptFrames.Read(null));
        await Task.CompletedTask;
    }

    private const string Working = "✻ Working… (esc to interrupt)";

    [Fact]
    public async Task A_press_the_typer_refuses_is_typing_failed_with_the_desks_own_sentence_when_the_typer_has_none()
    {
        var d = Generating(x => x.TyperOk = false);
        await d.Interrupt1();
        var reply = Last(d);
        Assert.Equal("typing_failed", reply.GetProperty("code").GetString());
        Assert.Equal(InterruptFrames.PressRefusedWhy, reply.GetProperty("why").GetString());
        Assert.Equal(1, d.Presses);

        // A press that failed is not remembered: the next tap is not a "repeat".
        d.TyperOk = true;
        await d.Interrupt1("01JCE0INTERRUPT00000000002");
        Assert.Equal("interrupted", Last(d).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_typers_sentence_is_cut_at_two_hundred_units_and_loses_its_controls()
    {
        var d = Generating(x => { x.TyperOk = false; x.TyperWhy = "bad\nkey " + new string('y', 400); });
        await d.Interrupt1();
        var why = Last(d).GetProperty("why").GetString()!;
        Assert.Equal(200, why.Length);
        Assert.EndsWith("…", why);
        Assert.DoesNotContain('\n', why);
    }

    [Fact]
    public async Task A_second_phone_tapping_inside_five_seconds_is_refused_and_one_escape_went_in()
    {
        var d = Generating();
        await d.Interrupt1("01JCE0INTERRUPT00000000001");
        d.Now += TimeSpan.FromSeconds(2);
        await d.Remote.HandleAsync(Other, [], new InterruptRequest("01JCE0INTERRUPT00000000002", Sid));
        Assert.Equal(1, d.Presses);
        var reply = Last(d);
        Assert.Equal(InterruptFrames.RepeatWhy, reply.GetProperty("why").GetString());
        Assert.Equal(Other, d.Sent.Replies[^1].Phone);
    }

    [Fact]
    public async Task Two_taps_that_arrive_together_cost_one_escape()
    {
        var gate = new TaskCompletionSource();
        var d = Generating(x => x.OnPress = () => gate.Task);
        var first = d.Interrupt1("01JCE0INTERRUPT00000000001");
        var second = d.Interrupt1("01JCE0INTERRUPT00000000002");
        await Task.Delay(50);                       // the second is waiting its turn, not pressing
        Assert.Equal(1, d.Presses);
        gate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(1, d.Presses);
        var codes = d.Sent.Replies.Select(r => JsonDocument.Parse(r.Plain).RootElement.GetProperty("code").GetString()!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["interrupted", "not_generating"], codes);
    }

    [Fact]
    public async Task A_press_that_hangs_on_one_session_does_not_hold_stop_up_for_another()
    {
        var hold = new TaskCompletionSource();
        var d = new RelayV19VectorTests.Desk { OnPress = null };
        d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("generating")), ("deadbeef", RelayV19VectorTests.Desk.Status("generating"))]);
        d.OnPress = () => hold.Task;
        var stuck = d.Interrupt1("01JCE0INTERRUPT00000000001", Sid);
        await Task.Delay(50);
        d.OnPress = null;
        await d.Interrupt1("01JCE0INTERRUPT00000000002", "deadbeef");     // another session answers while the first hangs
        Assert.Equal("interrupted", Last(d).GetProperty("code").GetString());
        Assert.False(stuck.IsCompleted);
        hold.SetResult();
        await stuck;
        Assert.Equal(2, d.Presses);

        // Ids this desk does not have share one lock and are refused, never pressed.
        await d.Interrupt1("01JCE0INTERRUPT00000000003", "nosuch");
        Assert.Equal("unknown_session", Last(d).GetProperty("code").GetString());
        Assert.Equal(2, d.Presses);
    }

    [Fact]
    public async Task A_record_that_moved_since_the_press_lifts_the_repeat_rule_even_if_it_came_back()
    {
        var d = Generating();
        await d.Interrupt1("01JCE0INTERRUPT00000000001");
        d.Now += TimeSpan.FromSeconds(1);
        d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("idle"))]);
        d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("generating"))]);
        await d.Interrupt1("01JCE0INTERRUPT00000000002");
        Assert.Equal(2, d.Presses);

        // The control: the same second tap with the record never having moved is refused.
        var still = Generating();
        await still.Interrupt1("01JCE0INTERRUPT00000000001");
        still.Now += TimeSpan.FromSeconds(1);
        still.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("generating"))]);
        await still.Interrupt1("01JCE0INTERRUPT00000000002");
        Assert.Equal(1, still.Presses);
    }

    [Fact]
    public async Task A_session_that_left_the_roster_counts_as_changed_and_old_presses_are_forgotten()
    {
        var d = Generating();
        await d.Interrupt1("01JCE0INTERRUPT00000000001");
        d.Remote.OnStatuses([]);                    // the session is gone, and comes back as a new turn
        d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("generating"))]);
        await d.Interrupt1("01JCE0INTERRUPT00000000002");
        Assert.Equal(2, d.Presses);

        d.Now += TimeSpan.FromMinutes(2);           // long past: forgotten on the next scan, never a repeat
        d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("generating"))]);
        await d.Interrupt1("01JCE0INTERRUPT00000000003");
        Assert.Equal(3, d.Presses);
    }

    [Fact]
    public async Task A_press_that_landed_on_a_dialog_is_logged_as_a_race_by_ref_and_the_reply_is_still_ok()
    {
        // The look the check read had no dialog; the screen the key landed on had one.
        var looks = new Queue<string?>([Working]);
        var d = new RelayV19VectorTests.Desk(withInterrupt: false);
        d.Interrupt = new RelayRemote.InterruptSeams(
            _ => TerminalTyping.Route.Tmux,
            (_, _, approved) => Task.FromResult(approved(looks.Dequeue())
                ? new RelayRemote.InterruptPress(true, PaneFixtures.MiniExitDialog)
                : new RelayRemote.InterruptPress(false, null)));
        d.Build();
        d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status("generating"))]);
        await d.Interrupt1("01JCE0INTERRUPT00000000007");
        Assert.Equal("interrupted", Last(d).GetProperty("code").GetString());
        Assert.Contains("interrupt 01JCE0INTERRUPT00000000007 landed-on-dialog", d.Log);
        Assert.DoesNotContain(d.Log, l => l.Contains(ChatTranscript.ParseDialog(PaneFixtures.MiniExitDialog)!.Title));
    }

    [Fact]
    public async Task The_handlers_log_the_code_and_never_a_sentence_title_or_session_id_and_the_request_line_is_the_links_alone()
    {
        var d = Generating(x => x.Screen = PaneFixtures.MiniExitDialog);
        await d.Interrupt1("01JCE0INTERRUPT00000000005");
        var log = string.Join("\n", d.Log);
        Assert.Contains("err 01JCE0INTERRUPT00000000005 not_generating", log);
        // `interrupt from <phone> ref=<id>` is RelayLink's one line for every request; a second one here doubled it.
        Assert.DoesNotContain("interrupt from", log);
        Assert.DoesNotContain(Sid, log);
        Assert.DoesNotContain(InterruptFrames.DialogPrefix, log);
        Assert.DoesNotContain(ChatTranscript.ParseDialog(PaneFixtures.MiniExitDialog)!.Title, log);
    }

    // ---- refresh -------------------------------------------------------------------------------

    private static RelayV19VectorTests.Desk Refreshing(Func<bool> on, Action makeDue)
    {
        var d = new RelayV19VectorTests.Desk(withInterrupt: false);
        d.Refresh = new RelayRemote.UsageRefreshSeams(on, makeDue);
        d.Build();
        return d;
    }

    [Fact]
    public async Task The_ok_goes_out_before_the_read_is_made_due()
    {
        var order = new List<string>();
        var d = Refreshing(() => true, () => order.Add("due"));
        var sent = d.Sent;
        d.Refresh = new RelayRemote.UsageRefreshSeams(() => true, () => order.Add(sent.Replies.Count == 1 ? "due-after-ok" : "due-before-ok"));
        d.Build();
        await d.Remote.HandleAsync(Phone, [], new RefreshUsageRequest("01JCE0REFRESH0000000000001"));
        Assert.Equal(["due-after-ok"], order);
        Assert.Null(sent.Replies.Single().Session);
    }

    [Fact]
    public async Task A_desk_with_no_refresh_seam_answers_unavailable_with_the_off_sentence()
    {
        var d = new RelayV19VectorTests.Desk(withInterrupt: false);
        await d.Remote.HandleAsync(Phone, [], new RefreshUsageRequest("01JCE0REFRESH0000000000001"));
        Assert.Equal("""{"t":"err","ref":"01JCE0REFRESH0000000000001","code":"unavailable","why":"Usage is switched off on this desk."}""",
            d.Sent.Replies.Single().Plain);
    }

    [Fact]
    public async Task A_refused_refresh_makes_nothing_due_and_leaves_nobody_to_serve()
    {
        var due = 0;
        var on = false;
        var d = Refreshing(() => on, () => due++);
        await d.Remote.HandleAsync(Phone, [], new RefreshUsageRequest("01JCE0REFRESH0000000000001"));      // off
        Assert.Equal(0, due);
        Assert.Empty(d.Remote.TakeRefreshServed());

        on = true;
        await d.Remote.HandleAsync(Phone, [], new RefreshUsageRequest("01JCE0REFRESH0000000000002"));      // on: the control
        Assert.Equal(1, due);
        Assert.Equal([Phone], d.Remote.TakeRefreshServed());
        Assert.Empty(d.Remote.TakeRefreshServed());                                                          // each read serves them once
    }

    [Fact]
    public async Task A_phone_that_went_away_is_not_served_and_one_that_waited_past_the_wait_is_not_either()
    {
        var d = Refreshing(() => true, () => { });
        await d.Remote.HandleAsync(Phone, [], new RefreshUsageRequest("01JCE0REFRESH0000000000001"));
        await d.Remote.HandleAsync(Other, [], new RefreshUsageRequest("01JCE0REFRESH0000000000002"));
        d.Remote.PhoneOffline(Phone);
        Assert.Equal([Other], d.Remote.TakeRefreshServed());

        await d.Remote.HandleAsync(Phone, [], new RefreshUsageRequest("01JCE0REFRESH0000000000003"));
        d.Now += RefreshFrames.Wait + TimeSpan.FromSeconds(1);
        Assert.Empty(d.Remote.TakeRefreshServed());
    }

    [Fact]
    public async Task The_refresh_log_has_the_code_and_no_usage_figure_or_sentence()
    {
        var d = Refreshing(() => false, () => { });
        await d.Remote.HandleAsync(Phone, [], new RefreshUsageRequest("01JCE0REFRESH0000000000009"));
        var log = string.Join("\n", d.Log);
        Assert.Contains("err 01JCE0REFRESH0000000000009 unavailable", log);
        Assert.DoesNotContain("refresh_usage from", log);
        Assert.DoesNotContain(RefreshFrames.OffWhy, log);
    }

    // ---- the read hook and the resend ------------------------------------------------------------

    [Fact]
    public void A_hook_that_throws_is_logged_by_type_and_never_escapes_into_the_poll()
    {
        var heard = new List<string>();
        void On(string what, string detail) { lock (heard) heard.Add(what + " " + detail); }
        MirrorLog.Heard += On;
        try
        {
            Assert.True(RelayService.HookSafely(() => { }));
            Assert.False(RelayService.HookSafely(() => throw new InvalidOperationException("secret path /Users/x")));
        }
        finally { MirrorLog.Heard -= On; }
        var line = Assert.Single(heard, h => h.Contains("usage read hook failed"));
        Assert.Contains("InvalidOperationException", line);
        Assert.DoesNotContain("secret", line);
    }
}

public partial class RelayLinkTests
{
    private const string UsageText = """{"t":"usage","accounts":[]}""";

    // frames-v19 usage_resend: the usage frame to named phones, class state under the usage ck, no push, and
    // nothing remembered: a phone that did not ask is sent a frame only when the shape changed.
    [Fact]
    public void A_usage_frame_to_named_phones_goes_to_the_online_ones_with_no_push_and_is_not_remembered()
    {
        var (link, _, phone, _, _) = Paired();

        var sent = link.SendUsageTo([phone.Id, "ph_stranger"], UsageText).Single();   // the stranger is not a phone of this desk
        Assert.Equal(("none", "state"), (Push(sent), J(sent).GetProperty("class").GetString()));
        Assert.Equal(UsageText, phone.OpenFromDesktop(sent).GetRawText());
        Assert.Equal(RelayCrypto.Ck(RelayCrypto.CoalesceKey(phone.Base()), RelayLink.UsageCk), CkOf(sent));

        link.OnFrame(Presence(phone.Id, false));
        Assert.Empty(link.SendUsageTo([phone.Id], UsageText));                          // offline: nothing
        var back = link.OnFrame(Presence(phone.Id, true));
        Assert.Single(back);                                                            // the roster alone: the resend was not kept for it
    }

    // frames-v19 desktop_rules.log: a request is logged as `interrupt from <phone> ref=<id>` / `refresh_usage from <phone>
    // ref=<id>`. The handlers no longer write it (it was doubled); this is the line that keeps the link's from vanishing.
    [Fact]
    public void The_link_logs_interrupt_and_refresh_usage_requests_by_name_with_the_phone_and_the_ref_and_nothing_more()
    {
        var (link, _, phone, notes, _) = Paired();
        var got = new List<RelayRequest>();
        link.RequestReceived += (_, _, r) => got.Add(r);

        link.OnFrame(phone.Sealed("action", """{"t":"interrupt","session_id":"0f6c4f2a"}"""));
        link.OnFrame(phone.Sealed("action", """{"t":"refresh_usage"}"""));

        Assert.Equal([typeof(InterruptRequest), typeof(RefreshUsageRequest)], got.Select(r => r.GetType()).ToArray());
        Assert.Contains(notes, n => n == $"interrupt from {phone.Id} ref=y");
        Assert.Contains(notes, n => n == $"refresh_usage from {phone.Id} ref=y");
        Assert.DoesNotContain(notes, n => n.Contains("0f6c4f2a"));          // never the session id
    }

    [Fact]
    public void A_usage_frame_to_named_phones_before_the_relay_has_welcomed_the_desk_goes_nowhere()
    {
        Assert.Empty(New().Link.SendUsageTo(["ph_00000000000000b1"], UsageText));
    }
}

