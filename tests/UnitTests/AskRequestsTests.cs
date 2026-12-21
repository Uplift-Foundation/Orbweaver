using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: the store, over a temp folder with a fake clock, process table and transcript.
// AskRequests.Shared is process-wide, like the settings: a test that sets it restores it, and every class that
// sets it is in this one collection so two of them never run at once. Classes that only read it through the
// TypingGate default pass a store of their own, which is what keeps them independent of it.
[Collection("AskShared")]
public sealed class AskRequestsTests : IDisposable
{
    private readonly AskHarness _h = new();
    public void Dispose() => _h.Dispose();

    private const string Colour = "in-1797372478-41197", Two = "in-1797372452-40565", Bash = "in-1797372600-47491",
        Planet = "in-1797372583-46677", City = "in-1797372592-47319";

    private static AskAnswer Key(string k) => new(Key: k);

    // A status file that is gone ends a session only when two checks in a row agree.
    private static void Check(AskRequests s) { s.CheckOver(); s.CheckOver(); }

    // ---- start, the heartbeat and the directory

    [Fact]
    public void Start_makes_a_private_directory_and_writes_the_app_file()
    {
        using var s = _h.Store();
        Assert.True(s.Enabled);
        using var d = JsonDocument.Parse(File.ReadAllText(Path.Combine(_h.AskDir, ".app")));
        Assert.Equal(1, d.RootElement.GetProperty("v").GetInt32());
        Assert.Equal(4242, d.RootElement.GetProperty("pid").GetInt32());
        Assert.Equal(0, d.RootElement.GetProperty("beat").GetInt32());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_h.AskDir));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_h.AskDir, ".app")));
        }
        Assert.Empty(Directory.GetFiles(_h.AskDir, ".*.tmp"));
    }

    [Fact]
    public void A_beat_rewrites_the_app_file_with_the_next_count()
    {
        using var s = _h.Store();
        s.Beat(); s.Beat();
        Assert.Contains("\"beat\":2", File.ReadAllText(Path.Combine(_h.AskDir, ".app")));
    }

    [Fact]
    public void Pump_scans_beats_and_checks_on_their_own_clocks_and_not_before()
    {
        using var s = _h.Store();
        var app = Path.Combine(_h.AskDir, ".app");
        _h.Request(Colour, out var id);
        s.Pump();
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        Assert.Contains("\"beat\":0", File.ReadAllText(app));
        _h.Now += AskRequests.HeartbeatEvery;
        s.Pump();
        Assert.Contains("\"beat\":1", File.ReadAllText(app));
        // The over-check ran at 2 s and found nothing: no transcript, no facts.
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public void Pump_does_nothing_when_the_channel_is_not_enabled()
    {
        var s = _h.Store(start: false);
        s.Pump();
        Assert.False(File.Exists(Path.Combine(_h.AskDir, ".app")));
    }

    [Fact]
    public void A_failure_inside_a_pump_is_logged_and_the_next_pump_runs()
    {
        var calls = 0;
        var s = new AskRequests(_h.Root, _h.Seams() with { Now = () => ++calls == 3 ? throw new InvalidOperationException() : _h.Now });
        Assert.True(s.Start(timer: false));
        calls = 2;
        s.Pump();
        Assert.Contains(_h.Log, l => l.Contains("ask-pump-failed"));
        s.Pump();
    }

    [Fact]
    public void Start_with_a_real_timer_adopts_requests_as_they_appear_and_dispose_removes_the_app_file()
    {
        var s = _h.Store(start: false);
        Assert.True(s.Start());
        _h.Request(Colour, out _);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (s.OpenFor(AskHarness.Session1) is null && DateTime.UtcNow < until) System.Threading.Thread.Sleep(20);
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        s.Dispose();
        Assert.False(File.Exists(Path.Combine(_h.AskDir, ".app")));
        Assert.False(s.Enabled);
        s.Dispose();
    }

    [Fact]
    public void A_symlinked_ask_directory_refuses_the_channel_and_writes_no_app_file()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_h.Root, "elsewhere");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(_h.AskDir, target);
        var s = _h.Store(start: false);
        Assert.False(s.Start(timer: false));
        Assert.False(s.Enabled);
        Assert.False(File.Exists(Path.Combine(target, ".app")));
        Assert.Contains("ask-channel-refused symlink", _h.Log);
    }

    [Fact]
    public void A_symlinked_status_directory_refuses_the_channel()
    {
        if (OperatingSystem.IsWindows()) return;
        var real = Path.Combine(_h.Root, "real"); Directory.CreateDirectory(real);
        var link = Path.Combine(_h.Root, "link"); Directory.CreateSymbolicLink(link, real);
        var s = new AskRequests(link, _h.Seams());
        Assert.False(s.Start(timer: false));
    }

    [Fact]
    public void A_symlinked_seen_directory_refuses_the_channel()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_h.Root, "elsewhere"); Directory.CreateDirectory(target);
        Directory.CreateDirectory(_h.AskDir);
        Directory.CreateSymbolicLink(Path.Combine(_h.AskDir, "seen"), target);
        Assert.False(_h.Store(start: false).Start(timer: false));
    }

    [Fact]
    public void A_directory_that_cannot_be_made_refuses_the_channel()
    {
        // The "status directory" is a file, so the ask folder cannot be created under it.
        var file = Path.Combine(_h.Root, "afile"); File.WriteAllText(file, "x");
        var s = new AskRequests(file, _h.Seams());
        Assert.False(s.Start(timer: false));
        Assert.Contains(_h.Log, l => l.StartsWith("ask-channel-refused"));
    }

    // ---- adopting

    [Fact]
    public void A_whole_request_is_adopted_and_shows_as_its_prompt()
    {
        using var s = _h.Store();
        var changed = new List<string>(); s.Changed += changed.Add;
        _h.Request(Colour, out var id);
        s.Scan();
        var r = s.OpenFor(AskHarness.Session1)!;
        Assert.Equal(id, r.Id);
        Assert.Equal("Which colour?", r.Prompt.Title);
        Assert.Equal(new[] { AskHarness.Session1 }, changed);
        s.Scan();
        Assert.Single(changed);
    }

    [Fact]
    public void Nothing_open_for_another_session_or_before_a_scan()
    {
        using var s = _h.Store();
        _h.Request(Colour, out _);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session2));
    }

    [Fact]
    public void Two_sessions_asking_at_once_each_see_only_their_own_request()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a);
        _h.Request(Planet, out var b, pid: 46677);
        s.Scan();
        Assert.Equal(a, s.OpenFor(AskHarness.Session1)!.Id);
        Assert.Equal(b, s.OpenFor(AskHarness.Session2)!.Id);
        Assert.Equal("Which planet?", s.OpenFor(AskHarness.Session2)!.Prompt.Title);
    }

    [Fact]
    public async Task Answering_one_sessions_request_leaves_the_other_alone()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a);
        _h.Request(Planet, out var b, pid: 46677);
        s.Scan();
        _h.OnDelay = _ => _h.HelperEnds(a);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(a, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1")));
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.Equal(b, s.OpenFor(AskHarness.Session2)!.Id);
        Assert.False(File.Exists(_h.AnsPath(b)));
    }

    [Fact]
    public void The_oldest_request_of_a_session_is_the_one_shown_and_the_next_shows_when_it_closes()
    {
        using var s = _h.Store();
        var now = _h.Now.ToUnixTimeSeconds();
        _h.Request(City, out var late, pid: 47319, at: now + 10);
        _h.Request(Colour, out var early, at: now);
        _h.Request(Colour, out var tie, at: now, edit: p => AsAgent(p, "agentone"));   // a different call, same second
        s.Scan();
        var sid = AskHarness.Session1;
        // City is session 60c9, Colour is 4a9c; use Colour twice for the same session.
        Assert.Equal(early, s.OpenFor(sid)!.Id);
        _h.HelperEnds(early);
        s.Scan();
        Assert.Equal(tie, s.OpenFor(sid)!.Id);
        Assert.Equal(AskHarness.Session1, s.OpenFor(sid)!.SessionId);   // the other session's request is not this one's
        var citySession = JsonDocument.Parse(AskHarness.Fixture(City)).RootElement.GetProperty("session_id").GetString()!;
        Assert.Equal(late, s.OpenFor(citySession)!.Id);                  // each session shows its own
    }

    [Fact]
    public void Requests_the_store_must_not_trust_are_never_adopted()
    {
        using var s = _h.Store();
        var changed = new List<string>(); s.Changed += changed.Add;
        _h.Request(Colour, out _, pid: 99999);                               // helper not alive
        _h.Request(Colour, out _, deadline: _h.Now.ToUnixTimeSeconds());     // already past its deadline
        _h.Request(Colour, out var mismatch);
        File.WriteAllText(_h.ReqPath(mismatch), File.ReadAllText(_h.ReqPath(mismatch)).Replace(mismatch, new string('a', 32)));
        _h.Request(Colour, out var big);
        File.AppendAllText(_h.ReqPath(big), new string(' ', (int)AskRequestFile.MaxBytes));
        _h.Request(Colour, out var noOptions, edit: p => p.Replace("\"options\":[{\"label\":\"Red\",\"description\":\"A warm, bold red that stands out clearly against most backgrounds.\"},{\"label\":\"Blue\",\"description\":\"A cool, calm blue that reads as steady and dependable.\"}]", "\"options\":[]"));
        File.WriteAllText(Path.Combine(_h.AskDir, "readme.req.json"), "{}");
        File.WriteAllText(Path.Combine(_h.AskDir, ".00000000000000000000000000000009.req.json.tmp"), "{}");
        File.WriteAllText(Path.Combine(_h.AskDir, new string('b', 32) + ".req.json"), "not json");
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.Empty(changed);
    }

    [Fact]
    public void A_symlinked_request_file_is_never_adopted()
    {
        if (OperatingSystem.IsWindows()) return;
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        var real = Path.Combine(_h.Root, "real.json");
        File.Move(_h.ReqPath(id), real);
        File.CreateSymbolicLink(_h.ReqPath(id), real);
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public void A_request_file_that_vanishes_between_listing_and_reading_is_skipped()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        // Replace the file with a directory of the same name: listing finds nothing to read as a file.
        File.Delete(_h.ReqPath(id));
        Directory.CreateDirectory(_h.ReqPath(id));
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    // ---- dropping

    [Fact]
    public void A_request_whose_file_is_gone_is_dropped_and_the_session_told()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var changed = new List<string>(); s.Changed += changed.Add;
        _h.HelperEnds(id);
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.Equal(new[] { AskHarness.Session1 }, changed);
        Assert.Contains(_h.Log, l => l.StartsWith("ask-dropped"));
    }

    [Fact]
    public void A_request_whose_helper_died_is_dropped()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        _h.Alive.Remove(41197);
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.False(File.Exists(_h.AnsPath(id)));      // nothing is decided by default
    }

    [Fact]
    public void A_request_past_its_deadline_is_dropped()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id, deadline: _h.Now.ToUnixTimeSeconds() + 100);
        s.Scan();
        _h.Now += TimeSpan.FromSeconds(101);
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.False(File.Exists(_h.AnsPath(id)));      // nothing is decided by default
    }

    [Fact]
    public void A_dropped_request_whose_file_lingers_is_not_adopted_again_until_the_file_goes()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        _h.Alive.Remove(41197);
        s.Scan();
        _h.Alive.Add(41197);   // pid reused
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
        _h.HelperEnds(id);
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    // ---- a restart with a question open

    [Fact]
    public void A_new_app_instance_picks_up_a_question_still_waiting_from_its_first_step()
    {
        var first = _h.Store();
        _h.Request(Two, out var id, pid: 40565);
        first.Scan();
        Assert.Equal("Question 1 of 2", first.OpenFor(AskHarness.Session1)!.Prompt.Progress);
        // The app dies without ceremony (no Dispose): its .app file is left behind, the request too.
        var second = _h.Store();
        Assert.Equal(id, second.OpenFor(AskHarness.Session1)!.Id);
        Assert.Equal("Question 1 of 2", second.OpenFor(AskHarness.Session1)!.Prompt.Progress);
    }

    [Fact]
    public async Task A_restarted_app_answers_a_request_the_old_one_adopted()
    {
        _h.Request(Colour, out var id);
        var s = _h.Store();
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("2")));
        Assert.Contains("\"Which colour?\":\"Blue\"", File.ReadAllText(_h.AnsPath(id)));
    }

    // ---- seen

    [Fact]
    public void A_session_answers_only_when_its_marker_is_newer_than_its_process()
    {
        using var s = _h.Store();
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        Assert.False(s.Answers(AskHarness.Session1, start));
        var marker = Path.Combine(_h.AskDir, "seen", AskHarness.Session1);
        File.WriteAllText(marker, "");
        Assert.True(s.Answers(AskHarness.Session1, start));
        // A marker an earlier run of the same session id left: older than this process.
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddHours(-1));
        Assert.False(s.Answers(AskHarness.Session1, start));
        Assert.False(s.Answers(AskHarness.Session2, start));
        Assert.False(s.Answers("../.app", start));
        Assert.False(s.Answers("", start));
    }

    [Fact]
    public void A_marker_that_cannot_be_read_is_not_a_hook()
    {
        using var s = _h.Store();
        Directory.CreateDirectory(Path.Combine(_h.AskDir, "seen", AskHarness.Session1));   // a directory, not a file
        Assert.False(s.Answers(AskHarness.Session1, DateTimeOffset.UtcNow.AddHours(-1)));
    }

    [Fact]
    public void The_shared_store_is_null_until_startup_sets_it()
    {
        var before = AskRequests.Shared;
        try
        {
            AskRequests.Shared = null;
            Assert.Null(AskRequests.Shared);
            var fake = new InMemoryAskRequests();
            AskRequests.Shared = fake;
            Assert.Same(fake, AskRequests.Shared);
        }
        finally { AskRequests.Shared = before; }
    }

    // ---- answering

    [Fact]
    public async Task An_answer_writes_one_verdict_for_that_request_and_is_Took_once_the_helper_acknowledges()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var changed = new List<string>(); s.Changed += changed.Add;
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        var seenAns = "";
        _h.OnDelay = _ => { seenAns = File.ReadAllText(_h.AnsPath(id)); _h.HelperEnds(id); };
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, step, Key("2")));
        var lines = seenAns.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal($"{{\"v\":1,\"id\":\"{id}\",\"kind\":\"answer\"}}", lines[0]);
        Assert.Contains("\"answers\":{\"Which colour?\":\"Blue\"}", lines[1]);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.Equal(new[] { AskHarness.Session1 }, changed);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_h.AnsPath(id)));
        Assert.Empty(Directory.GetFiles(_h.AskDir, ".*.tmp"));
    }

    [Fact]
    public async Task A_helper_that_has_already_taken_it_acknowledges_without_a_wait()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        File.Delete(_h.ReqPath(id));   // the helper exits as soon as the verdict lands; model it as before the first look
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, step, Key("1")));
        Assert.Equal(0, _h.Delays);
    }

    [Fact]
    public async Task A_verdict_nobody_takes_is_taken_back_before_the_phone_may_answer_again()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        Assert.Equal(AskOutcome.NoEffect, await s.AnswerAsync(id, step, Key("1")));
        Assert.Equal(100, _h.Delays);                       // five seconds in fifty-millisecond looks
        Assert.False(File.Exists(_h.AnsPath(id)));          // taken back by rename: an old answer cannot land later
        Assert.Empty(Directory.GetFiles(_h.AskDir, "*.retracted"));
        Assert.Contains(_h.Log, l => l.StartsWith("ask-verdict-retracted"));
        // The request is answerable again, and a new answer writes a new verdict.
        Assert.Equal(id, s.OpenFor(AskHarness.Session1)!.Id);
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, step, Key("2")));
        Assert.Contains("Blue", File.ReadAllText(_h.AnsPath(id)));
    }

    [Fact]
    public async Task A_verdict_the_helper_took_just_before_the_rename_is_reported_as_taken()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var n = 0;
        // The helper reads and deletes its verdict on the very last look, but leaves its request
        // file in place (so the wait itself sees no acknowledgement) until after.
        _h.OnDelay = _ => { if (++n == 100) File.Delete(_h.AnsPath(id)); };
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1")));
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public async Task A_verdict_that_cannot_be_taken_back_stays_written_and_is_reported_as_no_effect()
    {
        if (OperatingSystem.IsWindows()) return;
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var n = 0;
        // The folder stops allowing renames out of it on the last look.
        _h.OnDelay = _ => { if (++n == 100) File.SetUnixFileMode(_h.AskDir, UnixFileMode.UserRead | UnixFileMode.UserExecute); };
        try
        {
            Assert.Equal(AskOutcome.NoEffect, await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1")));
        }
        finally { File.SetUnixFileMode(_h.AskDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.Contains(_h.Log, l => l.StartsWith("warning ask-retract-failed"));
        Assert.True(File.Exists(_h.AnsPath(id)));
        Assert.Null(s.OpenFor(AskHarness.Session1));   // written: not answerable until it clears
    }

    [Fact]
    public async Task A_request_being_answered_does_not_hide_a_later_one_for_the_same_session()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var first);
        s.Scan();
        _h.Request(Two, out var second, pid: 40565);
        s.Scan();
        string? seen = null;
        _h.OnDelay = _ => seen ??= s.OpenFor(AskHarness.Session1)?.Id;
        await s.AnswerAsync(first, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1"));
        Assert.Equal(second, seen);
    }

    [Fact]
    public async Task An_answer_that_arrives_after_the_withdrawal_claimed_the_verdict_is_not_taken()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(StatusGone: true, false, false, null);
        Check(s);
        Assert.Equal(AskOutcome.Changed, await s.AnswerAsync(id, step, Key("1")));
        Withdrawn(id);
    }

    // ---- an always-ask MCP tool: an mcp__ tool with no permission_suggestions

    private static string AlwaysAskPayload(string payload, bool withSuggestions = false)
    {
        var n = System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject();
        n["tool_name"] = "mcp__echo__shout";
        n["tool_input"] = System.Text.Json.Nodes.JsonNode.Parse("{\"text\":\"abc\"}");
        n["mcp_server"] = System.Text.Json.Nodes.JsonNode.Parse("{\"name\":\"echo\"}");
        if (!withSuggestions) n.Remove("permission_suggestions");
        else n["permission_suggestions"] = System.Text.Json.Nodes.JsonNode.Parse("[{\"type\":\"addRules\",\"rules\":[{\"toolName\":\"mcp__echo__shout\"}],\"behavior\":\"allow\",\"destination\":\"localSettings\"}]");
        return n.ToJsonString();
    }

    private AskRequests AlwaysAskStore(bool on)
    {
        var s = new AskRequests(_h.Root, _h.Seams() with { AlwaysAskTools = on });
        Assert.True(s.Start(timer: false));
        return s;
    }

    [Fact]
    public void An_always_ask_request_is_withdrawn_on_read_while_its_switch_is_off()
    {
        using var s = AlwaysAskStore(on: false);
        _h.Request(Bash, out var id, pid: 47491, edit: p => AlwaysAskPayload(p));
        s.Scan();
        Assert.Null(s.OpenFor(BashSession));
        Withdrawn(id);
    }

    [Fact]
    public void An_always_ask_request_carries_its_server_and_whole_input_when_the_switch_is_on()
    {
        using var s = AlwaysAskStore(on: true);
        _h.Request(Bash, out var id, pid: 47491, edit: p => AlwaysAskPayload(p));
        s.Scan();
        var r = s.OpenFor(BashSession)!;
        Assert.True(r.TerminalOnly);
        Assert.Equal("echo", r.McpServer);
        Assert.Equal("{\"text\":\"abc\"}", r.ToolInput!.Value.GetRawText());
        Assert.False(File.Exists(_h.AnsPath(id)));
        Assert.DoesNotContain(r.Prompt.Options, o => o.Label.Contains("don't ask again"));
    }

    [Fact]
    public void An_ordinary_mcp_approval_that_carries_a_suggestion_is_not_terminal_only()
    {
        using var s = AlwaysAskStore(on: false);
        _h.Request(Bash, out _, pid: 47491, edit: p => AlwaysAskPayload(p, withSuggestions: true));
        s.Scan();
        var r = s.OpenFor(BashSession)!;
        Assert.False(r.TerminalOnly);
        Assert.Null(r.McpServer);
        Assert.Contains(r.Prompt.Options, o => o.Label == "Yes, and don't ask again for any use of mcp__echo__shout in this project, from now on");
    }

    [Fact]
    public void An_empty_suggestion_list_counts_as_none_and_a_non_mcp_tool_is_never_terminal_only()
    {
        using var s = AlwaysAskStore(on: true);
        _h.Request(Bash, out var a, pid: 47491, edit: p => AlwaysAskPayload(p).Replace("\"mcp_server\"", "\"permission_suggestions\":[],\"mcp_server\""));
        s.Scan();
        Assert.True(s.OpenFor(BashSession)!.TerminalOnly);
        var plain = AskRequestFile.Parse(File.ReadAllText(_h.ReqPath(a)), a)! with { Tool = "Bash" };
        Assert.False(plain.TerminalOnly);
    }

    [Fact]
    public async Task An_allow_is_never_written_for_an_always_ask_request_but_a_deny_is()
    {
        using var s = AlwaysAskStore(on: true);
        _h.Request(Bash, out var id, pid: 47491, edit: p => AlwaysAskPayload(p));
        s.Scan();
        var step = s.OpenFor(BashSession)!.StepHash;
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, step, Key("1")));
        Assert.False(File.Exists(_h.AnsPath(id)));
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, step, Key("2")));
        Assert.Contains("\"behavior\":\"deny\"", File.ReadAllText(_h.AnsPath(id)));
    }

    // ---- what the store reads and will not present is withdrawn, at once

    private static string MakePlan(string payload)
    {
        var n = System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject();
        n["tool_name"] = "ExitPlanMode";
        n["tool_input"] = System.Text.Json.Nodes.JsonNode.Parse("{\"plan\":\"Do the thing\"}");
        return n.ToJsonString();
    }

    [Fact]
    public void A_request_that_will_not_parse_is_withdrawn_so_its_helper_ends()
    {
        using var s = _h.Store();
        var id = new string('b', 32);
        File.WriteAllText(Path.Combine(_h.AskDir, id + ".req.json"), "not json");
        s.Scan();
        Withdrawn(id);
        s.Scan();   // and not again
        Withdrawn(id);
    }

    [Fact]
    public void A_request_larger_than_the_cap_is_withdrawn()
    {
        using var s = _h.Store();
        var id = new string('c', 32);
        File.WriteAllText(Path.Combine(_h.AskDir, id + ".req.json"), new string((char)120, (int)AskRequestFile.MaxBytes + 1));
        s.Scan();
        Withdrawn(id);
    }

    [Fact]
    public void A_question_form_that_cannot_be_shown_is_withdrawn()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id, edit: p =>
        {
            var n = System.Text.Json.Nodes.JsonNode.Parse(p)!.AsObject();
            n["tool_input"] = System.Text.Json.Nodes.JsonNode.Parse("{\"questions\":[]}");
            return n.ToJsonString();
        });
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Withdrawn(id);
    }

    [Fact]
    public void A_symlinked_request_and_a_dead_helpers_request_are_left_without_a_verdict()
    {
        if (OperatingSystem.IsWindows()) return;
        using var s = _h.Store();
        _h.Request(Colour, out var linked);
        var real = Path.Combine(_h.Root, "real2.json");
        File.Move(_h.ReqPath(linked), real);
        File.CreateSymbolicLink(_h.ReqPath(linked), real);
        _h.Request(Two, out var dead, pid: 1);   // 1 is not in the harness's process table
        s.Scan();
        Assert.False(File.Exists(_h.AnsPath(linked)));
        Assert.False(File.Exists(_h.AnsPath(dead)));
    }

    [Fact]
    public void A_read_that_fails_in_passing_is_tried_again_and_never_closes_the_request()
    {
        if (OperatingSystem.IsWindows()) return;
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        File.SetUnixFileMode(_h.ReqPath(id), UnixFileMode.None);
        try
        {
            s.Scan();
            Assert.Null(s.OpenFor(AskHarness.Session1));
            Assert.False(File.Exists(_h.AnsPath(id)));
        }
        finally { File.SetUnixFileMode(_h.ReqPath(id), UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        s.Scan();
        Assert.Equal(id, s.OpenFor(AskHarness.Session1)!.Id);
    }

    // ---- a subagent's calls are in its own transcript

    private static string AsAgent(string payload, string agent)
    {
        var n = System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject();
        n["agent_id"] = agent;
        return n.ToJsonString();
    }

    private static string SubPath(string fixture, string agent) =>
        PathOf(fixture)[..^".jsonl".Length] + "/subagents/agent-" + agent + ".jsonl";

    private List<string> Done(string fixture) => Rows("t1", "AskUserQuestion", InputOf(fixture), true).Split('\n').ToList();

    [Fact]
    public void A_subagents_request_closes_when_the_result_is_in_its_own_file()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id, edit: p => AsAgent(p, "a1b2c3d4e5f6a7b8c"));
        s.Scan();
        _h.Transcripts[SubPath(Colour, "a1b2c3d4e5f6a7b8c")] = Done(Colour);
        Check(s);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Withdrawn(id);
    }

    [Fact]
    public void The_same_result_in_the_main_file_does_not_close_a_subagents_request_and_a_missing_file_is_unknown()
    {
        using var s = _h.Store();
        _h.Request(Colour, out _, edit: p => AsAgent(p, "a1b2c3d4e5f6a7b8c"));
        s.Scan();
        _h.Transcripts[PathOf(Colour)] = Done(Colour);
        Check(s);
        Assert.NotNull(s.OpenFor(AskHarness.Session1));     // no subagent file at all: unknown, as today
    }

    [Fact]
    public void The_same_command_open_from_the_main_session_and_a_subagent_closes_one_without_the_other()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var main);
        _h.Request(Colour, out var sub, edit: p => AsAgent(p, "agentone"));
        s.Scan();
        _h.Transcripts[PathOf(Colour)] = Done(Colour);       // only the main session's call resulted
        Check(s);
        Withdrawn(main);
        Assert.False(File.Exists(_h.AnsPath(sub)));
        Assert.Equal(sub, Assert.Single(s.AllOpenFor(AskHarness.Session1)).Id);
    }

    [Theory]
    [InlineData("../../x")]
    [InlineData("a b")]
    [InlineData("abc\n")]    // $ would match before a trailing line break; \z does not
    public void A_bad_agent_id_reads_no_transcript(string agent)
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id, edit: p => AsAgent(p, agent));
        s.Scan();
        _h.Transcripts[PathOf(Colour)] = Done(Colour);
        _h.Transcripts[SubPath(Colour, agent)] = Done(Colour);
        Check(s);
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    [Fact]
    public void A_main_path_that_is_not_a_jsonl_file_gives_a_subagent_no_transcript()
    {
        var f = AskRequestFile.Parse(File.ReadAllText(Write(Colour, out var id)), id)! with { AgentId = "abc", TranscriptPath = "/x/y" };
        Assert.Null(f.TranscriptFor("/x/y"));
        Assert.Null(f.TranscriptFor(null));
        Assert.Equal("/x/y/subagents/agent-abc.jsonl", f.TranscriptFor("/x/y.jsonl"));
        Assert.Equal("/x/y.jsonl", (f with { AgentId = null }).TranscriptFor("/x/y.jsonl"));
    }

    private string Write(string fixture, out string id) { _h.Request(fixture, out id); return _h.ReqPath(id); }

    [Fact]
    public void A_strike_left_by_a_request_that_closed_another_way_does_not_count_for_the_next_one()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var first);
        s.Scan();
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(StatusGone: true, false, false, null);
        s.CheckOver();                                             // one strike
        _h.HelperEnds(first);                                       // the request closes some other way
        s.Scan();
        s.CheckOver();                                             // nothing open: the strike goes
        _h.Request(Two, out _, pid: 40565);
        s.Scan();
        s.CheckOver();                                             // the first missed read of the new request
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public async Task AllOpenFor_counts_a_request_whose_verdict_is_written_while_OpenFor_hides_it()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        int all = -1; AskRequest? shown = new AskRequest("x", "x", "x", "x", null, new ChatPrompt("", []), [], "", null);
        _h.OnDelay = _ => { if (all < 0) { all = s.AllOpenFor(AskHarness.Session1).Count; shown = s.OpenFor(AskHarness.Session1); } };
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1"));
        Assert.Equal(1, all);
        Assert.Null(shown);
    }

    // ---- of identical open requests only the newest is live

    private List<string> Notified(AskRequests s) { var l = new List<string>(); s.Changed += l.Add; return l; }

    [Fact]
    public void Of_two_identical_open_requests_the_newer_is_shown_and_both_are_counted()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a, at: _h.Now.ToUnixTimeSeconds());
        _h.Request(Colour, out var b, at: _h.Now.ToUnixTimeSeconds() + 5);
        s.Scan();
        Assert.Equal(b, s.OpenFor(AskHarness.Session1)!.Id);
        Assert.Equal(new[] { a, b }, s.AllOpenFor(AskHarness.Session1).Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task Answering_the_newest_closes_the_older_identical_one_with_a_withdrawn_verdict_and_it_never_reappears()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a, at: _h.Now.ToUnixTimeSeconds());
        _h.Request(Colour, out var b, at: _h.Now.ToUnixTimeSeconds() + 5);
        s.Scan();
        _h.OnDelay = _ => _h.HelperEnds(b);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(b, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1")));
        Withdrawn(a);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.Empty(s.AllOpenFor(AskHarness.Session1));
    }

    [Fact]
    public void Withdrawing_or_losing_the_newest_closes_the_older_identical_one_too()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a, at: _h.Now.ToUnixTimeSeconds());
        _h.Request(Colour, out var b, at: _h.Now.ToUnixTimeSeconds() + 5);
        s.Scan();
        s.Withdraw(b);
        Withdrawn(a);
        Assert.Empty(s.AllOpenFor(AskHarness.Session1));
    }

    [Fact]
    public void An_older_identical_request_whose_newest_helper_has_gone_is_closed_too()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a, at: _h.Now.ToUnixTimeSeconds());
        _h.Request(Colour, out var b, at: _h.Now.ToUnixTimeSeconds() + 5);
        s.Scan();
        File.Delete(_h.ReqPath(b));
        s.Scan();
        Withdrawn(a);
        Assert.Empty(s.AllOpenFor(AskHarness.Session1));
    }

    [Fact]
    public void An_over_rule_closing_only_the_newest_closes_the_older_identical_one_with_it()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a, at: _h.Now.ToUnixTimeSeconds());
        _h.Request(Colour, out var b, at: _h.Now.ToUnixTimeSeconds() + 5);
        s.Scan();
        // Two calls in the transcript; only the second, the newest request's, has a result. The older
        // one's own evidence is "still pending", so only retiring it with the newest can close it.
        var input = InputOf(Colour);
        var two = Rows("t1", "AskUserQuestion", input, false) + "\n" + Rows("t2", "AskUserQuestion", input, true);
        _h.Transcripts[PathOf(Colour)] = two.Split('\n').ToList();
        s.CheckOver();   // one pass: a second would re-read the older one alone, and then it would match the second call
        Withdrawn(b);
        Withdrawn(a);
        Assert.Empty(s.AllOpenFor(AskHarness.Session1));
    }

    [Fact]
    public async Task Withdraw_leaves_a_request_alone_while_its_verdict_is_written_and_not_yet_taken()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        var openMeanwhile = -1;
        var verdictMeanwhile = "";
        _h.OnDelay = _ =>
        {
            if (openMeanwhile >= 0) return;
            s.Withdraw(id);   // a caller ending the request while its answer waits for the helper
            openMeanwhile = s.AllOpenFor(AskHarness.Session1).Count;
            verdictMeanwhile = File.ReadAllText(_h.AnsPath(id));
        };

        Assert.Equal(AskOutcome.NoEffect, await s.AnswerAsync(id, step, Key("1")));   // nobody took it: taken back after 5 s

        Assert.Equal(1, openMeanwhile);                                  // Withdraw did not remove the request
        Assert.Contains("\"answer\"", verdictMeanwhile);                  // nor replace the verdict with a withdrawal
        Assert.False(File.Exists(_h.AnsPath(id)));                       // the take-back still happened
        Assert.Equal(id, s.OpenFor(AskHarness.Session1)!.Id);            // and the request is answerable again
    }

    [Fact]
    public async Task While_the_newer_identical_verdict_is_written_and_not_taken_the_older_stays_hidden_and_the_newer_returns_after_the_take_back()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a, at: _h.Now.ToUnixTimeSeconds());
        _h.Request(Colour, out var b, at: _h.Now.ToUnixTimeSeconds() + 5);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        var shownWhileWritten = new List<string?>();
        _h.OnDelay = _ => { if (shownWhileWritten.Count == 0) shownWhileWritten.Add(s.OpenFor(AskHarness.Session1)?.Id); };
        Assert.Equal(AskOutcome.NoEffect, await s.AnswerAsync(b, step, Key("1")));   // nobody took it: taken back
        Assert.Equal(new string?[] { null }, shownWhileWritten);                      // neither a nor b shown meanwhile
        Assert.Equal(b, s.OpenFor(AskHarness.Session1)!.Id);                           // b answerable again, a still hidden
        Assert.False(File.Exists(_h.AnsPath(a)));
    }

    [Fact]
    public void A_different_input_or_agent_still_shows_the_oldest_first()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a, at: _h.Now.ToUnixTimeSeconds());
        _h.Request(Colour, out var other, at: _h.Now.ToUnixTimeSeconds() + 5, edit: p => AsAgent(p, "agentone"));
        s.Scan();
        Assert.Equal(a, s.OpenFor(AskHarness.Session1)!.Id);
        Assert.Equal(2, s.AllOpenFor(AskHarness.Session1).Count);
    }

    [Fact]
    public void A_subagent_file_that_does_not_exist_is_unknown_with_the_real_TranscriptReader_and_the_request_stays_open()
    {
        var seams = _h.Seams() with { TailLines = TranscriptReader.TailLines };
        using var s = new AskRequests(_h.Root, seams);
        Assert.True(s.Start(timer: false));
        _h.Request(Colour, out var id, edit: p => AsAgent(p, "a1b2c3d4e5f6a7b8c"));
        s.Scan();
        var main = Path.Combine(_h.Root, "main.jsonl");
        File.WriteAllText(main, Rows("t1", "AskUserQuestion", InputOf(Colour), true));   // the main file holds a result; it must not count
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(false, false, false, main);
        Check(s);
        Assert.False(File.Exists(Path.Combine(_h.Root, "main/subagents/agent-a1b2c3d4e5f6a7b8c.jsonl")));
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    // ---- one missed read never ends a session

    [Fact]
    public void A_missing_status_file_ends_a_sessions_requests_only_when_two_checks_in_a_row_agree()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(StatusGone: true, false, false, null);
        s.CheckOver();
        Assert.NotNull(s.OpenFor(AskHarness.Session1));          // one miss: kept
        _h.Facts.Remove(AskHarness.Session1);                      // the file is back
        s.CheckOver();
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(StatusGone: true, false, false, null);
        s.CheckOver();
        Assert.NotNull(s.OpenFor(AskHarness.Session1));          // the count started again
        s.CheckOver();
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Withdrawn(id);
    }

    [Fact]
    public void A_request_whose_row_and_result_only_appear_after_the_terminal_answer_closes_then_and_not_before()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var path = PathOf(Colour);
        _h.Transcripts[path] = new List<string>();                  // no row while the dialog is up
        Check(s);
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        _h.Transcripts[path] = Rows("t1", "AskUserQuestion", InputOf(Colour), false).Split('\n').ToList();   // row, no result
        Check(s);
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        _h.Transcripts[path] = Rows("t1", "AskUserQuestion", InputOf(Colour), true).Split('\n').ToList();    // answered at the terminal
        Check(s);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Withdrawn(id);
    }

    [Fact]
    public async Task A_helper_that_acknowledges_on_the_last_look_still_counts()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var n = 0;
        _h.OnDelay = _ => { if (++n == 100) _h.HelperEnds(id); };
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1")));
    }

    [Fact]
    public async Task An_answer_for_a_step_that_is_not_the_current_one_changes_nothing()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        Assert.Equal(AskOutcome.Changed, await s.AnswerAsync(id, "stale-hash", Key("1")));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    [Fact]
    public async Task An_answer_for_a_request_that_is_not_open_is_Changed()
    {
        using var s = _h.Store();
        Assert.Equal(AskOutcome.Changed, await s.AnswerAsync(new string('c', 32), "h", Key("1")));
    }

    [Fact]
    public async Task An_answer_that_arrives_after_the_question_closed_is_Changed_and_writes_nothing()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        _h.HelperEnds(id);        // answered in the terminal; the helper ended and took its file with it
        s.Scan();
        Assert.Equal(AskOutcome.Changed, await s.AnswerAsync(id, step, Key("1")));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    [Fact]
    public async Task An_answer_that_arrives_after_the_request_was_withdrawn_is_Changed()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(StatusGone: true, false, false, null);
        Check(s);
        Assert.Equal(AskOutcome.Changed, await s.AnswerAsync(id, step, Key("1")));
        Assert.Single(Directory.GetFiles(_h.AskDir, "*.ans"));
        Assert.DoesNotContain("answers", File.ReadAllText(_h.AnsPath(id)));
    }

    [Fact]
    public async Task An_answer_that_is_not_an_option_is_Refused_and_writes_nothing()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, step, Key("7")));
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, step, new AskAnswer(Keys: new[] { "1" })));
        Assert.False(File.Exists(_h.AnsPath(id)));
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        // and the request is still answerable afterwards
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, step, Key("1")));
    }

    [Fact]
    public async Task A_typed_answer_goes_out_as_typed()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, new AskAnswer(Text: "Green \"mint\"")));
        Assert.Contains("\"Which colour?\":\"Green \\\"mint\\\"\"", File.ReadAllText(_h.AnsPath(id)));
    }

    [Fact]
    public async Task A_multi_question_form_advances_a_step_at_a_time_ends_on_a_review_and_writes_only_on_submit()
    {
        using var s = _h.Store();
        _h.Request(Two, out var id, pid: 40565);
        s.Scan();
        var changed = new List<string>(); s.Changed += changed.Add;
        var first = s.OpenFor(AskHarness.Session1)!;
        Assert.Equal(AskOutcome.Advanced, await s.AnswerAsync(id, first.StepHash, Key("2")));
        Assert.False(File.Exists(_h.AnsPath(id)));
        Assert.Equal(new[] { AskHarness.Session1 }, changed);
        var second = s.OpenFor(AskHarness.Session1)!;
        Assert.Equal("Which tools?", second.Prompt.Title);
        Assert.NotEqual(first.StepHash, second.StepHash);
        // The first step's hash no longer answers anything.
        Assert.Equal(AskOutcome.Changed, await s.AnswerAsync(id, first.StepHash, Key("1")));
        // A whole selection answers and commits that step.
        Assert.Equal(AskOutcome.Advanced, await s.AnswerAsync(id, second.StepHash, new AskAnswer(Keys: new[] { "3", "1" })));
        Assert.False(File.Exists(_h.AnsPath(id)));
        var review = s.OpenFor(AskHarness.Session1)!;
        Assert.True(review.Form!.IsReview);
        Assert.Equal(new[] { "Pear", "Saw, Tape" }, review.Form.Review!.Select(r => r.Answer));
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, review.StepHash, Key(AskPrompts.SubmitKey)));
        var v = File.ReadAllText(_h.AnsPath(id));
        Assert.Contains("\"Which fruit should I pack?\":\"Pear\"", v);
        Assert.Contains("\"Which tools?\":\"Saw, Tape\"", v);
    }

    [Fact]
    public async Task On_a_multi_select_keys_tick_boxes_and_a_commit_moves_on_with_what_is_ticked()
    {
        using var s = _h.Store();
        _h.Request(Two, out var id, pid: 40565);
        s.Scan();
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1"));
        var before = s.OpenFor(AskHarness.Session1)!;
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, before.StepHash, new AskAnswer(Commit: true)));   // nothing ticked
        Assert.Equal(AskOutcome.Advanced, await s.AnswerAsync(id, before.StepHash, Key("3")));
        var ticked = s.OpenFor(AskHarness.Session1)!;
        Assert.Equal(new[] { "3" }, ticked.Form!.Checked);
        Assert.NotEqual(before.StepHash, ticked.StepHash);
        Assert.Equal(AskOutcome.Changed, await s.AnswerAsync(id, before.StepHash, Key("2")));   // the unticked step is stale
        Assert.Equal(AskOutcome.Advanced, await s.AnswerAsync(id, ticked.StepHash, Key("1")));
        var two = s.OpenFor(AskHarness.Session1)!;
        Assert.Equal(AskOutcome.Advanced, await s.AnswerAsync(id, two.StepHash, Key("3")));   // untick Tape
        Assert.Equal(new[] { "1" }, s.OpenFor(AskHarness.Session1)!.Form!.Checked);
        Assert.Equal(AskOutcome.Advanced, await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, new AskAnswer(Commit: true)));
        Assert.Equal("Saw", s.OpenFor(AskHarness.Session1)!.Form!.Review![1].Answer);
    }

    [Fact]
    public async Task Cancel_on_the_review_declines_the_form()
    {
        using var s = _h.Store();
        _h.Request(Two, out var id, pid: 40565);
        s.Scan();
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1"));
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, new AskAnswer(Keys: new[] { "1" }));
        var review = s.OpenFor(AskHarness.Session1)!;
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, review.StepHash, Key(AskPrompts.CancelKey)));
        Assert.Contains("\"behavior\":\"deny\"", File.ReadAllText(_h.AnsPath(id)));
        Assert.DoesNotContain("answers", File.ReadAllText(_h.AnsPath(id)));
    }

    [Fact]
    public async Task The_review_takes_a_submit_or_a_cancel_key_and_nothing_else()
    {
        using var s = _h.Store();
        _h.Request(Two, out var id, pid: 40565);
        s.Scan();
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1"));
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, new AskAnswer(Keys: new[] { "1" }));
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, step, Key("3")));
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, step, new AskAnswer(Text: "yes")));
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, step, new AskAnswer(Commit: true)));
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, step, new AskAnswer(Key: "1", Note: "n")));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    [Fact]
    public async Task A_refused_step_in_a_multi_question_form_does_not_advance()
    {
        using var s = _h.Store();
        _h.Request(Two, out var id, pid: 40565);
        s.Scan();
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("9")));
        Assert.Equal("Which fruit should I pack?", s.OpenFor(AskHarness.Session1)!.Prompt.Title);
    }

    [Fact]
    public async Task A_verdict_that_cannot_be_written_is_NoEffect_and_the_question_can_be_answered_again()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        Directory.CreateDirectory(_h.AnsPath(id));   // something is in the way of the verdict
        Assert.Equal(AskOutcome.NoEffect, await s.AnswerAsync(id, step, Key("1")));
        Assert.Equal(AskOutcome.NoEffect, await s.AnswerAsync(id, step, Key("1")));
        Directory.Delete(_h.AnsPath(id));
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, step, Key("1")));
        Assert.Contains("\"Red\"", File.ReadAllText(_h.AnsPath(id)));
    }

    [Fact]
    public async Task A_verdict_that_cannot_be_written_leaves_the_review_to_be_submitted_again_cleanly()
    {
        using var s = _h.Store();
        _h.Request(Two, out var id, pid: 40565);
        s.Scan();
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1"));
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, new AskAnswer(Keys: new[] { "2" }));
        var step = s.OpenFor(AskHarness.Session1)!.StepHash;
        Directory.CreateDirectory(_h.AnsPath(id));
        Assert.Equal(AskOutcome.NoEffect, await s.AnswerAsync(id, step, Key(AskPrompts.SubmitKey)));
        Directory.Delete(_h.AnsPath(id));
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, step, Key(AskPrompts.SubmitKey)));
        var v = File.ReadAllText(_h.AnsPath(id));
        Assert.Contains("\"Which fruit should I pack?\":\"Apple\"", v);
        Assert.Contains("\"Which tools?\":\"Drill\"", v);
    }

    [Fact]
    public async Task Identical_repeated_questions_show_only_the_newest_and_answering_it_ends_both()
    {
        using var s = _h.Store();
        var now = _h.Now.ToUnixTimeSeconds();
        _h.Request(Colour, out var a, at: now);
        _h.Request(Colour, out var b, at: now + 1);
        s.Scan();
        var shown = s.OpenFor(AskHarness.Session1)!;
        Assert.Equal(b, shown.Id);
        // The older one's step hash cannot answer: it is not the dialog that is up.
        _h.OnDelay = _ => _h.HelperEnds(b);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(b, shown.StepHash, Key("2")));
        Assert.Contains("\"Blue\"", File.ReadAllText(_h.AnsPath(b)));
        Withdrawn(a);
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    // ---- approvals

    private static string BashSession => JsonDocument.Parse(AskHarness.Fixture(Bash)).RootElement.GetProperty("session_id").GetString()!;

    [Fact]
    public async Task Allow_is_answered_with_the_bare_allow()
    {
        using var s = _h.Store();
        _h.Request(Bash, out var id, pid: 47491);
        s.Scan();
        var r = s.OpenFor(BashSession)!;
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, r.StepHash, Key("1")));
        Assert.EndsWith("\n{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}}}", File.ReadAllText(_h.AnsPath(id)));
    }

    [Fact]
    public async Task Dont_ask_again_forwards_the_picked_suggestion_and_a_deny_carries_its_reason()
    {
        using var s = _h.Store();
        _h.Request(Bash, out var a, pid: 47491);
        s.Scan();
        _h.OnDelay = _ => _h.HelperEnds(a);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(a, s.OpenFor(BashSession)!.StepHash, Key("2")));
        var v = File.ReadAllText(_h.AnsPath(a));
        Assert.Contains("\"updatedPermissions\":[{\"type\":\"setMode\",\"mode\":\"acceptEdits\"", v);
        Assert.DoesNotContain("addDirectories", v);

        _h.Request(Bash, out var b, pid: 47491);
        s.Scan();
        _h.OnDelay = _ => _h.HelperEnds(b);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(b, s.OpenFor(BashSession)!.StepHash, new AskAnswer(Key: "4", Note: "use a different name")));
        Assert.Contains("\"behavior\":\"deny\",\"message\":\"use a different name\"", File.ReadAllText(_h.AnsPath(b)));
    }

    [Fact]
    public async Task An_approval_answer_that_is_not_an_option_is_Refused()
    {
        using var s = _h.Store();
        _h.Request(Bash, out var id, pid: 47491);
        s.Scan();
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, s.OpenFor(BashSession)!.StepHash, Key("9")));
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, s.OpenFor(BashSession)!.StepHash, new AskAnswer(Text: "yes")));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    // ---- ending: withdrawing

    private string Rows(string id, string tool, string input, bool result) =>
        $"{{\"message\":{{\"content\":[{{\"type\":\"tool_use\",\"id\":\"{id}\",\"name\":\"{tool}\",\"input\":{input}}}]}}}}"
        + (result ? $"\n{{\"timestamp\":\"{_h.Now.AddSeconds(10):o}\",\"message\":{{\"content\":[{{\"type\":\"tool_result\",\"tool_use_id\":\"{id}\"}}]}}}}" : "");

    private static string InputOf(string fixture) =>
        JsonDocument.Parse(AskHarness.Fixture(fixture)).RootElement.GetProperty("tool_input").GetRawText();

    private static string PathOf(string fixture) =>
        JsonDocument.Parse(AskHarness.Fixture(fixture)).RootElement.GetProperty("transcript_path").GetString()!;

    private void Withdrawn(string id)
    {
        var ans = File.ReadAllText(_h.AnsPath(id));
        Assert.Equal($"{{\"v\":1,\"id\":\"{id}\",\"kind\":\"withdrawn\"}}", ans);
    }

    [Fact]
    public void A_request_whose_call_has_a_result_in_the_transcript_is_withdrawn()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var changed = new List<string>(); s.Changed += changed.Add;
        _h.Transcripts[PathOf(Colour)] = Rows("t1", "AskUserQuestion", InputOf(Colour), true).Split('\n').ToList();
        Check(s);
        Withdrawn(id);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.Equal(new[] { AskHarness.Session1 }, changed);
        // Not adopted again while its file lingers.
        s.Scan();
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public void A_call_still_pending_in_the_transcript_keeps_the_request()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        _h.Transcripts[PathOf(Colour)] = Rows("t1", "AskUserQuestion", InputOf(Colour), false).Split('\n').ToList();
        Check(s);
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    [Fact]
    public void A_call_missing_from_the_transcript_is_unknown_and_never_withdraws()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        Check(s);                                           // no transcript at all
        _h.Transcripts[PathOf(Colour)] = new List<string>();     // an empty one
        Check(s);
        _h.Transcripts[PathOf(Colour)] = Rows("t9", "Bash", "{\"command\":\"ls\"}", true).Split('\n').ToList();   // other calls only
        Check(s);
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    [Fact]
    public void An_idle_session_alone_does_not_withdraw_a_request_because_a_subagent_may_be_asking()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(false, Idle: true, false, null);
        Check(s);
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    [Fact]
    public void A_dead_process_closes_on_one_check_and_a_gone_status_file_needs_two()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var a);
        _h.Request(Planet, out var b, pid: 46677);
        s.Scan();
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(StatusGone: true, false, false, null);
        _h.Facts[AskHarness.Session2] = new AskOverRule.Facts(false, false, ProcessDead: true, null);
        s.CheckOver();                                           // one check
        Withdrawn(b);
        Assert.Null(s.OpenFor(AskHarness.Session2));             // dead process: closed
        Assert.NotNull(s.OpenFor(AskHarness.Session1));          // status gone: still open
        Assert.False(File.Exists(_h.AnsPath(a)));
        s.CheckOver();                                           // two in a row
        Withdrawn(a);
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public void The_facts_transcript_path_is_preferred_and_the_payloads_is_the_fallback()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var other = "/elsewhere/t.jsonl";
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(false, false, false, other);
        _h.Transcripts[other] = Rows("t1", "AskUserQuestion", InputOf(Colour), true).Split('\n').ToList();
        Check(s);
        Withdrawn(id);
    }

    [Fact]
    public void Identical_open_requests_are_withdrawn_only_for_the_calls_that_resulted()
    {
        using var s = _h.Store();
        var now = _h.Now.ToUnixTimeSeconds();
        _h.Request(Colour, out var a, at: now);
        _h.Request(Colour, out var b, at: now + 1);
        s.Scan();
        var input = InputOf(Colour);
        _h.Transcripts[PathOf(Colour)] = (Rows("t1", "AskUserQuestion", input, true) + "\n" + Rows("t2", "AskUserQuestion", input, false)).Split('\n').ToList();
        Check(s);
        Withdrawn(a);
        Assert.False(File.Exists(_h.AnsPath(b)));
        Assert.Equal(b, s.OpenFor(AskHarness.Session1)!.Id);
    }

    [Fact]
    public async Task A_request_with_a_verdict_already_written_is_not_withdrawn_over_it()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        string? before = null, during = null;
        _h.OnDelay = _ =>
        {
            if (before is not null) return;
            // The verdict is written and waiting for the helper; the session ends now.
            before = File.ReadAllText(_h.AnsPath(id));
            _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(StatusGone: true, false, false, null);
            Check(s);
            during = File.ReadAllText(_h.AnsPath(id));
        };
        await s.AnswerAsync(id, s.OpenFor(AskHarness.Session1)!.StepHash, Key("1"));
        Assert.Contains("\"kind\":\"answer\"", before);
        Assert.Equal(before, during);   // the withdrawal never replaced the answer
    }

    [Fact]
    public void Withdrawing_when_a_verdict_cannot_be_written_still_closes_the_request_in_the_app()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        Directory.CreateDirectory(_h.AnsPath(id));
        _h.Facts[AskHarness.Session1] = new AskOverRule.Facts(StatusGone: true, false, false, null);
        Check(s);
        Assert.Null(s.OpenFor(AskHarness.Session1));
    }

    // ---- the read-error paths, Refresh and Directory

    [Fact]
    public void Refresh_rescans_and_Directory_names_the_ask_folder()
    {
        using var s = _h.Store();
        Assert.Equal(_h.AskDir, s.Directory);
        _h.Request(Colour, out _);
        Assert.Null(s.OpenFor(AskHarness.Session1));          // not scanned yet
        ((IAskRequests)s).Refresh();
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public void A_scan_of_a_folder_that_has_gone_does_nothing_and_keeps_what_was_open()
    {
        using var s = _h.Store();
        _h.Request(Colour, out _);
        s.Scan();
        Directory.Delete(_h.AskDir, true);
        s.Scan();                                              // GetFiles throws DirectoryNotFound: the scan returns
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public void A_request_file_that_cannot_be_read_is_tried_again_and_adopted_when_it_can()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        var path = _h.ReqPath(id);
        using var hold = OperatingSystem.IsWindows() ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            if (!OperatingSystem.IsWindows() && Environment.UserName == "root") return;
            s.Scan();
            Assert.Null(s.OpenFor(AskHarness.Session1));
            Assert.False(File.Exists(_h.AnsPath(id)));         // a read that failed in passing never closes the id
        }
        finally
        {
            hold?.Dispose();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        s.Scan();
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
    }

    [Fact]
    public void A_transcript_that_cannot_be_read_is_unknown_and_never_closes_the_request()
    {
        var seams = _h.Seams() with { TailLines = _ => throw new IOException("locked") };
        using var s = new AskRequests(_h.Root, seams);
        Assert.True(s.Start(timer: false));
        _h.Request(Colour, out var id);
        s.Scan();
        Check(s);
        Assert.NotNull(s.OpenFor(AskHarness.Session1));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    // ---- a background subagent's request is let go the moment it is read (the shipped default)

    private AskRequests ShippedStore()
    {
        var s = new AskRequests(_h.Root, _h.Seams() with { HoldSubagentRequests = false });
        Assert.True(s.Start(timer: false));
        return s;
    }

    [Fact]
    public void With_the_shipped_default_a_subagents_request_is_withdrawn_on_the_first_scan_and_raises_no_event()
    {
        Assert.False(new AskSeams(() => default, _ => true, _ => Task.CompletedTask, _ => default!, _ => [], 1, _ => { }).HoldSubagentRequests);
        using var s = ShippedStore();
        var events = new List<string>(); s.Changed += events.Add;
        _h.Request(Colour, out var sub, edit: p => AsAgent(p, "a1b2c3d4e5f6a7b8c"));
        s.Scan();
        Withdrawn(sub);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        Assert.Empty(s.AllOpenFor(AskHarness.Session1));
        Assert.Empty(events);
    }

    [Fact]
    public void A_main_session_request_in_the_same_scan_is_still_opened()
    {
        using var s = ShippedStore();
        _h.Request(Colour, out var sub, edit: p => AsAgent(p, "a1b2c3d4e5f6a7b8c"));
        _h.Request(Colour, out var main);
        s.Scan();
        Withdrawn(sub);
        Assert.Equal(main, s.OpenFor(AskHarness.Session1)!.Id);
        Assert.False(File.Exists(_h.AnsPath(main)));
    }

    [Fact]
    public void A_subagent_request_already_in_the_folder_when_the_app_starts_is_let_go_at_once()
    {
        _h.Request(Colour, out var sub, edit: p => AsAgent(p, "a1b2c3d4e5f6a7b8c"));
        using var s = ShippedStore();                              // a restart: the file is already there
        s.Scan();
        Withdrawn(sub);
        Assert.Empty(s.AllOpenFor(AskHarness.Session1));
    }

    [Fact]
    public void With_the_switch_on_a_subagents_request_is_held_like_any_other()
    {
        using var s = _h.Store();                                  // the harness runs with it on
        _h.Request(Colour, out var sub, edit: p => AsAgent(p, "a1b2c3d4e5f6a7b8c"));
        s.Scan();
        Assert.Equal(sub, s.OpenFor(AskHarness.Session1)!.Id);
    }


    // ---- CB-566: a background subagent's request outlives its helper, which exits at once

    private const string Agent = "a1b2c3d4e5f6a7b8c";
    private const int DeadPid = 999001;   // the helper that wrote it has exited
    // A subagent cannot ask a question, so these use the Bash approval fixture and its session (BashSession, above).
    private List<string> BashDone() => Rows("t1", "Bash", InputOf(Bash), true).Split('\n').ToList();

    [Fact]
    public void A_detached_subagent_request_is_kept_as_a_card_after_its_helper_has_exited()
    {
        using var s = ShippedStore();
        var events = new List<string>(); s.Changed += events.Add;
        _h.Request(Bash, out var id, pid: DeadPid, edit: p => AsAgent(p, Agent), detached: true);
        s.Scan();
        var card = s.OpenFor(BashSession)!;
        Assert.Equal(id, card.Id);
        Assert.True(card.Detached);
        Assert.Contains(BashSession, events);
        s.Scan();                                                // still there on the next look
        Assert.Equal(id, Assert.Single(s.AllOpenFor(BashSession)).Id);
        Assert.False(File.Exists(_h.AnsPath(id)));               // nobody is waiting for a verdict
    }

    [Fact]
    public void Negative_control_a_subagent_request_whose_helper_is_gone_and_is_not_detached_is_not_shown()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out _, pid: DeadPid, edit: p => AsAgent(p, Agent));
        s.Scan();
        Assert.Empty(s.AllOpenFor(BashSession));
    }

    [Fact]
    public void Negative_control_a_main_session_request_marked_detached_still_goes_with_its_helper()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out _, pid: DeadPid, detached: true);   // no agent_id: the mark means nothing
        s.Scan();
        Assert.Empty(s.AllOpenFor(BashSession));
    }

    [Fact]
    public void A_detached_card_closes_when_the_subagents_own_transcript_shows_the_result_and_its_file_is_removed()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out var id, pid: DeadPid, edit: p => AsAgent(p, Agent), detached: true);
        s.Scan();
        _h.Transcripts[SubPath(Bash, Agent)] = BashDone();
        Check(s);
        Assert.Empty(s.AllOpenFor(BashSession));
        Assert.False(File.Exists(_h.ReqPath(id)));
    }

    [Fact]
    public void Negative_control_the_result_in_the_main_transcript_does_not_close_a_detached_card()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out _, pid: DeadPid, edit: p => AsAgent(p, Agent), detached: true);
        s.Scan();
        _h.Transcripts[PathOf(Bash)] = BashDone();
        Check(s);
        Assert.Single(s.AllOpenFor(BashSession));
    }

    [Fact]
    public async Task A_detached_card_takes_no_verdict_because_only_the_key_press_answers_it_and_withdraw_removes_it_with_its_file()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out var id, pid: DeadPid, edit: p => AsAgent(p, Agent), detached: true);
        s.Scan();
        var card = s.OpenFor(BashSession)!;
        Assert.Equal(AskOutcome.Refused, await s.AnswerAsync(id, card.StepHash, new AskAnswer(Key: "2")));
        Assert.False(File.Exists(_h.AnsPath(id)));
        s.Withdraw(id);
        Assert.Empty(s.AllOpenFor(BashSession));
        Assert.False(File.Exists(_h.ReqPath(id)));
        Assert.False(File.Exists(_h.AnsPath(id)));
    }

    // CB-585: on Claude Code 2.1.354 (measured on mini, 191 subagent meta files) a subagent that has ended has
    // `"finished": true` in subagents/agent-<id>.meta.json, and 73 of them never wrote an agent-<id>.jsonl, so the
    // transcript read is Unknown for ever. The shape below is a real one with the home path left out of nothing
    // (it carries none); a running or killed subagent's file has no `finished` key (14 of 191).
    private const string FinishedMeta = "{\"agentType\":\"claude-security:scan-redactor\",\"isBuiltIn\":false,\"description\":\"Redact credentials in report\",\"toolUseId\":\"toolu_0198MKpRsVxant3LYxJ4cqtN\",\"spawnDepth\":1,\"requestShape\":\"background\",\"requestNonInteractive\":true,\"model\":\"claude-sonnet-5-5\",\"modelNotNamed\":true,\"pickedEffortModel\":\"claude-opus-5-5\",\"finished\":true}";
    private static string MetaPath(string fixture, string agent) =>
        PathOf(fixture)[..^".jsonl".Length] + "/subagents/agent-" + agent + ".meta.json";

    [Fact]
    public void A_detached_card_closes_when_its_subagent_has_finished_though_it_never_wrote_a_transcript()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out var id, pid: DeadPid, edit: p => AsAgent(p, Agent), detached: true);
        s.Scan();
        Check(s);
        Assert.Single(s.AllOpenFor(BashSession));                       // asked, no sign of an end: stays up
        _h.Transcripts[MetaPath(Bash, Agent)] = [FinishedMeta];
        Check(s);
        Assert.Empty(s.AllOpenFor(BashSession));
        Assert.False(File.Exists(_h.ReqPath(id)));
    }

    [Fact]
    public void Negative_control_a_subagent_meta_without_finished_or_for_another_agent_keeps_a_detached_card_up()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out _, pid: DeadPid, edit: p => AsAgent(p, Agent), detached: true);
        s.Scan();
        _h.Transcripts[MetaPath(Bash, Agent)] = [FinishedMeta.Replace(",\"finished\":true", "")];
        _h.Transcripts[MetaPath(Bash, "ffffffffffffffff0")] = [FinishedMeta];
        Check(s);
        Assert.Single(s.AllOpenFor(BashSession));
    }

    [Fact]
    public void The_finished_rule_reads_only_a_true_finished_key()
    {
        Assert.True(AskOverRule.SubagentFinished([FinishedMeta]));
        Assert.False(AskOverRule.SubagentFinished([FinishedMeta.Replace("true", "false")]));
        Assert.False(AskOverRule.SubagentFinished([FinishedMeta.Replace("\"finished\":true", "\"finished\":\"true\"")]));
        Assert.False(AskOverRule.SubagentFinished(["not json", "[]", ""]));
        Assert.False(AskOverRule.SubagentFinished([]));
    }

    [Fact]
    public void Meta_path_is_the_subagents_folder_beside_the_main_transcript_and_only_for_a_safe_agent_id()
    {
        var f = new AskRequestFile("i", 1, 1, 1, "s", "Bash", default, null, null, AgentId: "abc");
        Assert.Equal("/x/y/subagents/agent-abc.meta.json", f.MetaFor("/x/y.jsonl"));
        Assert.Null(f.MetaFor("/x/y"));
        Assert.Null(f.MetaFor(null));
        Assert.Null((f with { AgentId = null }).MetaFor("/x/y.jsonl"));
        Assert.Null((f with { AgentId = "../a" }).MetaFor("/x/y.jsonl"));
    }

    // CB-585: Dismiss answers nothing and only removes the card.
    [Fact]
    public async Task Dismiss_removes_a_detached_card_and_its_file_without_writing_a_verdict()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out var id, pid: DeadPid, edit: p => AsAgent(p, Agent), detached: true);
        s.Scan();
        var card = s.OpenFor(BashSession)!;
        Assert.Null(await FormAnswer.AnswerAskAsync(s, card, card.StepHash, AskFormView.DismissKey, null, null));
        Assert.Empty(s.AllOpenFor(BashSession));
        Assert.False(File.Exists(_h.ReqPath(id)));
        Assert.False(File.Exists(_h.AnsPath(id)));
        s.Scan();                                                // and it is not shown again
        Assert.Empty(s.AllOpenFor(BashSession));
    }

    [Fact]
    public async Task Dismiss_ends_an_ordinary_card_with_a_withdrawn_verdict_never_an_answer()
    {
        using var s = _h.Store();
        _h.Request(Colour, out var id);
        s.Scan();
        var card = s.OpenFor(AskHarness.Session1)!;
        Assert.Null(await FormAnswer.AnswerAskAsync(s, card, "a-stale-step", AskFormView.DismissKey, null, null));
        Assert.Empty(s.AllOpenFor(AskHarness.Session1));
        Assert.Contains("withdrawn", File.ReadAllText(_h.AnsPath(id)));
    }

    [Fact]
    public void A_detached_card_past_its_deadline_is_dropped_and_its_file_removed()
    {
        using var s = ShippedStore();
        _h.Request(Bash, out var id, pid: DeadPid, edit: p => AsAgent(p, Agent), deadline: _h.Now.ToUnixTimeSeconds() + 60, detached: true);
        s.Scan();
        Assert.Single(s.AllOpenFor(BashSession));
        _h.Now += TimeSpan.FromSeconds(61);
        s.Scan();
        Assert.Empty(s.AllOpenFor(BashSession));
        Assert.False(File.Exists(_h.ReqPath(id)));
    }

    // ---- a request let go on read keeps typing refused for a few seconds

    [Fact]
    public void A_request_let_go_on_read_marks_its_session_for_five_seconds_and_no_other_and_opens_nothing()
    {
        using var s = new AskRequests(_h.Root, _h.Seams() with { HoldSubagentRequests = false });
        Assert.True(s.Start(timer: false));
        var events = new List<string>(); s.Changed += events.Add;
        Assert.False(s.JustLetGo(AskHarness.Session1));
        _h.Request(Colour, out _, edit: p => AsAgent(p, "a1b2c3d4e5f6a7b8c"));
        s.Scan();
        Assert.True(s.JustLetGo(AskHarness.Session1));
        Assert.False(s.JustLetGo(AskHarness.Session2));
        Assert.Empty(events);
        Assert.Null(s.OpenFor(AskHarness.Session1));
        _h.Now += TimeSpan.FromSeconds(4.9);
        Assert.True(s.JustLetGo(AskHarness.Session1));
        _h.Now += TimeSpan.FromSeconds(0.2);
        Assert.False(s.JustLetGo(AskHarness.Session1));
        Assert.False(s.JustLetGo(AskHarness.Session1));      // and stays false
    }

    [Fact]
    public void A_plan_let_go_marks_its_session_too_and_a_request_that_is_opened_does_not()
    {
        using var s = _h.Store();                              // plans are off here
        _h.Request(Colour, out _, edit: p => p.Replace("\"tool_name\":\"AskUserQuestion\"", "\"tool_name\":\"ExitPlanMode\"")
            .Replace("\"tool_input\":{", "\"tool_input\":{\"plan\":\"p\","));
        s.Scan();
        Assert.True(s.JustLetGo(AskHarness.Session1));

        using var t = new AskRequests(_h.Root + "2", _h.Seams());
        Assert.False(t.JustLetGo(AskHarness.Session1));
    }
}
