using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-512: Claude Code fires no hook when a turn is interrupted, so the status file says `generating` until the next
/// prompt; the transcript's interrupted row, newer than the hook's last write, is what says the turn ended. The pure rule
/// is pinned against a tail captured off the Mac mini (Fixtures/interrupt/SOURCE.md), then at each way it must NOT fire:
/// a new turn since, any later conversation row, a tail that is not an interrupt (an Escape that did not take).
/// </summary>
public class TranscriptInterruptTests : IDisposable
{
    // The status file's last hook write in the capture, and the interrupted row's own timestamp (01:15:19.919Z).
    private static readonly DateTime HookWrote = new(2026, 11, 29, 1, 14, 34, DateTimeKind.Utc);

    private static readonly string[] Real = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "interrupt", "claude-2.1.332-esc-during-tool.jsonl"));

    public TranscriptInterruptTests() => TranscriptInterrupt.ForgetForTests();

    public void Dispose() => TranscriptInterrupt.ForgetForTests();

    // ---- rows ---------------------------------------------------------------------------------

    private static string User(string text, string at) =>
        $$"""{"type":"user","message":{"role":"user","content":[{"type":"text","text":"{{text}}"}]},"timestamp":"{{at}}"}""";

    private static string UserString(string text, string at) =>
        $$"""{"type":"user","message":{"role":"user","content":"{{text}}"},"timestamp":"{{at}}"}""";

    private static string Assistant(string at) =>
        $$"""{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"working"}]},"timestamp":"{{at}}"}""";

    private const string Bookkeeping = """{"type":"last-prompt","lastPrompt":"x","sessionId":"s"}""";

    private static string Interrupted(string at, string tail = "]") => User("[Request interrupted by user" + tail, at);

    // ---- the captured tail -------------------------------------------------------------------

    [Fact]
    public void The_real_tail_after_an_escape_during_a_tool_says_the_turn_ended()
    {
        Assert.True(TranscriptInterrupt.Ended(Real, HookWrote));
        // The control the whole fixture rests on: the same rows with the interrupted row and what follows removed are a
        // turn still running (the assistant's tool call is the newest message row).
        var before = Real.TakeWhile(l => !l.Contains("Request interrupted")).Where(l => !l.Contains("tool_result")).ToArray();
        Assert.False(TranscriptInterrupt.Ended(before, HookWrote));
    }

    [Fact]
    public void An_interrupted_row_older_than_the_hooks_last_write_is_a_new_turn_so_generating()
    {
        // A new prompt wrote `generating` after the old interruption: the status file is newer than the row.
        Assert.False(TranscriptInterrupt.Ended(Real, new DateTime(2026, 11, 29, 1, 15, 20, DateTimeKind.Utc)));
    }

    [Fact]
    public void Newer_means_at_least_one_second_newer_and_equal_is_not_newer()
    {
        // The interrupted row in the capture is at 01:15:19.919Z (frames-v19 interrupt.tail).
        Assert.True(TranscriptInterrupt.Ended(Real, new DateTime(2026, 11, 29, 1, 15, 18, 919, DateTimeKind.Utc)));    // exactly 1 s newer
        Assert.True(TranscriptInterrupt.Ended(Real, new DateTime(2026, 11, 29, 1, 15, 18, DateTimeKind.Utc)));
        Assert.False(TranscriptInterrupt.Ended(Real, new DateTime(2026, 11, 29, 1, 15, 18, 920, DateTimeKind.Utc)));   // 0.999 s: not enough
        Assert.False(TranscriptInterrupt.Ended(Real, new DateTime(2026, 11, 29, 1, 15, 19, 919, DateTimeKind.Utc)));   // equal
    }

    [Fact]
    public void Any_conversation_row_after_the_interrupted_one_means_generating()
    {
        Assert.False(TranscriptInterrupt.Ended([.. Real, User("next prompt", "2026-11-29T01:15:30.000Z")], HookWrote));
        Assert.False(TranscriptInterrupt.Ended([.. Real, Assistant("2026-11-29T01:15:31.000Z")], HookWrote));
        Assert.False(TranscriptInterrupt.Ended([.. Real, """{"type":"system","subtype":"informational","content":"x","timestamp":"2026-11-29T01:15:32.000Z"}"""], HookWrote));
    }

    [Fact]
    public void Bookkeeping_rows_after_the_interrupted_one_do_not_count_as_the_conversation_moving()
    {
        Assert.True(TranscriptInterrupt.Ended([Interrupted("2026-11-29T01:15:19.919Z"), Bookkeeping, Bookkeeping,
            """{"type":"attachment","timestamp":"2026-11-29T01:15:20.000Z"}""",
            """{"type":"api-request","timestamp":"2026-11-29T01:15:20.100Z"}"""], HookWrote));
    }

    // ---- an Escape that did not take stays generating (so the desk may press again) -----------

    [Fact]
    public void A_tail_that_is_not_an_interrupted_row_is_a_turn_still_running()
    {
        Assert.False(TranscriptInterrupt.Ended([UserString("ping", "2026-11-29T01:14:30.000Z"), Assistant("2026-11-29T01:14:34.000Z"), Bookkeeping], HookWrote));
        Assert.False(TranscriptInterrupt.Ended([], HookWrote));
        Assert.False(TranscriptInterrupt.Ended([Bookkeeping, Bookkeeping], HookWrote));
    }

    // ---- the row's shapes and what is not it --------------------------------------------------

    [Theory]
    [InlineData("]")]
    [InlineData(" for tool use]")]
    public void Both_shapes_of_the_interrupted_row_count(string tail)
    {
        Assert.True(TranscriptInterrupt.Ended([Interrupted("2026-11-29T01:15:19.919Z", tail)], HookWrote));
        Assert.True(TranscriptInterrupt.Ended(["""{"type":"user","message":{"role":"user","content":"[Request interrupted by user]"},"timestamp":"2026-11-29T01:15:19.919Z"}"""], HookWrote));
    }

    [Fact]
    public void Text_that_only_mentions_an_interruption_is_not_the_row()
    {
        Assert.False(TranscriptInterrupt.Ended([User("Request interrupted by user", "2026-11-29T01:15:19.919Z")], HookWrote));        // no bracket
        Assert.False(TranscriptInterrupt.Ended([User("please explain [Request interrupted by user]", "2026-11-29T01:15:19.919Z")], HookWrote)); // not first
        Assert.False(TranscriptInterrupt.Ended([Assistant("2026-11-29T01:15:19.919Z").Replace("working", "[Request interrupted by user]")], HookWrote)); // an assistant row
    }

    [Fact]
    public void A_row_whose_shape_is_not_a_message_is_not_the_row()
    {
        Assert.False(TranscriptInterrupt.Ended(["""{"type":"user","message":{"role":"user"},"timestamp":"2026-11-29T01:15:19.919Z"}"""], HookWrote));       // no content
        Assert.False(TranscriptInterrupt.Ended(["""{"type":"user","message":"x","timestamp":"2026-11-29T01:15:19.919Z"}"""], HookWrote));                    // message not an object
        Assert.False(TranscriptInterrupt.Ended(["""{"type":"user","message":{"content":7},"timestamp":"2026-11-29T01:15:19.919Z"}"""], HookWrote));         // content neither string nor array
        Assert.False(TranscriptInterrupt.Ended(["""{"type":"user","message":{"content":[1,{"text":3}]},"timestamp":"2026-11-29T01:15:19.919Z"}"""], HookWrote));
        Assert.False(TranscriptInterrupt.Ended(["[1,2]", "7"], HookWrote));
    }

    [Fact]
    public void A_row_without_a_usable_timestamp_is_not_known_to_be_newer_so_not_ended()
    {
        Assert.False(TranscriptInterrupt.Ended(["""{"type":"user","message":{"role":"user","content":"[Request interrupted by user]"}}"""], HookWrote));
        Assert.False(TranscriptInterrupt.Ended(["""{"type":"user","message":{"role":"user","content":"[Request interrupted by user]"},"timestamp":"not a time"}"""], HookWrote));
        Assert.False(TranscriptInterrupt.Ended(["""{"type":"user","message":{"role":"user","content":"[Request interrupted by user]"},"timestamp":5}"""], HookWrote));
    }

    [Fact]
    public void A_partial_first_line_and_junk_are_skipped_and_never_throw()
    {
        // The tail window can begin mid-line.
        Assert.True(TranscriptInterrupt.Ended(["ssage\":{\"role\":\"user\"},\"timestamp\":\"x\"}", "", "   ", "not json at all", "{\"type\":", Interrupted("2026-11-29T01:15:19.919Z")], HookWrote));
        Assert.False(TranscriptInterrupt.Ended(["{\"type\":\"user\",\"message\":{\"content\":\"[Request interrupted by user]\""], HookWrote));   // truncated mid-row
    }

    // ---- the I/O half --------------------------------------------------------------------------

    private readonly string _dir = Directory.CreateTempSubdirectory("cb512-unit-").FullName;

    private string Transcript(IEnumerable<string> rows, DateTime writtenUtc)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllLines(path, rows);
        File.SetLastWriteTimeUtc(path, writtenUtc);
        return path;
    }

    [Fact]
    public void A_transcript_not_written_since_the_hook_is_not_read_and_a_missing_one_is_not_ended()
    {
        var older = Transcript(Real, HookWrote.AddSeconds(-1));
        Assert.False(TranscriptInterrupt.EndedAfter(older, HookWrote));
        Assert.False(TranscriptInterrupt.EndedAfter(Path.Combine(_dir, "nope.jsonl"), HookWrote));
        Assert.False(TranscriptInterrupt.EndedAfter(null, HookWrote));
        Assert.False(TranscriptInterrupt.EndedAfter("", HookWrote));
        Assert.False(TranscriptInterrupt.EndedAfter(_dir, HookWrote));                    // a directory is not a transcript
    }

    [Fact]
    public void A_transcript_written_since_the_hook_whose_tail_is_the_interrupted_row_is_ended()
    {
        var path = Transcript(Real, HookWrote.AddSeconds(45));
        Assert.True(TranscriptInterrupt.EndedAfter(path, HookWrote));
        Assert.True(TranscriptInterrupt.EndedAfter(path, HookWrote));                     // held: the same answer without a second read
        // The same file once the next prompt has arrived is not ended: the answer follows the file, not the memo.
        File.AppendAllLines(path, [User("next", "2026-11-29T01:16:00.000Z")]);
        File.SetLastWriteTimeUtc(path, HookWrote.AddSeconds(90));
        Assert.False(TranscriptInterrupt.EndedAfter(path, HookWrote));
    }

    [Fact]
    public void The_hooks_own_write_after_the_interrupt_turns_the_answer_back_to_generating()
    {
        var path = Transcript(Real, HookWrote.AddSeconds(45));
        Assert.True(TranscriptInterrupt.EndedAfter(path, HookWrote));
        Assert.False(TranscriptInterrupt.EndedAfter(path, HookWrote.AddSeconds(60)));   // UserPromptSubmit wrote generating since
    }

    [Fact]
    public void The_memo_is_bounded()
    {
        for (var i = 0; i < 300; i++) TranscriptInterrupt.EndedAfter(Transcript(Real, HookWrote.AddSeconds(45)), HookWrote);
        Assert.True(TranscriptInterrupt.EndedAfter(Transcript(Real, HookWrote.AddSeconds(45)), HookWrote));
    }

    [Fact]
    public void EndedSinceHook_asks_only_a_claude_code_session_with_a_hook_write()
    {
        var path = Transcript(Real, HookWrote.AddSeconds(45));
        SessionStatus Status(SessionSource source, DateTime? wrote) => new() { Source = source, TranscriptPath = path, State = "generating", HookWrittenUtc = wrote };
        Assert.True(TranscriptInterrupt.EndedSinceHook(Status(SessionSource.ClaudeCode, HookWrote)));
        Assert.False(TranscriptInterrupt.EndedSinceHook(Status(SessionSource.ClaudeCode, null)));
        Assert.False(TranscriptInterrupt.EndedSinceHook(Status(SessionSource.Codex, HookWrote)));
        Assert.False(TranscriptInterrupt.EndedSinceHook(Status(SessionSource.Grok, HookWrote)));
    }

    // ---- the scan's use of it ----------------------------------------------------------------

    [Fact]
    public void A_generating_claude_session_whose_turn_ended_reads_idle_and_remembers_the_hook_write()
    {
        var s = new SessionStatus { Source = SessionSource.ClaudeCode, State = "generating", TranscriptPath = "/t.jsonl" };
        var asked = new List<(string? Path, DateTime At)>();
        SessionManager.ApplyInterruptEnded(s, HookWrote, (p, at) => { asked.Add((p, at)); return true; });
        Assert.Equal("idle", s.State);
        Assert.Equal(HookWrote, s.HookWrittenUtc);
        Assert.Equal([("/t.jsonl", HookWrote)], asked);
    }

    [Fact]
    public void A_turn_that_did_not_end_stays_generating()
    {
        var s = new SessionStatus { Source = SessionSource.ClaudeCode, State = "generating", TranscriptPath = "/t.jsonl" };
        SessionManager.ApplyInterruptEnded(s, HookWrote, (_, _) => false);
        Assert.Equal("generating", s.State);
        Assert.Equal(HookWrote, s.HookWrittenUtc);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("waiting")]
    [InlineData("ended")]
    public void Only_a_generating_session_has_its_transcript_asked_about(string state)
    {
        var s = new SessionStatus { Source = SessionSource.ClaudeCode, State = state, TranscriptPath = "/t.jsonl" };
        SessionManager.ApplyInterruptEnded(s, HookWrote, (_, _) => throw new InvalidOperationException("must not be read"));
        Assert.Equal(state, s.State);
        Assert.Equal(HookWrote, s.HookWrittenUtc);   // still remembered, for the press-side check
    }

    [Theory]
    [InlineData(SessionSource.Codex)]
    [InlineData(SessionSource.Grok)]
    [InlineData(SessionSource.Paperclip)]
    public void Codex_grok_and_the_rest_are_never_touched_because_they_write_no_such_row(SessionSource source)
    {
        var s = new SessionStatus { Source = source, State = "generating", TranscriptPath = "/t.jsonl" };
        SessionManager.ApplyInterruptEnded(s, HookWrote, (_, _) => throw new InvalidOperationException("must not be read"));
        Assert.Equal("generating", s.State);
        Assert.Null(s.HookWrittenUtc);
    }

    [Fact]
    public void The_scans_seam_defaults_to_the_real_reader()
    {
        Assert.Equal((Func<string?, DateTime, bool>)TranscriptInterrupt.EndedAfter, SessionManager.InterruptEndedSource);   // the same method, not a fake
    }

    [Fact]
    public void A_status_with_no_transcript_is_asked_with_no_path_and_the_real_reader_says_no()
    {
        var s = new SessionStatus { Source = SessionSource.ClaudeCode, State = "generating", TranscriptPath = "" };
        SessionManager.ApplyInterruptEnded(s, HookWrote, TranscriptInterrupt.EndedAfter);
        Assert.Equal("generating", s.State);
    }

    // ---- the handler's on-demand guard -------------------------------------------------------

    private const string Sid = "0f6c4f2a";

    private static async Task<(RelayV19VectorTests.Desk Desk, string Code, string? Why)> Tap(
        Func<SessionStatus, bool>? turnEnded, string state = "generating", TerminalTyping.Route route = TerminalTyping.Route.Tmux, RelayV19VectorTests.Desk? reuse = null)
    {
        var d = reuse ?? new RelayV19VectorTests.Desk(withInterrupt: false);
        if (reuse is null)
        {
            d.Route = route;
            d.Interrupt = new RelayRemote.InterruptSeams(
                _ => d.Route,
                (_, key, approved) =>
                {
                    d.ScreenAsks++;
                    if (!approved(d.Screen)) return Task.FromResult(new RelayRemote.InterruptPress(false, d.Screen));
                    d.Presses++;
                    d.Keys.Add(key);
                    return Task.FromResult(new RelayRemote.InterruptPress(true, d.Screen));
                },
                null,
                s => turnEnded?.Invoke(s) ?? false);
            d.Build();
            d.Remote.OnStatuses([(Sid, RelayV19VectorTests.Desk.Status(state))]);
        }
        await d.Interrupt1();
        var reply = System.Text.Json.JsonDocument.Parse(d.Sent.Replies[^1].Plain).RootElement;
        return (d, reply.GetProperty("code").GetString()!, reply.TryGetProperty("why", out var w) ? w.GetString() : null);
    }

    [Fact]
    public async Task A_stale_generating_record_whose_transcript_says_the_turn_ended_is_not_pressed_into()
    {
        var (d, code, why) = await Tap(_ => true);
        Assert.Equal(("not_generating", InterruptFrames.IdleWhy), (code, why));      // the contract's idle case, not the 5 s repeat case
        Assert.Equal(0, d.Presses);
        Assert.Equal(0, d.ScreenAsks);                                                // refused before any pane is read
    }

    [Fact]
    public async Task The_control_a_transcript_that_does_not_say_ended_is_pressed_into()
    {
        var (d, code, _) = await Tap(_ => false);
        Assert.Equal("interrupted", code);
        Assert.Equal(["Escape"], d.Keys);
    }

    [Fact]
    public async Task An_escape_that_did_not_stop_the_turn_may_be_pressed_again_after_five_seconds_until_the_transcript_says_it_ended()
    {
        var ended = false;
        var (d, first, _) = await Tap(_ => ended);
        Assert.Equal("interrupted", first);

        d.Now += TimeSpan.FromSeconds(2);                       // inside the repeat window: refused as a repeat
        var (_, second, secondWhy) = await Tap(null, reuse: d);
        Assert.Equal(("not_generating", InterruptFrames.RepeatWhy), (second, secondWhy));

        d.Now += TimeSpan.FromSeconds(4);                       // 6 s on, the turn is still running: pressed again
        var (_, third, _) = await Tap(null, reuse: d);
        Assert.Equal("interrupted", third);
        Assert.Equal(2, d.Presses);

        ended = true;                                           // now the transcript says it ended: refused as idle, nothing pressed
        d.Now += TimeSpan.FromSeconds(6);
        var (_, fourth, fourthWhy) = await Tap(null, reuse: d);
        Assert.Equal(("not_generating", InterruptFrames.IdleWhy), (fourth, fourthWhy));
        Assert.Equal(2, d.Presses);
    }

    [Fact]
    public async Task Untypeable_is_still_answered_before_the_transcript_is_asked_about()
    {
        var asked = 0;
        var (d, code, _) = await Tap(_ => { asked++; return true; }, route: TerminalTyping.Route.TerminalApp);
        Assert.Equal("untypeable", code);
        Assert.Equal(0, d.Presses);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("waiting")]
    public async Task The_transcript_is_asked_about_only_for_a_record_that_says_generating(string state)
    {
        var asked = 0;
        var (_, code, _) = await Tap(_ => { asked++; return true; }, state);
        Assert.Equal("not_generating", code);
        Assert.Equal(0, asked);
    }
}
