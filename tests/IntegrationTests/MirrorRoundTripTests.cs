using System.Text;
using Xunit;

namespace Orbweaver.Tests;

// Drives a whole mirror — client, protocol and server — over real transcript
// files on disk, with the relay replaced by a delegate that hands one side's
// frames straight to the other.
//
// The seam being cut is deliberately narrow. Everything below is the real
// RemoteMirrorClient talking to the real RemoteMirrorServer through the real
// MirrorProtocol, reading real FileStreams; the only thing faked is the pair of
// `SendFrame` delegates, which in production paste a line into a tmux pane and
// wait for a model to relay it. That is the one part a test cannot have —
// it needs two machines, a live Claude Code session on each, and somebody's
// quota — and it is also the part that carries no logic. Everything it *would*
// have carried is asserted here.
//
// What these prove that the unit tests cannot: that the bytes coming out the far
// end are the same bytes that were on the far disk. A hash agreeing with itself
// is easy; a transcript arriving intact through chunking, gzip, base64, framing,
// reassembly and window alignment is the actual claim this feature makes.
// CB-252: in ConfigDirEnv because three tests below set CLAUDE_CONFIG_DIR, and
// ConfigDirEnvCollection.cs explains what a sibling reading it mid-test does.
// The whole class rather than just those tests, since xUnit serialises by
// collection and a class cannot be half in one.
[Collection("ConfigDirEnv")]
public partial class MirrorRoundTripTests : IDisposable
{
    // Assigned inside MirrorGate.Hold, so not readonly.
    private string _dir = "";
    private string? _previousConfigDir;

