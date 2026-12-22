using Xunit;

namespace Orbweaver.Tests;

// CB-560 slice C: a peer's panel served from a request the hook reported, over the real
// client, protocol and server. The client here is the build that predates the hook: nothing
// on the client side changed, so every frame it sends and decodes is the old wire, and what
// these prove is that a new far machine answers it without reading or pressing its pane.
// The control is the far machine without the store (an old build): the same session is read
// off its screen exactly as before, and refused as it was when the pane cannot be read.
// AskRequests.Shared is process-wide, like the settings. The tests below that set it restore it, and this
// class is the only one in this project that sets it (it is in the ConfigDirEnv collection, on MirrorRoundTripTests.cs).
public partial class MirrorRoundTripTests
{
    private const string AskSid = "hooked-session";

    private static AskRequest Question(string step = "h1", string title = "Which colour?") =>
        new("r1", AskSid, "AskUserQuestion", AskRequest.QuestionKind,
            new AskForm(new ChatPrompt(title, [new("1", "Red"), new("2", "Blue"), new("3", "Type something.", FreeText: true)]),
                [], -1, "3", null),
            new ChatPrompt(title, [new("1", "Red"), new("2", "Blue"), new("3", "Type something.", FreeText: true)]),
            [], step, null);

    private static AskRequest Approval(string? plan = null) =>
        new("r2", AskSid, "Bash", AskRequest.PermissionKind, null,
            new ChatPrompt("Bash", [new("1", "Yes"), new("2", "No"), new("3", "No, and tell Claude what to do differently", FreeText: true)]),
            ["rm -rf build"], "p1", plan);

    private async Task<(Harness Harness, InMemoryAskRequests Store, List<string> Log)> AskHarness(
        bool dialogReadable = true, bool paneReadable = true, bool withStore = true)
    {
        // A screen that would be answered if anything read it: the control proves it is not.
        var harness = new Harness(_dir) { Screen = Cb373Captures.Screen("askform-single-100x40"), PaneReadable = paneReadable, DialogReadable = dialogReadable };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        var store = new InMemoryAskRequests();
        if (withStore) harness.Server.Ask = store;
        harness.AddSession("ask", Cb373Captures.PathOf("askform-single-pending.jsonl"), s => { s.State = "waiting"; s.SessionId = AskSid; });
        await harness.HandshakeAsync("ask");
        return (harness, store, log);
    }

    [Fact]
    public async Task AnOldPeerIsOfferedTheQuestionAndNothingOnTheFarPaneIsReadOrPressed()
    {
        var (harness, store, log) = await AskHarness();
        store.Open(Question(step: "step-1"));

        var (prompt, error) = await harness.Client.FetchPromptAsync("ask");

        Assert.Null(error);
        Assert.Equal("Which colour?", prompt!.Title);
        Assert.Equal(["Red", "Blue", "Type something.", "Dismiss"], prompt.Options.Select(o => o.Label));
        Assert.Equal("step-1", prompt.Fingerprint);
        Assert.Equal("3", prompt.FreeTextKey);
        Assert.Equal((0, 0), (harness.Captures, harness.DialogReads));
        Assert.Contains(log, l => l.Contains("-> ok") && l.EndsWith("source=hook"));
    }

    [Fact]
    public async Task AnAnswerFromAnOldPeerGoesIntoTheStoreWithItsFingerprintAndPressesNothing()
    {
        var (harness, store, log) = await AskHarness();
        store.Open(Question(step: "step-1"));
        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;

        Assert.Null(await harness.Client.AnswerPromptAsync("ask", "2", prompt.Fingerprint));

        var answered = Assert.Single(store.Answered);
        Assert.Equal(("r1", "step-1", new AskAnswer(Key: "2")), answered);
        Assert.Empty(harness.Pressed);
        Assert.Empty(harness.Literal);
        Assert.Equal((0, 0), (harness.Captures, harness.DialogReads));
        Assert.Contains(log, l => l.Contains("key=2 -> ok"));
    }

