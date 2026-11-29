using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-505: the desk's half of frames-v19 (Stop and Refresh from the phone), replayed against the committed
/// frames-v19-vectors.json, whose independent check is Orbweaver-Mobile's check_v19_vectors.py. The interrupt
/// gate is replayed as a pure function over every case's model and then again through RelayRemote with a fake
/// press seam (so the counts of presses and the key pressed are the contract's); every shape row is read by the
/// shipped parser; the refresh rate table is replayed through RefreshRateLimiter and the refresh sequences
/// through RelayRemote; every sealed box is opened and written again by the desk. The phone's tables (offer,
/// wait, copy) are the phone's to prove and are not read.
/// </summary>
public class RelayV19VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v19-vectors.json"))).RootElement;

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static string? Opt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static readonly JsonElement In = V.GetProperty("inputs");
    private static readonly string Sid = Str(In, "session_id");
    private static readonly string Phone = Str(In, "phone_id");

    // ---- the model desk ----------------------------------------------------------------------

    internal static TerminalTyping.Route RouteOf(string route) => route switch
    {
        "tmux" => TerminalTyping.Route.Tmux,
        "kitty" => TerminalTyping.Route.Kitty,
        "wezterm" => TerminalTyping.Route.WezTerm,
        "iterm2" => TerminalTyping.Route.ITerm2,
        "windows_console" => TerminalTyping.Route.WindowsConsole,
        "terminal_app" => TerminalTyping.Route.TerminalApp,
        _ => TerminalTyping.Route.None,
    };

    private static InterruptFacts FactsOf(JsonElement model)
    {
        var screen = model.GetProperty("screen");
        var kind = Str(screen, "kind");
        var press = model.GetProperty("last_press");
        var row = Opt(model, "row");
        return new InterruptFacts(
            Known: row is not null,
            PaperclipRow: row == "paperclip",
            DeskHosted: model.GetProperty("desk_hosted").GetBoolean(),
            Route: RouteOf(Str(model, "route")),
            State: Str(model, "state"),
            Screen: kind switch { "dialog" => InterruptScreen.Dialog, "other" => InterruptScreen.Other, _ => InterruptScreen.Unreadable },
            DialogTitle: kind == "dialog" ? Str(screen, "title") : null,
            SincePress: press.ValueKind == JsonValueKind.Object ? TimeSpan.FromSeconds(press.GetProperty("age").GetInt32()) : null,
            RecordChanged: press.ValueKind == JsonValueKind.Object && press.GetProperty("record_changed").GetBoolean(),
            TailInterrupted: model.TryGetProperty("tail_interrupted", out var tail) && tail.ValueKind == JsonValueKind.True);
    }

    private static IEnumerable<JsonElement> Cases => V.GetProperty("interrupt").GetProperty("cases").EnumerateArray();

    public static TheoryData<string> CaseNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var c in Cases) data.Add(Str(c, "name"));
            return data;
        }
    }

    private static JsonElement Case(string name) => Cases.First(c => Str(c, "name") == name);

    [Fact]
    public void The_vectors_carry_the_cases_this_file_replays_and_a_resync_has_to_be_read()
    {
        Assert.Equal(34, Cases.Count());   // CB-512 appended six (the interrupted tail)
        Assert.Equal(9, V.GetProperty("interrupt").GetProperty("shape").GetArrayLength());
        Assert.Equal(9, V.GetProperty("refresh").GetProperty("sequences").GetArrayLength());
        Assert.Equal(28, V.GetProperty("sealed").GetProperty("boxes").GetArrayLength());
    }

    // ---- caps ---------------------------------------------------------------------------------

    [Fact]
    public void The_caps_frame_names_each_cap_on_its_own_in_byte_order_and_neither_is_frames_v18()
    {
        var p = V.GetProperty("caps").GetProperty("plaintexts");
        Assert.Equal(Str(p, "both"), BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true));
        Assert.Equal(Str(p, "interrupt-only"), BrowseFrames.CapsFor(true, interrupt: true));
        Assert.Equal(Str(p, "usage-refresh-only"), BrowseFrames.CapsFor(true, usageRefresh: true));
        Assert.Equal(Str(p, "neither-is-frames-v18"), BrowseFrames.CapsFor(true));
        Assert.Equal(Str(p, "neither-is-frames-v18"), BrowseFrames.CapsFor(true, false, false));
        Assert.Equal(Str(p, "a-desk-with-nothing-else"), BrowseFrames.CapsFrame(InterruptFrames.Cap, RefreshFrames.Cap));
        foreach (var plain in p.EnumerateObject())
        {
            var names = JsonDocument.Parse(plain.Value.GetString()!).RootElement.GetProperty("caps").EnumerateArray().Select(n => n.GetString()!).ToArray();
            Assert.Equal(names.Order(StringComparer.Ordinal), names);
        }
        // What the running desk offers: both names, always (a refresh with usage off is answered, not ignored).
        var offered = JsonDocument.Parse(RelayService.CapsFrame()).RootElement.GetProperty("caps").EnumerateArray().Select(n => n.GetString()).ToList();
        Assert.Contains("interrupt", offered);
        Assert.Contains("usage_refresh", offered);
        // frames-v18's own constant is untouched.
        Assert.Equal(Str(p, "neither-is-frames-v18"), BrowseFrames.CapsFor(true));
        Assert.DoesNotContain("interrupt", BrowseFrames.Caps);
    }

    [Fact]
    public void The_contracts_limits_are_the_constants_the_desk_uses()
    {
        var l = V.GetProperty("limits");
        Assert.Equal(l.GetProperty("max_reason_utf16").GetInt32(), InterruptFrames.MaxReason);
        Assert.Equal(TimeSpan.FromSeconds(l.GetProperty("repress_seconds").GetInt32()), InterruptFrames.Repress);
        Assert.Equal(TimeSpan.FromSeconds(l.GetProperty("refresh_interval_seconds").GetInt32()), RefreshFrames.Interval);
        Assert.Equal(TimeSpan.FromSeconds(l.GetProperty("refresh_wait_seconds").GetInt32()), RefreshFrames.Wait);
        var why = V.GetProperty("interrupt").GetProperty("why");
        Assert.Equal(Str(why, "idle"), InterruptFrames.IdleWhy);
        Assert.Equal(Str(why, "waiting"), InterruptFrames.WaitingWhy);
        Assert.Equal(Str(why, "repeat"), InterruptFrames.RepeatWhy);
        Assert.Equal(Str(why, "dialog"), InterruptFrames.DialogPrefix);
        Assert.Equal(Str(V.GetProperty("refresh").GetProperty("why"), "off"), RefreshFrames.OffWhy);
        Assert.Equal("interrupted", InterruptFrames.Ok);
        Assert.Equal("refreshing", RefreshFrames.Ok);
        Assert.Equal("not_generating", InterruptFrames.NotGenerating);
    }

    // ---- the shape of an interrupt ------------------------------------------------------------

    [Fact]
    public void Every_shape_row_is_read_as_the_contract_says_and_a_bad_one_never_names_a_session()
    {
        foreach (var row in V.GetProperty("interrupt").GetProperty("shape").EnumerateArray())
        {
            var parsed = RelayRequests.Parse(JsonDocument.Parse(Str(row, "frame")).RootElement, Str(row, "ref"));
            if (Str(row, "verdict") == "accepted")
            {
                var accepted = Assert.IsType<InterruptRequest>(parsed);
                Assert.Equal(Sid, accepted.SessionId);
                Assert.Equal(Str(row, "ref"), accepted.Ref);
            }
            else
            {
                var bad = Assert.IsType<BadFrameRequest>(parsed);
                Assert.Null(bad.SessionId);                       // an interrupt's bad_frame never carries session_id
                Assert.Equal(Str(row, "reply"), RelayReplies.Err(bad.Ref, RelayReplies.BadFrame, bad.SessionId));
            }
        }
    }

    [Fact]
    public void A_refresh_has_no_shape_to_refuse()
    {
        var r = RelayRequests.Parse(JsonDocument.Parse("""{"t":"refresh_usage"}""").RootElement, "r1");
        Assert.Equal(new RefreshUsageRequest("r1"), r);
        Assert.Equal(new RefreshUsageRequest("r2"),
            RelayRequests.Parse(JsonDocument.Parse("""{"t":"refresh_usage","extra":1}""").RootElement, "r2"));
    }

    // ---- the gate, as a pure function ----------------------------------------------------------

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Every_case_is_decided_by_the_pure_gate_as_the_contract_decides_it(string name)
    {
        var c = Case(name);
        var verdict = InterruptFrames.Decide(FactsOf(c.GetProperty("model")));
        var reply = JsonDocument.Parse(Str(c, "reply")).RootElement;
        // ok, and typing_failed (the press's own outcome, never the gate's), are both a gate that said press.
        if (Str(reply, "t") == "ok" || Str(reply, "code") == RelayReplies.TypingFailed)
        {
            Assert.True(verdict.Press);
            return;
        }
        Assert.Equal(Str(reply, "code"), verdict.Code);
        Assert.Equal(Opt(reply, "why"), verdict.Why);
        Assert.Equal(Str(c, "reply"), RelayReplies.Err(Str(c, "ref"), verdict.Code!, Str(JsonDocument.Parse(Str(c, "frame")).RootElement, "session_id"), verdict.Why));
    }

    // ---- the gate through the handler ----------------------------------------------------------

    private const string Working = "✻ Working… (esc to interrupt)";

    internal sealed class Sent : IRemoteSender
    {
        public readonly List<(string Phone, string? Session, string Plain)> Replies = [];
        public void Reply(string phoneId, string? sessionId, string plaintext) { lock (this) Replies.Add((phoneId, sessionId, plaintext)); }
        public void Window(string phoneId, string sessionId, string plaintext) { }
        public bool ImageWindow(string phoneId, string hash, string plaintext) => false;
        public void Run(string phoneId, string sessionId, string plaintext) { }
    }

    // A desk whose press seam records what it was asked and answers as the model's typer would.
    internal sealed class Desk
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1794111792);
        public readonly Sent Sent = new();
        public readonly List<string> Log = [];
        public TerminalTyping.Route Route = TerminalTyping.Route.Tmux;
        public string? Screen = Working;
        public bool TyperOk = true;
        public string? TyperWhy;
        public bool? PaneHolds;
        public bool TurnEnded;                // CB-512: the transcript says the turn ended (the model's tail_interrupted)
        public int Presses;
        public readonly List<string> Keys = [];
        public int ScreenAsks;
        public Func<Task>? OnPress;
        public RelayRemote Remote = null!;
        public RelayRemote.InterruptSeams? Interrupt;
        public RelayRemote.UsageRefreshSeams? Refresh;

        public Desk(bool withInterrupt = true)
        {
            Interrupt = withInterrupt
                ? new RelayRemote.InterruptSeams(
                    _ => Route,
                    async (status, key, approved) =>
                    {
                        ScreenAsks++;
                        var look = Screen;
                        if (!approved(look)) return new RelayRemote.InterruptPress(false, look);
                        Presses++;
                        Keys.Add(key);
                        if (OnPress is not null) await OnPress();
                        return new RelayRemote.InterruptPress(TyperOk, look, TyperWhy);
                    },
                    _ => PaneHolds ?? true,
                    _ => TurnEnded)
                : null;
            Build();
        }

        public void Build()
        {
            Remote = new RelayRemote(new RelayRemote.Seams(
                () => Now,
                d => { Now += d; return Task.CompletedTask; },
                _ => new TranscriptWatcher.Seams(() => null, _ => null, _ => null),
                new RelayInput(new RelayInput.Seams(_ => TerminalTyping.Route.None, _ => Task.FromResult<string?>(null),
                    (_, _) => Task.FromResult(false), _ => Task.CompletedTask)),
                new RelayRemote.LaunchSeams(false, _ => null, _ => false, () => "/bin/zsh", (_, _) => (null, null), _ => null),
                Log.Add)
            {
                Interrupt = Interrupt,
                Refresh = Refresh,
            }, Sent, new NonceWindow());
        }

        public static SessionStatus Status(string state, SessionSource source = SessionSource.ClaudeCode, bool deskHosted = false) => new()
        {
            State = state,
            Source = source,
            Cwd = "/w",
            SessionPid = 123,
            Entrypoint = deskHosted ? SessionStatus.DesktopEntrypoint : "",
        };

        public Task Interrupt1(string reference = "01JCE0INTERRUPT00000000001", string sid = "0f6c4f2a") =>
            Remote.HandleAsync(Phone, [], new InterruptRequest(reference, sid));
    }

    private static SessionSource SourceOf(string? row) => row switch
    {
        "codex" => SessionSource.Codex,
        "grok" => SessionSource.Grok,
        "paperclip" => SessionSource.Paperclip,
        _ => SessionSource.ClaudeCode,
    };

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Every_case_through_the_handler_sends_the_contracts_reply_and_presses_the_contracts_keys(string name)
    {
        var c = Case(name);
        var m = c.GetProperty("model");
        if (Str(m.GetProperty("screen"), "kind") == "dialog" && Str(m, "route") != "tmux") return;   // no case has one
        var d = new Desk
        {
            Route = RouteOf(Str(m, "route")),
            Screen = Str(m.GetProperty("screen"), "kind") == "unreadable" ? null : Working,
            TyperOk = m.GetProperty("typer").GetProperty("ok").GetBoolean(),
            TyperWhy = Opt(m.GetProperty("typer"), "why"),
            TurnEnded = m.TryGetProperty("tail_interrupted", out var tail) && tail.ValueKind == JsonValueKind.True,
        };
        var row = Opt(m, "row");
        var frame = JsonDocument.Parse(Str(c, "frame")).RootElement;
        var sid = Str(frame, "session_id");
        void Scan(string state, string? screen = null)
        {
            if (row is not null) d.Remote.OnStatuses([(sid, Desk.Status(state, SourceOf(row), m.GetProperty("desk_hosted").GetBoolean()))]);
            if (screen != null) d.Screen = screen;
        }

        var press = m.GetProperty("last_press");
        if (press.ValueKind == JsonValueKind.Object)
        {
            // An earlier press into this session, over a generating record and a screen with no dialog.
            Scan("generating");
            var tailFact = d.TurnEnded;
            d.TurnEnded = false;                                   // the earlier press went in over a running turn
            await d.Interrupt1("01JCE0INTERRUPT00000000999", sid);
            d.TurnEnded = tailFact;
            Assert.Equal(1, d.Presses);
            d.Now += TimeSpan.FromSeconds(press.GetProperty("age").GetInt32());
            if (press.GetProperty("record_changed").GetBoolean()) Scan("idle");   // a new turn came and went
            d.Sent.Replies.Clear();
            d.Presses = 0;
            d.Keys.Clear();
        }
        // The model's screen, now.
        var screen = m.GetProperty("screen");
        var shown = Str(screen, "kind") switch { "dialog" => null, "unreadable" => null, _ => Working };
        Scan(Str(m, "state"), shown);
        if (Str(screen, "kind") == "dialog") d.Screen = DialogScreen(Str(screen, "title"));
        d.Sent.Replies.Clear();

        await d.Interrupt1(Str(c, "ref"), sid);

        var (to, session, plain) = Assert.Single(d.Sent.Replies);
        Assert.Equal(Phone, to);
        if (Str(m.GetProperty("screen"), "kind") == "dialog")
        {
            // The vectors' titles are not screens this desk can be shown, so the pure gate (above) owns them;
            // here a real dialog stands in and the sentence is the desk's for ITS title.
            var title = ChatTranscript.ParseDialog(d.Screen!)!.Title;
            var expected = InterruptFrames.Decide(FactsOf(m) with { DialogTitle = title });
            Assert.False(expected.Press);
            Assert.Equal(RelayReplies.Err(Str(c, "ref"), expected.Code!, sid, expected.Why), plain);
            Assert.Equal(0, d.Presses);
            return;
        }
        Assert.Equal(Str(c, "reply"), plain);
        Assert.Equal(sid, session);                             // every reply travels under the session's ck
        Assert.Equal(c.GetProperty("typer_calls").GetInt32(), d.Presses);
        Assert.Equal(c.GetProperty("keys").EnumerateArray().Select(k => k.GetString()), d.Keys);
    }

    // A real dialog screen for a model whose title is not one the parser can be shown: the desk's own fixture.
    private static string DialogScreen(string _) => PaneFixtures.MiniExitDialog;

    [Fact]
    public void Every_cut_row_is_the_dialog_sentence_cut_at_two_hundred_units()
    {
        var rows = V.GetProperty("interrupt").GetProperty("cut").EnumerateArray().ToList();
        Assert.NotEmpty(rows);
        foreach (var row in rows)
        {
            var sentence = Str(row, "sentence");
            Assert.Equal(Str(row, "why"), RunFrames.Clean(sentence, InterruptFrames.MaxReason));
            Assert.Equal(Str(row, "why"), InterruptFrames.DialogWhy(sentence[InterruptFrames.DialogPrefix.Length..]));
            Assert.True(Str(row, "why").Length <= 200);
        }
    }

    // frames-v19 interrupt.tail: when the fact "the tail is the interrupted row and newer than the record" is true. Replayed through
    // the real reader over transcript lines built from each row's own times, so the one-second rule and "equal is not newer" are
    // the contract's, not mine.
    [Fact]
    public void Every_tail_row_is_decided_by_the_real_transcript_reader_as_the_contract_decides_it()
    {
        var table = V.GetProperty("interrupt").GetProperty("tail").EnumerateArray().ToList();
        Assert.Equal(7, table.Count);
        foreach (var row in table)
        {
            var record = DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("record_at").GetInt64()).UtcDateTime;
            var lines = new List<string>();
            var at = row.GetProperty("row_at");
            string Stamp(long s) => DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime.ToString("O");
            switch (Str(row, "last_row"))
            {
                case "interrupted":
                    lines.Add($$"""{"type":"user","message":{"role":"user","content":[{"type":"text","text":"[Request interrupted by user]"}]},"timestamp":"{{Stamp(at.GetInt64())}}"}""");
                    lines.Add("""{"type":"last-prompt","lastPrompt":"x"}""");       // bookkeeping after it never counts
                    break;
                case "other":
                    // "followed by a later row": the interrupted row, then an ordinary one newer still.
                    if (Str(row, "name").Contains("followed"))
                        lines.Add($$"""{"type":"user","message":{"role":"user","content":[{"type":"text","text":"[Request interrupted by user]"}]},"timestamp":"{{Stamp(at.GetInt64() - 5)}}"}""");
                    lines.Add($$"""{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"x"}]},"timestamp":"{{Stamp(at.GetInt64())}}"}""");
                    break;
                default:    // "none": no transcript at all
                    break;
            }
            Assert.True(row.GetProperty("tail_interrupted").GetBoolean() == TranscriptInterrupt.Ended(lines, record), Str(row, "name"));
        }
    }

    // ---- refresh -------------------------------------------------------------------------------

    [Fact]
    public void Every_rate_row_is_decided_by_the_limiter_and_a_refused_request_does_not_move_the_window()
    {
        foreach (var row in V.GetProperty("refresh").GetProperty("rate").EnumerateArray())
        {
            var limiter = new RefreshRateLimiter();
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1794000000);
            var times = row.GetProperty("times").EnumerateArray().Select(t => t.GetInt32()).ToList();
            var expected = row.GetProperty("accepted").EnumerateArray().Select(a => a.GetBoolean()).ToList();
            var actual = new List<bool>();
            foreach (var t in times)
            {
                var now = t0 + TimeSpan.FromSeconds(t);
                var allowed = limiter.Allows("ph_a", now);
                if (allowed) limiter.Accepted("ph_a", now);
                actual.Add(allowed);
            }
            Assert.True(expected.SequenceEqual(actual), Str(row, "name"));
        }
        // The window is per phone.
        var l = new RefreshRateLimiter();
        var at = DateTimeOffset.FromUnixTimeSeconds(1794000000);
        l.Accepted("ph_a", at);
        Assert.True(l.Allows("ph_b", at));
        Assert.False(l.Allows("ph_a", at));
    }

    // The refresh sequences replayed on the model desk: a pump whose read is "in flight" from a poll or a
    // request until read_done, and a served set that read_done drains. What the desk then SENDS (the reply, the
    // number of reads started, and who the read serves) is the contract's. Who additionally gets the frame
    // because the shape changed is the tracker's rule, which RelayClient owns and the integration test replays.
    [Fact]
    public async Task Every_refresh_sequence_gets_the_contracts_replies_reads_and_served_phones()
    {
        foreach (var s in V.GetProperty("refresh").GetProperty("sequences").EnumerateArray())
        {
            var d = new Desk(withInterrupt: false);
            var usageOn = s.GetProperty("usage_on").GetBoolean();
            var inFlight = false;
            var starts = 0;
            d.Refresh = new RelayRemote.UsageRefreshSeams(() => usageOn, () =>
            {
                if (inFlight) return;
                inFlight = true;
                starts++;
            });
            d.Build();
            var t0 = d.Now;
            var steps = s.GetProperty("events").EnumerateArray().ToList();
            var desk = s.GetProperty("desk").EnumerateArray().ToList();
            Assert.Equal(steps.Count, desk.Count);
            for (var i = 0; i < steps.Count; i++)
            {
                var e = steps[i];
                var expect = desk[i];
                d.Now = t0 + TimeSpan.FromSeconds(e.GetProperty("at").GetInt32());
                var before = starts;
                switch (Str(e, "kind"))
                {
                    case "poll":
                        // A poll nobody asked for: the pump's own cadence starts a read.
                        inFlight = true;
                        starts++;
                        Assert.True(expect.GetProperty("read_started").GetBoolean());
                        break;
                    case "request":
                        d.Sent.Replies.Clear();
                        await d.Remote.HandleAsync(Str(e, "phone"), [], new RefreshUsageRequest(Str(expect, "ref")));
                        var reply = Assert.Single(d.Sent.Replies);
                        Assert.Equal(Str(expect, "reply"), reply.Plain);
                        Assert.Null(reply.Session);                        // refresh replies carry no session, so an empty ck
                        if (expect.TryGetProperty("read_started", out var started)) Assert.Equal(started.GetBoolean(), starts > before);
                        else Assert.Equal(before, starts);                  // a refusal starts no read
                        break;
                    case "read_done":
                        inFlight = false;
                        var served = d.Remote.TakeRefreshServed();
                        var usageTo = expect.GetProperty("usage_to").EnumerateArray().Select(x => x.GetString()!).Order(StringComparer.Ordinal).ToList();
                        // Whoever asked and was accepted is sent the frame even when the shape did not change, and
                        // then it is exactly them; when it did change the tracker sends every online phone, a superset.
                        foreach (var p in served) Assert.Contains(p, usageTo);
                        if (!e.GetProperty("shape_changed").GetBoolean()) Assert.Equal(usageTo, served);
                        break;
                    case "usage_off":
                        usageOn = false;
                        break;
                }
            }
            Assert.Equal(s.GetProperty("reads").GetInt32(), starts);
        }
    }

    // ---- the resend ----------------------------------------------------------------------------

    [Fact]
    public void The_resend_is_the_frame_the_desk_would_send_on_a_change_with_only_as_of_moved()
    {
        var r = V.GetProperty("refresh").GetProperty("resend");
        var before = JsonDocument.Parse(Str(r, "before")).RootElement;
        var after = JsonDocument.Parse(Str(r, "after")).RootElement;
        // Only as_of moved, so frames-v4's rule alone would send nothing: the shape the tracker compares is equal.
        Assert.NotEqual(Str(r, "before"), Str(r, "after"));
        static IEnumerable<string> Shapes(JsonElement f) => f.GetProperty("accounts").EnumerateArray()
            .Select(a => string.Join("|", a.EnumerateObject().Where(p => p.Name != "as_of").Select(p => p.Name + "=" + p.Value.GetRawText())));
        Assert.Equal(Shapes(before), Shapes(after));
        Assert.NotEqual(
            before.GetProperty("accounts")[0].GetProperty("as_of").GetInt64(),
            after.GetProperty("accounts")[0].GetProperty("as_of").GetInt64());
    }

    // ---- the sealed boxes ----------------------------------------------------------------------

    private static readonly byte[] Key = Convert.FromHexString(Str(V.GetProperty("sealed").GetProperty("inputs"), "session_key_epoch0"));
    private static readonly byte[] CkKey = Convert.FromHexString(Str(V.GetProperty("sealed").GetProperty("inputs"), "ck_key"));

    [Fact]
    public void Every_sealed_box_opens_and_is_written_again_by_the_desk_under_the_ck_the_contract_names()
    {
        var desk = Str(In, "desktop_id");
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
            // The ck: a state frame under its name, a request empty, a reply under the session's when it names one.
            var expectedCk = t switch
            {
                "caps" => Ck(CkKey, "caps"),
                "usage" => Ck(CkKey, "usage"),
                "interrupt" or "refresh_usage" => "",
                _ => Opt(p, "session_id") is { } sid ? Ck(CkKey, sid) : "",
            };
            Assert.True(expectedCk == Str(box, "ck"), name);

            // A request is read by the shipped parser; a reply is the bytes the desk's own builders write.
            if (t is "interrupt" or "refresh_usage")
                Assert.IsAssignableFrom<RelayRequest>(RelayRequests.Parse(p, Str(box, "id")));
            else if (t == "ok" && Opt(p, "session_id") is null)
                Assert.Equal(plaintext, RelayReplies.OkWithoutSession(Str(p, "ref"), Str(p, "code")));
            else if (t == "ok")
                Assert.Equal(plaintext, RelayReplies.Ok(Str(p, "ref"), Str(p, "code"), Str(p, "session_id")));
            else if (t == "err")
                Assert.Equal(plaintext, RelayReplies.Err(Str(p, "ref"), Str(p, "code"), Opt(p, "session_id"), Opt(p, "why")));
            else if (t == "caps")
                Assert.Equal(plaintext, BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true));
        }
    }

    // The relay is blind: every planted string is in a sealed plaintext and in none of the fields the relay reads.
    [Fact]
    public void The_relay_reads_none_of_the_planted_strings_in_any_envelope_field()
    {
        var planted = V.GetProperty("blindness").GetProperty("planted").EnumerateArray().Select(p => p.GetString()!).ToList();
        Assert.NotEmpty(planted);
        var boxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToList();
        foreach (var s in planted)
        {
            Assert.Contains(boxes, b => Str(b, "plaintext").Contains(s, StringComparison.Ordinal));      // the positive control
            foreach (var b in boxes)
                foreach (var field in V.GetProperty("blindness").GetProperty("relay_visible").EnumerateArray().Select(f => f.GetString()!).Where(f => f != "ct"))
                {
                    var seen = b.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                    Assert.DoesNotContain(s, seen, StringComparison.Ordinal);
                    Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(s)), seen, StringComparison.Ordinal);
                }
        }
    }
}
