using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-563: a plan approval (ExitPlanMode) is answered through the PermissionRequest hook, with no screen read.
// The fixtures are the real capture (Fixtures/plan-cb563, README there): the CLI 2.1.348 at pane widths 24 and 80,
// A started in plan mode, B in default mode then EnterPlanMode. What it showed, and these tests hold to: the hook
// payload has permission_mode "plan" and tool_input {} (no plan text, no prior mode); the transcript's
// permission-mode rows are plan,plan for A and auto,plan for B; the choices are two, whose words depend on the start mode.
[Collection("AskShared")]
public sealed class AskPlanTests : IDisposable
{
    private readonly AskHarness _h = new();
    public void Dispose() => _h.Dispose();

    private const string Transcript = "/tmp/plan-session.jsonl";

    private static string Fx(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "plan-cb563", name)).Trim();

    // The capture printed each row's members without the braces; a line is those members in braces.
    private static List<string> RowsOf(string file) =>
        Fx(file).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => "{" + l.Trim() + "}").ToList();

    // B's rows were captured as two separate blocks (rows-B*.txt, then rows-B*-second.txt, each one verbatim section of the
    // capture); the transcript the app reads holds both, so they are joined here, in this code and not in the fixtures.
    private static List<string> Rows(string which) =>
        which.StartsWith('B') ? RowsOf($"rows-{which}.txt").Concat(RowsOf($"rows-{which}-second.txt")).ToList() : RowsOf($"rows-{which}.txt");

    private static string Flat(string s) => Regex.Replace(s, @"\s+", " ");

    private static string SessionOf(string which) => JsonDocument.Parse(Fx($"payload-{which}.json")).RootElement.GetProperty("session_id").GetString()!;

    private AskRequests StoreFor(string which, IEnumerable<string>? rows = null)
    {
        _h.Facts[SessionOf(which)] = new AskOverRule.Facts(false, false, false, Transcript);
        _h.Transcripts[Transcript] = (rows ?? Rows(which)).ToList();
        var s = _h.Store();
        _h.Request("in-1797372478-41197", out _, edit: _ => Fx($"payload-{which}.json"));
        s.Scan();
        return s;
    }

    private async Task<string> Answer(AskRequests s, string which, string label)
    {
        var open = s.OpenFor(SessionOf(which))!;
        var id = Directory.GetFiles(_h.AskDir, "*.req.json").Select(f => Path.GetFileName(f)[..32]).Single();
        var key = open.Prompt.Options.Single(o => o.Label == label).Key;
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await s.AnswerAsync(id, open.StepHash, new AskAnswer(Key: key)));
        return File.ReadAllText(_h.AnsPath(id));
    }

    private const string AYes = "Yes, and switch to default (ask each time) for this session", BYes = "Yes, and use auto mode";

    [Theory]
    [InlineData("A24")]
    [InlineData("A80")]
    [InlineData("B24")]
    [InlineData("B80")]
    public void The_captured_payload_carries_neither_the_plan_nor_the_prior_mode(string which)
    {
        var root = JsonDocument.Parse(Fx($"payload-{which}.json")).RootElement;
        Assert.Equal("plan", root.GetProperty("permission_mode").GetString());
        Assert.Equal("ExitPlanMode", root.GetProperty("tool_name").GetString());
        Assert.Equal(JsonValueKind.Object, root.GetProperty("tool_input").ValueKind);
        Assert.Empty(root.GetProperty("tool_input").EnumerateObject());
    }

    [Theory]
    [InlineData("B24")]
    [InlineData("B80")]
    public void A_plan_entered_from_auto_mode_reaches_the_panel_model_with_the_captured_choices(string which)
    {
        Assert.Equal("auto", AskPrompts.PriorModeOf(Rows(which)));
        using var s = StoreFor(which);
        var r = s.OpenFor(SessionOf(which))!;
        Assert.True(r.Prompt.PlanApproval);
        Assert.Null(r.Prompt.Plan);   // the payload holds no plan text
        Assert.Equal(new[] { BYes, "No" }, r.Prompt.Options.Select(o => o.Label));
        // The words are the ones the CLI drew (the 24-column pane wraps them).
        var pane = Flat(Fx($"pane-{which}.txt"));
        Assert.All(r.Prompt.Options, o => Assert.Contains(o.Label == "No" ? "2. No" : "1. " + o.Label, pane));
    }

    [Theory]
    [InlineData("A24")]
    [InlineData("A80")]
    public void A_plan_in_a_session_that_began_in_plan_mode_is_offered_with_the_captured_choices(string which)
    {
        Assert.Equal("plan", AskPrompts.PriorModeOf(Rows(which)));
        using var s = StoreFor(which);
        var r = s.OpenFor(SessionOf(which))!;
        Assert.True(r.Prompt.PlanApproval);
        Assert.Equal(new[] { AYes, "No" }, r.Prompt.Options.Select(o => o.Label));
        var pane = Flat(Fx($"pane-{which}.txt"));
        Assert.All(r.Prompt.Options, o => Assert.Contains(o.Label == "No" ? "2. No" : "1. " + o.Label, pane));
    }

    [Theory]
    [InlineData("B80", BYes, "auto")]
    [InlineData("A80", AYes, "default")]
    public async Task Yes_allows_and_sets_the_mode_the_choice_names(string which, string label, string mode)
    {
        using var s = StoreFor(which);
        var decision = JsonDocument.Parse((await Answer(s, which, label)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Last())
            .RootElement.GetProperty("hookSpecificOutput").GetProperty("decision");
        Assert.Equal("allow", decision.GetProperty("behavior").GetString());
        var set = decision.GetProperty("updatedPermissions")[0];
        Assert.Equal("setMode", set.GetProperty("type").GetString());
        Assert.Equal(mode, set.GetProperty("mode").GetString());
        Assert.Equal("session", set.GetProperty("destination").GetString());
    }

    // CB-568: cards are ordered oldest first across the hook's and the teammates' requests, by AskedAt. A plan
    // approval carries the time its request was written, so it never sorts ahead of everything as the epoch.
    [Fact]
    public void A_plan_approval_carries_the_time_it_was_asked()
    {
        using var s = StoreFor("B80");
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(_h.Now.ToUnixTimeSeconds()), s.OpenFor(SessionOf("B80"))!.AskedAt);
    }

    [Fact]
    public async Task No_denies_with_the_fixed_words_and_sets_no_mode()
    {
        using var s = StoreFor("B80");
        var text = await Answer(s, "B80", "No");
        Assert.Contains("\"behavior\":\"deny\"", text);
        Assert.Contains(AskPrompts.DeclinedText, text);
        Assert.DoesNotContain("setMode", text);
    }

    [Fact]
    public void Negative_control_the_same_transcript_without_the_approval_gives_no_prompt()
    {
        _h.Facts[SessionOf("B80")] = new AskOverRule.Facts(false, false, false, Transcript);
        _h.Transcripts[Transcript] = Rows("B80");
        using var s = _h.Store();
        s.Scan();
        Assert.Null(s.OpenFor(SessionOf("B80")));
    }

    [Theory]
    [InlineData("default")]                // choices for a start mode nobody captured are not guessed
    [InlineData("acceptEdits")]
    [InlineData("bypassPermissions")]
    public void A_prior_mode_that_was_not_captured_stays_on_the_screen_readers_path(string prior)
    {
        using var s = StoreFor("B80", new[] { "{\"type\":\"permission-mode\",\"permissionMode\":\"" + prior + "\"}", Rows("B80").Last() });
        Assert.Null(s.OpenFor(SessionOf("B80")));
        Assert.Contains(_h.Log, l => l.StartsWith("ask-withdrawn-on-read"));
    }

    [Fact]
    public void A_transcript_that_cannot_be_read_gives_no_prior_mode_and_the_plan_stays_on_the_screen_readers_path()
    {
        _h.Facts[SessionOf("B80")] = new AskOverRule.Facts(false, false, false, Transcript);
        using var s = new AskRequests(_h.Root, _h.Seams() with { TailLines = _ => throw new IOException("locked") });
        _h.Request("in-1797372478-41197", out _, edit: _ => Fx("payload-B80.json"));
        s.Scan();
        // The PriorModeOf catch answers null, so the plan is withdrawn for the screen reader; were the exception to reach
        // the adopt-level catch instead, it would be retried and nothing would be logged as withdrawn.
        Assert.Null(s.OpenFor(SessionOf("B80")));
        Assert.Contains(_h.Log, l => l.StartsWith("ask-withdrawn-on-read"));
    }

    [Fact]
    public void The_newest_row_not_being_plan_or_no_transcript_gives_no_prior_mode()
    {
        Assert.Null(AskPrompts.PriorModeOf(Rows("B80").Take(1)));
        Assert.Null(AskPrompts.PriorModeOf(Array.Empty<string>()));
        using var s = _h.Store();
        _h.Request("in-1797372478-41197", out _, edit: _ => Fx("payload-B80.json"));
        s.Scan();
        Assert.Null(s.OpenFor(SessionOf("B80")));
    }
}