    public MirrorRoundTripTests()
    {
        MirrorGate.Shared.Hold(() =>
        {
            _previousConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            _dir = Path.Combine(Path.GetTempPath(), "cb-mirror-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", _previousConfigDir);
        try { Directory.Delete(_dir, recursive: true); } catch { }
        MirrorGate.Shared.Leave();
    }

    // --- the claim ------------------------------------------------------------

    // The whole feature in one test: what the panel is handed is exactly the
    // rows on the other machine's disk, byte for byte.
    [Fact]
    public async Task ATailArrivesAsTheSameBytesThatAreOnTheFarDisk()
    {
        var rows = Conversation(60);
        var path = WriteTranscript("session.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        Assert.True(await harness.HandshakeAsync("job-hunter"));
        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var delivered = Assert.Single(harness.Windows);

        // Not "looks right" — identical to what this machine's own parser
        // produces from those same bytes. The far Buddy runs the same
        // ChatTranscript, so equality here is the whole verbatim claim: the
        // panel is handed exactly the turns a local panel would have built.
        Assert.Equal(
            MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode),
            delivered.Turns);
    }

    // CB-330: a teammate message is a relay turn on this side of the link, not a
    // user bubble. The rows are the real captures, written to a real transcript
    // on the far disk, sent through the real server and client; what arrives is
    // what this machine's own parser produces, relay and all.
    [Fact]
    public async Task ARelayedTeammateMessageArrivesAsARelayTurnNotAUserBubble()
    {
        var rows = new[] { "lead-idle-result", "lead-multi-terminated-and-approved", "synthetic-control-user-quotes-wrapper" }
            .Select(n => File.ReadAllText(Path.Combine(Cb330Dir(), n + ".jsonl")).TrimEnd('\n'))
            .ToList();
        var path = WriteTranscript("relay.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        Assert.True(await harness.HandshakeAsync("job-hunter"));
        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var delivered = Assert.Single(harness.Windows);

        Assert.Equal(MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode), delivered.Turns);

        // 1 idle + 4 in the multi row + the control.
        Assert.Equal(6, delivered.Turns.Count);
        Assert.All(delivered.Turns.Take(5), t =>
        {
            Assert.Equal("s", t.Role);
            Assert.NotNull(t.Relay);
            Assert.DoesNotContain("Another Claude session", t.Text);
        });
        Assert.Equal("hana-moriyama", delivered.Turns[0].Relay!.Name);

        // The control is a person quoting the wrapper: still theirs, no relay.
        Assert.Equal("u", delivered.Turns[5].Role);
        Assert.Null(delivered.Turns[5].Relay);

        // And the session adopts all five relay turns, not just the first of a
        // row that shares one uuid.
        var adopted = MirrorProtocol.AdoptTurns(delivered.Turns);
        Assert.Equal(5, adopted.Count(a => a.Turn.Relay is not null));
        Assert.Equal(adopted.Count, adopted.Select(a => a.Key).Distinct().Count());
    }

    private static string Cb330Dir([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "TranscriptTests", "Captures", "cb330"));

    // CB-356: a compaction on the far disk arrives as one compaction turn, not
    // a user bubble holding the summary. The rows are the real capture.
    [Fact]
    public async Task ACompactionArrivesAsOneCompactionTurnNotAUserBubble()
    {
        var rows = File.ReadAllLines(Path.Combine(Cb356Dir(), "auto-attachments-between.jsonl")).ToList();
        var path = WriteTranscript("compacted.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        Assert.True(await harness.HandshakeAsync("job-hunter"));
        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var delivered = Assert.Single(harness.Windows);
        Assert.Equal(MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode), delivered.Turns);
        Assert.Equal(new[] { "a", "s", "a" }, delivered.Turns.Select(t => t.Role));
        Assert.DoesNotContain(delivered.Turns, t => t.Role == "u");

        var adopted = MirrorProtocol.AdoptTurns(delivered.Turns);
        var compaction = Assert.Single(adopted, a => a.Turn.Compaction is not null).Turn.Compaction!;
        Assert.Equal(("auto", 168548L, 16159L, true), (compaction.Trigger, compaction.PreTokens, compaction.PostTokens, compaction.HasSummary));
        Assert.DoesNotContain("This session is being continued", compaction.Summary);
    }

    // The boundary and the summary appended in two separate writes reach the
    // far side as two updates, one half each. The receiving session folds them
    // with TryAbsorb (pinned in the UI suite); what this pins is that each half
    // crosses the wire as itself rather than as a user bubble or nothing.
    [Fact]
    public async Task ACompactionWrittenInTwoPiecesArrivesAsTheTwoHalves()
    {
        var capture = File.ReadAllLines(Path.Combine(Cb356Dir(), "auto-adjacent.jsonl"));
        var path = WriteTranscript("live-compaction.jsonl", new[] { capture[0] });

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");

        File.AppendAllText(path, capture[1] + "\n");
        await harness.Server.TickAsync();
        File.AppendAllText(path, capture[2] + "\n");
        await harness.Server.TickAsync();

        Assert.Equal(2, harness.Deltas.Count);
        var boundary = Assert.Single(MirrorProtocol.AdoptTurns(harness.Deltas[0].Turns)).Turn;
        var summary = Assert.Single(MirrorProtocol.AdoptTurns(harness.Deltas[1].Turns)).Turn;
        Assert.True(boundary.Compaction is { HasBoundary: true, HasSummary: false });
        Assert.True(summary.Compaction is { HasBoundary: false, HasSummary: true });

        Assert.True(CompactionNote.TryAbsorb(boundary, summary));
        Assert.Equal(boundary.Compaction,
            Assert.Single(MirrorProtocol.AdoptTurns(MirrorProtocol.TurnsFrom(capture.Take(3), MirrorProtocol.CliClaudeCode)),
                a => a.Turn.Compaction is not null).Turn.Compaction);
    }

    private static string Cb356Dir([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "TranscriptTests", "Captures", "cb356"));

    // A conversation big enough to need many frames, which is where chunking,
    // ordering and the whole-payload hash all have to hold at once.
    [Fact]
    public async Task ALongTranscriptArrivesWholeAndUnbroken()
    {
        // Large enough that the opening window cannot cover the file, so what
        // is asserted below — an exact, unbroken suffix — is a real claim about
        // where the window starts rather than about a small fixture.
        var rows = Conversation(120_000);
        var path = WriteTranscript("long.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");

        // Counted from after the handshake, because the roster is a transfer
        // too — it goes through the same SendTransferAsync as a window does,
        // which is why a total would say two and mean one.
        var beforeOpen = harness.ChunkFrames;

        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var delivered = Assert.Single(harness.Windows);
        var all = MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode);

        // **This used to assert `> 1`, and the transcript really did arrive in
        // dozens of frames.** Each was ~8KB of base64 a far model retyped as
        // tool input at roughly two minutes a turn, which is why chunking,
        // per-chunk hashes and resends existed at all.
        //
        // The wire carries a message whole now, so the claim worth making is
        // the opposite one — and the half that mattered is unchanged and
        // asserted below: what arrives is an exact, unbroken suffix of the
        // file, with no row dropped, duplicated or reworded.
        Assert.Equal(1, harness.ChunkFrames - beforeOpen);

        // A tail, so the end of the file rather than all of it — the same
        // 512KB window a local panel opens on. What matters is that it is an
        // exact, unbroken suffix: no row dropped at a frame boundary, none
        // duplicated, none reworded.
        Assert.NotEmpty(delivered.Turns);
        Assert.True(delivered.Turns.Count < all.Count, "this file should be bigger than one window");
        Assert.Equal(all.Skip(all.Count - delivered.Turns.Count).ToList(), delivered.Turns);
    }

    // The bulk of a transcript is tool results and file-history snapshots that
    // no panel ever shows. Sending them would be paying a model to paste
    // megabytes into the void, so they are dropped on the far side — and the
    // rows that *are* shown must be untouched by that.
    [Fact]
    public async Task TheRowsNobodySeesNeverCrossTheWire()
    {
        var rows = new List<string>
        {
            Row("user", "u1", "a question"),
            "{\"type\":\"file-history-snapshot\",\"uuid\":\"h1\",\"blob\":\"" + new string('x', 200_000) + "\"}",
            Row("assistant", "a1", "an answer")
        };

        var path = WriteTranscript("noisy.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");

        var delivered = Assert.Single(harness.Windows);

        Assert.Equal(2, delivered.Turns.Count);
        Assert.DoesNotContain(delivered.Turns, t => t.Text.Contains("file-history-snapshot"));
        Assert.Contains("a question", delivered.Turns[0].Text);
        Assert.Contains("an answer", delivered.Turns[1].Text);

        // And the snapshot's 200KB did not become frames.
        Assert.True(harness.ChunkFrames <= 2, $"the big row was relayed anyway ({harness.ChunkFrames} frames)");
    }

    // --- serving with no dispatcher (CB-39) -------------------------------------

    // The regression itself: a machine whose screen never unlocks has no
    // dispatcher, so the two DispatcherTimers that drive a relay never run, and
    // for two hours the relay answered nothing while looking perfectly alive
    // from every other machine.
    //
    // This suite has no Avalonia lifetime in it at all, which is what makes it
    // the right place to assert the fix: if ServeOneAsync needed the UI thread
    // for anything, there is nothing here to give it one.
    [Fact]
    public async Task AServeTickDeliversAnUpdateWithNoDispatcherAnywhere()
    {
        var path = WriteTranscript("headless.jsonl", Conversation(6));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");

        Assert.Single(harness.Windows);

        File.AppendAllText(path, Row("assistant", "later", "said while the screen was locked") + "\n");

        // Exactly what the pump's timer calls, and the only thing standing
        // between an unattended machine and serving nothing.
        await RemoteControlSessions.ServeOneAsync(
            harness.Server, harness.Client);

        var delta = Assert.Single(harness.Deltas);
        Assert.Contains("said while the screen was locked", Assert.Single(delta.Turns).Text);
    }

    // The handover window, from the side that has to stand down (CB-28).
    //
    // For one round at the moment the dispatcher arrives, the serve pump and the
    // mirror DispatcherTimer both exist: EnsureTimer disposes the pump before it
    // creates the timers, but disposing a timer does not reach inside a round
    // already running. Two rounds on one relay would both read from the same
    // transcript offset and route the same lines twice, so a message could reach
    // a panel twice. The shared gate is what stops it, and this is where "the
    // caller actually asks" can be proved rather than read.
    [Fact]
    public async Task AServeTickStandsDownWhileTheOtherPumpHoldsTheGate()
    {
        var path = WriteTranscript("handover.jsonl", Conversation(6));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");
        Assert.Single(harness.Windows);

        File.AppendAllText(path, Row("assistant", "later", "said mid-handover") + "\n");

        Assert.True(RemoteControlSessions.PumpGate.TryEnter());
        try
        {
            // The mirror timer's round is in flight. This round is declined
            // rather than queued or run late — the pump's own timer is what
            // brings it back.
            Assert.False(await RemoteControlSessions.ServeOneAsync(
                harness.Server, harness.Client));

            Assert.Empty(harness.Deltas);
        }
        finally
        {
            RemoteControlSessions.PumpGate.Exit();
        }

        // ...and nothing was lost by standing down: the next round delivers the
        // rows the declined one would have.
        Assert.True(await RemoteControlSessions.ServeOneAsync(
            harness.Server, harness.Client));

        var delta = Assert.Single(harness.Deltas);
        Assert.Contains("said mid-handover", Assert.Single(delta.Turns).Text);
    }

    // A gate that is not released is worse than no gate: it stops the machine
    // serving permanently, silently, on the one machine nobody is watching. So
    // the `finally` is asserted through the failure that would exercise it.
    [Fact]
    public async Task AServeTickLeavesTheGateFreeEvenWhenAHalfThrows()
    {
        var path = WriteTranscript("throwing-gate.jsonl", Conversation(4));

        var harness = new Harness(_dir) { AgentsThrow = true };
        harness.AddSession("job-hunter", path);

        Assert.True(await RemoteControlSessions.ServeOneAsync(
            harness.Server, harness.Client));

        Assert.False(RemoteControlSessions.PumpGate.Busy);

        // And the next round can still get in, which is the thing that actually
        // matters about the previous line.
        Assert.True(await RemoteControlSessions.ServeOneAsync(
            harness.Server, harness.Client));
    }

    // A relay with neither half built yet — the window between the bridge
    // starting and StartAsync putting a server and client on it. Nothing to
    // tick, and specifically not a null dereference in the loop that is meant to
    // be keeping the machine alive.
    [Fact]
    public async Task AServeTickOverARelayWithNoMirrorHalvesDoesNothing()
    {
        await RemoteControlSessions.ServeOneAsync(null, null);
    }

    // One half throwing must cost that half's round and nothing else. The
    // client is still ticked afterwards, and the next tick still delivers —
    // because on a serving machine there is nobody to notice a loop that quietly
    // stopped.
    [Fact]
    public async Task AServeTickSurvivesAMirrorHalfThatThrows()
    {
        var path = WriteTranscript("throwing.jsonl", Conversation(4));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");

        File.AppendAllText(path, Row("assistant", "later", "arrived during the outage") + "\n");

        harness.AgentsThrow = true;
        await RemoteControlSessions.ServeOneAsync(
            harness.Server, harness.Client);

        Assert.Empty(harness.Deltas);

        harness.AgentsThrow = false;
        await RemoteControlSessions.ServeOneAsync(
            harness.Server, harness.Client);

        var delta = Assert.Single(harness.Deltas);
        Assert.Contains("arrived during the outage", Assert.Single(delta.Turns).Text);
    }

    // --- keeping up ------------------------------------------------------------

    [Fact]
    public async Task WhatIsAppendedAfterwardsArrivesAsAnUpdate()
    {
        var rows = Conversation(10);
        var path = WriteTranscript("live.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");

        Assert.Single(harness.Windows);

        File.AppendAllText(path, Row("assistant", "later", "said after the panel opened") + "\n");
        await harness.Server.TickAsync();

        var delta = Assert.Single(harness.Deltas);
        Assert.Contains("said after the panel opened", Assert.Single(delta.Turns).Text);
    }

    // An update that is nothing but tool results moves the offset without
    // sending anything, which is silence rather than a gap — and specifically
    // must not deliver an empty update that the panel would render as a blank
    // turn.
    [Fact]
    public async Task AnUpdateWithNothingWorthShowingSaysNothing()
    {
        var path = WriteTranscript("quiet.jsonl", Conversation(4));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");

        File.AppendAllText(path, "{\"type\":\"file-history-snapshot\",\"uuid\":\"h9\"}\n");
        await harness.Server.TickAsync();

        Assert.Empty(harness.Deltas);
    }

    // /clear starts a new transcript. A client holding a byte offset into the
    // old one would be asking for a position that now means something else, so
    // the generation counter tells it to throw away what it has.
    [Fact]
    public async Task ATranscriptReplacedUnderneathBumpsItsGenerationAndReAnchors()
    {
        var path = WriteTranscript("cleared.jsonl", Conversation(40));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");

        var first = Assert.Single(harness.Windows);

        // Shorter than where the watch was reading: the /clear case.
        File.WriteAllText(path, Row("user", "fresh", "starting over") + "\n");
        await harness.Server.TickAsync();

        // The client re-anchors by itself: a delta whose generation does not
        // match what the feed is holding means the file underneath changed, so
        // it re-reads the tail rather than appending onto a file that no longer
        // exists. Nothing here asks it to.
        Assert.Equal(2, harness.Windows.Count);

        var second = harness.Windows[^1];
        Assert.Contains("starting over", Assert.Single(second.Turns).Text);
        Assert.NotEqual(first.Gen, second.Gen);
    }

    // --- CB-46: a first paint that can actually arrive --------------------------

    // The headline claim, and the one the user's empty panel came down to.
    //
    // Every chunk is a model emitting ~8KB of base64 as tool input, so
    // throughput is one chunk per model turn — measured at close to two minutes
    // on a real relay. A 512KB opening window came out as two chunks, which is a
    // four-minute first paint against a three-minute request timeout: the reply
    // could not exist before the request expired, and the panel showed nothing
    // for hours.
    //
    // So an opening window is one chunk, and it is asserted on a transcript far
    // bigger than one — because a rule that only holds for small files is not
    // the rule that was needed.
    [Fact]
    public async Task ALargeTranscriptOpensInASingleChunk()
    {
        // Bigger than one opening window, so there is a backlog to page.
        //
        // Briefly sized to eight megabytes while the window grew until it
        // stopped fitting a chunk — which, once a chunk became the whole 32MB
        // message, meant growing to the cap every time. The window stops at
        // enough conversation now rather than at what fits, so a megabyte is
        // once again comfortably more than one window.
        var path = WriteTranscript("huge.jsonl", Rows(MirrorProtocol.InitialBytes * 8));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        harness.ForgetFramesSoFar();

        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        Assert.Equal(1, harness.ChunkFrames);

        // And it is a real conversation, not an empty window bought by cutting
        // until nothing was left — which would satisfy the frame count while
        // reproducing the bug.
        Assert.NotEmpty(Assert.Single(harness.Windows).Turns);
    }

    // The newest end, specifically. Someone opening a panel is looking for what
    // just happened, so what survives the shrink is the tail rather than an
    // arbitrary slice.
    [Fact]
    public async Task WhatSurvivesIsTheNewestPartOfTheConversation()
    {
        // Bigger than one opening window, so there is a backlog to page.
        //
        // Briefly sized to eight megabytes while the window grew until it
        // stopped fitting a chunk — which, once a chunk became the whole 32MB
        // message, meant growing to the cap every time. The window stops at
        // enough conversation now rather than at what fits, so a megabyte is
        // once again comfortably more than one window.
        var rows = Rows(MirrorProtocol.InitialBytes * 8);
        rows.Add(Row("assistant", "last", "the most recent thing said"));

        var path = WriteTranscript("newest.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var window = Assert.Single(harness.Windows);

        Assert.Contains("the most recent thing said", window.Turns[^1].Text);
    }

    // Growing is what makes the noise case work, and the noise case is most of a
    // real transcript. A stretch of rows no panel shows contributes no turns and
    // therefore no payload, so a window can cover it for free — where a fixed
    // byte window that landed inside one would paint a single message and call
    // it the conversation.
    [Fact]
    public async Task AStretchOfRowsNobodySeesDoesNotCostTheConversation()
    {
        var rows = new List<string> { Row("user", "u1", "the question") };

        // Comfortably more than the old fixed window, all of it invisible.
        for (var i = 0; i < 40; i++)
            rows.Add("{\"type\":\"file-history-snapshot\",\"uuid\":\"h" + i + "\",\"blob\":\""
                     + new string('x', 20_000) + "\"}");

        rows.Add(Row("assistant", "a1", "the answer"));

        var path = WriteTranscript("buried.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var turns = Assert.Single(harness.Windows).Turns;

        // Both ends of the conversation, from opposite sides of 800KB of noise.
        Assert.Equal(2, turns.Count);
        Assert.Contains("the question", turns[0].Text);
        Assert.Contains("the answer", turns[1].Text);
    }

    // --- paging back ------------------------------------------------------------

    [Fact]
    public async Task ScrollingBackReadsTheOlderBytesAndStopsAtTheStart()
    {
        // Comfortably more than one *window*, and since CB-46 that is no longer
        // the same thing as more than InitialBytes. The opening window is now
        // searched for rather than fixed: the server grows it while the turns
        // still fit in one chunk, because the wire moves one chunk per model
        // turn and a bigger window costs nothing when the extra bytes compress
        // away. These rows are two hundred repeated characters each, so they
        // compress to almost nothing and the old fixture — twice InitialBytes —
        // now arrives whole, with no backlog behind it and nothing for this test
        // to page through.
        //
        // Sized against the real constraint instead. Big enough that its turns
        // cannot fit one chunk however well they compress, and small enough that
        // the loop below can still reach the start of the file.
        // Bigger than one opening window, so there is a backlog to page.
        //
        // Briefly sized to eight megabytes while the window grew until it
        // stopped fitting a chunk — which, once a chunk became the whole 32MB
        // message, meant growing to the cap every time. The window stops at
        // enough conversation now rather than at what fits, so a megabyte is
        // once again comfortably more than one window.
        var rows = Rows(MirrorProtocol.InitialBytes * 8);
        var path = WriteTranscript("deep.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");

        Assert.True(harness.Client.HasMore("job-hunter"), "a file this size should have a backlog");

        var seen = new List<MirrorProtocol.MirrorTurn>(Assert.Single(harness.Windows).Turns);

        for (var page = 0; page < 40 && harness.Client.HasMore("job-hunter"); page++)
        {
            var older = await harness.Client.LoadOlderAsync("job-hunter");
            if (older is null) break;

            seen.InsertRange(0, older);
        }

        Assert.False(harness.Client.HasMore("job-hunter"));

        // Every row in the file, in order, with none read twice — which is the
        // thing window alignment exists to guarantee.
        Assert.Equal(MirrorProtocol.TurnsFrom(rows, MirrorProtocol.CliClaudeCode), seen);
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    // A window that lands entirely inside one row — which a megabyte-long
    // file-history snapshot manages — reports where it started rather than where
    // it ended, so paging steps over it instead of re-reading the same megabyte
    // for ever. Ported from LocalCliChatSession, where the same rule lives.
    [Fact]
    public void AWindowInsideOneEnormousRowStepsOverItRatherThanStalling()
    {
        var path = Path.Combine(_dir, "giant.jsonl");

        var giant = "{\"type\":\"file-history-snapshot\",\"blob\":\"" + new string('x', 3_000_000) + "\"}";
        File.WriteAllText(path,
            Row("user", "first", "before the giant") + "\n" + giant + "\n" + Row("user", "last", "after") + "\n");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        // A window wholly inside the giant row: no newline anywhere in it.
        var read = RemoteMirrorServer.ReadRange(fs, 1_000_000, 2_000_000, alignStart: true);

        Assert.Empty(read.Lines);
        Assert.Equal(1_000_000, read.From);
    }

    [Fact]
    public void AWindowStartingMidRowDropsThePartialLineAndSaysWhereItActuallyBegan()
    {
        var path = Path.Combine(_dir, "aligned.jsonl");

        var first = Row("user", "u1", "first row");
        var second = Row("user", "u2", "second row");
        File.WriteAllText(path, first + "\n" + second + "\n");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        var mid = first.Length / 2;
        var read = RemoteMirrorServer.ReadRange(fs, mid, fs.Length, alignStart: true);

        Assert.Equal(second, Assert.Single(read.Lines));
        Assert.Equal(first.Length + 1, read.From);
    }

    // CB-330: AdoptTurns keys the n-th turn of a row as uuid#n, so a row that maps
    // to several turns must always reach the session whole, or the keys of a
    // later frame would shift. A frame is cut by ReadRange, which skips a partial
    // first line and drops a partial last one, so a row is sent whole or not at
    // all. Windows that start and end mid-row, then the full file: no row is
    // partly delivered, none is duplicated and none is dropped.
    [Fact]
    public void AMidRowCutNeverSendsPartOfARowAndALaterFullReadKeepsEveryTurn()
    {
        static string Multi(string uuid, params string[] texts) =>
            "{\"type\":\"assistant\",\"uuid\":\"" + uuid + "\",\"timestamp\":\"2026-11-16T10:00:00Z\","
            + "\"message\":{\"role\":\"assistant\",\"content\":["
            + string.Join(",", texts.Select(t => "{\"type\":\"text\",\"text\":\"" + t + "\"}")) + "]}}";

        var r1 = Multi("m1", "a1", "a2", "a3");
        var r2 = Multi("m2", "b1", "b2", "b3");
        var r3 = Multi("m3", "c1", "c2", "c3");
        var path = Path.Combine(_dir, "multi.jsonl");
        File.WriteAllText(path, r1 + "\n" + r2 + "\n" + r3 + "\n");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        // From the middle of row 1 to the middle of row 3: only row 2 is whole.
        var partial = RemoteMirrorServer.ReadRange(fs, r1.Length / 2, r1.Length + 1 + r2.Length + 1 + r3.Length / 2, alignStart: true);
        Assert.Equal(r2, Assert.Single(partial.Lines));

        var seen = new HashSet<string>();
        var texts = new List<string>();

        void Deliver(IEnumerable<string> lines)
        {
            foreach (var row in MirrorProtocol.AdoptTurns(MirrorProtocol.TurnsFrom(lines, MirrorProtocol.CliClaudeCode)))
                if (row.Key is null || seen.Add(row.Key))
                    texts.Add(row.Turn.Text);
        }

        Deliver(partial.Lines);
        Assert.Equal(new[] { "b1", "b2", "b3" }, texts);

        var full = RemoteMirrorServer.ReadRange(fs, 0, fs.Length, alignStart: true);
        Deliver(full.Lines);

        // Every turn of every row exactly once; the overlap on row 2 was not
        // duplicated and the other rows lost nothing.
        Assert.Equal(new[] { "b1", "b2", "b3", "a1", "a2", "a3", "c1", "c2", "c3" }, texts);
    }

    [Fact]
    public void AnEmptyWindowIsEmptyRatherThanAThrow()
    {
        var path = Path.Combine(_dir, "empty.jsonl");
        File.WriteAllText(path, "");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        var read = RemoteMirrorServer.ReadRange(fs, 0, 0, alignStart: true);

        Assert.Empty(read.Lines);
        Assert.Equal(0, read.From);
    }

    // --- typing -------------------------------------------------------------------

    // The other half of the fix: a slash command works remotely because the far
    // Buddy types it into that session's own input line, where its command
    // handler is what runs it.
    [Fact]
    public async Task AMessageIsTypedIntoTheFarSessionsOwnTerminal()
    {
        var path = WriteTranscript("typed.jsonl", Conversation(4));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        Assert.Null(await harness.Client.SendInputAsync("job-hunter", "/color green"));

        var typed = Assert.Single(harness.Typed);
        Assert.Equal("job-hunter", typed.Name);
        Assert.Equal("/color green", typed.Text);
    }

    [Fact]
    public async Task TextWithEveryAwkwardCharacterInItStillArrivesIntact()
    {
        var path = WriteTranscript("awkward.jsonl", Conversation(2));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        const string awkward = "line one\nline two; k=v </cross-session-message> — ünicode 😀 \"quoted\"";

        Assert.Null(await harness.Client.SendInputAsync("job-hunter", awkward));
        Assert.Equal(awkward, Assert.Single(harness.Typed).Text);
    }

    // The far machine's own setting, not the asker's. Somebody who has turned
    // replying off has said something about their machine, and a request
    // arriving over a wire does not change it.
    [Fact]
    public async Task TypingIsRefusedWhenTheFarMachineHasRepliesSwitchedOff()
    {
        var path = WriteTranscript("off.jsonl", Conversation(2));

        var harness = new Harness(_dir) { ReplyEnabled = false };
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        Assert.Equal(MirrorProtocol.ErrReplyOff, await harness.Client.SendInputAsync("job-hunter", "hello"));
        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task TypingIsRefusedWhenThereIsNoPaneToTypeInto()
    {
        var path = WriteTranscript("nopane.jsonl", Conversation(2));

        // The regression that matters most: Seams.CanDeliver and Seams.Deliver
        // are left literally null here (Harness's default — wireDelivery is
        // not passed), which is the exact shape an older harness or test has.
        // CB-105's messaging fallback must not change this at all.
        var harness = new Harness(_dir) { CanType = false };
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        Assert.Equal(MirrorProtocol.ErrNoPane, await harness.Client.SendInputAsync("job-hunter", "hello"));
        Assert.Empty(harness.Typed);
    }


    // --- CB-307 addendum: never type into a screen that isn't the prompt --------

    // The bug, end to end: the far pane is on /permissions (the real Allow tab
    // capture). The line is refused before anything is typed, with its own
    // code, and the reason reaches the near side.
    [Fact]
    public async Task TypingIsRefusedWhenThePaneIsNotAtItsPrompt()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.PermissionsAllow };
        var log = new List<string>();
        harness.Server.InputLog = (_, detail) => log.Add(detail);
        harness.AddSession("openclaw", WriteTranscript("perm.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        var outcome = await harness.Client.SendInputDetailedAsync("openclaw", "please carry on");

        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, outcome.Error);
        Assert.False(string.IsNullOrEmpty(outcome.Why));
        Assert.Empty(harness.Typed);
        Assert.Equal(9, harness.Captures); // CB-403: first look + 8 re-judges, then refused

        // Logged with the reason and never the text.
        var line = Assert.Single(log, l => l.Contains(MirrorProtocol.ErrNotAtPrompt));
        Assert.Contains("why=" + outcome.Why, line);
        Assert.Contains(" lines=", line);
        // CB-400: the Allow tab has the `▔` edge and an `Esc to cancel` footer, so it is now
        // named as a pane to leave rather than "no prompt mark". Still refused, still not typed.
        Assert.EndsWith(" check=overlay", line);
        Assert.DoesNotContain("please carry on", string.Join("\n", log));

        // And the near panel's sentence quotes it.
        Assert.Contains(outcome.Why!, RemoteControlChatSession.TypingRefusal(outcome.Error, "openclaw", outcome.Why));
    }

    // A real dialog is named in the reason.
    [Fact]
    public async Task ADialogIsNamedInTheRefusal()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniExitDialog };
        harness.AddSession("exit-sess01", WriteTranscript("exit.jsonl", Conversation(2)));
        await harness.HandshakeAsync("exit-sess01");

        var outcome = await harness.Client.SendInputDetailedAsync("exit-sess01", "hello");

        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, outcome.Error);
        Assert.Equal(TypingGate.DialogWhy(ChatTranscript.ParseDialog(PaneFixtures.MiniExitDialog)!.Title), outcome.Why);
        Assert.Empty(harness.Typed);
    }

    // The record says waiting: refused without reading the screen at all,
    // even though the screen (the harness default) is a perfectly good prompt.
    [Fact]
    public async Task TypingIsRefusedWhenTheRecordSaysWaiting()
    {
        var harness = new Harness(_dir) { Record = "waiting" };
        harness.AddSession("openclaw", WriteTranscript("rec.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        var outcome = await harness.Client.SendInputDetailedAsync("openclaw", "hello");

        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, outcome.Error);
        Assert.Equal(TypingGate.WaitingWhy, outcome.Why);
        // CB-400: the screen is now read once, only to name an overlay if that is
        // what the record is waiting on. It is a prompt here, so the wording stays.
        Assert.Equal(1, harness.Captures);
        Assert.Empty(harness.Typed);
    }

    // The control for both: a normal prompt, an idle record, and the line is
    // typed, having been through both reads.
    [Fact]
    public async Task TypingProceedsAtANormalPrompt()
    {
        var harness = new Harness(_dir);
        harness.AddSession("openclaw", WriteTranscript("ok.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        var outcome = await harness.Client.SendInputDetailedAsync("openclaw", "hello");

        Assert.Null(outcome.Error);
        Assert.Equal(new[] { ("openclaw", "hello") }, harness.Typed);
        Assert.Equal(1, harness.RecordReads);
        Assert.Equal(1, harness.Captures);
    }

    // The back-compat contract: neither read wired, and a screen that would
    // refuse if anyone looked at it — the line is typed exactly as before.
    [Fact]
    public async Task AnUngatedHarnessStillTypes()
    {
        var harness = new Harness(_dir, ungated: true) { Screen = PaneFixtures.PermissionsAllow, Record = "waiting" };
        harness.AddSession("openclaw", WriteTranscript("ungated.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        Assert.Null(await harness.Client.SendInputAsync("openclaw", "hello"));
        Assert.Single(harness.Typed);
        Assert.Equal(0, harness.Captures);
        Assert.Equal(0, harness.RecordReads);
    }

    // An ERR's msg rides along as Why, and an ERR with no msg gives no reason
    // rather than echoing its code back as one — which would read as
    // "isn't at its prompt — not-at-prompt".
    [Fact]
    public async Task AnErrsMessageRidesAlongAndACodeAloneIsNoReason()
    {
        var harness = new Harness(_dir);
        harness.AddSession("openclaw", WriteTranscript("nomsg.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        harness.CodeOnlyInputRefusal = MirrorProtocol.ErrNotAtPrompt;
        var bare = await harness.Client.SendInputDetailedAsync("openclaw", "hello");
        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, bare.Error);
        Assert.Null(bare.Why);

        harness.CodeOnlyInputRefusal = null;
        harness.ForgetSessionKeepingAgent("openclaw");
        var named = await harness.Client.SendInputDetailedAsync("openclaw", "hello");
        Assert.Equal(MirrorProtocol.ErrNoSession, named.Error);
        Assert.Equal("openclaw", named.Why);
    }

    // Both slash paths: the server's own default runner and the real slash
    // host's Typed arm. A slash line is still keystrokes when it is typed.
    [Fact]
    public async Task ASlashLineIsRefusedOnADialogWithAReasonByTheDefaultRunner()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniExitDialog };
        harness.AddSession("exit-sess01", WriteTranscript("slash-default.jsonl", Conversation(2)));
        await harness.HandshakeAsync("exit-sess01");

        var outcome = await harness.Client.SendInputDetailedAsync("exit-sess01", "/color green", slash: true);
        await harness.Server.SlashInFlight;

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
        Assert.Equal(TypingGate.NotAtPromptReason(
            TypingGate.DialogWhy(ChatTranscript.ParseDialog(PaneFixtures.MiniExitDialog)!.Title)), outcome.Why);
        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task ASlashLineIsTypedAtAPromptByTheDefaultRunner()
    {
        var harness = new Harness(_dir);
        harness.AddSession("openclaw", WriteTranscript("slash-default-ok.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        var outcome = await harness.Client.SendInputDetailedAsync("openclaw", "/color green", slash: true);

        Assert.Equal(MirrorProtocol.ViaTyped, outcome.Via);
        Assert.Single(harness.Typed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSlashHostsTypedArmGoesThroughTheGate(bool atPrompt)
    {
        var harness = new Harness(_dir, wireSlash: true)
        {
            Screen = atPrompt ? PaneFixtures.MacPromptAfterEsc : PaneFixtures.PermissionsAllow
        };
        var typed = new List<string>();
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => true, _ => false, _ => null,
            _ => new[] { new SlashCommand("/ship-it", "") },
            (_, line) => { typed.Add(line); return Task.FromResult(true); },
            (_, _, _) => Task.FromResult(MirrorSlashHost.ControlVerdict.Done),
            RecordStatus: harness.ReadRecord,
            CapturePane: harness.CaptureScreen,
            CanReadPane: _ => true));
        harness.AddSession("openclaw", WriteTranscript("slash-host-" + atPrompt + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        var outcome = await harness.Client.SendInputDetailedAsync("openclaw", "/ship-it", slash: true);

        if (atPrompt)
        {
            Assert.Equal(MirrorProtocol.ViaTyped, outcome.Via);
            Assert.Equal(new[] { "/ship-it" }, typed);
        }
        else
        {
            Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
            Assert.StartsWith("the terminal there isn't at its prompt (", outcome.Why);
            Assert.Empty(typed);
        }
    }

    // --- CB-306: slash lines over the link ---------------------------------------

    [Fact]
    public async Task TheRosterCarriesARouteKindForEachCommandWhenNoRunnerIsWired()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("s1.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var entry = harness.Client.StateFor("job-hunter").Entry!;

        Assert.NotNull(entry.CommandRoutes);
        Assert.Equal(entry.Commands!.Count, entry.CommandRoutes!.Count);
        // A pane to type into: today's catalogue, offered as keystrokes.
        Assert.All(entry.CommandRoutes, r => Assert.Equal("typed", r));
    }

    [Fact]
    public async Task ACommandOnAPanelessSessionIsOfferedAsUnavailableWhenNoRunnerIsWired()
    {
        var harness = new Harness(_dir) { CanType = false };
        harness.AddSession("job-hunter", WriteTranscript("s2.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var entry = harness.Client.StateFor("job-hunter").Entry!;

        Assert.All(entry.CommandRoutes!, r => Assert.Equal("unavailable", r));
        Assert.Empty(ChatPanel.OfferedCommands(RemoteControlSessions.CommandsFrom(entry)));
    }

    [Fact]
    public async Task TheRosterCarriesTheRunnersRouteKinds()
    {
        var harness = new Harness(_dir, wireSlash: true)
        {
            SlashCatalogue = new[]
            {
                new SlashCommand("/color", "", SlashRouteKind.Control),
                new SlashCommand("/compact", "", SlashRouteKind.Unavailable),
            }
        };
        harness.AddSession("job-hunter", WriteTranscript("s3.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var entry = harness.Client.StateFor("job-hunter").Entry!;

        Assert.Equal(new[] { "/color", "/compact" }, entry.Commands);
        Assert.Equal(new[] { "control", "unavailable" }, entry.CommandRoutes);
        var all = RemoteControlSessions.CommandsFrom(entry);
        Assert.Equal(2, all.Count);
        var offered = Assert.Single(ChatPanel.OfferedCommands(all));
        Assert.Equal(SlashRouteKind.Control, offered.Route);
    }

    [Fact]
    public async Task AControlSlashLineRunsOnTheFarMachineAndSaysHow()
    {
        var harness = new Harness(_dir, wireSlash: true)
        {
            SlashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) },
            SlashRunner = (_, _) => new RemoteMirrorServer.SlashOutcome(MirrorProtocol.ViaControl, null),
        };
        harness.AddSession("job-hunter", WriteTranscript("s4.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaControl, outcome.Via);
        Assert.Equal("/color pink", Assert.Single(harness.SlashRan));
        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task ARefusedSlashLineCarriesItsReasonAcrossTheLink()
    {
        var harness = new Harness(_dir, wireSlash: true)
        {
            SlashCatalogue = new[] { new SlashCommand("/compact", "", SlashRouteKind.Unavailable) },
            SlashRunner = (_, _) => new RemoteMirrorServer.SlashOutcome(
                MirrorProtocol.ViaRefused, "a message from here arrives as a teammate's request, with \"quotes\" and ünicode"),
        };
        harness.AddSession("job-hunter", WriteTranscript("s5.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/compact", slash: true);

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
        Assert.Equal("a message from here arrives as a teammate's request, with \"quotes\" and ünicode", outcome.Why);
    }

    [Fact]
    public async Task ARefusalWithNoReasonStillSaysSomething()
    {
        var harness = new Harness(_dir, wireSlash: true)
        {
            SlashCatalogue = new[] { new SlashCommand("/x", "", SlashRouteKind.Unavailable) },
            SlashRunner = (_, _) => new RemoteMirrorServer.SlashOutcome(MirrorProtocol.ViaRefused, null),
        };
        harness.AddSession("job-hunter", WriteTranscript("s6.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/x", slash: true);

        Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Why));
    }

    [Fact]
    public async Task ACatalogueSeamThatThrowsLeavesTheEntryWithNoCommandsRatherThanNoRoster()
    {
        var harness = new Harness(_dir, wireSlash: true) { SlashCatalogueThrows = true };
        harness.AddSession("job-hunter", WriteTranscript("boom.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var entry = harness.Client.StateFor("job-hunter").Entry!;

        Assert.True(entry.HasTranscript);
        Assert.Empty(entry.Commands!);
        Assert.Empty(entry.CommandRoutes!);
    }

    // CB-306's second reopen: on the mini a session whose cwd was under
    // ~/Documents made the catalogue scan's opendir never return, on the pump
    // thread, and no HELLO was answered again. Here the scan blocks for ever
    // through the real SlashCatalogueCache and the real resolver, and the
    // roster still arrives, carrying the built-ins in its place; once the scan
    // lets go, the next ask carries what it read.
    [Fact]
    public async Task AFolderWhoseScanNeverReturnsStillLetsTheRosterArrive()
    {
        using var release = new System.Threading.ManualResetEventSlim(false);
        var cache = new SlashCatalogueCache(new SlashCatalogueCache.Seams(
            (_, _) =>
            {
                release.Wait();
                return new[] { new SlashCommand("/compact", ""), new SlashCommand("/ship-it", "") };
            },
            SlashCommandCatalog.BuiltinsFor,
            () => DateTime.UtcNow,
            work => new System.Threading.Thread(() => work()) { IsBackground = true }.Start()));

        var harness = new Harness(_dir, wireSlash: true);
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => true, _ => false, _ => null,
            status => cache.Peek(status.Source, status.Cwd),
            (_, _) => Task.FromResult(true),
            (_, _, _) => Task.FromResult(MirrorSlashHost.ControlVerdict.Done)));
        harness.AddSession("lawyer-search", WriteTranscript("hung.jsonl", Conversation(2)));

        try
        {
            var hello = harness.HandshakeAsync("lawyer-search");
            Assert.Same(hello, await Task.WhenAny(hello, Task.Delay(TimeSpan.FromSeconds(20))));
            await hello;

            var entry = harness.Client.StateFor("lawyer-search").Entry!;
            Assert.True(entry.HasTranscript);
            Assert.Contains("/color", entry.Commands!);
            Assert.DoesNotContain("/ship-it", entry.Commands!);

            // A second ask while the scan is still stuck neither waits nor
            // starts another scan.
            var again = harness.Client.AskWhatTheyHaveAsync(harness.Peers);
            Assert.Same(again, await Task.WhenAny(again, Task.Delay(TimeSpan.FromSeconds(20))));
            Assert.Equal(1, cache.InFlight);

            release.Set();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (cache.InFlight > 0 && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(5);

            await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
            Assert.Contains("/ship-it", harness.Client.StateFor("lawyer-search").Entry!.Commands!);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ARunnerThatThrowsIsAnsweredAsARefusalNotATornDownLink()
    {
        var harness = new Harness(_dir, wireSlash: true)
        {
            SlashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) },
            SlashRunnerThrows = true,
        };
        harness.AddSession("job-hunter", WriteTranscript("s7.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
    }

    [Fact]
    public async Task ASlashLineIsTypedWhenThereIsAPaneAndNoRunnerIsWired()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("s8.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        Assert.Equal(MirrorProtocol.ViaTyped, outcome.Via);
        Assert.Equal("/color pink", Assert.Single(harness.Typed).Text);
    }

    [Fact]
    public async Task ASlashLineIsRefusedWhenThereIsNoPaneAndNoRunnerIsWired()
    {
        var harness = new Harness(_dir) { CanType = false };
        harness.AddSession("job-hunter", WriteTranscript("s9.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
        Assert.Equal(SlashRouting.PeerSocketReason, outcome.Why);
        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task ASlashLineIsRefusedWhenThePaneRefusesTheKeystrokes()
    {
        var harness = new Harness(_dir) { TypeFails = true };
        harness.AddSession("job-hunter", WriteTranscript("s10.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
    }

    [Fact]
    public async Task ASlashLineIsStillRefusedWhenReplyingIsOffOnTheFarMachine()
    {
        var harness = new Harness(_dir, wireSlash: true)
        {
            SlashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) },
            SlashRunner = (_, _) => new RemoteMirrorServer.SlashOutcome(MirrorProtocol.ViaControl, null),
            ReplyEnabled = false,
        };
        harness.AddSession("job-hunter", WriteTranscript("s11.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        Assert.Equal(MirrorProtocol.ErrReplyOff, outcome.Error);
        Assert.Empty(harness.SlashRan);
    }

    // A headless job with a Remote Control bridge and no pane, through the real
    // far resolver rather than a canned runner: /color is a control request,
    // /compact is a command that cannot run there, and both are said so across
    // the link. The only fakes are at the machine's edges.
    [Fact]
    public async Task APanelessBridgedJobRunsControlCommandsAndRefusesTheRestThroughTheRealResolver()
    {
        var posted = new List<(string Subtype, string Color)>();
        var harness = new Harness(_dir, wireSlash: true) { CanType = false };
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => false, _ => false, _ => "session_01ABCDEFGHJKMNPQRSTVWXYZ12",
            _ => new[] { new SlashCommand("/compact", ""), new SlashCommand("/color", "") },
            (_, _) => Task.FromResult(false),
            (_, subtype, request) =>
            {
                posted.Add((subtype, (string?)request["color"] ?? ""));
                return Task.FromResult(MirrorSlashHost.ControlVerdict.Done);
            }));
        harness.AddSession("job-hunter", WriteTranscript("real.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var entry = harness.Client.StateFor("job-hunter").Entry!;
        Assert.Contains("/compact", entry.Commands!);
        Assert.Equal("unavailable", entry.CommandRoutes![entry.Commands!.ToList().IndexOf("/compact")]);
        Assert.Equal("control", entry.CommandRoutes![entry.Commands!.ToList().IndexOf("/color")]);
        // The panel offers only what runs.
        var offeredNames = ChatPanel.OfferedCommands(RemoteControlSessions.CommandsFrom(entry)).Select(c => c.Name);
        Assert.Contains("/color", offeredNames);
        Assert.DoesNotContain("/compact", offeredNames);
        // ...but it is still a known command, so typing it is refused, not sent.
        Assert.Contains(RemoteControlSessions.CommandsFrom(entry), c => c.Name == "/compact");

        var ran = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);
        Assert.Equal(MirrorProtocol.ViaControl, ran.Via);
        Assert.Equal(("set_color", "pink"), Assert.Single(posted));

        var refused = await harness.Client.SendInputDetailedAsync("job-hunter", "/compact", slash: true);
        Assert.Equal(MirrorProtocol.ViaRefused, refused.Via);
        Assert.Equal(SlashRouting.PeerMessageReason, refused.Why);
        Assert.Single(posted);
        Assert.Empty(harness.Typed);
    }

    // CB-306's product-readiness round: the far side's gate is its own
    // bridge-commands setting, through the real GatedPost the live server
    // wires. On, the command is posted to the job's bridge; off, it is refused
    // across the link with the sentence naming the toggle, and nothing is
    // posted. Only the post itself is a fake.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheFarSideGatesControlCommandsOnItsOwnBridgeCommandsSetting(bool enabled)
    {
        const string bridge = "session_01ABCDEFGHJKMNPQRSTVWXYZ12";
        var posted = new List<(string Bridge, string Subtype)>();
        var harness = new Harness(_dir, wireSlash: true) { CanType = false };
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => false, _ => false, _ => bridge,
            _ => new[] { new SlashCommand("/color", "") },
            (_, _) => Task.FromResult(false),
            MirrorSlashHost.GatedPost(
                () => enabled,
                _ => bridge,
                _ => "2.1.318",
                (_, id, request) =>
                {
                    posted.Add((id, (string?)request["subtype"] ?? ""));
                    return Task.FromResult(new CloudTurnSender.ControlAttempt(null, null));
                })));
        harness.AddSession("job-hunter", WriteTranscript("gate-" + enabled + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        if (enabled)
        {
            Assert.Equal(MirrorProtocol.ViaControl, outcome.Via);
            Assert.Equal((bridge, "set_color"), Assert.Single(posted));
        }
        else
        {
            Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
            Assert.Equal(LocalCliChatSession.BridgeCommandsOffHint, outcome.Why);
            Assert.Empty(posted);
        }
        Assert.Empty(harness.Typed);
    }

    // CB-306's product-readiness round: a control request now waits up to
    // five seconds for the far CLI's answer, and the production pump
    // (PeerMirrorHost) awaits HandleAsync one frame at a time, so a slash
    // INPUT must not hold HandleAsync for that long. Driven the way the pump
    // drives it: HandleAsync returns while the post is still waiting, and the
    // OK reply with the verdict arrives once it is released. Negative control,
    // run once while writing it: with the slash awaited inline, HandleAsync
    // did not return within the window and this failed.
    [Fact]
    public async Task ASlashInputDoesNotHoldTheFrameLoopWhileItsAnswerIsAwaited()
    {
        const string bridge = "session_01ABCDEFGHJKMNPQRSTVWXYZ12";
        var release = new TaskCompletionSource<CloudTurnSender.ControlAttempt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new Harness(_dir, wireSlash: true) { CanType = false };
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => false, _ => false, _ => bridge,
            _ => new[] { new SlashCommand("/color", "") },
            (_, _) => Task.FromResult(false),
            MirrorSlashHost.GatedPost(() => true, _ => bridge, _ => null, (_, _, _) => release.Task)));
        harness.AddSession("job-hunter", WriteTranscript("stall.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");
        harness.ToClient.Clear();

        var input = MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
            MirrorProtocol.Input, "slash001",
            new Dictionary<string, string>
            {
                ["n"] = MirrorProtocol.Encode("job-hunter"),
                [MirrorProtocol.SlashField] = "1",
            },
            System.Text.Encoding.UTF8.GetBytes("/color pink")))!;

        try
        {
            var handled = harness.Server.HandleAsync(Harness.NearRelay, input);
            Assert.Same(handled, await Task.WhenAny(handled, Task.Delay(TimeSpan.FromSeconds(5))));
            await handled;
            Assert.Empty(harness.ToClient);

            release.SetResult(new CloudTurnSender.ControlAttempt(null, null, true));
            await harness.Server.SlashInFlight;

            var reply = MirrorProtocol.TryParseFrame(Assert.Single(harness.ToClient))!;
            Assert.Equal(MirrorProtocol.Ok, reply.Type);
            Assert.Equal("slash001", reply.Id);
            Assert.Contains(";" + MirrorProtocol.VerdictField + "=" + MirrorProtocol.VerdictDone, Assert.Single(harness.ToClient));
        }
        finally
        {
            release.TrySetResult(new CloudTurnSender.ControlAttempt(null, null));
        }
    }

    // CB-306's product-readiness round: the far side's verdict on a control
    // request crosses the real link in the reply's `verdict` field, through
    // the real GatedPost and resolver, with only the HTTP post faked.
    [Theory]
    [InlineData(true, MirrorProtocol.VerdictDone)]
    [InlineData(false, MirrorProtocol.VerdictUnconfirmed)]
    public async Task TheFarCliVerdictCrossesTheLink(bool confirmed, string expected)
    {
        const string bridge = "session_01ABCDEFGHJKMNPQRSTVWXYZ12";
        var harness = new Harness(_dir, wireSlash: true) { CanType = false };
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => false, _ => false, _ => bridge,
            _ => new[] { new SlashCommand("/color", "") },
            (_, _) => Task.FromResult(false),
            MirrorSlashHost.GatedPost(() => true, _ => bridge, _ => "2.1.318",
                (_, _, _) => Task.FromResult(new CloudTurnSender.ControlAttempt(null, null, confirmed)))));
        harness.AddSession("job-hunter", WriteTranscript("verdict-" + confirmed + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        Assert.Equal(MirrorProtocol.ViaControl, outcome.Via);
        Assert.Equal(expected, outcome.Verdict);
    }

    // CB-306's product-readiness round: the far CLI refusing a control
    // request reaches the near panel as a refusal that carries the far
    // session's Claude Code version and the one the requests were measured on.
    [Fact]
    public async Task AFarCliRejectionCrossesTheLinkWithBothVersions()
    {
        const string bridge = "session_01ABCDEFGHJKMNPQRSTVWXYZ12";
        var harness = new Harness(_dir, wireSlash: true) { CanType = false };
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => false, _ => false, _ => bridge,
            _ => new[] { new SlashCommand("/color", "") },
            (_, _) => Task.FromResult(false),
            MirrorSlashHost.GatedPost(() => true, _ => bridge, _ => "2.1.318",
                (_, _, _) => Task.FromResult(new CloudTurnSender.ControlAttempt(null,
                    "Unknown color \"teal\". Available: red, blue, green, yellow, purple, orange, pink, cyan, default")))));
        harness.AddSession("job-hunter", WriteTranscript("reject.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color teal", slash: true);

        Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
        Assert.StartsWith("Claude Code refused it: Unknown color \"teal\"", outcome.Why);
        Assert.EndsWith("This session runs Claude Code 2.1.318; Orbweaver's commands were measured on 2.1.317", outcome.Why);
    }

    // The roster carries the whole catalogue: a catalogue past the old 120-name
    // cut still lists its last name, so the near side knows it as a command.
    [Fact]
    public async Task ARosterCarriesACatalogueLongerThanOneHundredAndTwentyNames()
    {
        var harness = new Harness(_dir, wireSlash: true)
        {
            SlashCatalogue = Enumerable.Range(0, 400).Select(i => new SlashCommand($"/cmd{i}", "", SlashRouteKind.Unavailable)).ToList(),
        };
        harness.AddSession("job-hunter", WriteTranscript("long.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var entry = harness.Client.StateFor("job-hunter").Entry!;

        Assert.Equal(400, entry.Commands!.Count);
        Assert.Equal("/cmd399", entry.Commands![399]);
        Assert.Equal(400, entry.CommandRoutes!.Count);
    }

    // The old-far-Buddy fallback. Such a Buddy never sees the flag, so it
    // types the line as ordinary text — which is why the near side only sets
    // the flag after the roster carried route kinds.
    [Fact]
    public async Task AFarBuddyThatPredatesTheFlagTypesTheLineAsText()
    {
        var harness = new Harness(_dir) { FarPredatesSlash = true };
        harness.AddSession("job-hunter", WriteTranscript("s12.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "/color pink", slash: true);

        Assert.Null(outcome.Error);
        Assert.Null(outcome.Via);
        Assert.Equal("/color pink", Assert.Single(harness.Typed).Text);
    }

    [Fact]
    public async Task AnOrdinaryInputFrameCarriesNoSlashFlag()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("s13.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        await harness.Client.SendInputDetailedAsync("job-hunter", "hello");

        var input = harness.ToServer.Select(MirrorProtocol.TryParseFrame)
            .Single(f => f is { Type: MirrorProtocol.Input })!;
        Assert.False(input.Fields.ContainsKey(MirrorProtocol.SlashField));
    }

    // --- CB-105: delivering to a session with no pane at all --------------------

    [Fact]
    public async Task TypingWithNoPaneFallsBackToDeliveringOverMessaging()
    {
        var path = WriteTranscript("headless.jsonl", Conversation(2));

        var harness = new Harness(_dir, wireDelivery: true)
        {
            CanType = false,
            CanDeliverAnswer = true,
            DeliverAgentStatus = "working"
        };
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "hello");

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaMessage, outcome.Via);
        Assert.Equal("working", outcome.AgentStatus);
        Assert.Equal("hello", Assert.Single(harness.Delivered).Text);
        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task DeliveryToASessionTheRegistryNoLongerKnowsIsRefused()
    {
        var path = WriteTranscript("gone.jsonl", Conversation(2));

        var harness = new Harness(_dir, wireDelivery: true)
        {
            CanType = false,
            CanDeliverAnswer = true,
            DeliverResult = DeliveryResult.NoRegistryEntry
        };
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "hello");

        Assert.Equal(MirrorProtocol.ErrNotRegistered, outcome.Error);
    }

    // DeliveryResult is internal, so it cannot ride a [Theory]'s InlineData on
    // a public test method — one Fact per arm, matching how
    // SessionMessengerTests already covers the same enum.
    [Fact]
    public async Task ASocketRefusalIsReportedAsErrDeliverFailed() =>
        await AssertDeliverFailed(DeliveryResult.SocketRefused);

    [Fact]
    public async Task AWriteFailureIsReportedAsErrDeliverFailed() =>
        await AssertDeliverFailed(DeliveryResult.WriteFailed);

    [Fact]
    public async Task AnUnsupportedProtocolIsReportedAsErrDeliverFailed() =>
        await AssertDeliverFailed(DeliveryResult.UnsupportedProtocol);

    private async Task AssertDeliverFailed(DeliveryResult result)
    {
        var path = WriteTranscript($"refused-{result}.jsonl", Conversation(2));

        var harness = new Harness(_dir, wireDelivery: true)
        {
            CanType = false,
            CanDeliverAnswer = true,
            DeliverResult = result
        };
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "hello");

        Assert.Equal(MirrorProtocol.ErrDeliverFailed, outcome.Error);
    }

    [Fact]
    public async Task ADeliverySeamThatThrowsIsCaughtRatherThanKillingTheConnection()
    {
        var path = WriteTranscript("throws.jsonl", Conversation(2));

        var harness = new Harness(_dir, wireDelivery: true)
        {
            CanType = false,
            CanDeliverAnswer = true,
            DeliverThrows = true
        };
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "hello");

        Assert.Equal(MirrorProtocol.ErrDeliverFailed, outcome.Error);
    }

    [Fact]
    public async Task ARosterOffersDeliveryWhenTheSeamSaysSo()
    {
        var path = WriteTranscript("offers-deliver.jsonl", Conversation(2));

        var harness = new Harness(_dir, wireDelivery: true) { CanType = false, CanDeliverAnswer = true };
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");

        Assert.True(harness.Client.StateFor("job-hunter").Entry!.CanDeliver);
    }

    [Fact]
    public async Task ARosterCarriesThePersonaResolvedOnTheServingMachine()
    {
        // The receiver has no access to this directory. This assertion reaches
        // the same result only because RemoteMirrorServer resolved the local
        // CLAUDE.md before serialising the roster.
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), """
            ## Persona
            **Name:** Faraday
            - Voice: Samantha (Kokoro TTS, rate 1.2)
            """);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("persona.jsonl", Conversation(2)));

        await harness.HandshakeAsync("job-hunter");

        var persona = harness.Client.StateFor("job-hunter").Entry!.Persona;
        Assert.NotNull(persona);
        Assert.Equal("Faraday", persona!.Name);
        Assert.Equal("Samantha", persona.Voice);
        Assert.Equal(1.2, persona.Rate);
    }

    // CB-306's second reopen: the persona files live in the same folders the
    // slash catalogue walk froze on, and were read on the pump right after it.
    // Here the persona read blocks for ever through the real PeerPersonaCache;
    // the roster still arrives, with no persona on the entry, and once the read
    // lets go the next ask carries the persona from the real resolver.
    [Fact]
    public async Task APersonaFolderWhoseReadNeverReturnsStillLetsTheRosterArrive()
    {
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), """
            ## Persona
            **Name:** Faraday
            - Voice: Samantha (Kokoro TTS, rate 1.2)
            """);

        using var release = new System.Threading.ManualResetEventSlim(false);
        var harness = new Harness(_dir);
        harness.PersonaCache = new PeerPersonaCache(
            (source, cwd, agent, dirs) =>
            {
                release.Wait();
                return RemoteMirrorServer.ReadPeerPersona(source, cwd, agent, dirs);
            },
            () => DateTime.UtcNow,
            OffThread.OnOwnThread,
            PeerAvatarStore.Shared.ById);
        harness.AddSession("lawyer-search", WriteTranscript("hung-persona.jsonl", Conversation(2)));

        try
        {
            var hello = harness.HandshakeAsync("lawyer-search");
            Assert.Same(hello, await Task.WhenAny(hello, Task.Delay(TimeSpan.FromSeconds(20))));
            await hello;

            var entry = harness.Client.StateFor("lawyer-search").Entry!;
            Assert.True(entry.HasTranscript);
            Assert.Null(entry.Persona);
            Assert.Equal(1, harness.PersonaCache.InFlight);

            release.Set();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (harness.PersonaCache.InFlight > 0 && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(5);

            await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
            var persona = harness.Client.StateFor("lawyer-search").Entry!.Persona;
            Assert.NotNull(persona);
            Assert.Equal("Faraday", persona!.Name);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task TypingIntoASessionTheFarBuddyHasNeverHeardOfIsRefused()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("known.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        // Known to the client's roster, gone from the far machine by the time
        // the message arrives.
        harness.RemoveSession("job-hunter");

        Assert.Equal(MirrorProtocol.ErrNoSession, await harness.Client.SendInputAsync("job-hunter", "hello"));
        Assert.Empty(harness.Typed);
    }

    // --- the roster ------------------------------------------------------------------

    [Fact]
    public async Task TheFarBuddyAnswersOnlyAboutTheSessionsItWasAskedAbout()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("a.jsonl", Conversation(2)));
        harness.AddSession("private-thing", WriteTranscript("b.jsonl", Conversation(2)));

        await harness.Client.DiscoverAsync(harness.Peers, new[] { "job-hunter" });

        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Available,
            harness.Client.StateFor("job-hunter").Availability);

        // Never asked about, so never mentioned — a session with Remote Control
        // off is deliberately invisible to the other machine, and a roster is no
        // place to undo that.
        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Unknown,
            harness.Client.StateFor("private-thing").Availability);
    }

    // Cannot read and cannot type: no transcript and no pane is settled.
    [Fact]
    public async Task ASessionTheFarBuddyCannotReadOrTypeIntoIsSettledAsNoLiveView()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", Path.Combine(_dir, "does-not-exist.jsonl"));
        harness.Paneless.Add("job-hunter");

        await harness.Client.DiscoverAsync(harness.Peers, new[] { "job-hunter" });

        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Unavailable,
            harness.Client.StateFor("job-hunter").Availability);
    }

    // CB-357: the same missing file with a pane is a session that has not been
    // spoken to yet, and is offered.
    [Fact]
    public async Task ASessionWithAPaneAndNoFileYetIsOfferedNotSettledAsNoLiveView()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", Path.Combine(_dir, "does-not-exist.jsonl"));

        await harness.Client.DiscoverAsync(harness.Peers, new[] { "job-hunter" });

        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Available,
            harness.Client.StateFor("job-hunter").Availability);
    }

    // No Buddy over there at all — the ordinary case for a bare peer or a
    // session on a phone. Settled rather than left unknown, so the panel can say
    // "no live view" instead of sitting on "checking…" for ever.
    [Fact]
    public async Task WithNoBuddyOnTheOtherMachineEveryNameIsSettledAsNoLiveView()
    {
        var harness = new Harness(_dir);

        // Nobody to ask. Over the relay this was said with a peer list holding
        // the session but no Buddy; over a link it is said by being connected to
        // no machines, which is the same fact with the indirection removed.
        await harness.Client.DiscoverAsync(Array.Empty<string>(), new[] { "job-hunter" });

        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Unavailable,
            harness.Client.StateFor("job-hunter").Availability);
    }

    // **This used to assert that a relay reading "offline" was not mistaken for
    // a live Buddy, and that state no longer exists.** A relay was a
    // registration that outlived the process behind it, so the list could name
    // something that was not there; a connection cannot. A machine is connected
    // or it is not, and the case above — nobody to ask — is now the whole of it.
    //
    // Kept as a note rather than deleted silently, because "a test disappeared"
    // and "a state stopped being possible" look identical in a diff.
    //
    // What still needs asserting is that a session Buddy *has* is not settled
    // as unavailable merely because a different name went unanswered, which is
    // the surviving half of the same worry.
    [Fact]
    public async Task OneNameGoingUnansweredDoesNotSettleAnother()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("c.jsonl", Conversation(2)));

        await harness.Client.DiscoverAsync(
            new[] { Harness.FarRelay }, new[] { "job-hunter", "never-heard-of-it" });

        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Available,
            harness.Client.StateFor("job-hunter").Availability);

        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Unavailable,
            harness.Client.StateFor("never-heard-of-it").Availability);
    }

    // The far Buddy reads the command list off its own disk, which is how a
    // built-in becomes offerable again: it genuinely runs now, because the send
    // is typed into that CLI's input line.
    [Fact]
    public async Task TheRosterCarriesWhatTheFarSessionCanActuallyRun()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("d.jsonl", Conversation(2)));

        await harness.HandshakeAsync("job-hunter");

        var entry = harness.Client.StateFor("job-hunter").Entry;

        Assert.NotNull(entry);
        Assert.NotNull(entry!.Commands);
        Assert.Contains("/color", entry.Commands!);
        Assert.True(entry.HasTranscript);
        Assert.True(entry.HasPane);
    }

    // --- a conversation, not just a process ---------------------------------------

    // A session nobody has spoken to since yesterday is offered parked.
    //
    // **Measured on real machines and not reproducible any other way.** The Mac
    // mini had two sessions both called `job-hunter-mac-mini`, both with a live
    // process, both listed by `claude agents` — and one of them had last been
    // spoken to 23 hours earlier. The trap this pins is the one that makes it
    // hard to see: the quiet session's transcript had been *written six
    // minutes earlier*. Remote Control's bridge keeps poking the file of a
    // session it is attached to, with rows carrying no timestamp at all — so
    // file mtime, process liveness and registry presence all agreed it was in
    // use. Only the newest turn did not. The fixture below is that exact shape.
    //
    // CB-307: such a session used to be left out of the roster entirely, which
    // gave a long-lived quiet session no orb at all on a peer. It is now
    // offered, and flagged parked so the near side draws it dimmed; the server
    // logs it under hello-parked, and the hello-abandoned key is gone.
    [Fact]
    public async Task ASessionNobodyHasSpokenToSinceYesterdayIsOfferedParked()
    {
        var stale = WriteTranscript("abandoned.jsonl",
            Conversation(2).Concat(Enumerable.Range(0, 40).Select(BridgeRow)));

        var harness = new Harness(_dir);
        var said = new List<string>();
        harness.Server.QuietLog = (what, _) => said.Add(what);
        harness.AddSession("job-hunter", stale);

        // A day after the rows, rather than a minute. Nothing else changes.
        harness.Server.Now = () => LiveAt.AddHours(23);

        await harness.Client.DiscoverAsync(new[] { Harness.FarRelay }, new[] { "job-hunter" });

        var state = harness.Client.StateFor("job-hunter");
        Assert.Equal(RemoteMirrorClient.MirrorAvailability.Available, state.Availability);
        Assert.True(state.Entry!.Parked);
        Assert.Contains("hello-parked:job-hunter", said);
        Assert.DoesNotContain(said, w => w.StartsWith("hello-abandoned", StringComparison.Ordinal));
    }

    // ...and the same session, an hour later rather than a day, is not parked.
    //
    // The other half of the boundary, and the mistake this must not repeat:
    // CB-74 removed a filter that keyed off the status file's heartbeat, which
    // stops for a session that is merely idle — so it hid sessions that were
    // alive and waiting. Walking away for an hour is not leaving a
    // conversation, and the field is absent rather than false.
    [Fact]
    public async Task ASessionSpokenToWithinTheHourStillIs()
    {
        var recent = WriteTranscript("still-warm.jsonl",
            Conversation(2).Concat(Enumerable.Range(0, 40).Select(BridgeRow)));

        var harness = new Harness(_dir);
        var said = new List<string>();
        harness.Server.QuietLog = (what, _) => said.Add(what);
        harness.AddSession("job-hunter", recent);

        harness.Server.Now = () => LiveAt.AddHours(1);

        await harness.Client.DiscoverAsync(new[] { Harness.FarRelay }, new[] { "job-hunter" });

        var state = harness.Client.StateFor("job-hunter");
        Assert.Equal(RemoteMirrorClient.MirrorAvailability.Available, state.Availability);
        Assert.Null(state.Entry!.Parked);
        Assert.Empty(said);
    }

    // CB-307's one remaining hide: a quiet copy beside a live copy of the same
    // name. Two registry rows answer to `job-hunter` (Offer qualifies their
    // names); the live one is offered and the quiet one is not, and the server
    // says so once under hello-duplicate.
    [Fact]
    public async Task AQuietCopyBesideALiveCopyOfTheSameNameIsSuppressed()
    {
        var harness = new Harness(_dir);
        var said = new List<string>();
        harness.Server.QuietLog = (what, _) => said.Add(what);
        harness.AddSession("job-hunter", WriteTranscript("dup-live.jsonl", Conversation(2)));
        var live = harness.SessionIdOf("job-hunter");
        harness.AddSession("job-hunter", WriteTranscript("dup-quiet.jsonl", new[] { DayOldTurn }));
        var quiet = harness.SessionIdsOf("job-hunter").Single(id => id != live);

        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("dup1"));
        var known = MirrorProtocol.DecodeRoster(ReassembledPayload(harness.ToClient, "dup1"))!.ToList();

        var entry = Assert.Single(known);
        Assert.Equal(RemoteMirrorServer.RouteFor(live), entry.Route);
        Assert.Null(entry.Parked);
        Assert.DoesNotContain(known, e => e.Route == RemoteMirrorServer.RouteFor(quiet));
        Assert.Contains("hello-duplicate:job-hunter", said);
        Assert.DoesNotContain(said, w => w.StartsWith("hello-abandoned", StringComparison.Ordinal));
    }