    // CB-585: a peer's Dismiss crosses the existing ANSWER frame and only removes the card: nothing is answered.
    [Fact]
    public async Task APeersDismissRemovesTheCardWithoutAnsweringAndPressesNothing()
    {
        var (harness, store, log) = await AskHarness();
        store.Open(Question(step: "step-1"));
        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;
        Assert.Equal(AskFormView.DismissKey, prompt.Options[^1].Key);

        Assert.Null(await harness.Client.AnswerPromptAsync("ask", AskFormView.DismissKey, prompt.Fingerprint));

        Assert.Equal(["r1"], store.Withdrawn);
        Assert.Empty(store.Answered);
        Assert.Empty(harness.Pressed);
        Assert.Contains(log, l => l.Contains("key=dismiss -> ok"));
    }

    [Fact]
    public async Task FreeTextAndCommitCrossTheSameWire()
    {
        var (harness, store, _) = await AskHarness();
        store.Open(Question());
        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;

        Assert.Null(await harness.Client.AnswerFreeTextAsync("ask", "3", prompt.Fingerprint, "green"));
        Assert.Null(await harness.Client.CommitPromptAsync("ask", prompt.Fingerprint));

        Assert.Equal([new AskAnswer(Text: "green"), new AskAnswer(Commit: true)], store.Answered.Select(a => a.Answer));
        Assert.Empty(harness.Literal);
    }

    [Fact]
    public async Task AStaleFingerprintIsRefusedAsChangedAndNothingIsRecorded()
    {
        var (harness, store, _) = await AskHarness();
        store.Open(Question(step: "step-1"));
        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;
        store.Step(Question(step: "step-2", title: "Which size?"));

        Assert.Equal(MirrorProtocol.ErrPromptChanged, await harness.Client.AnswerPromptAsync("ask", "1", prompt.Fingerprint));

        Assert.Empty(store.Answered);
        Assert.Equal("step-2", (await harness.Client.FetchPromptAsync("ask")).Prompt!.Fingerprint);
    }

    [Fact]
    public async Task AnApprovalIsOfferedWithItsToolAndInputAndAPlanIsFlagged()
    {
        var (harness, store, _) = await AskHarness();
        store.Open(Approval(plan: "1. build it"));

        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;

        Assert.Equal("Bash\nrm -rf build", prompt.Title);
        Assert.True(prompt.PlanApproval);
        Assert.Equal("1. build it", prompt.Plan);
        Assert.Null(prompt.CursorKey);   // nothing is preselected
        Assert.Null(await harness.Client.AnswerPromptAsync("ask", "1", prompt.Fingerprint));
        Assert.Equal(new AskAnswer(Key: "1"), store.Answered.Single().Answer);
    }

    [Fact]
    public async Task ADenialReasonTravelsAsFreeTextAndArrivesAsANote()
    {
        var (harness, store, _) = await AskHarness();
        store.Open(Approval());
        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;

        Assert.Null(await harness.Client.AnswerFreeTextAsync("ask", "3", prompt.Fingerprint, "use rm -i"));

        Assert.Equal(new AskAnswer(Key: "3", Note: "use rm -i"), store.Answered.Single().Answer);
    }

    [Theory]
    [InlineData((int)AskOutcome.Changed, "prompt-changed")]
    [InlineData((int)AskOutcome.Refused, "bad-key")]
    [InlineData((int)AskOutcome.NoEffect, "type-failed")]
    public async Task WhatTheStoreDoesNotTakeComesBackAsTheCodeAnOldPeerAlreadyKnows(int outcome, string code)
    {
        var (harness, store, _) = await AskHarness();
        store.NextOutcome = (AskOutcome)outcome;
        store.Open(Question());
        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;

        Assert.Equal(code, await harness.Client.AnswerPromptAsync("ask", "1", prompt.Fingerprint));
    }

    [Fact]
    public async Task APaneThatCannotBeReadDoesNotStopAnOpenRequestBeingServedOrAnswered()
    {
        var (harness, store, _) = await AskHarness(dialogReadable: false, paneReadable: false);
        store.Open(Question());

        var (prompt, error) = await harness.Client.FetchPromptAsync("ask");

        Assert.Null(error);
        Assert.Null(await harness.Client.AnswerPromptAsync("ask", "1", prompt!.Fingerprint));
        Assert.Single(store.Answered);
    }

    // ---- an always-ask approval answered from a peer's panel ----

    private static AskRequest AlwaysAsk() => Approval() with
    {
        Tool = "mcp__echo__shout", TerminalOnly = true, McpServer = "echo",
        ToolInput = System.Text.Json.JsonDocument.Parse("{\"text\":\"abc\"}").RootElement.Clone(),
    };

