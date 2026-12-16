using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-568: the store of teammates' approvals, rule by rule (docs/cb-568-plan.md sections 1
// and 2). Half of these say what does NOT end a request: closing a card somebody still has
// to answer is the worse mistake, and the lead empties its mailbox within a second of
// every single one.
public class TeammateAskRequestsTests
{
    private const string LeadId = "cba65096-0000-4000-8000-000000000001", TinaId = "tina-session";

    internal sealed class Team
    {
        internal DateTimeOffset Now = new(2026, 12, 16, 6, 7, 33, TimeSpan.Zero);
        internal readonly Dictionary<string, TeamConfig?> Configs = new() { [Folder] = new TeamConfig(LeadId, 100, []) };
        // Configs that are there and cannot be read.
        internal readonly HashSet<string> Unreadable = [];
        internal readonly HashSet<int> Dead = [];
        internal readonly Dictionary<int, DateTimeOffset> Started = new();
        internal int StartsAsked;
        internal readonly Dictionary<string, AskOverRule.Facts> Facts = new();
        internal readonly Dictionary<string, string> Sessions = new();
        internal readonly Dictionary<string, List<string>> Transcripts = new();
        internal readonly List<string> Log = [], Changes = [], Reread = [];
        internal readonly List<Action> Later = [];
        internal Exception? TailFails;
        internal bool Waiting;
        internal Action? OnReread;
        internal readonly TeammateAskRequests Store;

        internal Team()
        {
            Store = new TeammateAskRequests(new TeammateAskSeams(() => Now, f => Unreadable.Contains(f) ? null : Configs.GetValueOrDefault(f),
                f => Unreadable.Contains(f) || Configs.GetValueOrDefault(f) is not null, p => !Dead.Contains(p),
                p => { StartsAsked++; return Started.TryGetValue(p, out var at) ? at : null; },
                s => Facts.GetValueOrDefault(s) ?? new AskOverRule.Facts(false, false, false, null),
                _ => Waiting, (team, who) => Sessions.GetValueOrDefault(Path.GetFileName(team) + "/" + who),
                p => TailFails is { } ex ? throw ex : Transcripts[p], f => { Reread.AddRange(f); OnReread?.Invoke(); }, Later.Add, Log.Add));
            Store.Changed += Changes.Add;
        }

        internal void Hear(params TeamMailbox.Request[] asked) => Hear(Folder, asked);

        internal void Hear(string folder, params TeamMailbox.Request[] asked)
        {
            Hear(folder, new TeamMailbox.Mail(asked, [], []));
        }

        // What the watcher does, and then the work it left for another thread.
        internal void Hear(string folder, TeamMailbox.Mail mail)
        {
            Store.Hear(folder, mail);
            foreach (var work in Later.ToList()) work();
            Later.Clear();
        }

        internal void Verdict(string id, string call, bool yes = true) => Hear(Folder, new TeamMailbox.Mail([], [new(id, call, yes)], []));
        internal void Idle(string who, DateTimeOffset at) => Hear(Folder, new TeamMailbox.Mail([], [], [new(who, at)]));

        // The two-second timer, so many times.
        internal void Ticks(int n) { for (var i = 0; i < n; i++) { Now += TimeSpan.FromSeconds(2); Store.Refresh(); } }

        internal IReadOnlyList<string> Open => Store.AllOpenFor(LeadId).Select(r => r.Id).ToList();
    }

    private static readonly string Folder = Path.Combine("cfg", "teams", "session-1");
    private static readonly DateTimeOffset At = new(2026, 12, 16, 6, 7, 32, 183, TimeSpan.Zero);

    private static TeamMailbox.Request Ask(string id = "perm-1", string who = "tina", string tool = "Bash", string command = "touch a.txt", DateTimeOffset? at = null, string? call = null) =>
        new(id, who, tool, call ?? "toolu_" + id, "Make a file", JsonSerializer.SerializeToElement(new { command, description = "Make a file" }), null, at ?? At);

    // ---- what a person sees