    // ...and two quiet copies are both offered, both parked: there is nothing
    // to prefer one over the other.
    [Fact]
    public async Task TwoQuietCopiesAreBothOfferedParked()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("dup-quiet-a.jsonl", new[] { DayOldTurn }));
        harness.AddSession("job-hunter", WriteTranscript("dup-quiet-b.jsonl", new[] { DayOldTurn }));

        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("dup2"));
        var known = MirrorProtocol.DecodeRoster(ReassembledPayload(harness.ToClient, "dup2"))!.ToList();

        Assert.Equal(2, known.Count);
        Assert.All(known, e => Assert.True(e.Parked));
    }

    // The wire, both directions, on bytes the server really served. Stripping
    // the one field from a parked roster gives back exactly the bytes of the
    // same roster unparked — which is both what an older Buddy reads (it
    // ignores the member, and decodes the same entries) and why the hash moves
    // when, and only when, a session flips: that is how a peer learns a parked
    // session has cleared.
    [Fact]
    public async Task ParkedIsOneOptionalFieldOnTheWireAndMovesTheHash()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("wire.jsonl", Conversation(2)));

        harness.Server.Now = () => LiveAt.AddHours(23);
        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("wire1"));
        var parkedRaw = MirrorProtocol.Gunzip(ReassembledPayload(harness.ToClient, "wire1"));

        harness.Server.Now = () => LiveAt;
        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("wire2"));
        var liveRaw = MirrorProtocol.Gunzip(ReassembledPayload(harness.ToClient, "wire2"));

        var parkedText = Encoding.UTF8.GetString(parkedRaw);
        Assert.Contains(",\"parked\":true", parkedText);
        Assert.DoesNotContain("parked", Encoding.UTF8.GetString(liveRaw));
        Assert.Equal(Encoding.UTF8.GetString(liveRaw), parkedText.Replace(",\"parked\":true", ""));

        Assert.NotEqual(MirrorProtocol.Hash(parkedRaw), MirrorProtocol.Hash(liveRaw));

        // And an older roster (no field) read by this Buddy is not parked.
        var older = MirrorProtocol.DecodeRoster(MirrorProtocol.Gzip(liveRaw))!;
        Assert.Null(Assert.Single(older).Parked);
    }

    // The cost claim behind LastTurnCache: a peer asks every ten seconds, and
    // an unchanged transcript is read once, not once per ask. The cache is
    // the server's seam, with the real disk arms and the read counted.
    [Fact]
    public async Task RepeatedHellosReadAnUnchangedTranscriptOnce()
    {
        var reads = 0;
        var cache = new LastTurnCache(LastTurnCache.RealLengthOf, path =>
        {
            reads++;
            return TranscriptReader.TailLines(path, LastTurnCache.TailBytes);
        });

        var harness = new Harness(_dir, lastTurns: cache);
        var path = WriteTranscript("read-once.jsonl", Conversation(2));
        harness.AddSession("job-hunter", path);

        for (var i = 0; i < 3; i++)
            await harness.Server.HandleAsync(Harness.NearRelay, OldHello("once" + i));
        Assert.Equal(1, reads);

        File.AppendAllText(path, Row("user", "u9", "back again") + "\n");
        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("once9"));
        Assert.Equal(2, reads);
    }

    // CB-307: Codex and Grok sessions are never offered parked. Their real
    // transcripts hold no Claude-shaped turn rows (the first rows below are
    // the shapes measured on real files), and the host's scan only reads
    // last turns for Claude Code — so the server says "not parked" outright.
    // The Claude-shaped day-old row is there to make that a decision rather
    // than an accident of the fixture: it would park a Claude Code session,
    // and the Claude Code control beside them, on the same clock with the
    // same row, is parked.
    [Fact]
    public async Task CodexAndGrokSessionsAreNeverOfferedParked()
    {
        var dayOld = new[]
        {
            "{\"timestamp\":\"2026-08-15T10:00:00Z\",\"type\":\"response_item\",\"payload\":{}}",
            "{\"timestamp\":\"2026-08-15T10:00:01Z\",\"update\":{}}",
            DayOldTurn,
        };

        var harness = new Harness(_dir);
        harness.AddCodexSession("codex quiet", WriteTranscript("codex-quiet.jsonl", dayOld));
        harness.AddCodexSession("grok quiet", WriteTranscript("grok-quiet.jsonl", dayOld), SessionSource.Grok);
        harness.AddSession("claude quiet", WriteTranscript("claude-quiet.jsonl", dayOld));

        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("cg1"));
        var known = MirrorProtocol.DecodeRoster(ReassembledPayload(harness.ToClient, "cg1"))!.ToList();

        Assert.Equal(3, known.Count);
        Assert.Null(known.Single(e => e.Name == "codex quiet").Parked);
        Assert.Null(known.Single(e => e.Name == "grok quiet").Parked);
        Assert.True(known.Single(e => e.Name == "claude quiet").Parked);
    }

    // --- CB-307 addendum item 3: answering a dialog over the link -------------

    // The real (redacted) AskUserQuestion form on the far pane: the near side
    // learns the far Buddy answers prompts, reads the form, and one click
    // presses exactly that option's key there — and nothing else.
    [Fact]
    public async Task AFarFormIsReadAndOneClickPressesExactlyItsKey()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniAskForm };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        harness.AddSession("evidence", WriteTranscript("ask.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");

        Assert.True(harness.Client.SpeaksPrompts("evidence"));

        var (prompt, error) = await harness.Client.FetchPromptAsync("evidence");
        Assert.Null(error);
        Assert.Equal(6, prompt!.Options.Count);
        Assert.Equal(4, prompt.Tabs!.Count);
        Assert.Equal("5", prompt.FreeTextKey);

        Assert.Null(await harness.Client.AnswerPromptAsync("evidence", "2", prompt.Fingerprint));
        Assert.Equal(new[] { "2" }, harness.Pressed);
        Assert.Empty(harness.Typed);

        // Logged by key and fingerprint, never by what an option says.
        Assert.Contains(log, l => l.EndsWith("key=2 -> ok"));
        Assert.DoesNotContain(log, l => prompt.Options.Any(o => l.Contains(o.Label)));
    }

    // CB-407: a form squeezed to twelve columns with its top still on screen. Its free-text
    // row wrapped ("Type somethi ng."), the form reader missed it and declined, and the far
    // side served the screen as a plain dialog: title "prefer?", options "Apple Apple", "Type
    // somethi ng.", "Chat". The question and labels are the transcript's, whole, at any width,
    // and the fingerprint is the 80-column form's, so an answer made at either lands.
    [Fact]
    public async Task ATwelveColumnFormIsServedWithTheTranscriptsQuestionAndLabels()
    {
        var harness = new Harness(_dir) { Screen = Cb407Captures.Screen("mirror-form-12col-pane") };
        harness.AddSession("evidence", Cb407Captures.PathOf("mirror-form-12col-transcript-row.jsonl"));
        await harness.HandshakeAsync("evidence");

        var (prompt, error) = await harness.Client.FetchPromptAsync("evidence");

        Assert.Null(error);
        Assert.Equal("Which fruit do you prefer?", prompt!.Title);
        Assert.Equal(["Apple", "Banana", "Cherry", "Type something.", "Chat about this"], prompt.Options.Select(o => o.Label));
        Assert.Equal(["1", "2", "3", "4", "5"], prompt.Options.Select(o => o.Key));
        Assert.Equal("4", prompt.FreeTextKey);

        // The same question at 80 columns, with its own transcript row, is the same prompt.
        harness.Screen = Cb407Captures.Screen("mirror-form-80col-pane");
        var wide = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;
        Assert.Equal(wide.Fingerprint, prompt.Fingerprint);

        harness.Screen = Cb407Captures.Screen("mirror-form-12col-pane");
        Assert.Null(await harness.Client.AnswerPromptAsync("evidence", "2", prompt.Fingerprint));
        Assert.Equal(new[] { "2" }, harness.Pressed);
    }

    // CB-373: a peer asked for the prompt of a session showing a single-select AskUserQuestion
    // and was answered no-prompt. The pane and the transcript row are the real capture from the
    // Mac mini, byte for byte; the session's host-side status is `waiting`, as the hook wrote it.
    // The exchange runs the real server and the real client over the protocol: what the peer
    // gets back is the question with its three options, and the roster it holds says waiting.
    [Fact]
    public async Task APeerIsOfferedASingleSelectDialogFromTheRealCapture()
    {
        var harness = new Harness(_dir) { Screen = Cb373Captures.Screen("askform-single-100x40") };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        harness.AddSession("ask", Cb373Captures.PathOf("askform-single-pending.jsonl"), s => s.State = "waiting");
        await harness.HandshakeAsync("ask");

        Assert.True(harness.Client.SpeaksPrompts("ask"));
        Assert.Equal("waiting", harness.Client.StateFor("ask").Entry!.Status);

        var (prompt, error) = await harness.Client.FetchPromptAsync("ask");

        Assert.Null(error);
        Assert.Contains("Which database should the project use?", prompt!.Title);
        Assert.False(prompt.MultiSelect);
        foreach (var label in new[] { "Postgres", "SQLite", "MySQL" })
            Assert.Contains(prompt.Options, o => o.Label.Contains(label));
        Assert.Contains(log, l => l.Contains("-> ok") && l.EndsWith("call=yes"));
    }

    // CB-557: Claude Code 2.1.346 draws a multi-select tab's footer "space to toggle · esc to cancel", with
    // no "Enter to select", and the relay answered no-prompt (`no-dialog no-footer`). The pane and the pending
    // transcript are real captures of a two-question form (Q1 multi, Q2 single) at 64 columns; the exchange is
    // the real server and client over the protocol, and a peer is given the first question with its four boxes.
    [Theory]
    [InlineData("c-two-tab1-w64")]
    [InlineData("c-two-tab1-w100")]
    [InlineData("c-two-tab1-w32")]
    public async Task APeerIsOfferedTheTwoQuestionFormClaudeCode2_1_346Draws(string pane)
    {
        var harness = new Harness(_dir) { Screen = Cb557Captures.Screen(pane) };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        harness.AddSession("ask", Cb557Captures.PathOf("c-two-tab1.jsonl"), s => s.State = "waiting");
        await harness.HandshakeAsync("ask");

        var (prompt, error) = await harness.Client.FetchPromptAsync("ask");

        Assert.Null(error);
        Assert.Contains("Send what?", prompt!.Title);
        Assert.True(prompt.MultiSelect);
        Assert.Equal(["Report", "Photos", "Invoice", "Notes", "Type something else"], prompt.Options.Select(o => o.Label));
        Assert.Contains(log, l => l.Contains("-> ok") && l.EndsWith("call=yes"));
    }

    // Negative control: the same session and transcript with the footer row cut off the pane never reads
    // the transcript (`call=no:no-footer`, the wording of the 21:33:54 relay line on 1.0.20).
    [Fact]
    public async Task ThatForm_WithoutItsFooter_NeverReadsTheTranscript()
    {
        var withoutFooter = string.Join("\n", Cb557Captures.Screen("c-two-tab1-w64").Split('\n')
            .Where(l => !l.Contains("space to toggle")));
        var harness = new Harness(_dir) { Screen = withoutFooter };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        harness.AddSession("ask", Cb557Captures.PathOf("c-two-tab1.jsonl"), s => s.State = "waiting");
        await harness.HandshakeAsync("ask");

        await harness.Client.FetchPromptAsync("ask");

        Assert.Contains(log, l => l.EndsWith("call=no:no-footer"));
        Assert.DoesNotContain(log, l => l.EndsWith("call=yes"));
    }

    // Negative control for the test above: the same session, status and transcript row, but the
    // pane is the capture with its dialog rows removed, so the peer is answered no-prompt.
    [Fact]
    public async Task ASingleSelectSessionWithNoDialogOnScreenIsAnsweredNoPrompt()
    {
        var lines = Cb373Captures.Screen("askform-single-100x40").Split('\n');
        var at = Array.FindIndex(lines, l => l.Contains("\u2610 Database"));
        Assert.True(at > 0);
        var harness = new Harness(_dir) { Screen = string.Join('\n', lines.Take(at - 1)) };
        harness.AddSession("ask", Cb373Captures.PathOf("askform-single-pending.jsonl"), s => s.State = "waiting");
        await harness.HandshakeAsync("ask");

        Assert.Equal(new RemoteMirrorClient.PromptOutcome(null, MirrorProtocol.ErrNoPrompt),
            await harness.Client.FetchPromptAsync("ask"));
    }

    // CB-407: the prompt log line says whether a transcript call was found, and when not which
    // condition failed, as a fixed word and never any content, on the ok line and the err line.
    [Theory]
    [InlineData("mirror-form-12col-pane", "mirror-form-12col-transcript-row.jsonl", true, "call=yes")]
    [InlineData("mirror-form-12col-pane", null, true, "call=no:no-pending-call")]        // a transcript with no pending call: served as the plain dialog
    public async Task The_prompt_log_line_names_whether_a_call_was_found(string screen, string? rows, bool ok, string expected)
    {
        var harness = new Harness(_dir) { Screen = Cb407Captures.Screen(screen) };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        harness.AddSession("evidence", rows is null ? WriteTranscript("plain.jsonl", Conversation(2)) : Cb407Captures.PathOf(rows));
        await harness.HandshakeAsync("evidence");

        await harness.Client.FetchPromptAsync("evidence");

        var line = Assert.Single(log, l => l.Contains("-> ok") || l.Contains("-> err"));
        Assert.Equal(ok, line.Contains("-> ok"));
        Assert.EndsWith(" " + expected, line);
        Assert.DoesNotContain("Apple", line);
    }

    [Fact]
    public async Task The_err_line_for_no_prompt_names_why_no_call_was_found()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MacPromptAfterEsc };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        harness.AddSession("evidence", WriteTranscript("plain2.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");

        await harness.Client.FetchPromptAsync("evidence");

        Assert.EndsWith($"-> err code={MirrorProtocol.ErrNoPrompt} call=no:no-footer", Assert.Single(log));
    }

    // CB-353: a far pane with the jira-board mod docked beside the chat serves the clean
    // prompt, identical to the one its hand-cut twin serves, and pressing a key on it works.
    [Theory]
    [InlineData("FormTwoTabMulti")]
    [InlineData("FormTwoTabSingle")]
    [InlineData("PermissionBoard")]
    public async Task AFarPaneWithASidePanelServesTheSamePromptAsItsHandCutTwin(string name)
    {
        var screen = SidePanelFixtures.All.First(f => f.Name == name).Screen;
        var harness = new Harness(_dir) { Screen = screen };
        harness.AddSession("evidence", WriteTranscript("side.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        var withPanel = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;

        harness.Screen = SidePanelFixtures.HandCut(screen);
        var twin = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;

        Assert.Equal(twin.Fingerprint, withPanel.Fingerprint);
        Assert.Equal(twin.Title, withPanel.Title);
        Assert.Equal(twin.Options.Select(o => (o.Key, o.Label)), withPanel.Options.Select(o => (o.Key, o.Label)));
        Assert.DoesNotContain(withPanel.Options, o => o.Label.Contains('│'));

        // The fingerprint is what the answer is checked against, so it works end to end.
        harness.Screen = screen;
        Assert.Null(await harness.Client.AnswerPromptAsync("evidence", withPanel.Options[0].Key, withPanel.Fingerprint));
    }

    // An answer chosen from a screen that has since moved on presses nothing.
    [Fact]
    public async Task AnAnswerToAScreenThatChangedIsRefusedAndPressesNothing()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniAskForm };
        harness.AddSession("evidence", WriteTranscript("moved.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        var prompt = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;

        // The first question was answered in the terminal: the next tab shows.
        harness.Screen = PaneFixtures.MiniAskForm.Replace("☐ xxx xxxx", "☒ xxx xxxx");

        Assert.Equal(MirrorProtocol.ErrPromptChanged,
            await harness.Client.AnswerPromptAsync("evidence", "1", prompt.Fingerprint));
        Assert.Empty(harness.Pressed);

        // And a dialog that went away altogether.
        harness.Screen = PaneFixtures.MacPromptAfterEsc;
        Assert.Equal(MirrorProtocol.ErrNoPrompt,
            await harness.Client.AnswerPromptAsync("evidence", "1", prompt.Fingerprint));
        Assert.Empty(harness.Pressed);
    }

    // --- CB-407: a request nobody answers in time is not "unsupported" ---------------

    // Two different failures, and the harness has one switch for each. DropRequests: the request
    // never reaches the far side (nothing is read, nothing pressed). DropReplies: the far side
    // gets it and does the work, and only its reply is lost or late, which is what both
    // machines' logs showed in the ticket: the mini served every PROMPT and its reply left
    // about ten seconds later, after the MacBook had given up.

    // The request is lost: the PROMPT is not answered within the timeout. The client reports
    // no-reply, not unsupported, and a later request on the same link, once requests arrive
    // again, is answered normally. Nothing latches on the client.
    [Fact]
    public async Task ALostPromptRequestIsNoReplyAndTheNextRequestIsAnsweredNormally()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniAskForm };
        harness.AddSession("evidence", WriteTranscript("lost-prompt-request.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        harness.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);

        harness.DropRequests = true;
        var (none, error) = await harness.Client.FetchPromptAsync("evidence");
        Assert.Null(none);
        Assert.Equal(MirrorProtocol.ErrNoReply, error);
        Assert.NotEqual(MirrorProtocol.ErrUnsupported, error);

        harness.DropRequests = false;
        harness.Client.TimeoutOverrideForTests = null;
        var (prompt, again) = await harness.Client.FetchPromptAsync("evidence");
        Assert.Null(again);
        Assert.NotNull(prompt);
    }

    // An ANSWER whose request never arrives: no-reply, and nothing was pressed.
    [Fact]
    public async Task ALostAnswerRequestIsNoReplyAndNothingIsPressed()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniAskForm };
        harness.AddSession("evidence", WriteTranscript("lost-answer-request.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        var prompt = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;
        harness.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);

        harness.DropRequests = true;
        var code = await harness.Client.AnswerPromptAsync("evidence", "2", prompt.Fingerprint);

        Assert.Equal(MirrorProtocol.ErrNoReply, code);
        Assert.Empty(harness.Pressed);
    }

    // The real case from the ticket's logs: the far side gets the PROMPT, serves it, and the
    // reply is late. The client reports no-reply and the next PROMPT is answered normally.
    [Fact]
    public async Task ALostPromptReplyIsNoReplyAndTheFarSideDidServeIt()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniAskForm };
        harness.AddSession("evidence", WriteTranscript("lost-prompt-reply.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        harness.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);
        var capturesBefore = harness.Captures;

        harness.DropReplies = true;
        var (none, error) = await harness.Client.FetchPromptAsync("evidence");

        Assert.Null(none);
        Assert.Equal(MirrorProtocol.ErrNoReply, error);
        Assert.True(harness.Captures > capturesBefore, "the far side read its pane: the request arrived");

        harness.DropReplies = false;
        harness.Client.TimeoutOverrideForTests = null;
        Assert.NotNull((await harness.Client.FetchPromptAsync("evidence")).Prompt);
    }

    // The case that matters for an ANSWER: the far side presses the key and only the reply is
    // late. The client sees no-reply but the key landed exactly once.
    [Fact]
    public async Task ALostAnswerReplyIsNoReplyAndTheFarSideDidPressTheKey()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniAskForm };
        harness.AddSession("evidence", WriteTranscript("lost-answer-reply.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        var prompt = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;
        harness.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);

        harness.DropReplies = true;
        var code = await harness.Client.AnswerPromptAsync("evidence", "2", prompt.Fingerprint);

        Assert.Equal(MirrorProtocol.ErrNoReply, code);
        Assert.Equal(new[] { "2" }, harness.Pressed);
    }

    // And why the panel re-reads before it offers the buttons again: the same answer retried
    // with the same fingerprint, after the press landed and the far screen moved on, is refused
    // and presses nothing a second time. The screen went to the prompt (no form any more) or to
    // the next form (a different fingerprint); each is its own refusal.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetriedAnswerAfterTheLostReplyIsRefusedAndPressesNothingTwice(bool nextFormShows)
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniAskForm };
        harness.AfterPress = _ => nextFormShows
            ? PaneFixtures.MiniAskForm.Replace("☐ xxx xxxx", "☒ xxx xxxx")
            : PaneFixtures.MacPromptAfterEsc;
        harness.AddSession("evidence", WriteTranscript("retry-" + nextFormShows + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        var prompt = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;
        harness.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);

        harness.DropReplies = true;
        Assert.Equal(MirrorProtocol.ErrNoReply, await harness.Client.AnswerPromptAsync("evidence", "2", prompt.Fingerprint));
        Assert.Equal(new[] { "2" }, harness.Pressed);

        harness.DropReplies = false;
        harness.Client.TimeoutOverrideForTests = null;
        var retried = await harness.Client.AnswerPromptAsync("evidence", "2", prompt.Fingerprint);

        Assert.Equal(nextFormShows ? MirrorProtocol.ErrPromptChanged : MirrorProtocol.ErrNoPrompt, retried);
        Assert.Equal(new[] { "2" }, harness.Pressed);
    }

    // --- CB-400: a screen only Esc closes (the /mobile overlay) -----------------

    // The far terminal is on the QR overlay. Over the real link the prompt arrives with
    // its rows and one Close, and the answer presses Escape on the far pane exactly once.
    [Fact]
    public async Task AFarOverlayArrivesWithItsBodyAndCloseSendsEscapeOnce()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MobileOverlay80x50, Record = "waiting" };
        harness.AddSession("evidence", WriteTranscript("overlay.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");

        var (prompt, error) = await harness.Client.FetchPromptAsync("evidence");

        Assert.Null(error);
        Assert.Equal("Get the Claude app on your phone", prompt!.Title);
        var close = Assert.Single(prompt.Options);
        Assert.Equal(("Escape", "Close"), (close.Key, close.Label));
        Assert.NotNull(prompt.Body);
        Assert.Contains(prompt.Body!, r => r.Contains("Scan the QR code"));

        Assert.Null(await harness.Client.AnswerPromptAsync("evidence", "Escape", prompt.Fingerprint));

        Assert.Equal(new[] { "Escape" }, harness.Pressed);
        Assert.Empty(harness.Typed);
    }

    // Once the far screen has changed, the same answer presses nothing: Esc at a working
    // session interrupts the turn and a second one at an idle prompt opens the rewind picker.
    [Fact]
    public async Task AnEscapeAnswerAfterTheFarScreenChangedPressesNothing()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MobileOverlay80x50, Record = "waiting" };
        harness.AddSession("evidence", WriteTranscript("overlay-gone.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        var prompt = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;

        harness.Screen = PaneFixtures.MacPromptAfterEsc;

        Assert.Equal(MirrorProtocol.ErrNoPrompt,
            await harness.Client.AnswerPromptAsync("evidence", "Escape", prompt.Fingerprint));
        Assert.Empty(harness.Pressed);
    }

    // And Escape can never be pressed on anything but the overlay: a numbered dialog
    // does not offer it, so it is refused as a key that is not on the screen.
    [Fact]
    public async Task EscapeAskedOfANumberedDialogIsRefusedAndPressesNothing()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniExitDialog };
        harness.AddSession("ll", WriteTranscript("not-overlay.jsonl", Conversation(2)));
        await harness.HandshakeAsync("ll");
        var prompt = (await harness.Client.FetchPromptAsync("ll")).Prompt!;
        Assert.Null(prompt.Body);

        Assert.Equal(MirrorProtocol.ErrBadKey, await harness.Client.AnswerPromptAsync("ll", "Escape", prompt.Fingerprint));
        Assert.Empty(harness.Pressed);
    }

    // Typed text is discarded by the overlay, never queued, so a send during it is
    // refused with a reason that names the screen, whichever way the gate found out:
    // the record says waiting (the screen is read to name it), or only the screen says.
    [Theory]
    [InlineData("waiting")]
    [InlineData("idle")]
    public async Task TypingDuringAnOverlayIsRefusedAndTheReasonNamesIt(string record)
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MobileOverlay80x50, Record = record };
        harness.AddSession("openclaw", WriteTranscript("overlay-typing-" + record + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        var outcome = await harness.Client.SendInputDetailedAsync("openclaw", "hello there");

        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, outcome.Error);
        Assert.Equal(TypingGate.OverlayWhy("Get the Claude app on your phone"), outcome.Why);
        Assert.Empty(harness.Typed);

        // The near panel's sentence carries that reason, so the phone and the panel say the same thing.
        Assert.Contains("Get the Claude app on your phone",
            RemoteControlChatSession.TypingRefusal(outcome.Error, "openclaw", outcome.Why));
    }

    // The message route has no pane to read, so it cannot name the screen, but the far
    // record's status rides back and the near note says the session is blocked on one.
    [Fact]
    public async Task AMessageToAWaitingSessionCarriesItsStatusBack()
    {
        var harness = new Harness(_dir, wireDelivery: true)
        {
            CanType = false,
            CanDeliverAnswer = true,
            DeliverAgentStatus = "waiting",
        };
        harness.AddSession("job-hunter", WriteTranscript("headless-waiting.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job-hunter");

        var outcome = await harness.Client.SendInputDetailedAsync("job-hunter", "hello");

        Assert.Null(outcome.Error);
        Assert.Equal(MirrorProtocol.ViaMessage, outcome.Via);
        Assert.Equal("waiting", outcome.AgentStatus);
        Assert.Equal("hello", Assert.Single(harness.Delivered).Text);

        var note = RemoteControlChatSession.DeliveredRemotelyNote("job-hunter", outcome.AgentStatus);
        Assert.Equal(
            "Handed to job-hunter, but it is showing a screen that has to be closed or answered in its terminal first. "
            + "It will read this once that is done.",
            note);

        // Controls: the other two arms keep their wording.
        Assert.StartsWith("Handed to job-hunter. It's mid-turn", RemoteControlChatSession.DeliveredRemotelyNote("job-hunter", "working"));
        Assert.StartsWith("Handed to job-hunter for its next turn.", RemoteControlChatSession.DeliveredRemotelyNote("job-hunter", "idle"));
        Assert.StartsWith("Handed to job-hunter for its next turn.", RemoteControlChatSession.DeliveredRemotelyNote("job-hunter", null));
    }

    private static MirrorProtocol.WirePrompt WithBody(IReadOnlyList<string> body) =>
        new("t", new[] { new MirrorProtocol.WireOption("Escape", "Close") }, "fp", Body: body);

    private static IReadOnlyList<string> RoundTrip(IReadOnlyList<string> body) =>
        MirrorProtocol.DecodePrompt(MirrorProtocol.EncodePrompt(WithBody(body)))!.Body!;

    // Cut at rows: 61 rows come out as the first 60 verbatim and the marker, which rides one row
    // beyond the bound, the same shape the reader makes.
    [Fact]
    public void ASixtyOneRowBodyIsCutAndTheLastRowSaysSo()
    {
        var rows = Enumerable.Range(1, 61).Select(i => "row " + i).ToList();

        var got = RoundTrip(rows);

        Assert.Equal(MirrorProtocol.MaxBodyLines + 1, got.Count);
        Assert.Equal(rows.Take(MirrorProtocol.MaxBodyLines), got.Take(MirrorProtocol.MaxBodyLines));
        Assert.Equal(MirrorProtocol.BodyCutMarker, got[^1]);
    }

    // Cut at columns: a 201-character row is clipped to 200 and the last row says so.
    [Fact]
    public void ATwoHundredAndOneColumnRowIsClippedAndTheLastRowSaysSo()
    {
        var rows = new List<string> { "short", new string('x', MirrorProtocol.MaxBodyChars + 1), "after" };

        var got = RoundTrip(rows);

        Assert.Equal(new string('x', MirrorProtocol.MaxBodyChars), got[1]);
        Assert.Equal("short", got[0]);
        Assert.Equal("after", got[2]);
        Assert.Equal(MirrorProtocol.BodyCutMarker, got[^1]);
        Assert.Equal(4, got.Count);
    }

    // The controls: exactly at both bounds nothing is cut and nothing is added.
    [Fact]
    public void ABodyAtBothBoundsIsNotCut()
    {
        var atBounds = Enumerable.Range(0, MirrorProtocol.MaxBodyLines).Select(_ => new string('y', MirrorProtocol.MaxBodyChars)).ToList();

        Assert.Equal(atBounds, RoundTrip(atBounds));
    }

    // What the reader hands over when it cut (60 rows and its marker, 61 in all) crosses the wire
    // and the decoder unchanged: neither adds a second marker nor drops a row.
    [Fact]
    public void ABodyTheReaderAlreadyMarkedIsNotMarkedAgain()
    {
        var marked = Enumerable.Range(1, MirrorProtocol.MaxBodyLines).Select(i => "row " + i)
            .Append(OverlayScreen.CutMarker).ToList();

        Assert.Equal(MirrorProtocol.MaxBodyLines + 1, marked.Count);
        Assert.Equal(marked, RoundTrip(marked));
        Assert.Equal(OverlayScreen.CutMarker, MirrorProtocol.BodyCutMarker);
    }

    // A marker alone on a short body (a reader that cut at columns) still stays one marker.
    [Fact]
    public void AShortBodyMarkedForAColumnCutKeepsOneMarker()
    {
        var marked = new List<string> { "a", "b", OverlayScreen.CutMarker };

        Assert.Equal(marked, RoundTrip(marked));
    }

    // An empty body is not a cut and not a marked one: it stays empty, with no marker added.
    [Fact]
    public void AnEmptyBodyStaysEmpty() => Assert.Empty(RoundTrip(new List<string>()));

    // Either direction of version skew: a frame with no body decodes with none, which is
    // what an older far side sends and what every ordinary dialog sends.
    [Fact]
    public void AFrameWithNoBodyDecodesWithNone()
    {
        const string json = "{\"title\":\"t\",\"options\":[{\"key\":\"1\",\"label\":\"Yes\"}],\"fp\":\"abc\"}";

        var decoded = MirrorProtocol.DecodePrompt(System.Text.Encoding.UTF8.GetBytes(json))!;

        Assert.Null(decoded.Body);
        Assert.Null(AskFormView.FromWire(decoded).Body);
    }

    [Fact]
    public async Task AKeyThatIsNotOnTheScreenIsRefused()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniExitDialog };
        harness.AddSession("ll", WriteTranscript("badkey.jsonl", Conversation(2)));
        await harness.HandshakeAsync("ll");
        var prompt = (await harness.Client.FetchPromptAsync("ll")).Prompt!;

        Assert.Equal(MirrorProtocol.ErrBadKey, await harness.Client.AnswerPromptAsync("ll", "9", prompt.Fingerprint));
        Assert.Equal(MirrorProtocol.ErrBadKey, await harness.Client.AnswerPromptAsync("ll", "Escape", prompt.Fingerprint));
        Assert.Empty(harness.Pressed);
    }

    [Fact]
    public async Task AScreenThatIsNotADialogHasNoPrompt()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job", WriteTranscript("noprompt.jsonl", Conversation(2)));
        await harness.HandshakeAsync("job");

        Assert.Equal(new RemoteMirrorClient.PromptOutcome(null, MirrorProtocol.ErrNoPrompt),
            await harness.Client.FetchPromptAsync("job"));
    }

    [Fact]
    public async Task TheFarMachinesReplySettingAndItsPaneDecide()
    {
        var off = new Harness(_dir) { Screen = PaneFixtures.MiniExitDialog, ReplyEnabled = false };
        off.AddSession("ll", WriteTranscript("off.jsonl", Conversation(2)));
        await off.HandshakeAsync("ll");
        Assert.Equal(MirrorProtocol.ErrReplyOff, (await off.Client.FetchPromptAsync("ll")).Error);
        Assert.Equal(MirrorProtocol.ErrReplyOff, await off.Client.AnswerPromptAsync("ll", "1", "x"));

        var unreadable = new Harness(_dir) { Screen = PaneFixtures.MiniExitDialog, PaneReadable = false };
        unreadable.AddSession("ll", WriteTranscript("unreadable.jsonl", Conversation(2)));
        await unreadable.HandshakeAsync("ll");
        Assert.Equal(MirrorProtocol.ErrNoPane, (await unreadable.Client.FetchPromptAsync("ll")).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeyThePaneRefusedIsATypeFailure(bool throws)
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniExitDialog, PressFails = !throws, PressThrows = throws };
        harness.AddSession("ll", WriteTranscript("pressfail-" + throws + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("ll");
        var prompt = (await harness.Client.FetchPromptAsync("ll")).Prompt!;

        Assert.Equal(MirrorProtocol.ErrTypeFailed, await harness.Client.AnswerPromptAsync("ll", "3", prompt.Fingerprint));
    }

    // A server that cannot answer dialogs does not say it can, and refuses an
    // ANSWER outright; one that cannot type literally refuses free text.
    [Fact]
    public async Task WhatCannotBeAnsweredHereIsRefusedAsUnsupported()
    {
        var ungated = new Harness(_dir, ungated: true) { Screen = PaneFixtures.MiniExitDialog };
        ungated.AddSession("ll", WriteTranscript("unsupported.jsonl", Conversation(2)));
        await ungated.HandshakeAsync("ll");
        Assert.False(ungated.Client.SpeaksPrompts("ll"));
        Assert.Equal(MirrorProtocol.ErrNoPane, (await ungated.Client.FetchPromptAsync("ll")).Error);

        var harness = new Harness(_dir, noTypeLiteral: true) { Screen = PaneFixtures.MiniAskForm };
        harness.AddSession("evidence", WriteTranscript("freetext.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        var prompt = (await harness.Client.FetchPromptAsync("evidence")).Prompt!;

        await harness.Server.HandleAsync(Harness.NearRelay, MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
            MirrorProtocol.Answer, "free1",
            new Dictionary<string, string>
            {
                ["n"] = MirrorProtocol.Encode("evidence"),
                [MirrorProtocol.KeyField] = "5",
                [MirrorProtocol.FingerprintField] = prompt.Fingerprint,
            },
            Encoding.UTF8.GetBytes("my own answer")))!);

        Assert.Contains(harness.ToClient, l => l.Contains(";t=" + MirrorProtocol.Err + ";")
                                               && l.Contains(MirrorProtocol.ErrUnsupported));
        Assert.Empty(harness.Pressed);
        Assert.Empty(harness.Typed);
    }

    // The frame-level gates: a session nobody has, a payload that failed its
    // hash, a frame with no name, and a near side that asks about a session
    // it was never offered.
    [Fact]
    public async Task AnAnswerThatNamesNothingOrFailedItsHashIsRefused()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniExitDialog };
        harness.AddSession("ll", WriteTranscript("gates.jsonl", Conversation(2)));
        await harness.HandshakeAsync("ll");

        MirrorProtocol.MirrorFrame Frame(string id, Dictionary<string, string> fields, byte[]? payload = null) =>
            MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(MirrorProtocol.Prompt, id, fields, payload))!;

        await harness.Server.HandleAsync(Harness.NearRelay,
            Frame("g1", new() { ["n"] = MirrorProtocol.Encode("nobody-here") }));
        await harness.Server.HandleAsync(Harness.NearRelay, Frame("g2", new()));
        await harness.Server.HandleAsync(Harness.NearRelay,
            Frame("g3", new() { ["n"] = MirrorProtocol.Encode("ll") }, new byte[] { 1 }) with { PayloadVerified = false });

        string ErrOf(string id) => harness.ToClient.Single(l => l.Contains(";id=" + id + ";") || l.Contains("id=" + id));
        Assert.Contains(MirrorProtocol.ErrNoSession, ErrOf("g1"));
        Assert.Contains(MirrorProtocol.ErrNoSession, ErrOf("g2"));
        Assert.Contains(MirrorProtocol.ErrBadHash, ErrOf("g3"));

        Assert.Equal(new RemoteMirrorClient.PromptOutcome(null, MirrorProtocol.ErrNoSession),
            await harness.Client.FetchPromptAsync("never-offered"));
        Assert.Equal(MirrorProtocol.ErrNoSession, await harness.Client.AnswerPromptAsync("never-offered", "1", "x"));
        Assert.False(harness.Client.SpeaksPrompts("never-offered"));
    }

    // --- CB-307 item 3, the arms QA's captures unblocked ----------------------

    // --- the near panel's own transport, over the real link --------------------

    // RemoteControlChatSession's default transport (the one the app runs) driven
    // through this harness's real server and client, in the suite that measures
    // the async method with branch points the UI suite's engine counts
    // differently: every way an answer can leave the panel, and every way the
    // far side can answer it. The client is handed over rather than installed
    // process-wide: other classes run in parallel and own that state.
    private async Task<(RemoteControlChatSession Session, Harness Harness)> PanelOver(
        string name, string screen, Action<Harness>? setup = null)
    {
        var harness = new Harness(_dir) { Screen = screen };
        setup?.Invoke(harness);
        harness.AddSession(name, WriteTranscript(name + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync(name);

        var session = new RemoteControlChatSession("rc:.claude:" + name, ".claude", name)
        {
            ClientSeam = () => harness.Client,
        };

        var wire = (await harness.Client.FetchPromptAsync(name)).Prompt!;
        session.ApplyReply(new RemoteControlChatSession.PromptReply(
            RemoteControlChatSession.PromptReplyKind.Prompt, AskFormView.FromWire(wire), wire.Fingerprint));

        return (session, harness);
    }

    [Fact]
    public async Task APanelAnswersADigitThroughTheDefaultTransport()
    {
        var (session, harness) = await PanelOver("evidence", PaneFixtures.MiniAskForm);

        await session.AnswerAsync(session.Prompt!.Options[1]);

        Assert.Equal(new[] { "2" }, harness.Pressed);
    }

    [Fact]
    public async Task APanelCommitsAMultiSelectWithRightThroughTheDefaultTransport()
    {
        var (session, harness) = await PanelOver("evidence", PaneFixtures.QaMultiSelect);

        await session.AnswerAsync(session.Prompt!.Options[^1]);

        Assert.Equal(new[] { "Right" }, harness.Pressed);
    }

    [Fact]
    public async Task APanelTypesFreeTextThroughTheDefaultTransport()
    {
        var (session, harness) = await PanelOver("qa", PaneFixtures.QaFormQ1, h =>
        {
            var downs = 0;
            h.AfterPress = key => key switch
            {
                "Down" when ++downs == 2 => PaneFixtures.QaCursorOnFreeText,
                "Enter" => PaneFixtures.QaMultiSelect,
                _ => null,
            };
            h.AfterType = text => text == "my own answer" ? PaneFixtures.QaFreeTextTyped : null;
        });

        await session.AnswerFreeTextAsync(session.Prompt!.Options.Single(o => o.FreeText), "my own answer");

        Assert.Equal(new[] { "Down", "Down", "Enter" }, harness.Pressed);
        Assert.Equal(new[] { "my own answer" }, harness.Literal);
    }

    // The screen moved on to ANOTHER form: nothing is pressed, and that form is
    // what the user is shown, with the note.
    [Fact]
    public async Task APanelShownAFormThatMovedOnGetsTheNewFormAndPressesNothing()
    {
        var (session, harness) = await PanelOver("evidence", PaneFixtures.MiniAskForm);

        harness.Screen = PaneFixtures.MacModelSwitchDialog;
        await session.AnswerAsync(session.Prompt!.Options[0]);

        Assert.Empty(harness.Pressed);
        Assert.StartsWith("Opus 5.5's safeguards flagged this session.", session.Prompt!.Title);
        Assert.Contains(session.History, t => t.Text.Contains("nothing was answered", StringComparison.Ordinal));
    }

    // The screen moved on to NOTHING readable: nothing is pressed, and since there
    // is no form to show, the answer is reported as not given.
    [Fact]
    public async Task APanelShownAFormThatMovedOnToNothingPressesNothingAndSaysSo()
    {
        var (session, harness) = await PanelOver("evidence", PaneFixtures.MiniAskForm);

        // A different form first (so the key is refused as changed), then gone
        // by the time the panel re-reads it.
        harness.Screen = PaneFixtures.MiniAskForm.Replace("☐ xxx xxxx", "☒ xxx xxxx");
        harness.SwitchAfterCaptures = (harness.Captures + 1, PaneFixtures.MacPromptAfterEsc);
        await session.AnswerAsync(session.Prompt!.Options[0]);

        Assert.Empty(harness.Pressed);
        Assert.Contains(session.History, t => t.Text.Contains("Couldn't answer that", StringComparison.Ordinal));
    }

    // CB-568: a refusal reaches a linked panel in words only when the far side had words for it. One carrying
    // nothing but its code, one carrying the session's name (every refusal from a far build before CB-568, and
    // this build's own screen path), and another code's msg, which is a detail, all say what they said before.
    [Theory]
    [InlineData("code-only")]
    [InlineData("name")]
    [InlineData("other-code")]
    public async Task APanelRefusedWithNoSentenceSaysItCouldNotAnswerAsBefore(string shape)
    {
        var (session, harness) = await PanelOver("evidence", PaneFixtures.MiniAskForm, h =>
        {
            switch (shape)
            {
                case "code-only": h.AnswerRefusal = (MirrorProtocol.ErrTypeFailed, null); break;
                case "name": h.PressFails = true; break;
                default: h.AnswerRefusal = (MirrorProtocol.ErrNoSession, "no name"); break;
            }
        });

        await session.AnswerAsync(session.Prompt!.Options[1]);

        Assert.Contains(session.History, t => t.Text == "Couldn't answer that on evidence.");
        Assert.DoesNotContain(session.History, t => t.Text is "evidence" or "no name" or MirrorProtocol.ErrTypeFailed);
    }

    // Nothing is waiting any more: the form was already answered, which is said
    // quietly and is not an error.
    [Fact]
    public async Task APanelAnsweringAFormThatIsAlreadyGoneIsToldSoQuietly()
    {
        var (session, harness) = await PanelOver("evidence", PaneFixtures.MiniAskForm);

        harness.Screen = PaneFixtures.MacPromptAfterEsc;
        await session.AnswerAsync(session.Prompt!.Options[0]);

        Assert.Empty(harness.Pressed);
        Assert.Contains(session.History, t => t.Text == "That question was already answered.");
        Assert.DoesNotContain(session.History, t => t.Text.Contains("Couldn't answer", StringComparison.Ordinal));
    }

    // A form shown with no fingerprint, or no link at all, cannot be answered.
    [Fact]
    public async Task APanelWithNoFingerprintOrNoLinkReportsAFailure()
    {
        var (session, harness) = await PanelOver("evidence", PaneFixtures.MiniAskForm);
        var shown = session.Prompt!;

        session.ApplyReply(new RemoteControlChatSession.PromptReply(
            RemoteControlChatSession.PromptReplyKind.Prompt, shown with { Title = "no fingerprint" }, null));
        await session.AnswerAsync(session.Prompt!.Options[0]);
        Assert.Empty(harness.Pressed);

        // No link at all.
        session.ClientSeam = () => null;
        session.ApplyReply(new RemoteControlChatSession.PromptReply(
            RemoteControlChatSession.PromptReplyKind.Prompt, shown, "fp"));
        await session.AnswerAsync(session.Prompt!.Options[0]);

        Assert.Equal(2, session.History.Count(t => t.Text.Contains("Couldn't answer that", StringComparison.Ordinal)));
    }

    // The ask half of the same transport, polled the way the panel polls it: a
    // form on the far screen reaches the panel; no link is a one-off failure; a
    // far side that does not advertise prompts is "not yet", never final.
    private static async Task<RemoteControlChatSession> PollingPanel(
        string name, RemoteMirrorClient? client)
    {
        var session = new RemoteControlChatSession("rc:.claude:" + name, ".claude", name)
        {
            ClientSeam = () => client,
            WaitingNow = () => true,
            PromptLog = (_, _) => { },
        };
        session.AssumeMirroringForTests();
        session.PanelOpened();

        for (var i = 0; i < 100 && session.Prompt is null; i++) await Task.Delay(5);
        return session;
    }

    [Fact]
    public async Task APollingPanelReadsTheFormOffTheFarScreen()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniAskForm };
        harness.AddSession("evidence", WriteTranscript("poll.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");

        var session = await PollingPanel("evidence", harness.Client);

        Assert.NotNull(session.Prompt);
        Assert.StartsWith("xxxxx xx xxx xxxxx", session.Prompt!.Title);
        session.PanelClosed();
    }

    // CB-414: /exit with teammates running opens a menu on the far screen while the
    // far roster says `generating`, never `waiting`. The panel sends /exit, then the
    // far pane (the real capture) shows the menu; the panel must show it as a card.
    private async Task<(RemoteControlChatSession Session, Harness Harness)> SlashPanel(string screenAfter)
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MacPromptAfterEsc, Record = "generating" };
        harness.AddSession("evidence", WriteTranscript("slash.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");

        var session = new RemoteControlChatSession("rc:.claude:evidence", ".claude", "evidence")
        {
            ClientSeam = () => harness.Client,
            WaitingNow = () => false,
            PromptLog = (_, _) => { },
            Delay = (_, _) => Task.Delay(5),
            // Not the real setting: this class is not in the Settings collection, so flipping it races the classes that are.
            PeerLinkOnSeam = () => true,
        };
        session.AssumeMirroringForTests();
        session.PanelOpened();

        Assert.Equal(ChatSendOutcome.Sent, await session.SendAsync("/exit"));

        harness.Screen = screenAfter;
        for (var i = 0; i < 200 && session.Prompt is null; i++) await Task.Delay(5);
        return (session, harness);
    }

    [Fact]
    public async Task ASlashCommandThatOpensAMenuOnAFarSessionNotWaitingShowsItAsACard()
    {
        var (session, harness) = await SlashPanel(PaneFixtures.MiniExitDialog);

        Assert.Equal("Background work is running", session.Prompt!.Title);
        Assert.Equal(3, session.Prompt.Options.Count);
        Assert.Equal(new[] { "/exit" }, harness.Typed.Select(t => t.Text));

        // The menu is closed on the far side: the ordinary poll drops the card.
        harness.Screen = PaneFixtures.MacPromptAfterEsc;
        for (var i = 0; i < 1000 && session.Prompt is not null; i++) await Task.Delay(10);
        Assert.Null(session.Prompt);
        session.PanelClosed();
    }

    [Fact]
    public async Task ASlashCommandThatLeavesTheFarScreenAtItsPromptShowsNoCard()
    {
        var (session, _) = await SlashPanel(PaneFixtures.MacPromptAfterEsc);

        await Task.Delay(400);
        Assert.Null(session.Prompt);
        session.PanelClosed();
    }

    [Fact]
    public async Task APollingPanelWithNoLinkAsksNothingAndShowsNothing()
    {
        var session = await PollingPanel("evidence", null);

        Assert.Null(session.Prompt);
        session.PanelClosed();
    }

    [Fact]
    public async Task APollingPanelOverAFarSideThatDoesNotAdvertisePromptsShowsNothingAndAsksNothing()
    {
        var harness = new Harness(_dir, ungated: true) { Screen = PaneFixtures.MiniAskForm };
        harness.AddSession("evidence", WriteTranscript("old.jsonl", Conversation(2)));
        await harness.HandshakeAsync("evidence");
        Assert.False(harness.Client.SpeaksPrompts("evidence"));

        var session = await PollingPanel("evidence", harness.Client);

        Assert.Null(session.Prompt);
        Assert.Equal(0, harness.Captures);
        session.PanelClosed();
    }

    // QA's two-question form, its free-text row filled from the near side the
    // only safe way: cursor onto the row and seen there, text typed and seen
    // in the row, and only then Enter. Each step's screen is QA's real one.
    [Fact]
    public async Task FreeTextIsTypedIntoTheRowAndEnteredOnlyOnceItShows()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaFormQ1 };
        var downs = 0;
        harness.AfterPress = key => key switch
        {
            "Down" when ++downs == 2 => PaneFixtures.QaCursorOnFreeText,
            "Enter" => PaneFixtures.QaMultiSelect,
            _ => null,
        };
        harness.AfterType = text => text == "my own answer" ? PaneFixtures.QaFreeTextTyped : null;
        harness.AddSession("qa", WriteTranscript("free-ok.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.Null(await harness.Client.AnswerFreeTextAsync("qa", prompt.FreeTextKey!, prompt.Fingerprint, "my own answer"));
        Assert.Equal(new[] { "Down", "Down", "Enter" }, harness.Pressed);
        Assert.Equal(new[] { "my own answer" }, harness.Literal);
        Assert.Empty(harness.Typed);
    }

    // The cursor below the row moves up to it.
    // CB-406: a free-text answer whose row never shows the text is refused
    // type-failed, and the far side's log says why in numbers — the line the
    // next real failure is diagnosed from — never the text.
    [Fact]
    public async Task AFreeTextAnswerRefusedAtTheReadBackIsLoggedWithoutTheText()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("readback.jsonl", Conversation(2)));
        var downs = 0;
        harness.AfterPress = key => key == "Down" && ++downs == 2 ? PaneFixtures.QaCursorOnFreeText : null;
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.Equal(MirrorProtocol.ErrTypeFailed,
            await harness.Client.AnswerFreeTextAsync("qa", prompt.FreeTextKey!, prompt.Fingerprint, "my own answer"));

        Assert.Contains(log, l => l.StartsWith("n=qa readback stage=typed ", StringComparison.Ordinal) && l.Contains("wanted=13"));
        Assert.DoesNotContain(log, l => l.Contains("my own answer"));
        Assert.DoesNotContain("Enter", harness.Pressed);
    }

    [Fact]
    public async Task FreeTextFromBelowTheRowMovesUp()
    {
        var below = PaneFixtures.QaFormQ1.Replace("❯ 1. Red", "  1. Red").Replace("  4. Chat about this", "❯ 4. Chat about this");
        var harness = new Harness(_dir) { Screen = below };
        harness.AfterPress = key => key == "Up" ? PaneFixtures.QaCursorOnFreeText : null;
        harness.AfterType = _ => PaneFixtures.QaFreeTextTyped;
        harness.AddSession("qa", WriteTranscript("free-up.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.Null(await harness.Client.AnswerFreeTextAsync("qa", "3", prompt.Fingerprint, "my own answer"));
        Assert.Equal(new[] { "Up", "Enter" }, harness.Pressed);
    }

    // **Enter on an empty "Type something" declines the whole form**
    // (QA capture 03). So empty, blank and multi-line text is refused by the
    // near side before anything is sent, and by the far side if it arrives
    // anyway; and the option's digit on its own is refused — on a
    // single-select question it would select the field empty.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("line one\nline two")]
    [InlineData("ends with enter\r")]
    public async Task EmptyOrMultiLineFreeTextIsRefusedOnBothSidesAndPressesNothing(string text)
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("free-empty-" + text.Length + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;
        harness.ToServer.Clear();

        // Near side: refused, and no ANSWER leaves this machine.
        Assert.Equal(MirrorProtocol.ErrBadKey, await harness.Client.AnswerFreeTextAsync("qa", "3", prompt.Fingerprint, text));
        Assert.DoesNotContain(harness.ToServer, l => l.Contains(";t=" + MirrorProtocol.Answer + ";"));

        // Far side: the same text arriving anyway is refused too.
        await harness.Server.HandleAsync(Harness.NearRelay, AnswerFrame("raw-" + text.Length, "qa", "3", prompt.Fingerprint,
            text.Length == 0 ? null : Encoding.UTF8.GetBytes(text)));
        Assert.Contains(harness.ToClient, l => l.Contains(MirrorProtocol.ErrBadKey));

        Assert.Empty(harness.Pressed);
        Assert.Empty(harness.Literal);
    }

    [Fact]
    public async Task TheFreeTextOptionsDigitAloneIsNeverPressed()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("free-digit.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.Equal(MirrorProtocol.ErrBadKey, await harness.Client.AnswerPromptAsync("qa", "3", prompt.Fingerprint));
        Assert.Empty(harness.Pressed);

        // Nor is text sent with any other option.
        await harness.Server.HandleAsync(Harness.NearRelay,
            AnswerFrame("text-on-1", "qa", "1", prompt.Fingerprint, Encoding.UTF8.GetBytes("hello")));
        Assert.Contains(harness.ToClient, l => l.Contains(MirrorProtocol.ErrBadKey));
        Assert.Empty(harness.Pressed);
    }

    // Every step that is not seen on the far screen stops the sequence before
    // Enter: a cursor that did not reach the row, text that did not show,
    // typing that failed, a cursor nobody can see, a multi-select row nobody
    // captured.
    [Theory]
    [InlineData("cursor-stuck")]
    [InlineData("text-not-shown")]
    [InlineData("type-fails")]
    [InlineData("no-cursor")]
    public async Task FreeTextStopsBeforeEnterWhenAStepIsNotSeen(string fault)
    {
        var start = fault == "no-cursor" ? PaneFixtures.QaFormQ1.Replace("❯ 1. Red", "  1. Red") : PaneFixtures.QaFormQ1;
        var harness = new Harness(_dir) { Screen = start, TypeLiteralFails = fault == "type-fails" };
        var downs = 0;
        harness.AfterPress = key => key == "Down" && ++downs == 2 && fault != "cursor-stuck" ? PaneFixtures.QaCursorOnFreeText : null;
        harness.AfterType = _ => fault == "text-not-shown" ? null : PaneFixtures.QaFreeTextTyped;
        harness.AddSession("qa", WriteTranscript("free-" + fault + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.Equal(MirrorProtocol.ErrTypeFailed,
            await harness.Client.AnswerFreeTextAsync("qa", "3", prompt.Fingerprint, "my own answer"));
        Assert.DoesNotContain("Enter", harness.Pressed);
    }

    [Fact]
    public async Task FreeTextOnAMultiSelectQuestionOrWithoutLiteralTypingIsUnsupported()
    {
        var multi = new Harness(_dir) { Screen = PaneFixtures.QaMultiSelect };
        multi.AddSession("qa", WriteTranscript("free-multi.jsonl", Conversation(2)));
        await multi.HandshakeAsync("qa");
        var prompt = (await multi.Client.FetchPromptAsync("qa")).Prompt!;
        Assert.Equal(MirrorProtocol.ErrUnsupported, await multi.Client.AnswerFreeTextAsync("qa", "4", prompt.Fingerprint, "anchovies"));
        Assert.Empty(multi.Pressed);

        var noTyping = new Harness(_dir, noTypeLiteral: true) { Screen = PaneFixtures.QaFormQ1 };
        noTyping.AddSession("qa", WriteTranscript("free-notype.jsonl", Conversation(2)));
        await noTyping.HandshakeAsync("qa");
        var q1 = (await noTyping.Client.FetchPromptAsync("qa")).Prompt!;
        Assert.Equal(MirrorProtocol.ErrUnsupported, await noTyping.Client.AnswerFreeTextAsync("qa", "3", q1.Fingerprint, "green"));
        Assert.Empty(noTyping.Pressed);
    }

    // Multi-select: a digit toggles (QA capture 09), "commit" is Right and
    // only on a multi-select question, and the ticks travel in the form.
    [Fact]
    public async Task AMultiSelectQuestionTogglesByDigitAndCommitsWithRight()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaMultiSelectOneTicked };
        harness.AddSession("qa", WriteTranscript("multi.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.True(prompt.MultiSelect);
        Assert.True(prompt.HasSubmitRow);
        Assert.Equal(new[] { "1" }, prompt.Checked);

        Assert.Null(await harness.Client.AnswerPromptAsync("qa", "2", prompt.Fingerprint));
        Assert.Null(await harness.Client.CommitPromptAsync("qa", prompt.Fingerprint));
        Assert.Equal(new[] { "2", "Right" }, harness.Pressed);
    }

    [Fact]
    public async Task CommitIsOnlyForAMultiSelectQuestionAndAnUnknownActionIsRefused()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("commit-single.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.Equal(MirrorProtocol.ErrBadKey, await harness.Client.CommitPromptAsync("qa", prompt.Fingerprint));

        await harness.Server.HandleAsync(Harness.NearRelay, MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
            MirrorProtocol.Answer, "act-x", new Dictionary<string, string>
            {
                ["n"] = MirrorProtocol.Encode("qa"),
                [MirrorProtocol.ActionField] = "escape",
                [MirrorProtocol.FingerprintField] = prompt.Fingerprint,
            }))!);
        Assert.Contains(harness.ToClient, l => l.Contains(MirrorProtocol.ErrBadKey));
        Assert.Empty(harness.Pressed);
    }

    // The Submit tab: its two options travel by label, and only the one asked
    // for is pressed — never Cancel by implication.
    [Fact]
    public async Task TheReviewScreenOffersSubmitAndCancelByLabelAndPressesOnlyTheOneChosen()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaReview };
        harness.AddSession("qa", WriteTranscript("review.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.Equal("1", prompt.SubmitAnswersKey);
        Assert.Equal("2", prompt.CancelKey);
        Assert.Equal(2, prompt.Review!.Count);

        Assert.Null(await harness.Client.AnswerPromptAsync("qa", prompt.SubmitAnswersKey!, prompt.Fingerprint));
        Assert.Equal(new[] { "1" }, harness.Pressed);
    }

    // QA's first real run: PROMPT answered no-prompt for a live form near the
    // top of a tall pane, because the empty rows below it pushed it out of
    // the reader's window. The same capture, byte-exact with those rows.
    [Fact]
    public async Task AFormNearTheTopOfATallPaneIsOfferedToAPeer()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MacLiveFormTallPane };
        harness.AddSession("qa", WriteTranscript("tall.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");

        var (prompt, error) = await harness.Client.FetchPromptAsync("qa");

        Assert.Null(error);
        Assert.Equal(4, prompt!.Options.Count);
        Assert.Equal("3", prompt.FreeTextKey);
    }

    // Capture 02 as the starting screen: the cursor is already on the free-text
    // row, so nothing is moved — the text is typed, read back, then Enter.
    [Fact]
    public async Task FreeTextWithTheCursorAlreadyOnTheRowMovesNothing()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaCursorOnFreeText };
        harness.AfterType = _ => PaneFixtures.QaFreeTextTyped;
        harness.AddSession("qa", WriteTranscript("free-02.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;

        Assert.Equal("3", prompt.CursorKey);
        Assert.Null(await harness.Client.AnswerFreeTextAsync("qa", "3", prompt.Fingerprint, "my own answer"));
        Assert.Equal(new[] { "Enter" }, harness.Pressed);
        Assert.Equal(new[] { "my own answer" }, harness.Literal);
    }

    // --- CB-307: shadow mode on every remote typing path ----------------------
    //
    // With shadow on, the far machine still works out the gate's verdict and
    // logs it — in the local gate's format, never with the screen or the text
    // — and then types anyway. Off, it refuses exactly as before. The same
    // for INPUT, the server's default slash runner and the slash host.

    [Theory]
    [InlineData("dialog")]
    [InlineData("record-waiting")]
    [InlineData("prompt")]
    public async Task ShadowModeLogsTheRemoteVerdictAndTypesAnyway(string shape)
    {
        var harness = new Harness(_dir)
        {
            ShadowOn = true,
            Screen = shape == "dialog" ? PaneFixtures.PermissionsAllow : PaneFixtures.MacPromptAfterEsc,
            Record = shape == "record-waiting" ? "waiting" : "idle",
        };
        var log = new List<(string What, string Detail)>();
        harness.Server.InputLog = (what, detail) => log.Add((what, detail));
        harness.AddSession("openclaw", WriteTranscript("shadow-" + shape + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        Assert.Null(await harness.Client.SendInputAsync("openclaw", "please carry on"));
        Assert.Equal(new[] { ("openclaw", "please carry on") }, harness.Typed);

        var line = Assert.Single(log, l => l.What.StartsWith("remote-typing-", StringComparison.Ordinal));
        Assert.Equal(shape == "prompt" ? "remote-typing-allowed" : "remote-typing-refused", line.What);
        Assert.Contains("shadow=1", line.Detail);
        Assert.Contains(shape switch
        {
            "dialog" => "kind=other",
            "record-waiting" => "kind=record-waiting",
            _ => "kind=allowed",
        }, line.Detail);
        Assert.DoesNotContain(log, l => l.Detail.Contains("please carry on") || l.Detail.Contains("Add a new rule"));
    }

    // CB-403: a pane that is a dialog for a moment and then a prompt is typed
    // into once it reads as one, and the sender sees an ordinary success.
    [Fact]
    public async Task ADialogThatClearsWhileTheGateWaitsIsTypedInto()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.PermissionsAllow };
        var waits = 0;
        harness.OnGateWait = () => { if (++waits == 2) harness.Screen = PaneFixtures.MacPromptAfterEsc; };
        harness.AddSession("openclaw", WriteTranscript("settle.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        Assert.Null(await harness.Client.SendInputAsync("openclaw", "please carry on"));
        Assert.Equal(new[] { ("openclaw", "please carry on") }, harness.Typed);
        Assert.Equal(3, harness.Captures);
    }

    // CB-403: the evidence from the mini — a refused screen must come back to
    // the sender as not-at-prompt with nothing typed, with no shadow switch set.
    [Fact]
    public async Task WithNothingSetAnUnreadableScreenIsRefusedNotTypedBlind()
    {
        var harness = new Harness(_dir) { Screen = "" };
        harness.AddSession("openclaw", WriteTranscript("blind.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        var outcome = await harness.Client.SendInputDetailedAsync("openclaw", "please carry on");

        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, outcome.Error);
        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task WithShadowOffARemoteTypedLineIntoADialogIsStillRefused()
    {
        var harness = new Harness(_dir) { ShadowOn = false, Screen = PaneFixtures.PermissionsAllow };
        var log = new List<string>();
        harness.Server.InputLog = (what, _) => log.Add(what);
        harness.AddSession("openclaw", WriteTranscript("shadow-off.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, await harness.Client.SendInputAsync("openclaw", "hello"));
        Assert.Empty(harness.Typed);
        Assert.DoesNotContain(log, w => w.StartsWith("remote-typing-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDefaultSlashRunnerHonoursShadow(bool shadow)
    {
        var harness = new Harness(_dir) { ShadowOn = shadow, Screen = PaneFixtures.MiniExitDialog };
        var log = new List<string>();
        harness.Server.InputLog = (what, _) => log.Add(what);
        harness.AddSession("ll", WriteTranscript("shadow-slash-" + shadow + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("ll");

        var outcome = await harness.Client.SendInputDetailedAsync("ll", "/color green", slash: true);
        await harness.Server.SlashInFlight;

        Assert.Equal(shadow ? MirrorProtocol.ViaTyped : MirrorProtocol.ViaRefused, outcome.Via);
        Assert.Equal(shadow ? 1 : 0, harness.Typed.Count);
        Assert.Equal(shadow, log.Contains("remote-typing-refused"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSlashHostsTypedArmHonoursShadow(bool shadow)
    {
        var harness = new Harness(_dir, wireSlash: true) { Screen = PaneFixtures.PermissionsAllow };
        var typed = new List<string>();
        var log = new List<(string What, string Detail)>();
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => true, _ => false, _ => null,
            _ => new[] { new SlashCommand("/ship-it", "") },
            (_, line) => { typed.Add(line); return Task.FromResult(true); },
            (_, _, _) => Task.FromResult(MirrorSlashHost.ControlVerdict.Done),
            RecordStatus: harness.ReadRecord,
            CapturePane: harness.CaptureScreen,
            CanReadPane: _ => true,
            Shadow: () => shadow,
            Log: (what, detail) => log.Add((what, detail)),
            Delay: _ => Task.CompletedTask));
        harness.AddSession("openclaw", WriteTranscript("shadow-host-" + shadow + ".jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        var outcome = await harness.Client.SendInputDetailedAsync("openclaw", "/ship-it", slash: true);

        Assert.Equal(shadow ? MirrorProtocol.ViaTyped : MirrorProtocol.ViaRefused, outcome.Via);
        Assert.Equal(shadow ? new[] { "/ship-it" } : Array.Empty<string>(), typed);
        if (shadow)
        {
            var line = Assert.Single(log);
            Assert.Equal("remote-typing-refused", line.What);
            Assert.Contains("session=slash-host", line.Detail);
            Assert.Contains("shadow=1", line.Detail);
        }
        else Assert.Empty(log);
    }

    // --- the remaining server arms (coverage QA asked for) ---------------------

    [Fact]
    public async Task AServerThatCannotPressKeysRefusesAnAnswerAndDoesNotOfferPrompts()
    {
        var harness = new Harness(_dir, noPressKey: true) { Screen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("nopress.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");

        Assert.False(harness.Client.SpeaksPrompts("qa"));
        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;
        Assert.Equal(MirrorProtocol.ErrUnsupported, await harness.Client.AnswerPromptAsync("qa", "1", prompt.Fingerprint));
    }

    // CB-412: a dialog is read through DialogCapture when one is wired, so a session
    // the typing gate's tmux read cannot see (iTerm2, a Windows console) still gets
    // its prompt, and the gate's own pair is left alone.
    [Fact]
    public async Task ADialogIsReadThroughTheDialogSeamWhenOneIsWired()
    {
        var harness = new Harness(_dir) { Screen = "nothing readable by the gate", PaneReadable = false, DialogScreen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("dialogseam.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");

        Assert.Equal(4, (await harness.Client.FetchPromptAsync("qa")).Prompt!.Options.Count);
        Assert.True(harness.DialogReads > 0);
    }

    [Fact]
    public async Task ADialogSeamThatCannotReadTheRouteIsNoPane()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaFormQ1, DialogScreen = PaneFixtures.QaFormQ1, DialogReadable = false };
        harness.AddSession("qa", WriteTranscript("dialogseam-off.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");

        Assert.Equal(MirrorProtocol.ErrNoPane, (await harness.Client.FetchPromptAsync("qa")).Error);
    }

    [Fact]
    public async Task AnAnswerVerifiesAgainstTheDialogSeamsScreen()
    {
        var harness = new Harness(_dir) { Screen = "gate sees nothing", DialogScreen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("dialogseam-answer.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");

        var prompt = (await harness.Client.FetchPromptAsync("qa")).Prompt!;
        Assert.Null(await harness.Client.AnswerPromptAsync("qa", "1", prompt.Fingerprint));
        Assert.Equal(new[] { "1" }, harness.Pressed);
    }

    // No route check wired is "readable": the capture itself decides.
    [Fact]
    public async Task WithNoRouteCheckTheCaptureDecides()
    {
        var harness = new Harness(_dir, noCanReadPane: true) { Screen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("noroute.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");

        Assert.Equal(4, (await harness.Client.FetchPromptAsync("qa")).Prompt!.Options.Count);
    }

    [Fact]
    public async Task ACaptureThatThrowsIsNoPrompt()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("capthrows.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");
        harness.CaptureThrows = true;

        Assert.Equal(MirrorProtocol.ErrNoPrompt, (await harness.Client.FetchPromptAsync("qa")).Error);
    }

    // An ANSWER that names no fingerprint matches no dialog.
    [Fact]
    public async Task AnAnswerWithNoFingerprintIsAChangedScreen()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.QaFormQ1 };
        harness.AddSession("qa", WriteTranscript("nofp.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa");

        await harness.Server.HandleAsync(Harness.NearRelay, MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
            MirrorProtocol.Answer, "nofp", new Dictionary<string, string>
            {
                ["n"] = MirrorProtocol.Encode("qa"),
                [MirrorProtocol.KeyField] = "1",
            }))!);

        Assert.Contains(harness.ToClient, l => l.Contains(MirrorProtocol.ErrPromptChanged));
        Assert.Empty(harness.Pressed);
    }

    // The slash host with shadow on and no log sink of its own logs through
    // the app's mirror log (off in a test, so nothing is written), and types.
    [Fact]
    public async Task TheSlashHostsShadowLogsToTheMirrorLogWhenGivenNoSink()
    {
        var harness = new Harness(_dir, wireSlash: true) { Screen = PaneFixtures.PermissionsAllow };
        var typed = new List<string>();
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => true, _ => false, _ => null,
            _ => new[] { new SlashCommand("/ship-it", "") },
            (_, line) => { typed.Add(line); return Task.FromResult(true); },
            (_, _, _) => Task.FromResult(MirrorSlashHost.ControlVerdict.Done),
            RecordStatus: harness.ReadRecord,
            CapturePane: harness.CaptureScreen,
            CanReadPane: _ => true,
            Shadow: () => true));
        harness.AddSession("openclaw", WriteTranscript("shadow-host-nolog.jsonl", Conversation(2)));
        await harness.HandshakeAsync("openclaw");

        Assert.Equal(MirrorProtocol.ViaTyped,
            (await harness.Client.SendInputDetailedAsync("openclaw", "/ship-it", slash: true)).Via);
        Assert.Equal(new[] { "/ship-it" }, typed);
    }

    // The regression Warren hit on 2f8a228f: a peer asked for the form on a
    // screen shaped like this and was told no-prompt.
    [Fact]
    public async Task AFormAboveBlankRowsAndABottomTitledRuleIsOfferedToAPeer()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MiniFormTitledRuleAtBottom };
        harness.AddSession("qa-mini-d", WriteTranscript("bottom-rule.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa-mini-d");

        var (prompt, error) = await harness.Client.FetchPromptAsync("qa-mini-d");

        Assert.Null(error);
        Assert.Equal("Which fruit? (qa-mini-d)", prompt!.Title);
        Assert.Equal(4, prompt.Options.Count);
    }

    // Every named session draws its name into the bottom border; a peer asking
    // for one's form gets it (QA's real MacBook capture).
    [Fact]
    public async Task ANamedSessionsFormIsOfferedToAPeer()
    {
        var harness = new Harness(_dir) { Screen = PaneFixtures.MacNamedForm };
        harness.AddSession("qa-mac-d", WriteTranscript("named.jsonl", Conversation(2)));
        await harness.HandshakeAsync("qa-mac-d");

        var prompt = (await harness.Client.FetchPromptAsync("qa-mac-d")).Prompt;

        Assert.Equal("Which fruit? (qa-mac-d)", prompt!.Title);
        Assert.Equal(4, prompt.Options.Count);
    }

    private static MirrorProtocol.MirrorFrame AnswerFrame(string id, string name, string key, string fp, byte[]? text) =>
        MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(MirrorProtocol.Answer, id,
            new Dictionary<string, string>
            {
                ["n"] = MirrorProtocol.Encode(name),
                [MirrorProtocol.KeyField] = key,
                [MirrorProtocol.FingerprintField] = fp,
            }, text))!;

    // A single turn a day before the fixture's own rows: the shape of a quiet
    // session at the fixture's clock, written by hand because Conversation
    // stamps every row at RowAt.
    private const string DayOldTurn =
        "{\"type\":\"user\",\"uuid\":\"old\",\"timestamp\":\"2026-08-15T10:00:00Z\",\"message\":{\"role\":\"user\",\"content\":\"hi\"}}";

    // What the bridge appends to a session it is attached to: no timestamp, and
    // enough of them to bury the last real turn under bookkeeping.
    private static string BridgeRow(int n) =>
        $"{{\"type\":\"bridge-session\",\"sessionId\":\"dc6b769b\",\"seq\":{n}}}";

    // --- refusing what did not survive --------------------------------------------

    // The guarantee, end to end: a courier that alters a frame in flight
    // produces an error, never altered text on screen.
    [Fact]
    public async Task AFrameMangledInFlightFailsTheMirrorRatherThanShowingSomethingElse()
    {
        var path = WriteTranscript("tampered.jsonl", Conversation(20));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        // A courier that "tidies up" every payload it carries. Valid base64,
        // valid frame, different bytes — the most plausible-looking corruption
        // there is, and the one a hash exists to catch.
        harness.MangleChunks = true;

        Assert.False(await harness.Client.OpenAsync("job-hunter"));

        Assert.Empty(harness.Windows);
        Assert.NotEmpty(harness.Failures);
        Assert.Contains("integrity", Assert.Single(harness.Failures).Why);
    }

    // A single bad piece is asked for again rather than costing the whole
    // transfer — on a long transcript that is one round trip instead of thirty.
    [Fact]
    public async Task OneBadPieceIsAskedForAgainAndTheTransferSurvives()
    {
        var path = WriteTranscript("resend.jsonl", Conversation(1200));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);
        await harness.HandshakeAsync("job-hunter");

        // Exactly one piece is broken, once.
        harness.MangleOnce = true;

        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        Assert.True(harness.Resends >= 1, "the broken piece should have been asked for again");

        var all = MirrorProtocol.TurnsFrom(File.ReadAllLines(path), MirrorProtocol.CliClaudeCode);
        var delivered = Assert.Single(harness.Windows).Turns;

        // Recovered whole: the piece that was mangled is in here, correct, and
        // in the right place.
        Assert.NotEmpty(delivered);
        Assert.Equal(all.Skip(all.Count - delivered.Count).ToList(), delivered);
    }

    // Frames are addressed between Buddies, and a request arriving from anything
    // that is not one is not served. A weak check on its own — the account is
    // shared, so anything on it could wear the name — and named as such in the
    // PR rather than presented as a boundary.
    [Fact]
    public async Task ARequestFromSomethingThatIsNotABuddyRelayIsNotServed()
    {
        var path = WriteTranscript("guarded.jsonl", Conversation(4));

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        var frame = MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
            MirrorProtocol.Fetch, "abcd1234",
            new Dictionary<string, string>
            {
                ["n"] = MirrorProtocol.Encode("job-hunter"),
                ["w"] = "tail"
            }))!;

        await harness.Server.HandleAsync("job-hunter", frame);

        Assert.Empty(harness.ToClient);
    }

    // **The name test these covered was a guess dressed as a check, and it is
    // gone.** RemoteMirrorServer used to allow anything called
    // `claude-buddy-rc-…` to ask it for transcripts, on the reasoning that only
    // another Buddy would be called that. A name is not a credential: anyone on
    // the account could pick one. Who may ask is the transport's answer now, and
    // a peer has completed a TLS handshake with a certificate somebody pinned by
    // typing a code.
    //
    // What survives is the recognition of a *leftover* relay, which is a
    // different job — keeping one that outlived the upgrade from becoming an orb
    // — and lives with the machine-name helpers it belongs to.
    [Theory]
    [InlineData("claude-buddy-rc--claude-mini")]
    [InlineData("CLAUDE-BUDDY-RC--claude-mini")]
    public void ALeftoverRelayIsRecognisedByItsPrefix(string name) =>
        Assert.True(MachineNames.IsRelayName(name));

    [Theory]
    [InlineData("job-hunter")]
    [InlineData("claude-buddy")]
    [InlineData("")]
    public void AnythingElseIsNotALeftoverRelay(string name) =>
        Assert.False(MachineNames.IsRelayName(name));

    // Two machines on one account used to build the identical relay name, and
    // that name is what SendMessage addressed. The relay is gone; the tag is
    // not, because a peer announcement carries it — see MachineNames.
    [Fact]
    public void AMachineTagIsSafeToPutOnAWireAndNeverEmpty()
    {
        var tag = MachineNames.Tag();

        Assert.NotEmpty(tag);
        Assert.DoesNotContain('.', tag);
        Assert.DoesNotContain(':', tag);
        Assert.True(tag.Length <= 20);
        Assert.Equal(tag, MachineNames.Tag());
    }

    // --- a session with a pane and no transcript yet (CB-357) -------------------

    private string NoFile(string name) => Path.Combine(_dir, name + "-never-written.jsonl");

    [Fact]
    public async Task APaneWithNoTranscriptYetIsOfferedAndTheOthersAreUnchanged()
    {
        var harness = new Harness(_dir);
        harness.AddSession("fresh", NoFile("fresh"));
        harness.AddSession("spoken", WriteTranscript("spoken.jsonl", Conversation(2)));
        harness.AddSession("no-pane-no-file", NoFile("nopane"));
        harness.Paneless.Add("no-pane-no-file");

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var known = harness.Client.Known().Select(k => k.Entry.Name).ToList();
        Assert.Contains("fresh", known);
        Assert.Contains("spoken", known);

        // The negative control: neither a transcript nor a pane is still not
        // worth an orb.
        Assert.DoesNotContain("no-pane-no-file", known);
        Assert.Equal(RemoteMirrorClient.MirrorAvailability.Unknown,
            harness.Client.StateFor("no-pane-no-file").Availability);

        var fresh = harness.Client.StateFor("fresh").Entry!;
        Assert.False(fresh.HasTranscript);
        Assert.True(fresh.HasPane);
    }

    [Fact]
    public async Task APaneThatGoesAwayRemovesTheEntryOnTheNextRoster()
    {
        var harness = new Harness(_dir);
        harness.AddSession("fresh", NoFile("fresh"));
        var updates = 0;
        harness.Client.RosterUpdated += () => updates++;

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Single(harness.Client.Known());
        var before = updates;

        harness.Paneless.Add("fresh");
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Empty(harness.Client.Known());
        Assert.True(updates > before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASessionThatGainsItsTranscriptLaterOpensEmptyThenFills(bool emptyPathFilledLater)
    {
        var path = Path.Combine(_dir, "later.jsonl");
        var harness = new Harness(_dir);
        harness.AddSession("fresh", emptyPathFilledLater ? "" : path);
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.True(await harness.Client.OpenAsync("fresh"));

        var window = Assert.Single(harness.Windows);
        Assert.Empty(window.Turns);
        Assert.Empty(harness.Failures);
        Assert.Empty(harness.Deltas);

        File.WriteAllText(path, string.Join("\n", Conversation(3)) + "\n");
        if (emptyPathFilledLater) harness.Reshape("fresh", st => st.TranscriptPath = path);

        await harness.Server.TickAsync();

        var delta = Assert.Single(harness.Deltas);
        Assert.NotEmpty(delta.Turns);
        Assert.Single(harness.Windows);
        Assert.Empty(harness.Failures);
    }

    // The negative control for the rule above: when the roster said there was
    // a transcript, a file that is gone by the fetch is still a failure.
    [Fact]
    public async Task ATranscriptTheRosterPromisedButIsGoneStillFails()
    {
        var path = WriteTranscript("promised.jsonl", Conversation(2));
        var harness = new Harness(_dir);
        harness.AddSession("promised", path);
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.True(harness.Client.StateFor("promised").Entry!.HasTranscript);

        File.Delete(path);

        Assert.False(await harness.Client.OpenAsync("promised"));
        Assert.Single(harness.Failures);
        Assert.Empty(harness.Windows);
    }

    [Fact]
    public async Task TheFirstMessageToASessionWithNoTranscriptYetIsTyped()
    {
        var harness = new Harness(_dir);
        harness.AddSession("fresh", NoFile("fresh"));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Null(await harness.Client.SendInputAsync("fresh", "hello"));

        var typed = Assert.Single(harness.Typed);
        Assert.Equal(("fresh", "hello"), typed);
    }

    [Fact]
    public async Task DiscoveryKeepsAPaneWithNoTranscriptAndDropsOneWithNeither()
    {
        var harness = new Harness(_dir);
        harness.AddSession("fresh", NoFile("fresh"));
        harness.AddSession("neither", NoFile("neither"));
        harness.Paneless.Add("neither");

        await harness.Client.DiscoverAsync(harness.Peers, new[] { "fresh", "neither" });

        Assert.Equal(RemoteMirrorClient.MirrorAvailability.Available,
            harness.Client.StateFor("fresh").Availability);
        Assert.Equal(RemoteMirrorClient.MirrorAvailability.Unavailable,
            harness.Client.StateFor("neither").Availability);
    }

    // --- fixtures --------------------------------------------------------------------

    private string WriteTranscript(string name, IEnumerable<string> rows)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, string.Join("\n", rows) + "\n");
        return path;
    }

    private static List<string> Conversation(int turns)
    {
        var rows = new List<string>();

        for (var i = 0; i < turns; i++)
        {
            rows.Add(Row("user", $"u{i}", $"question number {i}"));

            // A tool result between every pair, because that is what a real
            // transcript looks like and it is most of the bytes.
            rows.Add("{\"type\":\"file-history-snapshot\",\"uuid\":\"h" + i + "\",\"blob\":\""
                     + new string('x', 400) + "\"}");

            rows.Add(Row("assistant", $"a{i}", $"answer number {i}"));
        }

        return rows;
    }

    // Enough rows to exceed a given number of bytes.
    private static List<string> Rows(int atLeastBytes)
    {
        var rows = new List<string>();
        var bytes = 0;

        for (var i = 0; bytes < atLeastBytes; i++)
        {
            var row = Row(i % 2 == 0 ? "user" : "assistant", $"r{i}", $"row {i} " + new string('y', 200));
            rows.Add(row);
            bytes += row.Length + 1;
        }

        return rows;
    }

    // Every row carries a timestamp, and that is not decoration.
    //
    // ChatTranscript stamps a row that has none with *now*, so a fixture without
    // one produces turns whose At depends on the moment it was mapped. These
    // tests compare turns that came over the mirror — mapped when the far side
    // read the file — against turns mapped again inside the assertion, and when
    // a second boundary fell between the two the whole comparison failed on a
    // one-second difference in a field nothing here is about.
    //
    // Measured, not theorised: ScrollingBackReadsTheOlderBytesAndStopsAtTheStart
    // and ALongTranscriptSurvivesBeingCutIntoManyFrames failed this way roughly
    // twice in twelve full runs, and the captured diff was two identical turns
    // whose At differed by exactly one.
    private const string RowAt = "2026-08-16T10:00:00Z";

    // A minute after the rows above, which is what the far side's clock is set
    // to. Far enough inside SessionLiveness.ParkedAfter that a change
    // to that window does not silently empty every roster in this file.
    internal static readonly DateTime LiveAt =
        new(2026, 8, 16, 10, 1, 0, DateTimeKind.Utc);

    private static string Row(string type, string uuid, string text) =>
        type == "user"
            ? $"{{\"type\":\"user\",\"uuid\":\"{uuid}\",\"timestamp\":\"{RowAt}\",\"message\":{{\"role\":\"user\",\"content\":\"{text}\"}}}}"
            : $"{{\"type\":\"assistant\",\"uuid\":\"{uuid}\",\"timestamp\":\"{RowAt}\",\"message\":{{\"role\":\"assistant\",\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}}}";

    // --- the loopback ------------------------------------------------------------------

    // Two Buddies wired directly to each other. Everything is real except the
    // pair of delegates that would otherwise paste a line into a tmux pane and
    // wait for a model to carry it.
    // --- the transfer table's bound -----------------------------------------

    // The far side keeps the last few transfers so a client can ask for a piece
    // again, and the table is bounded so a client that starts transfers and
    // never finishes them cannot accumulate. Eight is the bound; paging back
    // further than that is ordinary on a long conversation.
    //
    // What is asserted is that paging past the bound still works — an eviction
    // that dropped a transfer still in flight would show up as a page that
    // never arrives.
    [Fact]
    public async Task PagingBackFurtherThanTheTransferTableKeepsStillWorks()
    {
        // Past the window cap *and* far enough past it to need more pages than
        // the table keeps. The window covers up to MaxTailBytes now, so a
        // three-megabyte fixture arrives whole and there is nothing to page.
        var rows = Rows(MirrorProtocol.InitialBytes * 24);
        var path = WriteTranscript("verydeep.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        Assert.True(await harness.Client.OpenAsync("job-hunter"));

        var seen = new List<MirrorProtocol.MirrorTurn>(Assert.Single(harness.Windows).Turns);

        var pages = 0;
        for (; pages < 40 && harness.Client.HasMore("job-hunter"); pages++)
        {
            var older = await harness.Client.LoadOlderAsync("job-hunter");
            if (older is null) break;

            seen.InsertRange(0, older);
        }

        // More pages than the table keeps, so eviction genuinely happened rather
        // than the bound being wide enough to never apply.
        Assert.True(pages > 8, $"expected to page past the bound, managed {pages}");

        // Every page carried something, which is what an eviction dropping a
        // transfer still in flight would break — that is this test's subject.
        //
        // Deliberately NOT asserting the whole conversation came back in order:
        // that is ScrollingBackReadsTheOlderBytesAndStopsAtTheStart's claim, and
        // it is intermittently red on this branch's merge base for reasons that
        // have nothing to do with the transfer table (see the PR body). Copying
        // the assertion here would copy the flake with it.
        Assert.True(seen.Count > 0);
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    // --- a far side that starts transfers and never finishes them ------------

    // Pushed updates are assembled as they arrive, so a far side that starts one
    // and stops halfway leaves an assembly with nothing to complete it. The
    // table holding those is bounded at sixteen, because otherwise a far machine
    // — buggy, or malicious, or simply restarted mid-push — could grow it
    // without limit in a process the user leaves running for weeks.
    //
    // Driven by handing the client chunk frames directly: each one opens an
    // assembly and none of them ever completes, which is precisely the shape
    // being bounded.
    [Fact]
    public async Task AFarSideThatNeverFinishesAPushCannotGrowTheTableForEver()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("session.jsonl", Conversation(4)));

        Assert.True(await harness.HandshakeAsync("job-hunter"));

        // Twenty unfinished pushes, each claiming two pieces and sending one.
        for (var i = 0; i < 20; i++)
        {
            var frame = MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
                MirrorProtocol.Chunk, "push-" + i,
                new Dictionary<string, string>
                {
                    ["sub"] = "watch-1",
                    ["seq"] = "0",
                    ["of"] = "2"
                },
                Encoding.UTF8.GetBytes("half of something")));

            await harness.Client.OnFrameAsync(Harness.FarRelay, frame!);
        }

        // Nothing was delivered, because none of them completed — and, the point
        // of the case, nothing threw and the client is still usable.
        Assert.Empty(harness.Deltas);
        Assert.True(await harness.Client.OpenAsync("job-hunter"));
    }

    // --- a transfer that arrives whole and still is not what was sent --------

    // Every piece verified on arrival and the reassembled whole did not match.
    // Unlike a single bad piece, there is nothing to ask for again — asking for
    // any one of them would get the same bytes back — so the transfer is fatal
    // and the panel has to be told rather than left looking healthy.
    //
    // Produced by a courier that re-signs what it alters, which is a realistic
    // relay rather than a contrived one: anything that reformats a line and
    // re-frames it lands here.
    [Fact]
    public async Task ATransferWhoseWholeDigestFailsIsReportedRatherThanRetriedForEver()
    {
        var harness = new Harness(_dir) { ResignChunks = true };
        harness.AddSession("job-hunter", WriteTranscript("session.jsonl", Conversation(20)));

        Assert.True(await harness.HandshakeAsync("job-hunter"));

        Assert.False(await harness.Client.OpenAsync("job-hunter"));

        // Reported, and reported as the *whole* payload failing rather than as a
        // piece — which is what says there is nothing to ask for again.
        var failure = Assert.Single(harness.Failures);
        Assert.Equal("job-hunter", failure.Name);
        Assert.Contains("reassembled payload failed its hash", failure.Why);

        // And not re-requested: a resend would return the same bytes, so asking
        // again is a loop rather than a recovery.
        Assert.Equal(0, harness.Resends);
    }

    // --- a pushed update that did not survive --------------------------------

    // A delta cannot be re-requested usefully — the far side has already moved
    // its offset past it — so the honest answer is to say the live view is
    // broken rather than skip a message and carry on looking healthy. Skipping
    // is the tempting alternative and the wrong one: a panel that has quietly
    // lost a message is worse than one that says it stopped.
    [Fact]
    public async Task AnUpdateThatDidNotSurviveTheTripBreaksTheViewRatherThanSkippingAMessage()
    {
        var rows = Conversation(10);
        var path = WriteTranscript("live.jsonl", rows);

        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", path);

        await harness.HandshakeAsync("job-hunter");
        await harness.Client.OpenAsync("job-hunter");
        Assert.Single(harness.Windows);

        // Only from here, so the window that opened the view arrived intact and
        // this is genuinely about the push path.
        harness.MangleDeltas = true;

        File.AppendAllText(path, Row("assistant", "later", "said after the panel opened") + "\n");
        await harness.Server.TickAsync();

        Assert.Empty(harness.Deltas);

        var failure = Assert.Single(harness.Failures);
        Assert.Equal("job-hunter", failure.Name);

        // Says a hash failed rather than naming a message: from here the two are
        // indistinguishable, and the panel's job is to stop claiming to be live
        // rather than to explain the wire.
        Assert.Contains("hash", failure.Why);
    }

    // --- what each side calls itself ----------------------------------------

    // Both sides carry the account they belong to, and both are asked for it by
    // RemoteControlSessions when it routes a frame — a machine signed into two
    // accounts has a client and a server per account, and a frame answered by
    // the wrong one is a live view of somebody else's session.
    [Fact]
    public void EachSideKnowsWhichAccountItBelongsTo()
    {
        var harness = new Harness(_dir);

        Assert.Equal("acct", harness.Client.Account);
        Assert.Equal("acct", harness.Server.Account);
    }

    // --- a courier that dies mid-conversation ---------------------------------

    // The relay is a tmux pane on another machine and it can go away between one
    // frame and the next. Both sides swallow that rather than letting it out:
    // the client turns it into "couldn't reach the other machine" in the panel, and the
    // server simply stops talking to a peer it cannot reach.
    //
    // Asserted because the alternative is an exception on a background task —
    // which is not a live view that says it is broken, it is a live view that
    // silently stops updating while still looking healthy.
    [Fact]
    public async Task ARelayThatGoesAwayMidHandshakeIsReportedRatherThanThrown()
    {
        var harness = new Harness(_dir) { CourierThrows = true };
        harness.AddSession("job-hunter", WriteTranscript("session.jsonl", Conversation(4)));

        // Does not throw, and does not report the session as available.
        await harness.Client.DiscoverAsync(harness.Peers, new[] { "job-hunter" });

        Assert.NotEqual(
            RemoteMirrorClient.MirrorAvailability.Available,
            harness.Client.StateFor("job-hunter").Availability);
    }

    // And once a feed is open, a courier that starts throwing does not take the
    // panel down either — the open call answers false rather than propagating.
    [Fact]
    public async Task ARelayThatGoesAwayAfterTheHandshakeStillDoesNotThrow()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("session.jsonl", Conversation(4)));

        Assert.True(await harness.HandshakeAsync("job-hunter"));

        harness.CourierThrows = true;

        Assert.False(await harness.Client.OpenAsync("job-hunter"));
    }

    // The server's own send is wrapped for the same reason, and reaching it
    // needs the throw to start *after* the request has arrived — otherwise the
    // client's send fails first and the server is never asked anything.
    [Fact]
    public async Task TheServerSwallowsACourierThatDiesWhileItIsAnswering()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("session.jsonl", Conversation(4)));

        Assert.True(await harness.HandshakeAsync("job-hunter"));

        // Handed straight to the server, so the failing send is the reply.
        harness.CourierThrows = true;

        var frame = MirrorProtocol.TryParseFrame(
            MirrorProtocol.BuildFrame(MirrorProtocol.Roster, "r-1", new Dictionary<string, string>()));

        // Does not throw out of HandleAsync, which is what RemoteControlSessions
        // fires and forgets.
        await harness.Server.HandleAsync(Harness.NearRelay, frame!);
    }

    // --- a name that resolves to nothing ---------------------------------------

    // The registry knows a name and this machine has no session for it, which is
    // ordinary: `claude agents` lists what is registered, and Buddy only knows
    // what has fired a hook. The answer is "no live view", not an exception and
    // not somebody else's session.
    [Fact]
    public async Task ANameTheRegistryKnowsButNoSessionMatchesOffersNoLiveView()
    {
        var harness = new Harness(_dir);
        harness.AddSession("job-hunter", WriteTranscript("session.jsonl", Conversation(4)));

        // Registered, then its session taken away — the pid and the session id
        // both stop matching, which is the shape Resolve has to fall through.
        //
        // A second session is left in place on a different pid, so the pid
        // fallback genuinely iterates and finds nothing rather than skipping an
        // empty list. Those are different failures: one is "Buddy knows no
        // sessions", the other is "Buddy knows sessions, none of them this one",
        // and only the second is what a registry entry outliving its session
        // looks like.
        harness.AddSession("someone-else", WriteTranscript("other.jsonl", Conversation(2)));
        harness.ForgetSessionKeepingAgent("job-hunter");

        await harness.Client.DiscoverAsync(harness.Peers, new[] { "job-hunter" });

        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Unavailable,
            harness.Client.StateFor("job-hunter").Availability);
    }

    // CB-306: a Claude Code session OpenClaw spawned to run an agent's
    // heartbeat crosses the link marked as one, and the near machine's own
    // settings decide whether it is drawn. The ordinary session beside it is
    // the negative control: it is unmarked and passes every setting.
    [Fact]
    public async Task AnOpenClawHeartbeatSpawnCrossesMarkedAndTheViewersSettingsDecide()
    {
        var harness = new Harness(_dir);
        var workspace = Path.Combine(_dir, ".openclaw", "workspace-sample-zara");
        harness.AddSession("sid:0000aaaa", WriteTranscript("heartbeat.jsonl", new[]
        {
            "{\"type\":\"queue-operation\",\"operation\":\"enqueue\"}",
            "{\"type\":\"user\",\"uuid\":\"u1\",\"message\":{\"role\":\"user\",\"content\":"
                + "\"A scheduled reminder has been triggered. The reminder content is:\\n\\nHEARTBEAT: run the routine.\"}}",
            "{\"type\":\"assistant\",\"uuid\":\"a1\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"HEARTBEAT_OK\"}]}}"
        }), s =>
        {
            s.Entrypoint = OpenClawCliSession.SdkEntrypoint;
            s.Cwd = workspace;
            s.TmuxPane = "";
        });
        harness.AddSession("job-hunter", WriteTranscript("ordinary.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var known = harness.Client.Known();
        var spawn = Assert.Single(known, k => k.Entry.Name == "sid:0000aaaa").Entry;
        Assert.Equal("heartbeats", spawn.OpenClawCluster);
        Assert.Equal(workspace, spawn.OpenClawWorkspace);
        var ordinary = Assert.Single(known, k => k.Entry.Name == "job-hunter").Entry;
        Assert.Null(ordinary.OpenClawCluster);
        Assert.Null(ordinary.OpenClawWorkspace);

        string[] Shown(bool enabled, string[] gateway, ClusterMode heartbeats) =>
            RemoteControlSessions.ShownByOpenClawSettings(known, enabled, gateway,
                    heartbeats, ClusterMode.Hidden, ClusterMode.WithChats)
                .Select(k => k.Entry.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        // Heartbeats hidden, as the reporting viewer had them: only the ordinary session.
        Assert.Equal(new[] { "job-hunter" }, Shown(false, Array.Empty<string>(), ClusterMode.Hidden));

        // Heartbeats shown with the chats: both.
        Assert.Equal(new[] { "job-hunter", "sid:0000aaaa" },
            Shown(false, Array.Empty<string>(), ClusterMode.WithChats));

        // Shown, but this machine's gateway already draws that agent: the
        // spawn is a duplicate and goes; the ordinary session stays.
        Assert.Equal(new[] { "job-hunter" }, Shown(true, new[] { workspace }, ClusterMode.WithChats));

        // The same gateway list with the integration switched off draws no
        // gateway orb, so the spawn is not a duplicate.
        Assert.Equal(new[] { "job-hunter", "sid:0000aaaa" },
            Shown(false, new[] { workspace }, ClusterMode.WithChats));
    }

    // An open-ended roster is a complete snapshot of one machine, not an
    // append-only notification. The second answer deliberately has no entries:
    // this is the unplugged Mini case that used to leave its last orb on screen
    // forever.
    [Fact]
    public async Task AnEmptyLaterRosterRemovesSessionsThePeerNoLongerOffers()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        harness.AddSession("second", WriteTranscript("second.jsonl", Conversation(2)));
        var rosterUpdates = 0;
        harness.Client.RosterUpdated += () => rosterUpdates++;

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Equal(2, harness.Client.Known().Count);
        Assert.Equal(1, rosterUpdates);

        harness.RemoveSession("first");
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal("second", Assert.Single(harness.Client.Known()).Entry.Name);
        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Unavailable,
            harness.Client.StateFor("first").Availability);
        Assert.Equal(2, rosterUpdates);

        harness.RemoveSession("second");
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Empty(harness.Client.Known());
        Assert.Equal(3, rosterUpdates);
        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Unavailable,
            harness.Client.StateFor("second").Availability);
    }

    // --- CB-216: an unchanged roster is not sent again ----------------------------

    // The measured bug: a peer asks every ten seconds, and each answer carried
    // every persona picture again — about 17 MB, gzipped fresh, for a roster that
    // had not changed. The second ask here holds the hash of the first answer,
    // so it is told "unchanged" and nothing but a bare OK crosses the wire.
    [Fact]
    public async Task AnUnchangedRosterIsNotSentAgain()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        var rosterUpdates = 0;
        harness.Client.RosterUpdated += () => rosterUpdates++;

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.True(harness.ChunkFrames > 0);
        Assert.DoesNotContain(MirrorProtocol.RosterHashField + "=", AskedWith(harness));

        harness.ForgetFramesSoFar();
        harness.ToClient.Clear();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Contains(";" + MirrorProtocol.RosterHashField + "=", AskedWith(harness));
        Assert.Equal(0, harness.ChunkFrames);
        var answer = MirrorProtocol.TryParseFrame(Assert.Single(harness.ToClient))!;
        Assert.Equal(MirrorProtocol.Ok, answer.Type);
        Assert.Null(answer.Payload);

        // And the roster the client holds is untouched, with nothing announced.
        Assert.Equal("first", Assert.Single(harness.Client.Known()).Entry.Name);
        Assert.Equal(1, rosterUpdates);
    }

    [Fact]
    public async Task AChangedRosterIsSentInFullAgainstAStaleHash()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        harness.AddSession("second", WriteTranscript("second.jsonl", Conversation(2)));
        harness.ForgetFramesSoFar();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.True(harness.ChunkFrames > 0);
        Assert.Equal(2, harness.Client.Known().Count);

        // The new answer's hash replaces the old one, so a third ask with
        // nothing changed is unchanged again.
        harness.ForgetFramesSoFar();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Equal(0, harness.ChunkFrames);
    }

    // A reconnect starts again from nothing, so its first ask must be answered
    // in full — it is the only answer that puts the peer's orbs back.
    [Fact]
    public async Task ADisconnectForgetsTheHashSoTheNextAskIsAnsweredInFull()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        await harness.Client.AskWhatTheyHaveAsync(Array.Empty<string>());
        Assert.Empty(harness.Client.Known());

        harness.ForgetFramesSoFar();
        harness.ToServer.Clear();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.DoesNotContain(MirrorProtocol.RosterHashField + "=", AskedWith(harness));
        Assert.True(harness.ChunkFrames > 0);
        Assert.Equal("first", Assert.Single(harness.Client.Known()).Entry.Name);
    }

    // A relay answer changes this peer's entries by a route other than its
    // full roster, so the hash no longer describes what the client holds.
    [Fact]
    public async Task ARelayAnswerForgetsTheHashSoTheNextAskIsAnsweredInFull()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        harness.AddSession("second", WriteTranscript("second.jsonl", Conversation(2)));
        await harness.Client.DiscoverAsync(harness.Peers, new[] { "second" });

        harness.ToServer.Clear();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.DoesNotContain(MirrorProtocol.RosterHashField + "=", AskedWith(harness));
    }

    // An older server never sends a hash, so the client never has one to send
    // back and every ask gets the roster in full — the cost before this
    // change, and nothing worse.
    [Fact]
    public async Task AgainstAServerThatSendsNoHashEveryAskGetsTheRosterInFull()
    {
        var harness = new Harness(_dir) { StripRosterHash = true };
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        harness.ForgetFramesSoFar();
        harness.ToServer.Clear();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.DoesNotContain(MirrorProtocol.RosterHashField + "=", AskedWith(harness));
        Assert.True(harness.ChunkFrames > 0);
        Assert.Equal("first", Assert.Single(harness.Client.Known()).Entry.Name);
    }

    // An older *client* never sends a hash either, and is answered in full
    // every time. What it is sent is the same compressed bytes both times: the
    // server compresses an identical roster once, which is where its CPU went.
    [Fact]
    public async Task AnAskWithNoHashIsAnsweredInFullWithTheSameCompressedBytes()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("aaaa1111"));
        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("bbbb2222"));

        var payloads = harness.ToClient
            .Select(MirrorProtocol.TryParseFrame)
            .Where(frame => frame!.Type == MirrorProtocol.Chunk)
            .GroupBy(frame => frame!.Id)
            .Select(transfer => Convert.ToBase64String(
                transfer.SelectMany(frame => frame!.Payload!).ToArray()))
            .ToList();

        Assert.Equal(2, payloads.Count);
        Assert.Equal(payloads[0], payloads[1]);
    }

    // A hash that is present and wrong is a stale one, not a match.
    [Fact]
    public async Task AnAskHoldingSomeOtherHashIsAnsweredInFull()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        await harness.Server.HandleAsync(Harness.NearRelay, MirrorProtocol.TryParseFrame(
            MirrorProtocol.BuildFrame(MirrorProtocol.Hello, "cccc3333",
                new Dictionary<string, string>
                {
                    ["pv"] = "1",
                    [MirrorProtocol.RosterHashField] = new string('0', 64)
                }))!);

        Assert.Contains(harness.ToClient, line => line.Contains(";t=" + MirrorProtocol.Chunk));
    }

    // QA's repro on 0d427c22, verbatim: two sessions, nothing about either
    // changes, and the agent registry lists them the other way round on the
    // second poll. Content is identical, so the answer must be "unchanged".
    [Fact]
    public async Task TheSameSessionsListedInAnotherOrderAreUnchanged()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        harness.AddSession("second", WriteTranscript("second.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        harness.ReverseAgentOrder();
        harness.ForgetFramesSoFar();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal(0, harness.ChunkFrames);
        Assert.Equal(2, harness.Client.Known().Count);
    }

    // QA's follow-up: a reorder and a real change in the same poll. The sort
    // must not mask the new session, and once it has been sent the next poll
    // is unchanged again.
    [Fact]
    public async Task AReorderThatComesWithARealChangeIsSentAndThenSettles()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        harness.AddSession("second", WriteTranscript("second.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        harness.ReverseAgentOrder();
        harness.AddSession("third", WriteTranscript("third.jsonl", Conversation(2)));
        harness.ForgetFramesSoFar();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.True(harness.ChunkFrames > 0);
        Assert.Equal(3, harness.Client.Known().Count);

        harness.ForgetFramesSoFar();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Equal(0, harness.ChunkFrames);
    }

    // --- CB-216: pictures cross once, by id ----------------------------------------

    private static readonly byte[] Face = { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3 };
    private static readonly byte[] NewFace = { 137, 80, 78, 71, 13, 10, 26, 10, 9, 9, 9, 9 };

    private void WritePersona(byte[] picture, DateTime? written = null)
    {
        var path = Path.Combine(_dir, "face.png");
        File.WriteAllBytes(path, picture);
        if (written is not null) File.SetLastWriteTimeUtc(path, written.Value);
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"),
            "## Attributes\nName Faraday\nProfile Photo face.png\n");
    }

    [Fact]
    public async Task APictureCrossesOnceAndIsNotSentAgain()
    {
        WritePersona(Face);
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal(1, harness.PictureAsks);
        var persona = Assert.Single(harness.Client.Known()).Entry.Persona!;
        Assert.Equal(Face, persona.Avatar);
        Assert.Equal(MirrorProtocol.AvatarIdOf(Face), persona.AvatarId);

        harness.ForgetFramesSoFar();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal(1, harness.PictureAsks);
        Assert.Equal(0, harness.ChunkFrames);
        Assert.Equal(Face, Assert.Single(harness.Client.Known()).Entry.Persona!.Avatar);
    }

    // CB-322: a picture bigger than one piece goes in PictureChunkBytes pieces,
    // not as one frame that holds the link for as long as its write takes, and
    // the client puts them back together byte for byte. Three pieces, the last
    // one short, so the split has a remainder to get wrong.
    [Fact]
    public async Task ALargePictureCrossesInPiecesAndArrivesWhole()
    {
        var big = new byte[2 * MirrorProtocol.PictureChunkBytes + 1234];
        new Random(322).NextBytes(big);
        Face.CopyTo(big, 0);

        WritePersona(big);
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        harness.ForgetFramesSoFar();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal(1, harness.PictureAsks);
        Assert.Equal(big, Assert.Single(harness.Client.Known()).Entry.Persona!.Avatar);

        var pictureId = MirrorProtocol.AvatarIdOf(big);
        var pieces = harness.ToClient.Count(line =>
            line.Contains(";t=" + MirrorProtocol.Chunk + ";")
            && line.Contains(MirrorProtocol.AvatarIdField + "=" + pictureId));
        Assert.Equal(3, pieces);
    }

    // CB-306 regression on 6e1c2183: the persona, picture included, must still
    // reach the peer once a read that was pending at the first HELLO has
    // answered, and its id must be one the AVATAR request answers.
    [Fact]
    public async Task APersonaReadThatFinishesAfterTheFirstHelloReachesThePeerWithAFetchablePicture()
    {
        WritePersona(Face);
        using var release = new System.Threading.ManualResetEventSlim(false);
        var harness = new Harness(_dir);
        harness.PersonaCache = new PeerPersonaCache(
            (source, cwd, agent, dirs) =>
            {
                release.Wait();
                return RemoteMirrorServer.ReadPeerPersona(source, cwd, agent, dirs);
            },
            () => DateTime.UtcNow,
            OffThread.OnOwnThread,
            PeerAvatarStore.Shared.ById);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        try
        {
            await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
            Assert.Null(Assert.Single(harness.Client.Known()).Entry.Persona);
            Assert.Equal(0, harness.PictureAsks);

            release.Set();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (harness.PersonaCache.InFlight > 0 && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(5);

            await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

            Assert.Equal(1, harness.PictureAsks);
            var persona = Assert.Single(harness.Client.Known()).Entry.Persona!;
            Assert.Equal(MirrorProtocol.AvatarIdOf(Face), persona.AvatarId);
            Assert.Equal(Face, persona.Avatar);
        }
        finally { release.Set(); }
    }

    // The case the ticket's decision named: a picture that changes on the
    // serving machine reaches the peer, by a new id, on the next poll.
    [Fact]
    public async Task AChangedPersonaPictureReachesThePeer()
    {
        WritePersona(Face, written: new DateTime(2026, 9, 27, 12, 0, 0, DateTimeKind.Utc));
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        WritePersona(NewFace, written: new DateTime(2026, 9, 27, 12, 5, 0, DateTimeKind.Utc));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal(2, harness.PictureAsks);
        var persona = Assert.Single(harness.Client.Known()).Entry.Persona!;
        Assert.Equal(NewFace, persona.Avatar);
        Assert.Equal(MirrorProtocol.AvatarIdOf(NewFace), persona.AvatarId);
    }

    // A roster that changes for another reason is sent again, but it names the
    // same picture id, so the picture is not asked for again. This is the busy
    // case that A alone could not reach: a state flip used to resend every
    // picture.
    [Fact]
    public async Task ARosterChangeThatKeepsThePictureDoesNotFetchItAgain()
    {
        WritePersona(Face);
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        harness.AddSession("second", WriteTranscript("second.jsonl", Conversation(2)));
        harness.ForgetFramesSoFar();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.True(harness.ChunkFrames > 0);
        Assert.Equal(1, harness.PictureAsks);
        Assert.All(harness.Client.Known(), known => Assert.Equal(Face, known.Entry.Persona!.Avatar));
    }

    // A fetch that fails leaves the picture missing this poll, keeps no roster
    // hash, and so asks again, and gets the picture, on the next one.
    [Fact]
    public async Task AFailedPictureFetchIsRetriedOnTheNextPoll()
    {
        WritePersona(Face);
        var harness = new Harness(_dir) { RefusePictures = true };
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Null(Assert.Single(harness.Client.Known()).Entry.Persona!.Avatar);

        harness.RefusePictures = false;
        harness.ForgetFramesSoFar();
        harness.ToServer.Clear();
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.DoesNotContain(MirrorProtocol.RosterHashField + "=", AskedWith(harness));
        Assert.True(harness.ChunkFrames > 0);
        Assert.Equal(Face, Assert.Single(harness.Client.Known()).Entry.Persona!.Avatar);
    }

    // ...and one that fails for a picture that changed keeps the face the peer
    // was already showing, rather than dropping to letters.
    [Fact]
    public async Task AFailedFetchOfAChangedPictureKeepsTheOldOne()
    {
        WritePersona(Face, written: new DateTime(2026, 9, 27, 12, 0, 0, DateTimeKind.Utc));
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        WritePersona(NewFace, written: new DateTime(2026, 9, 27, 12, 5, 0, DateTimeKind.Utc));
        harness.RefusePictures = true;
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal(Face, Assert.Single(harness.Client.Known()).Entry.Persona!.Avatar);
    }

    // A session that had no picture, then gains one that fails to arrive, keeps
    // wearing its letters: there is no earlier face to fall back to.
    [Fact]
    public async Task AFirstPictureThatFailsToArriveLeavesTheLetters()
    {
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Null(Assert.Single(harness.Client.Known()).Entry.Persona);

        WritePersona(Face);
        harness.RefusePictures = true;
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var persona = Assert.Single(harness.Client.Known()).Entry.Persona!;
        Assert.Equal(MirrorProtocol.AvatarIdOf(Face), persona.AvatarId);
        Assert.Null(persona.Avatar);
    }

    // --- CB-252: the roster does not read the developer's own persona -------------

    private string WriteUserConfig(string name)
    {
        var dir = Path.Combine(_dir, "user-config");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "CLAUDE.md"), $"## Attributes\nName {name}\n");
        return dir;
    }

    // The shape measured red on develop before the seam: CLAUDE_CONFIG_DIR at a
    // persona, and a session that has no project persona of its own. A Harness
    // must not see it. Without the pin, this is the test that fails only on
    // machines that happen to have a persona.
    [Fact]
    public async Task AHarnessNeverReadsTheMachinesUserConfigPersona()
    {
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", WriteUserConfig("Leaked"));
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Null(Assert.Single(harness.Client.Known()).Entry.Persona);
    }

    // The control that stops the pin above passing trivially: the seam's own
    // directory is read, so an empty answer is a decision and not a dead path.
    [Fact]
    public async Task TheSeamsUserConfigDirIsWhatTheRosterReads()
    {
        var harness = new Harness(_dir);
        harness.UserConfigDirs = new[] { WriteUserConfig("Seamed") };
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal("Seamed", Assert.Single(harness.Client.Known()).Entry.Persona!.Name);
    }

    // The app's own default: no seam means ask the machine, which is
    // CLAUDE_CONFIG_DIR. Covers the `??` arm and pins that behaviour as unchanged.
    [Fact]
    public async Task WithNoSeamTheRosterAsksTheMachine()
    {
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", WriteUserConfig("Machine"));
        var harness = new Harness(_dir, machineUserConfigDirs: true);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        Assert.Equal("Machine", Assert.Single(harness.Client.Known()).Entry.Persona!.Name);
    }

    // Codex and Grok sessions reach the roster by a second path, straight from
    // the status files, and their pictures travel by id there too.
    [Fact]
    public async Task ACodexSessionsPictureAlsoTravelsById()
    {
        WritePersona(Face);
        var harness = new Harness(_dir);
        harness.AddCodexSession("codex work", WriteTranscript("codex.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var entry = Assert.Single(harness.Client.Known()).Entry;
        Assert.Equal(MirrorProtocol.CliCodex, entry.Cli);
        Assert.Equal(Face, entry.Persona!.Avatar);
        Assert.Equal(1, harness.PictureAsks);
    }

    // An AVATAR naming a picture this machine never offered is refused, so an
    // id cannot be used to read anything else off the serving machine.
    [Fact]
    public async Task APictureThisMachineNeverOfferedIsRefused()
    {
        var harness = new Harness(_dir);

        await harness.Server.HandleAsync(Harness.NearRelay, MirrorProtocol.TryParseFrame(
            MirrorProtocol.BuildFrame(MirrorProtocol.Avatar, "dddd4444",
                new Dictionary<string, string>
                {
                    [MirrorProtocol.AvatarIdField] = MirrorProtocol.AvatarIdOf(new byte[] { 1 })
                }))!);

        Assert.Contains(harness.ToClient, line => line.Contains("code=" + MirrorProtocol.ErrNoAvatar));
    }

    // Soren's mixed-version case: one server, an older peer that sends neither
    // `av` nor `rh`, and a newer one, asking in turn. The older peer is sent the
    // picture inline every time, as it always was; the newer one is sent an id,
    // fetches the picture once, and is then told "unchanged".
    [Fact]
    public async Task AnOlderAndANewerPeerAreEachAnsweredTheirOwnWay()
    {
        WritePersona(Face);
        var harness = new Harness(_dir);
        harness.AddSession("first", WriteTranscript("first.jsonl", Conversation(2)));

        for (var round = 0; round < 2; round++)
        {
            harness.ToClient.Clear();
            await harness.Server.HandleAsync(Harness.NearRelay, OldHello("old" + round));
            var old = MirrorProtocol.DecodeRoster(ReassembledPayload(harness.ToClient, "old" + round))!;
            var oldPersona = Assert.Single(old).Persona!;
            Assert.Equal(Face, oldPersona.Avatar);
            Assert.Null(oldPersona.AvatarId);

            harness.ForgetFramesSoFar();
            await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
            Assert.Equal(Face, Assert.Single(harness.Client.Known()).Entry.Persona!.Avatar);

            // The newer peer's first ask is answered in full; its second is not.
            Assert.Equal(round == 0, harness.ChunkFrames > 0);
        }

        Assert.Equal(1, harness.PictureAsks);
    }

    private static byte[] ReassembledPayload(IEnumerable<string> lines, string id) =>
        lines.Select(MirrorProtocol.TryParseFrame)
            .Where(frame => frame!.Type == MirrorProtocol.Chunk && frame.Id == id)
            .SelectMany(frame => frame!.Payload!)
            .ToArray();

    // --- CB-223: agent-team members over the direct link -----------------------

    // A team running on the far machine: the lead is registered, its two
    // members are not (the registry does not list them). The full roster now
    // offers all three, and each member says whose team it is in by the
    // lead's route — what the near side keys the lead's own orb by.
    [Fact]
    public async Task ATeamsMembersAreOfferedBesideTheirLeadAndSayWhoseTheyAre()
    {
        var harness = new Harness(_dir);
        harness.AddSession("backlog status check", WriteTranscript("lead.jsonl", Conversation(2)));
        var lead = harness.SessionIdOf("backlog status check");
        var a = harness.AddTeamMember("backlog status check", lead, "wren-asare", "blue",
            WriteTranscript("a.jsonl", Conversation(2)));
        var b = harness.AddTeamMember("backlog status check", lead, "hana-moriyama", "purple",
            WriteTranscript("b.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var known = harness.Client.Known().Select(k => k.Entry).ToList();
        Assert.Equal(3, known.Count);

        var leadEntry = known.Single(e => e.Route == RemoteMirrorServer.RouteFor(lead));
        Assert.Null(leadEntry.Lead);
        Assert.Null(leadEntry.Agent);

        var memberA = known.Single(e => e.Route == RemoteMirrorServer.RouteFor(a));
        Assert.Equal(RemoteMirrorServer.RouteFor(lead), memberA.Lead);
        Assert.Equal("wren-asare", memberA.Agent);
        Assert.Equal("blue", memberA.AgentColor);

        var memberB = known.Single(e => e.Route == RemoteMirrorServer.RouteFor(b));
        Assert.Equal(RemoteMirrorServer.RouteFor(lead), memberB.Lead);
        Assert.Equal("hana-moriyama", memberB.Agent);

        // And the near side pairs them on its own keys, with nothing
        // translated: each member's lead key is exactly the lead orb's key.
        var remotes = RemoteControlSessions.RemotesFromRoster("acct", harness.Client.Known(), DateTime.UtcNow);
        var leadRemote = remotes.Single(r => r.Route == RemoteMirrorServer.RouteFor(lead));
        Assert.Null(leadRemote.LeadKey);
        Assert.All(remotes.Where(r => r.Route != leadRemote.Route),
            member => Assert.Equal(leadRemote.Key, member.LeadKey));

        // Three sessions, one title: the client resolves each member by its
        // route and refuses the shared title outright, rather than handing
        // input to whichever arrived last.
        Assert.Equal(Harness.FarRelay, harness.Client.RelayFor(RemoteMirrorServer.RouteFor(a)));
        Assert.Equal(Harness.FarRelay, harness.Client.RelayFor(RemoteMirrorServer.RouteFor(b)));
        Assert.Null(harness.Client.RelayFor("backlog status check"));
    }

    // The visibility rule, pinned: a member whose lead this machine does not
    // offer — its lead has Remote Control off, so no registry row — is not
    // offered either. The lead row is the control: it is a live session on the
    // same disk and is not offered for the same reason.
    [Fact]
    public async Task AMemberWhoseLeadIsNotOfferedIsNotOfferedEither()
    {
        var harness = new Harness(_dir);
        harness.AddSession("someone else", WriteTranscript("other.jsonl", Conversation(2)));
        var hiddenLead = harness.AddUnregisteredSession("private team", WriteTranscript("hidden.jsonl", Conversation(2)));
        harness.AddTeamMember("private team", hiddenLead, "bryn-kowalczyk", "yellow",
            WriteTranscript("m.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var entry = Assert.Single(harness.Client.Known()).Entry;
        Assert.Equal("someone else", entry.Name);
        Assert.Null(entry.Lead);
    }

    // The real liveness rule on members, not an injected one: a member nobody
    // has spoken to since yesterday is offered parked (CB-307), exactly as a
    // registered session in that state is — and it is not taken for a
    // duplicate of its lead, whose title every member inherits. Its lead's transcript path names no file,
    // which is what keeps the lead itself out of the liveness question, and
    // the members that do get offered cover the other two transcript shapes —
    // a path to nothing, and no path at all — both offered without a
    // transcript to show.
    [Fact]
    public async Task AMemberNobodyHasSpokenToSinceYesterdayIsOfferedParked()
    {
        var harness = new Harness(_dir);
        harness.AddSession("backlog status check", Path.Combine(_dir, "no-such-lead.jsonl"));
        var lead = harness.SessionIdOf("backlog status check");
        var stale = harness.AddTeamMember("backlog status check", lead, "stale", "grey",
            WriteTranscript("stale-member.jsonl", Conversation(2)));
        var pathToNothing = harness.AddTeamMember("backlog status check", lead, "ghost", "blue",
            Path.Combine(_dir, "no-such-member.jsonl"));
        var noPath = harness.AddTeamMember("backlog status check", lead, "fresh", "green", "");

        harness.Server.Now = () => LiveAt.AddHours(23);

        // Read off what the server sent rather than what the client kept: the
        // client keeps only rows with a transcript or a pane to show. The
        // harness gives these team members a pane, so the client would now
        // keep them; this test passes because it reads the server's output,
        // not because the client drops them.
        await harness.Server.HandleAsync(Harness.NearRelay, OldHello("stale1"));
        var known = MirrorProtocol.DecodeRoster(ReassembledPayload(harness.ToClient, "stale1"))!.ToList();
        var staleEntry = known.Single(e => e.Route == RemoteMirrorServer.RouteFor(stale));
        Assert.True(staleEntry.Parked);
        Assert.Equal(RemoteMirrorServer.RouteFor(lead), staleEntry.Lead);

        var ghost = known.Single(e => e.Route == RemoteMirrorServer.RouteFor(pathToNothing));
        Assert.False(ghost.HasTranscript);
        Assert.Equal(RemoteMirrorServer.RouteFor(lead), ghost.Lead);

        var fresh = known.Single(e => e.Route == RemoteMirrorServer.RouteFor(noPath));
        Assert.False(fresh.HasTranscript);
        Assert.Null(fresh.Parked);
        Assert.Null(ghost.Parked);
        Assert.Equal(4, known.Count);
    }

    // A member's display name when it has no title: its folder, and with no
    // folder either, the name of its CLI — the same fallback Codex and Grok
    // rows get. The near side prefers the agent name anyway; this is what an
    // older Buddy, which knows nothing of agents, would show.
    [Fact]
    public async Task AnUntitledMemberIsNamedForItsFolderOrElseItsCli()
    {
        var harness = new Harness(_dir);
        harness.AddSession("lead", WriteTranscript("lead2.jsonl", Conversation(2)));
        var lead = harness.SessionIdOf("lead");
        var inFolder = harness.AddTeamMember("", lead, "a", "blue",
            WriteTranscript("folder.jsonl", Conversation(2)), cwd: Path.Combine(_dir, "menu-ux"));
        var nowhere = harness.AddTeamMember("", lead, "b", "blue",
            WriteTranscript("nowhere.jsonl", Conversation(2)), cwd: "");

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var known = harness.Client.Known().Select(k => k.Entry).ToList();
        Assert.Equal("menu-ux", known.Single(e => e.Route == RemoteMirrorServer.RouteFor(inFolder)).Name);
        Assert.Equal(MirrorProtocol.CliClaudeCode, known.Single(e => e.Route == RemoteMirrorServer.RouteFor(nowhere)).Name);
    }

    // A member offered from its status file carries the same facts any other
    // row does: its own /color when it set one (which outranks the team's on
    // the near side), and whether this machine can deliver text to it.
    [Fact]
    public async Task AMemberCarriesItsOwnColourAndItsDeliveryLikeAnyRow()
    {
        var harness = new Harness(_dir, wireDelivery: true) { CanDeliverAnswer = true };
        harness.AddSession("lead", WriteTranscript("lead3.jsonl", Conversation(2)));
        var lead = harness.SessionIdOf("lead");
        var member = harness.AddTeamMember("lead", lead, "wren", "blue",
            WriteTranscript("coloured.jsonl", Conversation(2)), color: "red");

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var entry = harness.Client.Known().Select(k => k.Entry).Single(e => e.Route == RemoteMirrorServer.RouteFor(member));
        Assert.Equal("red", entry.Color);
        Assert.Equal("blue", entry.AgentColor);
        Assert.True(entry.CanDeliver);
    }

    // A roster with no team in it is the same bytes it always was — the new
    // fields are absent, not null-valued — so CB-216's "unchanged" answer
    // still holds for every machine not running a team.
    [Fact]
    public async Task ARosterWithNoTeamCarriesNoTeamFieldsOnTheWire()
    {
        var harness = new Harness(_dir);
        harness.AddSession("solo", WriteTranscript("solo.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);

        var bytes = MirrorProtocol.RosterBytes(harness.Client.Known().Select(k => k.Entry).ToList());
        var json = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("\"lead\"", json);
        Assert.DoesNotContain("\"agent\"", json);
        Assert.DoesNotContain("\"agentColor\"", json);
    }

    private static MirrorProtocol.MirrorFrame OldHello(string id) =>
        MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
            MirrorProtocol.Hello, id, new Dictionary<string, string> { ["pv"] = "1" }))!;

    // The HELLO lines the client sent since ToServer was last cleared.
    private static string AskedWith(Harness harness) =>
        string.Join("\n", harness.ToServer.Where(line => line.Contains(";t=" + MirrorProtocol.Hello + ";")));

    // A failed refresh is not a roster saying "none": keep the last answer
    // until the peer either sends a verified replacement or disconnects.
    [Fact]
    public async Task AFailedRosterRefreshKeepsTheLastGoodAnswerUntilThePeerDisconnects()
    {
        var harness = new Harness(_dir);
        harness.AddSession("still-there", WriteTranscript("still.jsonl", Conversation(2)));

        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Single(harness.Client.Known());

        harness.CourierThrows = true;
        await harness.Client.AskWhatTheyHaveAsync(harness.Peers);
        Assert.Single(harness.Client.Known());

        await harness.Client.AskWhatTheyHaveAsync(Array.Empty<string>());
        Assert.Empty(harness.Client.Known());
        Assert.Equal(
            RemoteMirrorClient.MirrorAvailability.Unavailable,
            harness.Client.StateFor("still-there").Availability);
    }

    private sealed class Harness
    {
        public const string FarRelay = "claude-buddy-rc--claude-mini";
        public const string NearRelay = "claude-buddy-rc--claude-laptop";

        public RemoteMirrorClient Client { get; }
        public RemoteMirrorServer Server { get; }

        public List<RemoteMirrorClient.MirrorRows> Windows { get; } = new();
        public List<RemoteMirrorClient.MirrorRows> Deltas { get; } = new();
        public List<(string Name, string Why)> Failures { get; } = new();
        public List<(string Name, string Text)> Typed { get; } = new();
        public List<string> ToClient { get; } = new();

        // Every line the client sent, for asserting what it asked with.
        public List<string> ToServer { get; } = new();

        // A server that predates CB-216's roster hash: its answers carry no
        // `rh` field, so the client never learns one to send back.
        public bool StripRosterHash { get; set; }

        // CB-583: a far Buddy that predates PICS. Its HELLO replies carry no `ps`, and it never
        // answers a PICS it is sent (its switch has no default case), so a near side that sent
        // one anyway would wait out its timeout; ToServer shows whether any went.
        public bool FarPredatesPictures { get; set; }
        public int PicsFrames => ToServer.Count(line => line.Contains(";t=" + MirrorProtocol.Pics + ";"));

        // A server that cannot find the picture asked for: every AVATAR is
        // answered no-avatar, which is what a picture forgotten between the
        // roster and the fetch looks like.
        public bool RefusePictures { get; set; }

        // A far side that refuses every INPUT with this code and no msg.
        public string? CodeOnlyInputRefusal { get; set; }

        // Every ANSWER refused with this code, and this msg when there is one (CB-568).
        public (string Code, string? Msg)? AnswerRefusal { get; set; }

        // How many pictures the client has asked for.
        public int PictureAsks => ToServer.Count(line => line.Contains(";t=" + MirrorProtocol.Avatar + ";"));

        // CB-306: the far runner, wired only when a test sets it, so every
        // other test keeps the null seams an older harness has. SlashRan
        // records what reached it.
        public Func<SessionStatus, string, RemoteMirrorServer.SlashOutcome>? SlashRunner { get; set; }
        public IReadOnlyList<SlashCommand>? SlashCatalogue { get; set; }
        public bool SlashRunnerThrows { get; set; }
        public bool SlashCatalogueThrows { get; set; }

        // CB-306: the real far resolver, in place of the canned runner.
        public MirrorSlashHost? SlashHost { get; set; }

        // CB-306's second reopen: the persona cache the server reads through,
        // as LiveSeams wires PeerPersonaCache.Shared. Null resolves directly,
        // which is what every test written before it expects.
        public PeerPersonaCache? PersonaCache { get; set; }
        public List<string> SlashRan { get; } = new();

        // A far Buddy that predates the slash flag: it never sees `slash`, so
        // it types the line as ordinary text, which is what such a Buddy did.
        public bool FarPredatesSlash { get; set; }

        private int _chunkFrames;
        public int ChunkFrames => Volatile.Read(ref _chunkFrames);

        // The handshake pays for its own roster chunk, and a test about the
        // *window* should not have to subtract it.
        public void ForgetFramesSoFar() => Interlocked.Exchange(ref _chunkFrames, 0);
        public int Resends { get; private set; }

        // CB-307 addendum: the far pane's screen and Claude Code's own record,
        // as the typing gate reads them. Gated by default, on the real
        // MacBook prompt capture, so every typed test in this file goes
        // through the gate and still types; Ungated nulls both reads, which is
        // what a harness built before the gate looked like.
        public string? Screen { get; set; } = PaneFixtures.MacPromptAfterEsc;
        public string? Record { get; set; } = "idle";
        public int Captures { get; private set; }
        public (int After, string Then)? SwitchAfterCaptures { get; set; }

        // CB-307 item 3: the keys the far side pressed to answer a dialog, and
        // the ways that can go wrong. Wired unless the harness is ungated.
        public List<string> Pressed { get; } = new();
        public bool PressFails { get; set; }
        public bool PressThrows { get; set; }
        public bool PaneReadable { get; set; } = true;

        // CB-412: the dialog reader, apart from the typing gate's. Null leaves the
        // server on CapturePane/CanReadPane, as every harness before this was.
        public string? DialogScreen { get; set; }
        public bool DialogReadable { get; set; } = true;
        public int DialogReads { get; private set; }

        // The far screen moving after a key or typed text, as a real one
        // does: return the next screen, or null to leave it as it is.
        public Func<string, string?>? AfterPress { get; set; }
        public Func<string, string?>? AfterType { get; set; }
        public List<string> Literal { get; } = new();
        public bool TypeLiteralFails { get; set; }

        // CB-307: the typing gate's shadow mode on the far machine.
        public bool ShadowOn { get; set; }
        public Action? OnGateWait { get; set; }

        // A capture that throws rather than answering.
        public bool CaptureThrows { get; set; }

        // CB-407: two different lost messages. DropRequests loses what the client sends, so the
        // far side never sees it; DropReplies loses what the far side sends back, so it did the
        // work and only the answer never arrived.
        public bool DropRequests { get; set; }
        public bool DropReplies { get; set; }
        public int RecordReads { get; private set; }

        public bool ReplyEnabled { get; init; } = true;

        // CB-521: the far desktop's Muse orbs, as its Muse scan draws them.
        public List<(string, SessionStatus)> MuseRows { get; } = new();
        public bool NearPredatesMuse { get; set; }
        public FakeMuseHost? MuseHost { get; set; }

        // CB-521: stands in for the live Muse host; only the send gate is read by the roster.
        public sealed class FakeMuseHost : IMuseRemoteHost
        {
            public bool Available { get; set; } = true;
            public bool SendEnabled { get; set; }
            public MuseRemoteThread? Acquire(string key) => null;

            // The harness builds its server before a test sets MuseHost, so the server holds this
            // and asks for the current one each time.
            public sealed class Forward(Func<FakeMuseHost?> current) : IMuseRemoteHost
            {
                public bool Available => current()?.Available ?? false;
                public bool SendEnabled => current()?.SendEnabled ?? false;
                public MuseRemoteThread? Acquire(string key) => current()?.Acquire(key);
            }
        }
        public bool CanType { get; init; } = true;

        // Sessions that have no pane to type into, by title, while every
        // other session on the harness keeps one. Mutable, so a pane can
        // disappear between two rosters.
        public HashSet<string> Paneless { get; } = new(StringComparer.OrdinalIgnoreCase);

        // The far status file changing under a test, as Claude Code's does
        // when it fills in the transcript path after the first message.
        public void Reshape(string name, Action<SessionStatus> shape) =>
            shape(_sessions.First(s => s.Status.Title == name).Status);
        public bool TypeFails { get; init; }

        // CB-583: the terminal raising rather than answering, as a pane that vanished mid-type does.
        public bool TypeThrows { get; set; }

        // CB-105's messaging fallback. Only wired at all when the constructor
        // is told to (see wireDelivery below) — every test written before
        // this feature keeps constructing a Harness with Seams.CanDeliver and
        // Seams.Deliver literally null, which is the exact back-compat shape
        // TypingIsRefusedWhenThereIsNoPaneToTypeInto pins.
        public bool CanDeliverAnswer { get; set; }
        public DeliveryResult DeliverResult { get; set; } = DeliveryResult.Accepted;
        public string? DeliverAgentStatus { get; set; }
        public bool DeliverThrows { get; set; }
        public List<(string Name, string Text)> Delivered { get; } = new();

        // A courier that rewrites every payload it carries.
        public bool MangleChunks { get; set; }

        // A courier that rewrites a payload *and recomputes that piece's own
        // digest*, leaving the transfer's whole-payload digest alone.
        //
        // Every piece then verifies on arrival and the reassembled whole does
        // not, which is the one failure the resend machinery cannot fix — there
        // is no single bad piece to ask for again. Nothing about it is exotic: a
        // relay that reformats one line and re-frames it looks exactly like
        // this.
        public bool ResignChunks { get; set; }

        // ...and one that only rewrites *pushed* updates, which take a different
        // path through the client from a requested window.
        public bool MangleDeltas { get; set; }

        // ...or just the one, once.
        public bool MangleOnce { get; set; }

        private bool _mangledAlready;

        private readonly List<(string SessionId, SessionStatus Status)> _sessions = new();
        private readonly List<AgentRoster.Entry> _agents = new();
        private readonly string _dir;

        // `claude agents --json` failing where the server reads it. In
        // production that is a subprocess that timed out or a CLI that has been
        // upgraded out from under a running app — a throw, not an empty list —
        // and it is the one thing a serve tick has to survive without taking the
        // other accounts down with it. See ServeOneAsync.
        public bool AgentsThrow { get; set; }

        // What the roster resolves personas against. Empty by default, so a
        // Harness never reads the developer's real persona (CB-252).
        public IReadOnlyList<string> UserConfigDirs { get; set; } = Array.Empty<string>();

        public Harness(string dir, bool wireDelivery = false, bool machineUserConfigDirs = false, bool wireSlash = false,
            LastTurnCache? lastTurns = null, bool ungated = false, bool noTypeLiteral = false,
            bool noPressKey = false, bool noCanReadPane = false, Func<PeerFileEnv>? files = null,
            Func<IReadOnlyList<AgentRoster.Entry>?>? peekAgents = null, IRunControls? run = null,
            PeerChatPictures? chatPictures = null, bool endOffered = false,
            Func<byte[], string, string?>? savePicture = null)
        {
            _dir = dir;

            Server = new RemoteMirrorServer("acct", new RemoteMirrorServer.Seams(
                SendToClientAsync,
                () => _sessions,
                () => AgentsThrow
                    ? throw new InvalidOperationException("the agent registry did not answer")
                    : _agents,
                _ => ReplyEnabled,
                status => CanType && !Paneless.Contains(status.Title),
                (status, text) =>
                {
                    if (TypeThrows) throw new InvalidOperationException("the terminal went away");
                    Typed.Add((NameOf(status), text));
                    return Task.FromResult(!TypeFails);
                },
                // Left null unless a test asks for CB-105's messaging path —
                // see wireDelivery's own comment on CanDeliverAnswer above.
                CanDeliver: wireDelivery ? status => CanDeliverAnswer : null,
                Deliver: wireDelivery
                    ? (status, text) =>
                    {
                        if (DeliverThrows) throw new InvalidOperationException("messaging socket went away");

                        Delivered.Add((NameOf(status), text));
                        return Task.FromResult(new DeliveryReceipt(DeliverResult, DeliverAgentStatus));
                    }
                    : null,
                // Who may ask, which the server no longer guesses. It used to fall
                // back to a name test — anything called `claude-buddy-rc-…` was
                // taken for another Buddy's relay — and a name is not a credential.
                // It refuses by default now; the real transport answers properly,
                // because a peer has completed a TLS handshake with a certificate
                // somebody pinned by typing a code. A harness says yes explicitly.
                PeerAllowed: _ => true,
                MuseSessions: () => MuseRows,
                MuseHost: new FakeMuseHost.Forward(() => MuseHost),
                UserConfigDirs: machineUserConfigDirs ? null : () => UserConfigDirs,
                PersonaFor: (status, dirs, byId) => PersonaCache is { } personas
                    ? personas.Peek(status, dirs, byId)
                    : RemoteMirrorServer.ResolvePeerPersona(status, dirs, byId),
                SlashCommandsFor: wireSlash
                    ? status => SlashCatalogueThrows
                        ? throw new InvalidOperationException("catalogue scan failed")
                        : SlashHost?.CommandsFor(status) ?? SlashCatalogue!
                    : null,
                RunSlash: wireSlash
                    ? (status, line) =>
                    {
                        if (SlashHost is { } host) return host.RunAsync(status, line);
                        if (SlashRunnerThrows) throw new InvalidOperationException("bridge went away");
                        SlashRan.Add(line);
                        return Task.FromResult(SlashRunner!(status, line));
                    }
                    : null,
                LastTurns: lastTurns,
                RecordStatus: ungated ? null : ReadRecord,
                CapturePane: ungated ? null : CaptureScreen,
                CanReadPane: ungated || noCanReadPane ? null : _ => PaneReadable,
                DialogCapture: ungated ? null : status =>
                {
                    if (DialogScreen is null) return CaptureScreen(status);
                    DialogReads++;
                    return Task.FromResult<string?>(DialogScreen);
                },
                DialogCanRead: _ => DialogScreen is null ? noCanReadPane || PaneReadable : DialogReadable,
                PressKey: ungated || noPressKey ? null : (_, key) =>
                {
                    if (PressThrows) throw new InvalidOperationException("tmux went away");
                    if (PressFails) return Task.FromResult(false);
                    Pressed.Add(key);
                    if (AfterPress?.Invoke(key) is { } next) Screen = next;
                    return Task.FromResult(true);
                },
                Shadow: () => ShadowOn,
                GateDelay: _ => { OnGateWait?.Invoke(); return Task.CompletedTask; },
                TypeLiteral: ungated || noTypeLiteral ? null : (_, text) =>
                {
                    if (TypeLiteralFails) return Task.FromResult(false);
                    Literal.Add(text);
                    if (AfterType?.Invoke(text) is { } next) Screen = next;
                    return Task.FromResult(true);
                },
                // CB-363: null unless a test serves files, so every harness
                // above keeps a far side that never says rf=1.
                Files: files,
                PeekAgents: peekAgents,
                // CB-404: null unless a test drives run controls.
                RunControls: run,
                // CB-552: null unless a test offers CLI chat pictures, so every
                // harness above sends frames with no `i` on a CLI row.
                ChatPictures: chatPictures,
                EndOffered: endOffered ? () => true : null,
                // CB-583: null unless a test takes pictures, so every harness above
                // answers HELLO with no ps and refuses PICS as unsupported.
                SavePicture: savePicture));

            // The far machine's clock, parked beside the fixture's own instant.
            //
            // The roster now asks whether a session has been spoken to
            // recently, and `RowAt` below is deliberately a fixed moment rather
            // than "now" — so against a real clock every fixture here reads as
            // a conversation abandoned weeks ago, and the roster would answer
            // with nothing. Pinning the server's clock a minute after the rows
            // keeps that fixed instant *and* makes these sessions live, which
            // is what all but a handful of these tests are actually about.
            //
            // A test that cares about liveness sets it somewhere else; a test
            // about subscriptions lapsing already did exactly this.
            Server.Now = () => LiveAt;

            Client = new RemoteMirrorClient("acct", new RemoteMirrorClient.Seams(SendToServerAsync));

            Client.Delivered += rows =>
            {
                if (rows.Mode == RemoteMirrorClient.MirrorDelivery.Window) Windows.Add(rows);
                else Deltas.Add(rows);
            };

            Client.Failed += (name, why) => Failures.Add((name, why));
        }

        // The gate's two reads, counted.
        public string? ReadRecord(SessionStatus _)
        {
            RecordReads++;
            return Record;
        }

        public Task<string?> CaptureScreen(SessionStatus _)
        {
            Captures++;
            if (CaptureThrows) throw new InvalidOperationException("tmux went away");
            var shown = Screen;

            // The screen moves on after this many reads: what the next read sees.
            if (SwitchAfterCaptures is { } later && Captures >= later.After) Screen = later.Then;

            return Task.FromResult(shown);
        }

        // The machines to ask, by name. A direct link knows the machines it is
        // connected to; the relay-shaped list this replaced had to be filtered
        // down to that same answer.
        public IReadOnlyList<string> Peers => new[] { FarRelay };

        // `claude agents --json` listing the same sessions in another order,
        // which nothing about the real listing rules out between two polls.
        public void ReverseAgentOrder() => _agents.Reverse();

        // A Codex session: a status file with no agent-registry row, which the
        // full roster offers from the status files directly.
        public void AddCodexSession(string title, string transcriptPath,
            SessionSource source = SessionSource.Codex) =>
            _sessions.Add((Guid.NewGuid().ToString(), new SessionStatus
            {
                Title = title,
                Cwd = _dir,
                Source = source,
                TranscriptPath = transcriptPath,
                TmuxPane = "%2",
                SessionPid = 2000 + _sessions.Count,
            }));

        // CB-223: an agent-team member, as it really is on disk — a Claude
        // Code status file with no agent-registry row (the registry does not
        // list members; measured), whose Lead is its lead's session id, as the
        // snapshot's team read leaves it.
        public string AddTeamMember(string title, string leadSessionId, string agent, string agentColor,
            string transcriptPath, string? cwd = null, string color = "")
        {
            var sessionId = Guid.NewGuid().ToString();
            _sessions.Add((sessionId, new SessionStatus
            {
                Title = title,
                Cwd = cwd ?? _dir,
                Source = SessionSource.ClaudeCode,
                TranscriptPath = transcriptPath,
                TmuxPane = "%3",
                SessionPid = 3000 + _sessions.Count,
                Lead = leadSessionId,
                Agent = agent,
                AgentColor = agentColor,
                Color = color,
            }));
            return sessionId;
        }

        // A Claude Code session with no registry row and no team: the shape of
        // a lead whose own Remote Control is off, which the full roster must
        // not start offering because a member points at it.
        public string AddUnregisteredSession(string title, string transcriptPath)
        {
            var sessionId = Guid.NewGuid().ToString();
            _sessions.Add((sessionId, new SessionStatus
            {
                Title = title,
                Cwd = _dir,
                Source = SessionSource.ClaudeCode,
                TranscriptPath = transcriptPath,
                TmuxPane = "%4",
                SessionPid = 4000 + _sessions.Count,
            }));
            return sessionId;
        }

        public string SessionIdOf(string title) => _sessions.First(s => s.Status.Title == title).SessionId;

        public IEnumerable<string> SessionIdsOf(string title) =>
            _sessions.Where(s => s.Status.Title == title).Select(s => s.SessionId);

        public void AddSession(string name, string transcriptPath) => AddSession(name, transcriptPath, null);

        // CB-363: the registry as it stands, for a peek that has a roster.
        public IReadOnlyList<AgentRoster.Entry> AgentsNow => _agents.ToList();

        // CB-306: the same, with the status shaped by the test (an OpenClaw
        // spawn's entrypoint and workspace cwd).
        public void AddSession(string name, string transcriptPath, Action<SessionStatus>? shape)
        {
            var sessionId = Guid.NewGuid().ToString();

            _agents.Add(new AgentRoster.Entry(name, sessionId, 1000 + _agents.Count));

            _sessions.Add((sessionId, new SessionStatus
            {
                Title = name,
                Cwd = _dir,
                Source = SessionSource.ClaudeCode,
                TranscriptPath = transcriptPath,
                TmuxPane = "%1",
                SessionPid = 1000 + _sessions.Count,
                Color = "green"
            }));

            shape?.Invoke(_sessions[^1].Item2);
        }

        // Leaves the registry entry and takes the session away, which is what a
        // session that has exited without Buddy noticing looks like — and the
        // one shape where Resolve finds an agent and then matches nothing.
        public void ForgetSessionKeepingAgent(string name)
        {
            var at = _agents.FindIndex(a => a.Name == name);
            if (at < 0) return;

            _sessions.RemoveAll(s => s.SessionId == _agents[at].SessionId);
        }

        public void RemoveSession(string name)
        {
            var at = _agents.FindIndex(a => a.Name == name);
            if (at < 0) return;

            var sessionId = _agents[at].SessionId;
            _agents.RemoveAt(at);
            _sessions.RemoveAll(s => s.SessionId == sessionId);
        }

        public Task<bool> HandshakeAsync(params string[] names) =>
            Client.DiscoverAsync(Peers, names)
                .ContinueWith(_ => Client.StateFor(names[0]).Availability
                                   == RemoteMirrorClient.MirrorAvailability.Available);

        private string NameOf(SessionStatus status) => status.Title;

        // A courier that throws rather than answering, which is what a relay
        // that has died mid-conversation looks like from either side: the tmux
        // pane is gone, and the send does not fail politely.
        public bool CourierThrows { get; set; }

        // The near Buddy's frame reaching the far one.
        private async Task<bool> SendToServerAsync(string peer, string line)
        {
            Assert.Equal(FarRelay, peer);

            ToServer.Add(line);

            if (CourierThrows) throw new IOException("the relay went away");
            if (DropRequests) return true;

            var frame = MirrorProtocol.TryParseFrame(line);
            if (frame is null) return false;

            // An older far Buddy ignores a request it does not know and never replies.
            if (FarPredatesPictures && frame.Type == MirrorProtocol.Pics) return true;

            if (frame.Type == MirrorProtocol.Resend) Resends++;

            // CB-521: a near Buddy that predates Muse never says mu=1.
            if (NearPredatesMuse && frame.Fields.ContainsKey(MirrorProtocol.MuseField))
            {
                frame = frame with
                {
                    Fields = frame.Fields
                        .Where(field => field.Key != MirrorProtocol.MuseField)
                        .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal)
                };
            }

            if (FarPredatesSlash && frame.Fields.ContainsKey(MirrorProtocol.SlashField))
            {
                frame = frame with
                {
                    Fields = frame.Fields
                        .Where(field => field.Key != MirrorProtocol.SlashField)
                        .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal)
                };
            }

            if (CodeOnlyInputRefusal is { } code && frame.Type == MirrorProtocol.Input)
            {
                await Client.OnFrameAsync(FarRelay, MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
                    MirrorProtocol.Err, frame.Id, new Dictionary<string, string> { ["code"] = code }))!);
                return true;
            }

            if (AnswerRefusal is { } refusal && frame.Type == MirrorProtocol.Answer)
            {
                var fields = new Dictionary<string, string> { ["code"] = refusal.Code };
                if (refusal.Msg is { } msg) fields["msg"] = MirrorProtocol.Encode(msg);
                await Client.OnFrameAsync(FarRelay, MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(MirrorProtocol.Err, frame.Id, fields))!);
                return true;
            }

            if (RefusePictures && frame.Type == MirrorProtocol.Avatar)
            {
                await Client.OnFrameAsync(FarRelay, MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
                    MirrorProtocol.Err, frame.Id,
                    new Dictionary<string, string> { ["code"] = MirrorProtocol.ErrNoAvatar }))!);
                return true;
            }

            await Server.HandleAsync(NearRelay, frame);
            return true;
        }

        // ...and back the other way.
        private async Task<bool> SendToClientAsync(string peer, string line)
        {
            Assert.Equal(NearRelay, peer);

            ToClient.Add(line);

            if (CourierThrows) throw new IOException("the relay went away");
            if (DropReplies) return true;

            var frame = MirrorProtocol.TryParseFrame(line);
            if (frame is null) return false;

            if (FarPredatesPictures)
            {
                frame = frame with
                {
                    Fields = frame.Fields
                        .Where(field => field.Key != MirrorProtocol.PicturesField)
                        .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal)
                };
            }

            if (StripRosterHash)
            {
                frame = frame with
                {
                    Fields = frame.Fields
                        .Where(field => field.Key != MirrorProtocol.RosterHashField)
                        .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal)
                };
            }

            if (frame.Type == MirrorProtocol.Chunk)
            {
                Interlocked.Increment(ref _chunkFrames);

                if (MangleChunks || (MangleOnce && !_mangledAlready))
                {
                    _mangledAlready = true;
                    frame = Mangle(line) ?? frame;
                }
                else if (ResignChunks && frame.Get("wfrom") is not null)
                {
                    frame = Resign(frame) ?? frame;
                }
                else if (MangleDeltas && frame.Get("sub") is not null)
                {
                    frame = Mangle(line) ?? frame;
                }
            }

            await Client.OnFrameAsync(FarRelay, frame);

            // CB-384: the client acting on a frame the moment it lands, while the
            // far side is still inside the send that delivered it.
            if (AfterDelivered is { } after) await after(frame);

            return true;
        }

        // Called after every frame reaches the client, from inside the courier. A
        // test uses it to make the client's next request the instant a reply
        // arrives - what a fast client does - which is a race in production and a
        // certainty here.
        public Func<MirrorProtocol.MirrorFrame, Task>? AfterDelivered { get; set; }

        // Rebuilds the frame around different bytes, which recomputes that
        // piece's digest — BuildFrame appends it — while carrying the original
        // fields, and with them the transfer's whole-payload digest.
        private static MirrorProtocol.MirrorFrame? Resign(MirrorProtocol.MirrorFrame frame)
        {
            var swapped = Encoding.UTF8.GetBytes("a tidier version, correctly re-signed");

            return MirrorProtocol.TryParseFrame(
                MirrorProtocol.BuildFrame(frame.Type, frame.Id, frame.Fields, swapped));
        }

        // Swaps the payload for different bytes while leaving the digest alone,
        // which is precisely what a model rewording something it was asked to
        // relay would look like on the wire.
        private static MirrorProtocol.MirrorFrame? Mangle(string line)
        {
            var start = line.IndexOf(";p=", StringComparison.Ordinal);
            var end = line.IndexOf(";h=", StringComparison.Ordinal);
            if (start < 0 || end < 0) return null;

            var swapped = Convert.ToBase64String(
                Encoding.UTF8.GetBytes("a tidier version of whatever that said"));

            return MirrorProtocol.TryParseFrame(line[..(start + 3)] + swapped + line[end..]);
        }
    }
}