    // The structure of QA's real 2.1.348 capture, with the value as a parameter.
    private static string AlwaysAskDialog(string value) =>
        new string('─', 40) + "\n Tool use\n echo — Shout Tool: (MCP)\n" + new string('╌', 40) + $"\n text: \"{value}\"\n" + new string('╌', 40)
        + "\n About the echo — Shout Tool:\n │ Upper-cases text\n\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n\n tab to amend · esc to cancel\n";

    [Fact]
    public async Task AYesFromAPeerOnAnAlwaysAskApprovalIsEnterAtTheDialogThenWithdrawnAndADenyIsTheStoresVerdict()
    {
        var (harness, store, log) = await AskHarness();
        var screen = AlwaysAskDialog("abc");
        var keys = new List<string>();
        harness.Server.AskKeySeams = new AskKeyAnswer.Seams(_ => Task.FromResult<string?>(screen),
            (_, k) => { keys.Add(k); if (k == "Enter") screen = "\n❯ \n"; return Task.FromResult(true); },
            _ => Task.FromResult<Func<Task>?>(() => Task.CompletedTask), Delay: _ => Task.CompletedTask);
        store.Open(AlwaysAsk());
        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;

        Assert.Null(await harness.Client.AnswerPromptAsync("ask", "1", prompt.Fingerprint));

        Assert.Equal(["Enter"], keys);
        Assert.Equal(["r2"], store.Withdrawn);
        Assert.Empty(store.Answered);
        Assert.Empty(harness.Pressed);   // not the mirror's own screen path

        store.Open(AlwaysAsk() with { Id = "r3" });
        var again = (await harness.Client.FetchPromptAsync("ask")).Prompt!;
        Assert.Null(await harness.Client.AnswerPromptAsync("ask", "2", again.Fingerprint));
        Assert.Equal("r3", store.Answered.Single().RequestId);
        Assert.Equal(["Enter"], keys);   // a deny presses nothing
    }

    [Fact]
    public async Task AYesFromAPeerOnADialogThatIsNotThisRequestsIsRefusedAndTheCardStays()
    {
        var (harness, store, log) = await AskHarness();
        var keys = new List<string>();
        harness.Server.AskKeySeams = new AskKeyAnswer.Seams(_ => Task.FromResult<string?>(AlwaysAskDialog("other")),
            (_, k) => { keys.Add(k); return Task.FromResult(true); },
            _ => Task.FromResult<Func<Task>?>(() => Task.CompletedTask), Delay: _ => Task.CompletedTask);
        store.Open(AlwaysAsk());
        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;

        Assert.Equal(MirrorProtocol.ErrTypeFailed, await harness.Client.AnswerPromptAsync("ask", "1", prompt.Fingerprint));

        Assert.Empty(keys);
        Assert.Empty(store.Withdrawn);
        Assert.NotNull(store.OpenFor(AskSid));
        Assert.Contains(log, l => l.Contains("always-ask input-not-shown"));
    }

    // CB-568 rule 2d over the real client and server: a stopped teammate's Yes from a linked machine presses
    // nothing, and the panel there shows the far side's own sentence, word for word. The control is the same Yes
    // for a teammate still running, which goes on to read the far pane.
    [Fact]
    public async Task AYesFromAPeerForAStoppedTeammateShowsTheFarSidesSentenceAndPressesNothing()
    {
        var (harness, store, _) = await AskHarness();
        var (captures, keys) = (0, new List<string>());
        harness.Server.AskKeySeams = new AskKeyAnswer.Seams(_ => { captures++; return Task.FromResult<string?>("\n❯ \n"); },
            (_, k) => { keys.Add(k); return Task.FromResult(true); },
            _ => Task.FromResult<Func<Task>?>(() => Task.CompletedTask), Delay: _ => Task.CompletedTask);
        store.Open(AskPrompts.BuildTeammate("tm-1", AskSid,
            new TeamMailbox.Request("1", "tina", "Bash", "toolu_1", "",
                System.Text.Json.JsonDocument.Parse("{\"command\":\"touch short.txt\"}").RootElement.Clone(), null, null),
            DateTimeOffset.UnixEpoch));
        store.Stopped = true;
        var session = new RemoteControlChatSession("rc:.claude:ask", ".claude", "ask") { ClientSeam = () => harness.Client };

        async Task AnswerYes()
        {
            var wire = (await harness.Client.FetchPromptAsync("ask")).Prompt!;
            session.ApplyReply(new RemoteControlChatSession.PromptReply(
                RemoteControlChatSession.PromptReplyKind.Prompt, AskFormView.FromWire(wire), wire.Fingerprint));
            await session.AnswerAsync(session.Prompt!.Options.Single(o => o.Label == "Yes"));
        }

        await AnswerYes();
        Assert.Contains(session.History, t => t.Text == "tina has stopped, so this can't run. Choose No to clear it.");
        Assert.Equal(0, captures);
        Assert.Empty(keys);
        Assert.Empty(harness.Pressed);
        Assert.NotNull(store.OpenFor(AskSid));

        store.Stopped = false;
        await AnswerYes();
        Assert.True(captures > 0);
        Assert.Empty(keys);   // nothing on that screen is tina's dialog
        Assert.Contains(session.History, t => t.Text.Contains("Answer it at the terminal", StringComparison.Ordinal));
    }