    [Fact]
    public void ARequestShowsOnItsLeadWithTheNameTheWholeCommandAndOnlyYesAndNo()
    {
        var team = new Team();
        team.Hear(Ask());

        var r = team.Store.OpenFor(LeadId)!;
        Assert.Equal("tm-perm-1", r.Id);
        Assert.Equal((LeadId, "Bash", AskRequest.PermissionKind), (r.SessionId, r.Tool, r.Kind));
        Assert.Equal("Allow Bash for tina?", r.Prompt.Title);
        Assert.Equal(["From teammate tina", "Bash", "command: touch a.txt", "description: Make a file"], r.Preview);
        Assert.Equal([("1", "Yes"), ("2", "No")], r.Prompt.Options.Select(o => (o.Key, o.Label)));
        Assert.True(r.KeyOnly && r.TerminalOnly);
        Assert.Equal(("tina", "toolu_perm-1", At), (r.Teammate, r.ToolUseId, r.AskedAt));
        Assert.Equal("touch a.txt", r.ToolInput!.Value.GetProperty("command").GetString());
        Assert.Equal([LeadId], team.Changes);
        Assert.Null(team.Store.OpenFor(TinaId));

        // Read by their labels, as the phone's gate reads them: a Yes and a No.
        Assert.Equal([OptionKinds.Approve, OptionKinds.Deny], AnswerGate.ClassifiedOptions(r).Select(o => o.Kind));
        Assert.Equal("touch a.txt", PromptPipeline.AskCommand(r));
        Assert.Equal("", PromptPipeline.AskCommand(r with { Preview = ["From teammate tina", "Bash"] }));
        Assert.Equal("touch a.txt", PromptPipeline.AskCommand(r with { Teammate = null, Preview = ["Bash", "command: touch a.txt"] }));
    }

    [Fact]
    public void TheStepHashTellsTwoRequestsWithTheSameCommandApart()
    {
        var team = new Team();
        team.Hear(Ask("a"), Ask("b"));
        var both = team.Store.AllOpenFor(LeadId);
        Assert.NotEqual(both[0].StepHash, both[1].StepHash);
    }

    [Fact]
    public void TheOldestIsFirstByItsOwnTimeAndThenByArrival()
    {
        var team = new Team();
        team.Hear(Ask("late", at: At.AddSeconds(5)), Ask("early"), Ask("same", "omar"));
        Assert.Equal(["tm-early", "tm-same", "tm-late"], team.Open);
    }

    // Not taken, and not ignored either: the dialog it speaks of may be on the lead's screen.
    [Theory]
    [InlineData("has space", "toolu_1", "tina")]
    [InlineData("perm-1\n", "toolu_1", "tina")]
    [InlineData("perm-1", "../x", "tina")]
    [InlineData("perm-1", "toolu_1", "../tina")]
    [InlineData("perm-1", "toolu_1", "a234567890b234567890c234567890d234567890e234567890")]   // 50: the card would cut it to 48
    public void AnIdOrANameOfAnotherShapeIsNotTakenAndHoldsTyping(string id, string call, string who)
    {
        var team = new Team();
        team.Hear(Ask(id, who, call: call));
        Assert.True(team.Store.JustLetGo(LeadId));
        team.Ticks(1);
        Assert.Empty(team.Open);
        Assert.Equal(["warning team-ask-unusable"], team.Log);
    }

    [Fact]
    public void ANameOfFortyEightIsTakenWhole()
    {
        var team = new Team();
        team.Hear(Ask("perm-1", "a234567890b234567890c234567890d234567890e2345678"));
        Assert.Equal(["tm-perm-1"], team.Open);
        Assert.False(team.Store.JustLetGo(LeadId));
    }

    [Fact]
    public void AnApprovalTheParserCannotUseHoldsTypingIntoItsLeadIfThereIsOne()
    {
        var team = new Team();
        team.Hear(Folder + "-unknown", new TeamMailbox.Mail([], [], []) { Unusable = true });
        Assert.False(team.Store.JustLetGo(LeadId));
        team.Hear(Folder, new TeamMailbox.Mail([], [], []) { Unusable = true });
        Assert.True(team.Store.JustLetGo(LeadId));
    }

    // ---- what is not shown

    [Theory]
    [InlineData("AskUserQuestion")]
    [InlineData("ExitPlanMode")]
    public void AQuestionAndAPlanAreNotShownAndTypingIntoTheLeadWaitsAMoment(string tool)
    {
        var team = new Team();
        team.Hear(Ask(tool: tool));

        Assert.Empty(team.Open);
        Assert.Empty(team.Changes);
        Assert.True(team.Store.JustLetGo(LeadId));
        Assert.False(team.Store.JustLetGo(TinaId));
        Assert.EndsWith(" not-an-approval", team.Log[^1]);

        team.Now += AskRequests.LetGoWindow;
        Assert.False(team.Store.JustLetGo(LeadId));
        Assert.False(team.Store.JustLetGo(LeadId));
    }

