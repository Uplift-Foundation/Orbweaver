using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2: a Muse agent signed in on the far desktop shows on this one over the peer link.
// The far desktop serves what its own Muse scan draws; nothing about the sign-in crosses.
public partial class MirrorRoundTripTests
{
    private static SessionStatus MuseStatus(string title, bool dimmed = false, string state = "idle") => new()
    {
        Source = SessionSource.Muse,
        Title = title,
        State = state,
        Presence = dimmed ? OrbPresence.Parked : OrbPresence.Present,
    };

    [Fact]
    public async Task AMuseOrbOnTheFarDesktopArrivesInTheRoster()
    {
        var harness = new Harness(_dir);
        harness.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria", state: "generating")));
        harness.MuseRows.Add((MuseScan.TaskKeyFor("t1"), MuseStatus("Nightly digest", dimmed: true)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var known = harness.Client.Known().Select(k => k.Entry).OrderBy(e => e.Name).ToList();
        Assert.Equal(2, known.Count);
        Assert.All(known, e => Assert.Equal(MirrorProtocol.CliMuse, e.Cli));
        Assert.All(known, e => Assert.False(e.HasTranscript || e.HasPane));

        var main = known.Single(e => e.Name == "Aria");
        Assert.Equal(MuseScan.MainKey, main.Route);
        Assert.Equal(MirrorProtocol.MuseKindChat, main.Muse!.Kind);
        Assert.Equal("generating", main.Status);
        Assert.True(main.Parked is null or false);

        // Dimmed (expired or not signed in) rides the flag a peer already draws dimmed.
        Assert.True(known.Single(e => e.Name == "Nightly digest").Parked);
    }

    [Fact]
    public async Task TheHostsSendGateTravelsAsTheDeliveryFlagAndNotTheCliSwitch()
    {
        var off = new Harness(_dir) { ReplyEnabled = true, MuseHost = new Harness.FakeMuseHost { SendEnabled = false } };
        off.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));
        await off.Client.AskWhatTheyHaveAsync(off.Peers);
        Assert.False(off.Client.Known().Single().Entry.CanDeliver);

        var on = new Harness(_dir) { ReplyEnabled = false, MuseHost = new Harness.FakeMuseHost { SendEnabled = true } };
        on.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));
        await on.Client.AskWhatTheyHaveAsync(on.Peers);
        Assert.True(on.Client.Known().Single().Entry.CanDeliver);
    }

    [Fact]
    public async Task ANonMuseRowInTheMuseListIsNotOffered()
    {
        var harness = new Harness(_dir);
        harness.MuseRows.Add(("x", new SessionStatus { Source = SessionSource.ClaudeCode, Title = "stray" }));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Empty(harness.Client.Known());
    }

    [Fact]
    public async Task ARosterAskedByNameDoesNotCarryMuseOrbs()
    {
        // A named ask is a question about particular sessions, so the Muse list stays out of it.
        var harness = new Harness(_dir);
        harness.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));

        await harness.Client.DiscoverAsync(harness.Peers, new[] { "Aria" });

        Assert.Empty(harness.Client.Known());
    }

    [Fact]
    public async Task ANamelessColouredMuseOrbIsCalledMuseAndKeepsItsColour()
    {
        var harness = new Harness(_dir);
        var status = MuseStatus("");
        status.Color = "#8844cc";
        harness.MuseRows.Add((MuseScan.MainKey, status));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var entry = harness.Client.Known().Single().Entry;
        Assert.Equal("Muse", entry.Name);
        Assert.Equal("#8844cc", entry.Color);
    }

    [Fact]
    public async Task AnOlderNearBuddyIsOfferedNoMuseOrbs()
    {
        var harness = new Harness(_dir) { NearPredatesMuse = true };
        harness.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Empty(harness.Client.Known());
    }

    [Fact]
    public async Task SideChatsAndTasksCarryTheirShape()
    {
        var harness = new Harness(_dir) { MuseHost = new Harness.FakeMuseHost { SendEnabled = true } };
        var main = MuseStatus("Aria");
        main.MuseClipState = "waiting_for_subagents";
        main.StatusDetail = "Waking your Muse…";
        var waking = MuseStatus("Waker");
        waking.MuseClipState = "waking";
        harness.MuseRows.Add((MuseScan.MainKey, main));
        harness.MuseRows.Add((MuseScan.KeyFor("c1"), MuseStatus("Side")));
        harness.MuseRows.Add(("muse:waker", waking));
        harness.MuseRows.Add((MuseScan.TaskKeyFor("t1"),
            new SessionStatus { Source = SessionSource.Muse, Kind = SessionKind.Cron, Title = "Digest" }));
        harness.MuseRows.Add((MuseScan.TaskKeyFor("t2"),
            new SessionStatus { Source = SessionSource.Muse, Kind = SessionKind.Cron, Heartbeat = true, Title = "Beat" }));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var by = harness.Client.Known().Select(k => k.Entry).ToDictionary(e => e.Name);
        Assert.Equal(MuseScan.MainKey, by["Side"].Lead);
        Assert.Null(by["Aria"].Lead);
        Assert.Null(by["Digest"].Lead);
        Assert.Equal(MirrorProtocol.MuseKindCron, by["Digest"].Muse!.Kind);
        Assert.Equal(MirrorProtocol.MuseKindHeartbeat, by["Beat"].Muse!.Kind);
        Assert.True(by["Aria"].Muse!.Send);
        Assert.Equal("waiting_for_subagents", by["Aria"].Muse!.Clip);
        Assert.Equal("waking", by["Waker"].Muse!.Clip);
        Assert.Null(by["Side"].Muse!.Clip);
        Assert.Equal("Waking your Muse…", by["Aria"].Muse!.Detail);   // a live chat says its first line (2.13)
        Assert.True(by["Side"].Muse!.Send ?? false);
        Assert.Null(by["Digest"].Muse!.Send);   // a task is never sent to
        Assert.False(by["Digest"].CanDeliver);
    }

    [Fact]
    public async Task ASideChatHasNoLeadWhenTheMainOrbIsNotOffered()
    {
        var harness = new Harness(_dir);
        harness.MuseRows.Add((MuseScan.KeyFor("c1"), MuseStatus("Side")));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Null(harness.Client.Known().Single().Entry.Lead);
    }

    [Fact]
    public async Task WithNoLiveHostTheSendFlagIsOff()
    {
        var harness = new Harness(_dir) { ReplyEnabled = true };
        harness.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var entry = harness.Client.Known().Single().Entry;
        Assert.False(entry.CanDeliver);
        Assert.Null(entry.Muse!.Send);
    }

    private static List<string> RosterHashesOf(Harness harness) =>
        harness.ToClient.Select(l => System.Text.RegularExpressions.Regex.Match(l, ";" + MirrorProtocol.RosterHashField + "=([0-9a-f]{64})"))
            .Where(m => m.Success).Select(m => m.Groups[1].Value).ToList();

    [Fact]
    public async Task AnAskWithoutMuGetsTheSameRosterBytesWhetherOrNotMuseOrbsExist()
    {
        // The negative control for the gate, on one server so the session ids match: an older near
        // Buddy's roster hash must not move when Muse orbs appear on the far desktop.
        var harness = new Harness(_dir) { NearPredatesMuse = true };
        harness.AddSession("job", WriteTranscript("g1.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        var before = RosterHashesOf(harness);
        Assert.NotEmpty(before);

        harness.MuseRows.Add((MuseScan.MainKey, MuseStatus("Aria")));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.All(RosterHashesOf(harness), h => Assert.Equal(before[0], h));

        // The positive control: an asker that does say mu=1 is offered the orb, and the hash moves.
        harness.NearPredatesMuse = false;
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Contains(RosterHashesOf(harness), h => h != before[0]);
        Assert.Contains(harness.Client.Known(), k => k.Entry.Cli == MirrorProtocol.CliMuse);
    }

    [Fact]
    public async Task ADimmedMuseOrbSaysWhyAndIsNotDroppedAsAQuietDuplicate()
    {
        var harness = new Harness(_dir);
        harness.AddSession("Muse", WriteTranscript("dup.jsonl", Conversation(2)));
        var dimmed = MuseStatus("Muse", dimmed: true);
        dimmed.StatusDetail = "Muse sign-in expired. Sign in again in Settings";
        harness.MuseRows.Add((MuseScan.MainKey, dimmed));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var known = harness.Client.Known().Select(k => k.Entry).ToList();
        Assert.Equal(2, known.Count);
        var muse = known.Single(e => e.Cli == MirrorProtocol.CliMuse);
        Assert.Equal("Muse sign-in expired. Sign in again in Settings", muse.Muse!.Detail);
        Assert.True(muse.Parked);
    }

    [Fact]
    public async Task ATasksScheduleTravelsAsNumbersAndAChatsSnippetAsItsDetail()
    {
        var next = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var last = new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);
        var longSummary = new string('s', 300);
        try
        {
            MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty with
            {
                Tasks = new[] { new MuseTask("t1", "Digest", true, false, "cron", next, "completed and then some more words to pass forty bytes", longSummary, last) },
            });
            var harness = new Harness(_dir);
            harness.MuseRows.Add((MuseScan.TaskKeyFor("t1"),
                new SessionStatus { Source = SessionSource.Muse, Kind = SessionKind.Cron, Title = "Digest", StatusDetail = "next run in 3 min" }));
            var chat = MuseStatus("Aria");
            chat.StatusDetail = "hello there";
            harness.MuseRows.Add((MuseScan.MainKey, chat));

            await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

            var by = harness.Client.Known().Select(k => k.Entry).ToDictionary(e => e.Name);
            var task = by["Digest"].Muse!;
            Assert.Equal(new DateTimeOffset(next).ToUnixTimeSeconds(), task.NextRun);
            Assert.Equal(new DateTimeOffset(last).ToUnixTimeSeconds(), task.LastRun);
            Assert.Equal(40, System.Text.Encoding.UTF8.GetByteCount(task.LastStatus!));
            Assert.Equal(200, System.Text.Encoding.UTF8.GetByteCount(task.LastSummary!));
            Assert.Equal("on a schedule", task.Detail);   // the cadence words, never the countdown line
            Assert.Equal("hello there", by["Aria"].Muse!.Detail);
            Assert.Null(by["Aria"].Muse!.NextRun);
        }
        finally { MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty); }
    }

    [Fact]
    public async Task AMinutePassingChangesNoRosterByteButANewSnippetDoes()
    {
        var harness = new Harness(_dir);
        var chat = MuseStatus("Aria");
        chat.StatusDetail = "one";
        harness.MuseRows.Add((MuseScan.MainKey, chat));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        var first = RosterHashesOf(harness)[0];

        harness.Server.Now = () => DateTime.UtcNow.AddMinutes(5);
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.All(RosterHashesOf(harness), h => Assert.Equal(first, h));

        chat.StatusDetail = "two";
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Contains(RosterHashesOf(harness), h => h != first);
    }
}