    // CB-568, from QA on the mini: a status read off its file names no session (SessionId is [JsonIgnore]), and the
    // server found the open request by that name. So a teammate's open request was missed, and a peer's Yes on a
    // stopped teammate's card was read and pressed off the screen. Here the status is as a file gives it, and the
    // request is under the session's real id: the store must serve it and the stopped Yes must press nothing.
    [Fact]
    public async Task AStatusReadOffItsFileStillFindsTheOpenRequestAndAStoppedYesPressesNothing()
    {
        var harness = new Harness(_dir) { Screen = Cb373Captures.Screen("askform-single-100x40") };
        var log = new List<string>();
        harness.Server.AnswerLog = (_, detail) => log.Add(detail);
        var store = new InMemoryAskRequests();
        harness.Server.Ask = store;
        harness.AddSession("lead", Cb373Captures.PathOf("askform-single-pending.jsonl"), s => s.State = "waiting");   // no SessionId
        await harness.HandshakeAsync("lead");
        var sid = harness.AgentsNow.Single(a => a.Name == "lead").SessionId;
        var keys = new List<string>();
        harness.Server.AskKeySeams = new AskKeyAnswer.Seams(_ => Task.FromResult<string?>("\n❯ \n"),
            (_, k) => { keys.Add(k); return Task.FromResult(true); },
            _ => Task.FromResult<Func<Task>?>(() => Task.CompletedTask), Delay: _ => Task.CompletedTask);
        store.Open(AskPrompts.BuildTeammate("tm-1", sid,
            new TeamMailbox.Request("1", "omar", "Bash", "toolu_1", "",
                System.Text.Json.JsonDocument.Parse("{\"command\":\"touch real-omar.txt\"}").RootElement.Clone(), null, null),
            DateTimeOffset.UnixEpoch));
        store.Stopped = true;

        var prompt = (await harness.Client.FetchPromptAsync("lead")).Prompt!;
        Assert.Contains(log, l => l.Contains("source=hook"));
        var yes = prompt.Options.Single(o => o.Label == "Yes");
        var (code, why) = await harness.Client.AnswerPromptDetailedAsync("lead", yes.Key, prompt.Fingerprint);

        Assert.Equal(MirrorProtocol.ErrTypeFailed, code);
        Assert.Equal("omar has stopped, so this can't run. Choose No to clear it.", why);
        Assert.Empty(keys);
        Assert.Empty(harness.Pressed);   // and not the screen path either
    }

    // CB-568, the hole the lookup fix above does not close: the store has no card (it closed one the screen still
    // shows, has not opened one yet, or missed the mailbox line) while a teammate's dialog is on the lead's screen.
    // Rafaela's sequence: tina asks, tina is killed, a peer answers Yes off the screen. A Yes must name the stopped
    // teammate and press nothing; a live teammate's Yes still presses, and a No always does.
    internal static readonly string TinasDialog = string.Join("\n",
        "  as instructed. Both agents have finished,", "  and nothing is pending.", "",
        new string('─', 45),
        " Bash command · from the tina agent",
        " Create empty short.txt in project directory", "",
        new string('╌', 45),
        " touch /private/tmp/cb568/dlg/proj/short.txt",
        new string('╌', 45), "",
        " Do you want to proceed?",
        " ❯ 1. Yes",
        "   2. Yes, and switch to auto mode · auto",
        "      mode handles these prompts for you",
        "   3. No", "",
        " tab to amend · esc to cancel") + "\n";