    [Fact]
    public void MoreThanATeamCanHaveOpenIsNotShownEither()
    {
        var team = new Team();
        team.Configs[Folder + "2"] = new TeamConfig("other", 0, []);
        team.Hear(Enumerable.Range(0, TeammateAskRequests.MostOpenPerTeam).Select(i => Ask("p" + i)).ToArray());
        Assert.False(team.Store.JustLetGo(LeadId));

        team.Hear(Ask("one-more"));
        Assert.Equal(TeammateAskRequests.MostOpenPerTeam, team.Open.Count);
        Assert.True(team.Store.JustLetGo(LeadId));

        team.Hear(Folder + "2", Ask("elsewhere"));
        Assert.Single(team.Store.AllOpenFor("other"));
    }

    // Found lying there, with the number of the process it was written to in use by a later one.
    [Theory]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(-3600, true)]
    [InlineData(null, true)]
    public void ALeftoverWhoseLeadsProcessNumberWasTakenOverIsNotShown(int? startedAfter, bool shown)
    {
        var team = new Team { Waiting = true };
        if (startedAfter is { } s) team.Started[100] = At.AddSeconds(s);
        team.Hear(Folder, new TeamMailbox.Mail([Ask()], [], []) { Found = true });
        team.Ticks(3);
        Assert.Equal(shown, team.Open.Count == 1);
        Assert.Equal(!shown, team.Log[^1].EndsWith(" lead-replaced"));
        Assert.Equal(1, team.StartsAsked);
    }

    [Fact]
    public void OneHeardAsItWasWrittenIsNotHeldUpByAskingWhenItsLeadStarted()
    {
        var team = new Team();
        team.Started[100] = At.AddHours(1);
        team.Hear(Ask());
        Assert.Single(team.Open);
        Assert.Equal(0, team.StartsAsked);
    }

    // Left in the mailbox by a lead that died: never shown, not even for a moment.
    [Fact]
    public void ADeadLeadsLeftoverIsNeverShown()
    {
        var team = new Team();
        team.Dead.Add(100);
        team.Hear(Ask());
        Assert.Empty(team.Open);
        team.Ticks(2);

        Assert.Empty(team.Changes);
        Assert.EndsWith(" lead-gone", team.Log[^1]);
    }

    public static TheoryData<string> LateOnes => ["found", "no-time", "old"];

    // Not heard as it was written: read when the watcher came on, or with a time that is
    // missing or long past. It may have been left by a lead that has since been started
    // again, so it is shown only once that lead says a dialog is up.
    [Theory]
    [MemberData(nameof(LateOnes))]
    public void ARequestNotHeardLiveIsShownOnlyOnceItsLeadIsWaiting(string how)
    {
        Team Heard()
        {
            var team = new Team();
            if (how == "old") team.Now = At + TeammateAskRequests.FreshFor + TimeSpan.FromMilliseconds(1);
            team.Hear(Folder, new TeamMailbox.Mail([how == "no-time" ? Ask() with { At = null } : Ask()], [], []) { Found = how == "found" });
            return team;
        }

        var waits = Heard();
        waits.Ticks(5);
        Assert.Empty(waits.Open);
        waits.Waiting = true;
        waits.Ticks(1);
        var shown = waits.Store.OpenFor(LeadId)!;
        Assert.Equal(how == "no-time" ? waits.Now.AddSeconds(-12) : At, shown.AskedAt);
        waits.Waiting = false;
        waits.Ticks(100);
        Assert.Single(waits.Open);

        var never = Heard();
        never.Ticks(14);
        Assert.Single(never.Log);
        never.Ticks(1);
        Assert.EndsWith(" never-waiting", never.Log[^1]);
        never.Waiting = true;
        never.Ticks(1);
        Assert.Empty(never.Open);
        Assert.Empty(never.Changes);
    }

    // Every watcher in the app shares one thread, so nothing that listens runs on it.
    [Fact]
    public void NothingIsToldOnTheWatchersOwnThread()
    {
        var team = new Team();
        team.Store.Hear(Folder, new TeamMailbox.Mail([Ask()], [], []));
        Assert.Empty(team.Changes);
        Assert.Single(team.Later)();
        Assert.Single(team.Changes);

        team.Store.Hear(Folder, new TeamMailbox.Mail([], [new("perm-1", "toolu_perm-1", true)], []));
        Assert.Empty(team.Open);
        Assert.Single(team.Changes);
        team.Later[1]();
        Assert.Equal(2, team.Changes.Count);
    }

    // The request can be there before the config that says whose it is.
    [Fact]
    public void ATeamWithNoConfigYetIsAskedAgain()
    {
        var team = new Team();
        var config = team.Configs[Folder];
        team.Configs.Clear();
        team.Hear(Ask());
        Assert.Empty(team.Open);
        Assert.False(team.Store.JustLetGo(LeadId));
        team.Store.Withdraw("tm-perm-1");   // not shown, so no key of ours answered it
        Assert.False(team.Store.StillAsked("tm-perm-1"));

        team.Now += TimeSpan.FromSeconds(1);
        team.Configs[Folder] = config;
        team.Store.Pass();
        Assert.Equal(["tm-perm-1"], team.Open);
    }

    // ---- what ends one

    [Theory]
    [InlineData(true, "allowed")]
    [InlineData(false, "refused")]
    public void TheLeadsVerdictEndsItOnBothIdsAndNothingLess(bool yes, string why)
    {
        var team = new Team();
        team.Hear(Ask(), Ask("perm-2", "omar"));
        team.Changes.Clear();

        team.Verdict("perm-1", "toolu_perm-2", yes);
        team.Verdict("perm-9", "toolu_perm-1", yes);
        Assert.Equal(2, team.Open.Count);
        Assert.Empty(team.Changes);

        team.Verdict("perm-1", "toolu_perm-1", yes);
        Assert.Equal(["tm-perm-2"], team.Open);
        Assert.Equal([LeadId], team.Changes);
        Assert.Equal($"team-ask-closed perm-1 toolu_perm-1 Bash {why}", team.Log[^1]);
    }

    // Real rows: the first is a Yes, the second a No. Both calls got a result.
    [Theory]
    [InlineData("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"tool_use_id\":\"toolu_perm-1\",\"type\":\"tool_result\",\"content\":\"(Bash completed with no output)\",\"is_error\":false}]}}", true)]
    [InlineData("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"content\":\"The user doesn't want to proceed with this tool use.\",\"is_error\":true,\"tool_use_id\":\"toolu_perm-1\"}]}}", true)]
    [InlineData("{\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_perm-1\",\"name\":\"Bash\"}]}}", false)]
    [InlineData("{\"message\":{\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_other\",\"content\":\"toolu_perm-1\"}]}}", false)]
    [InlineData("{\"message\":{\"content\":[{\"type\":\"text\",\"tool_use_id\":\"toolu_perm-1\",\"text\":\"tool_result\"}, 4]}}", false)]
    [InlineData("{\"message\":{\"content\":\"tool_result toolu_perm-1\"}}", false)]
    [InlineData("{\"message\":\"tool_result toolu_perm-1\"}", false)]
    [InlineData("{\"note\":\"tool_result toolu_perm-1\"}", false)]
    [InlineData("[\"tool_result toolu_perm-1\"]", false)]
    [InlineData("tool_result\",\"toolu_perm-1\"}]}}", false)]
    public void AResultForExactlyThisCallInTheTeammatesTranscriptEndsIt(string row, bool ends)
    {
        var team = new Team();
        team.Sessions["session-1/tina"] = TinaId;
        team.Facts[TinaId] = new AskOverRule.Facts(false, false, false, "tina.jsonl");
        team.Transcripts["tina.jsonl"] = ["{\"type\":\"mode\"}"];
        team.Hear(Ask());
        team.Ticks(3);
        Assert.Single(team.Open);

        team.Transcripts["tina.jsonl"].Add(row);
        team.Ticks(1);
        Assert.Equal(ends ? 0 : 1, team.Open.Count);
        if (ends) Assert.EndsWith(" answered-in-transcript", team.Log[^1]);
    }

    [Fact]
    public void ATeammateThatWentIdleAfterAskingEndsItsOwnRequestOnly()
    {
        var team = new Team();
        team.Configs[Folder + "2"] = new TeamConfig("other", 0, []);
        team.Hear(Ask(), Ask("perm-2", "omar"));
        team.Hear(Folder + "2", Ask("perm-3"));

        team.Idle("tina", At);
        team.Idle("tina", At.AddSeconds(-1));
        Assert.Equal(2, team.Open.Count);

        team.Idle("tina", At.AddSeconds(1));
        Assert.Equal(["tm-perm-2"], team.Open);
        Assert.Single(team.Store.AllOpenFor("other"));
        Assert.EndsWith(" teammate-idle", team.Log[^1]);
    }

    public static TheoryData<string, string> Goings => new()
    {
        { "lead-status", "lead-gone" }, { "lead-process", "lead-gone" }, { "lead-pid", "lead-gone" },
        { "mate-status", "teammate-gone" }, { "mate-process", "teammate-gone" }, { "config", "team-gone" },
    };

    // Two looks in a row: one missed read, of a file being rewritten, closes nothing, and
    // neither do two that were not in a row.
    [Theory]
    [MemberData(nameof(Goings))]
    public void SomethingGoneForTwoLooksInARowEndsIt(string what, string why)
    {
        var team = new Team();
        team.Sessions["session-1/tina"] = TinaId;
        var config = team.Configs[Folder];
        team.Hear(Ask());

        void Set(bool gone)
        {
            team.Dead.Clear();
            team.Facts.Clear();
            team.Configs[Folder] = config;
            if (!gone) return;
            if (what == "config") team.Configs[Folder] = null;
            else if (what == "lead-pid") team.Dead.Add(100);
            else team.Facts[what.StartsWith("lead") ? LeadId : TinaId] = new AskOverRule.Facts(what.EndsWith("status"), false, what.EndsWith("process"), null);
        }

        Set(gone: true); team.Ticks(1);
        Set(gone: false); team.Ticks(1);
        Set(gone: true); team.Ticks(1);
        team.Store.Refresh();   // a key press looking twice in one moment is still one look
        Assert.Single(team.Open);

        team.Ticks(1);
        Assert.Empty(team.Open);
        Assert.EndsWith(" " + why, team.Log[^1]);
    }

    // Measured by QA on 2.1.348: kill a teammate while it asks and its dialog stays on the lead's
    // screen, with the lead stuck behind it until somebody answers.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStoppedTeammatesCardStaysWhileItsLeadSaysItIsWaiting(bool statusFileCleared)
    {
        var team = new Team { Waiting = true };
        team.Sessions["session-1/tina"] = TinaId;
        team.Hear(Ask());
        Assert.False(team.Store.TeammateStopped("tm-perm-1"));

        Stop(team, statusFileCleared);
        team.Ticks(1000);
        Assert.Equal(["tm-perm-1"], team.Open);
        Assert.Equal([LeadId], team.Changes);
        Assert.True(team.Store.TeammateStopped("tm-perm-1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStoppedTeammatesCardClosesWhenItsLeadIsNotWaitingOnTwoLooksInARow(bool statusFileCleared)
    {
        var team = new Team { Waiting = true };
        team.Sessions["session-1/tina"] = TinaId;
        team.Hear(Ask());
        Stop(team, statusFileCleared);
        team.Ticks(1);

        team.Waiting = false; team.Ticks(1);
        team.Waiting = true; team.Ticks(1);
        team.Waiting = false; team.Ticks(1);
        Assert.Single(team.Open);
        team.Ticks(1);
        Assert.Empty(team.Open);
        Assert.EndsWith(" teammate-gone", team.Log[^1]);
        Assert.False(team.Store.TeammateStopped("tm-perm-1"));
    }

    // Its process is gone, and its status file either still says so or has been cleared away. Then
    // the app has no session for it any more, which on its own means nothing.
    private static void Stop(Team team, bool statusFileCleared)
    {
        if (statusFileCleared) team.Sessions.Clear();
        team.Facts[TinaId] = new AskOverRule.Facts(statusFileCleared, false, !statusFileCleared, null);
    }

    [Fact]
    public void ATeammateTheAppHasNoSessionForHasNotStopped()
    {
        var team = new Team();
        team.Hear(Ask());
        Assert.False(team.Store.TeammateStopped("tm-perm-1"));
        Assert.False(team.Store.TeammateStopped("tm-perm-2"));
    }

    [Fact]
    public void OurOwnKeyPressEndsIt()
    {
        var team = new Team();
        team.Hear(Ask());
        team.Store.Withdraw("5f1c0a9e7b3d4c2e8a6f0d1b2c3e4f5a");
        Assert.Single(team.Open);
        team.Store.Withdraw("tm-perm-1");
        Assert.Empty(team.Open);
        Assert.Equal([LeadId, LeadId], team.Changes);
        Assert.EndsWith(" key-pressed", team.Log[^1]);
    }

    // ---- what does not

    [Fact]
    public void HoursOfAnIdleLeadAnEmptyMailboxAndAnUnknownTeammateEndNothing()
    {
        var team = new Team();
        team.Configs[Folder] = new TeamConfig(LeadId, 0, []);
        team.Facts[LeadId] = new AskOverRule.Facts(false, Idle: true, false, null);
        team.Hear(Ask());
        team.Hear(Folder, new TeamMailbox.Mail([], [], []));
        team.Ticks(6000);
        Assert.Single(team.Open);
    }

    // Unreadable is not gone: a file being rewritten, or held by something else.
    [Fact]
    public void AConfigThatCannotBeReadEndsNothingAndIsStillTheLeadsOwn()
    {
        var team = new Team();
        team.Unreadable.Add(Folder);
        team.Hear(Ask());
        team.Ticks(5);
        Assert.Empty(team.Open);

        team.Unreadable.Clear();
        team.Ticks(1);
        Assert.Single(team.Open);

        team.Unreadable.Add(Folder);
        team.Ticks(5);
        Assert.Single(team.Open);
        team.Dead.Add(100);
        team.Ticks(2);
        Assert.EndsWith(" lead-gone", team.Log[^1]);
    }

    // One message can carry two calls, and both may need an approval.
    [Fact]
    public void ANewerRequestFromTheSameTeammateLeavesTheOlderOneOpen()
    {
        var team = new Team();
        team.Hear(Ask("first"));
        team.Hear(Ask("second", at: At.AddSeconds(1)));
        Assert.Equal(["tm-first", "tm-second"], team.Open);
    }

    // QA's recording of one message with two fetches: the second request came 0.4 s after the first,
    // the lead emptied its mailbox after each, and the first was refused. Each is one card under one
    // id for as long as it is open, and closing one leaves the other.
    [Fact]
    public void TwoRecordedRequestsFromOneTeammateAreTwoCardsAndCloseOneByOne()
    {
        var team = new Team();
        var session = Path.Combine("cfg", "teams", "session-00000004");
        team.Configs[session] = new TeamConfig(LeadId, 100, []);
        var files = new Dictionary<string, string>();
        using var watch = new TeamMailboxWatch(new TeamMailboxWatch.Seams((_, _, _, _) => throw new InvalidOperationException(), _ => true, _ => [],
            f => files.GetValueOrDefault(f), () => 0, _ => { }, team.Log.Add));
        watch.Said += team.Hear;

        var seen = new List<string>();
        foreach (var (file, text) in TeamMailboxTests.Recording("two-from-one-teammate-2.1.348"))
        {
            var path = Path.Combine(["cfg", "teams", .. file.Split('/')]);
            files[path] = text;
            if (TeamMailbox.Parse(text)!.Requests is [{ At: { } at }]) team.Now = at;
            watch.Heard(path);
            team.Ticks(1);
            seen.Add(string.Join(" ", team.Store.AllOpenFor(LeadId).Select(r => r.Id[^7..] + "/" + r.Teammate)));
        }

        Assert.Equal(["", "", "gmltm8w/tina", "gmltm8w/tina", "gmltm8w/tina 34dbxdm/tina", "gmltm8w/tina 34dbxdm/tina", "34dbxdm/tina", "34dbxdm/tina"], seen);
        Assert.Equal("url: https://beta-cb568.example.invalid/", team.Store.OpenFor(LeadId)!.Preview[2]);
        // Two opened and one closed, and nothing said of either in between.
        Assert.Equal([LeadId, LeadId, LeadId], team.Changes);
    }

    [Fact]
    public void ATranscriptThatCannotBeReadEndsNothing()
    {
        var team = new Team();
        team.Sessions["session-1/tina"] = TinaId;
        team.Facts[TinaId] = new AskOverRule.Facts(false, false, false, "tina.jsonl");
        foreach (var ex in new Exception[] { new IOException(), new UnauthorizedAccessException() })
        {
            team.TailFails = ex;
            team.Hear(Ask());
            team.Ticks(2);
            Assert.Single(team.Open);
        }
    }

    // ---- the rest of IAskRequests

    [Fact]
    public void TheSameRequestHeardAgainIsOneRequest()
    {
        var team = new Team();
        team.Hear(Ask());
        team.Hear(Ask());
        Assert.Single(team.Open);
        Assert.Single(team.Changes);
        Assert.Single(team.Log);
    }

    // Just before a key press: both mailboxes of every team with something open are read, so
    // a verdict given at the terminal a moment ago has already closed the request.
    [Fact]
    public void RefreshingReadsTheMailboxesAndThenLooks()
    {
        var team = new Team();
        team.Store.Refresh();
        Assert.Empty(team.Reread);

        team.Hear(Ask(), Ask("perm-2"));
        team.OnReread = () => team.Verdict("perm-1", "toolu_perm-1");
        team.Store.Refresh();
        Assert.Equal(["team-lead.json", "tina.json"], team.Reread.Select(Path.GetFileName));
        Assert.All(team.Reread, f => Assert.Equal(Path.Combine(Folder, "inboxes"), Path.GetDirectoryName(f)));
        Assert.Equal(["tm-perm-2"], team.Open);
    }

    // A verdict that lands while the first look is still running must not be undone by it.
    [Fact]
    public void ARequestAnsweredDuringItsFirstLookIsNotShownAfterwards()
    {
        Team team = null!;
        team = new Team();
        team.Sessions["session-1/tina"] = TinaId;
        team.Facts[TinaId] = new AskOverRule.Facts(false, false, false, "tina.jsonl");
        team.Transcripts["tina.jsonl"] = [];
        var store = new TeammateAskRequests(new TeammateAskSeams(() => team.Now, f => team.Configs[f], _ => true, _ => true, _ => null,
            s => team.Facts.GetValueOrDefault(s) ?? new(false, false, false, null), _ => false, (_, _) => TinaId,
            _ => { team.OnReread!(); return []; }, _ => { }, work => team.Later.Add(work), team.Log.Add));
        var changes = new List<string>();
        store.Changed += changes.Add;
        team.OnReread = () => store.Hear(Folder, new TeamMailbox.Mail([], [new("perm-1", "toolu_perm-1", true)], []));

        store.Hear(Folder, new TeamMailbox.Mail([Ask()], [], []));
        team.Later[0]();

        Assert.Empty(store.AllOpenFor(LeadId));
        Assert.Empty(changes);
    }

    // Nothing here can be answered with a verdict, so an answer that came the wrong way is
    // refused and the request stays.
    [Fact]
    public async Task AnAnswerThatIsNotAKeyIsRefused()
    {
        var team = new Team();
        team.Hear(Ask());
        var r = team.Store.OpenFor(LeadId)!;
        Assert.Equal(AskOutcome.Refused, await team.Store.AnswerAsync(r.Id, r.StepHash, new AskAnswer(Key: "1")));
        Assert.Equal(AskOutcome.Changed, await team.Store.AnswerAsync(r.Id, "old", new AskAnswer(Key: "1")));
        Assert.Equal(AskOutcome.Changed, await team.Store.AnswerAsync("tm-other", r.StepHash, new AskAnswer(Key: "1")));
        Assert.Single(team.Open);
    }

    // Asked right before a key. Everything that is not plainly a yes is a no, and then no key
    // is pressed.
    [Fact]
    public void ARequestIsStillAskedOnlyWhileItsOwnCallIsSeenWithNoResult()
    {
        const string call = """{"message":{"id":"m","content":[{"type":"tool_use","id":"toolu_perm-1"}]}}""";
        const string other = """{"message":{"id":"m","content":[{"type":"tool_use","id":"toolu_other","input":"toolu_perm-1"}]}}""";
        const string result = """{"message":{"content":[{"type":"tool_result","tool_use_id":"toolu_perm-1"}]}}""";
        var team = new Team();
        team.Hear(Ask());
        Assert.False(team.Store.StillAsked("tm-perm-1"));            // the app has no session for tina
        team.Sessions["session-1/tina"] = TinaId;
        Assert.False(team.Store.StillAsked("tm-perm-1"));            // no transcript
        team.Facts[TinaId] = new AskOverRule.Facts(false, false, false, "tina.jsonl");
        team.Transcripts["tina.jsonl"] = [other];
        Assert.False(team.Store.StillAsked("tm-perm-1"));            // not in what was read

        team.Transcripts["tina.jsonl"] = [call, other];
        Assert.True(team.Store.StillAsked("tm-perm-1"));
        Assert.False(team.Store.StillAsked("tm-perm-2"));

        // Her process stopped and her status file was cleared away: the transcript is still read.
        team.Sessions.Clear();
        team.Facts[TinaId] = new AskOverRule.Facts(StatusGone: true, false, false, null);
        Assert.True(team.Store.StillAsked("tm-perm-1"));

        team.Transcripts["tina.jsonl"].Add(result);
        Assert.False(team.Store.StillAsked("tm-perm-1"));
        team.TailFails = new IOException();
        Assert.False(team.Store.StillAsked("tm-perm-1"));
    }

    [Fact]
    public void TheLeadIsClearOnlyWhenItsTranscriptIsReadAndShowsNoOpenCall()
    {
        const string call = """{"message":{"id":"m","content":[{"type":"tool_use","id":"toolu_lead"}]}}""";
        const string result = """{"message":{"content":[{"type":"tool_result","tool_use_id":"toolu_lead"}]}}""";
        var team = new Team();
        team.Hear(Ask());
        Assert.False(team.Store.LeadHasNoOpenCall("tm-perm-1"));     // no transcript known
        team.Facts[LeadId] = new AskOverRule.Facts(false, false, false, "lead.jsonl");
        team.Transcripts["lead.jsonl"] = [];
        Assert.False(team.Store.LeadHasNoOpenCall("tm-perm-1"));     // nothing could be read
        team.Transcripts["lead.jsonl"] = [call];
        Assert.False(team.Store.LeadHasNoOpenCall("tm-perm-1"));
        team.Transcripts["lead.jsonl"].Add(result);
        Assert.True(team.Store.LeadHasNoOpenCall("tm-perm-1"));
        Assert.False(team.Store.LeadHasNoOpenCall("tm-perm-2"));
    }

    // The log is read on three machines to see the catch rate: one line when a request is
    // caught and one when it closes, and never what it would run.
    [Fact]
    public void TheLogNamesTheRequestAndNeverTheCommand()
    {
        var team = new Team();
        team.Hear(Ask(command: "cat /private/secret", tool: "Ba\nsh"));
        team.Verdict("perm-1", "toolu_perm-1");
        Assert.Equal(["team-ask-caught perm-1 toolu_perm-1 Bash", "team-ask-closed perm-1 toolu_perm-1 Bash allowed"], team.Log);
    }

    [Fact]
    public void WithNobodyListeningItStillOpensAndCloses()
    {
        var store = new TeammateAskRequests(new TeammateAskSeams(() => At, _ => new TeamConfig(LeadId, 0, []), _ => true, _ => true, _ => null,
            _ => new(false, false, false, null), _ => false, (_, _) => null, _ => [], _ => { }, work => work(), _ => { }));
        store.Hear(Folder, new TeamMailbox.Mail([Ask()], [], []));
        Assert.Single(store.AllOpenFor(LeadId));
        store.Withdraw("tm-perm-1");
        Assert.Empty(store.AllOpenFor(LeadId));
        Assert.False(((IAskRequests)store).Answers(LeadId, At));
    }

    // The recording end to end, through the watcher's own filter. Six requests: one is a
    // question and not shown, four are closed by their verdicts, and one never got a verdict
    // before its session ended. That one stays until its lead is gone, and closes then.
    [Fact]
    public void TheRecordingClosesEveryAnsweredApprovalAndKeepsTheUnansweredOneUntilItsLeadIsGone()
    {
        var team = new Team();
        string[] sessions = ["session-00000001", "session-00000002", "session-00000003"];
        foreach (var (s, i) in sessions.Select((s, i) => (s, i)))
            team.Configs[Path.Combine("cfg", "teams", s)] = new TeamConfig("lead-of-" + s, 201 + i, []);
        var files = new Dictionary<string, string>();
        using var watch = new TeamMailboxWatch(new TeamMailboxWatch.Seams((_, _, _, _) => throw new InvalidOperationException(), _ => true, _ => [],
            f => files.GetValueOrDefault(f), () => 0, _ => { }, team.Log.Add));
        watch.Said += team.Hear;
        int OpenIn(string s) => team.Store.AllOpenFor("lead-of-" + s).Count;

        var most = sessions.ToDictionary(s => s, _ => 0);
        foreach (var (file, text) in TeamMailboxTests.Recording())
        {
            var path = Path.Combine(["cfg", "teams", .. file.Split('/')]);
            files[path] = text;
            if (TeamMailbox.Parse(text)!.Requests is [{ At: { } at }]) team.Now = at;
            watch.Heard(path);
            foreach (var s in sessions) most[s] = Math.Max(most[s], OpenIn(s));
        }

        Assert.Equal([2, 2, 0], sessions.Select(s => most[s]));
        Assert.Equal([1, 0, 0], sessions.Select(OpenIn));
        Assert.Equal("tina", team.Store.OpenFor("lead-of-session-00000001")!.Teammate);

        team.Ticks(100);
        Assert.Equal(1, OpenIn("session-00000001"));
        team.Dead.Add(201);
        team.Ticks(2);
        Assert.Equal(0, OpenIn("session-00000001"));

        Assert.Equal(6, team.Log.Count(l => l.StartsWith("team-ask-caught ")));
        Assert.Equal(["allowed", "refused", "allowed", "refused", "not-an-approval", "lead-gone"],
            team.Log.Where(l => l.StartsWith("team-ask-closed ")).Select(l => l.Split(' ')[^1]));
    }
}