    [Theory]
    [InlineData(true, "Yes", null, "tina has stopped, so this can't run. Choose No to clear it.")]
    [InlineData(true, "Yes, and switch to auto mode", null, "tina has stopped, so this can't run. Choose No to clear it.")]
    [InlineData(true, "No", "3", null)]
    [InlineData(false, "Yes", "1", null)]
    public async Task APeersYesOnAStoppedTeammatesDialogWithNoCardPressesNothing(bool stopped, string label, string? pressed, string? why)
    {
        var harness = new Harness(_dir) { Screen = TinasDialog };
        harness.Server.Ask = new InMemoryAskRequests();   // nothing open
        harness.AddSession("lead", Cb373Captures.PathOf("askform-single-pending.jsonl"), s => s.State = "waiting");
        await harness.HandshakeAsync("lead");
        var sid = harness.AgentsNow.Single(a => a.Name == "lead").SessionId;
        harness.Server.Teammates = new TeammateScreen.Seams(_ => false, lead => lead == sid ? ["tina", "omar"] : null,
            (lead, name) => stopped && lead == sid && name == "tina");

        var prompt = (await harness.Client.FetchPromptAsync("lead")).Prompt!;
        var option = prompt.Options.Single(o => o.Label.StartsWith(label, StringComparison.Ordinal) && (label != "Yes" || o.Label == "Yes"));
        var (code, said) = await harness.Client.AnswerPromptDetailedAsync("lead", option.Key, prompt.Fingerprint);

        if (pressed is null)
        {
            Assert.Equal(MirrorProtocol.ErrTypeFailed, code);
            Assert.Equal(why, said);
            Assert.Empty(harness.Pressed);
        }
        else
        {
            Assert.Null(code);
            Assert.Equal([pressed], harness.Pressed);
        }
    }

    // ---- the controls: a far build without the store, and a store with nothing open ----

    [Fact]
    public async Task ControlAFarBuildWithoutTheStoreStillRefusesAnUnreadablePane()
    {
        var (harness, _, _) = await AskHarness(dialogReadable: false, paneReadable: false, withStore: false);

        Assert.Equal(MirrorProtocol.ErrNoPane, (await harness.Client.FetchPromptAsync("ask")).Error);
    }

    [Fact]
    public async Task ControlAFarBuildWithoutTheStoreReadsTheScreenAndPressesTheKey()
    {
        var (harness, _, _) = await AskHarness(withStore: false);

        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;
        Assert.Null(await harness.Client.AnswerPromptAsync("ask", "2", prompt.Fingerprint));

        Assert.True(harness.Captures > 0 || harness.DialogReads > 0);
        Assert.Equal(["2"], harness.Pressed);
    }

    [Fact]
    public async Task ControlAStoreWithNothingOpenForThatSessionReadsTheScreenToo()
    {
        var (harness, store, _) = await AskHarness();
        store.Open(new AskRequest("other", "another-session", "Bash", AskRequest.PermissionKind, null,
            new ChatPrompt("t", []), [], "x", null));

        var prompt = (await harness.Client.FetchPromptAsync("ask")).Prompt!;
        Assert.Null(await harness.Client.AnswerPromptAsync("ask", "2", prompt.Fingerprint));

        Assert.Equal(["2"], harness.Pressed);
        Assert.Empty(store.Answered);
    }

    // ---- every typed path asks the shared store (nothing here sets an `ask` argument) ----

    private sealed class SharedStore : IDisposable
    {
        public readonly InMemoryAskRequests Store = new();
        private readonly IAskRequests? _before = AskRequests.Shared;

        public SharedStore() => AskRequests.Shared = Store;
        public void Dispose() => AskRequests.Shared = _before;
    }

    [Fact]
    public async Task AMirroredMessageIsRefusedWhileARequestIsOpenAndTypedWhenNoneIs()
    {
        using var shared = new SharedStore();
        var harness = new Harness(_dir);   // its pane reads as a clean prompt: the request is the only reason
        harness.AddSession("ask", WriteTranscript("ask-input.jsonl", Conversation(2)), s => s.SessionId = AskSid);
        await harness.HandshakeAsync("ask");

        Assert.Null((await harness.Client.SendInputDetailedAsync("ask", "before")).Error);   // control

        shared.Store.Open(Question());
        var refused = await harness.Client.SendInputDetailedAsync("ask", "during");

        Assert.Equal(MirrorProtocol.ErrNotAtPrompt, refused.Error);
        Assert.StartsWith("it is showing a dialog", refused.Why);
        Assert.Equal(["before"], harness.Typed.Select(t => t.Text));
    }

    // CB-568 (Hana): the same, for a status as a file gives it, with no SessionId. The typing gate finds an open
    // request by that name, so the server names it on every frame that resolves a session, not only an answer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStatusReadOffItsFileStillStopsTypingWhileARequestIsOpen(bool slash)
    {
        using var shared = new SharedStore();
        var typed = new List<string>();
        var harness = new Harness(_dir, wireSlash: slash);
        if (slash)
            harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
                _ => true, _ => false, _ => null,
                _ => new[] { new SlashCommand("/ship-it", "") },
                (_, line) => { typed.Add(line); return Task.FromResult(true); },
                (_, _, _) => Task.FromResult(MirrorSlashHost.ControlVerdict.Done),
                RecordStatus: harness.ReadRecord, CapturePane: harness.CaptureScreen, CanReadPane: _ => true));
        harness.AddSession("ask", WriteTranscript($"ask-file-{slash}.jsonl", Conversation(2)));   // no SessionId
        await harness.HandshakeAsync("ask");
        var sid = harness.AgentsNow.Single(a => a.Name == "ask").SessionId;

        shared.Store.Open(Question() with { SessionId = sid });
        var outcome = await harness.Client.SendInputDetailedAsync("ask", slash ? "/ship-it" : "during", slash: slash);

        if (slash) Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
        else Assert.Equal(MirrorProtocol.ErrNotAtPrompt, outcome.Error);
        Assert.Empty(typed);
        Assert.Empty(harness.Typed);
    }

    [Fact]
    public async Task TheSlashHostsTypedArmAndTheRunHostAskTheSharedStoreToo()
    {
        using var shared = new SharedStore();
        var typed = new List<string>();
        var harness = new Harness(_dir, wireSlash: true);
        harness.SlashHost = new MirrorSlashHost(new MirrorSlashHost.Seams(
            _ => true, _ => false, _ => null,
            _ => new[] { new SlashCommand("/ship-it", "") },
            (_, line) => { typed.Add(line); return Task.FromResult(true); },
            (_, _, _) => Task.FromResult(MirrorSlashHost.ControlVerdict.Done),
            RecordStatus: harness.ReadRecord, CapturePane: harness.CaptureScreen, CanReadPane: _ => true));
        harness.AddSession("ask", WriteTranscript("ask-slash.jsonl", Conversation(2)), s => s.SessionId = AskSid);
        await harness.HandshakeAsync("ask");

        var control = await harness.Client.SendInputDetailedAsync("ask", "/ship-it", slash: true);   // no request open: typed
        Assert.NotEqual(MirrorProtocol.ViaRefused, control.Via);
        Assert.Equal(["/ship-it"], typed);

        shared.Store.Open(Question());
        var outcome = await harness.Client.SendInputDetailedAsync("ask", "/ship-it", slash: true);

        Assert.Equal(MirrorProtocol.ViaRefused, outcome.Via);
        Assert.Equal(["/ship-it"], typed);   // still only the control's
    }

    [Fact]
    public async Task TheRunHostsTypedPathAsksTheSharedStore()
    {
        using var shared = new SharedStore();
        var typed = new List<string>();
        var status = new SessionStatus { SessionId = AskSid, Source = SessionSource.ClaudeCode, State = "idle", TmuxPane = "%1" };
        Task<(bool, string?, string?)> Send() => TypingGate.GuardedTypeAsync(status, "/model x",
            (_, line) => { typed.Add(line); return Task.FromResult(true); },
            _ => "idle", _ => Task.FromResult<string?>(PaneFixtures.MacPromptAfterEsc), _ => true);

        Assert.True((await Send()).Item1);   // no request open: typed
        shared.Store.Open(Question());
        var (ok, refusal, _) = await Send();

        Assert.False(ok);
        Assert.StartsWith("it is showing a dialog", refusal);
        Assert.Equal(["/model x"], typed);
    }
}
