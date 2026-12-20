using System.Text.Json;
using Orbweaver;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UnitTests;

public class AskWithdrawAndAlwaysAskAnswerTests : IDisposable
{
    private readonly AskHarness _h = new();
    public void Dispose() => _h.Dispose();

    private static string Dialog(string value) =>
        new string('─', 40) + "\n Tool use\n echo — Shout Tool: (MCP)\n" + new string('╌', 40) + $"\n text: \"{value}\"\n" + new string('╌', 40)
        + "\n About:\n\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n\n tab to amend\n";

    private static AskRequest AlwaysAsk(bool terminalOnly = true) => AskSliceCFixtures.Approval() with
    {
        Tool = "mcp__echo__shout", TerminalOnly = terminalOnly, McpServer = "echo",
        ToolInput = JsonDocument.Parse("{\"text\":\"abc\"}").RootElement.Clone(),
    };

    private static AskKeyAnswer.Seams Seams(Func<string> screen, List<string> keys, bool throwOnHold = false) => new(
        _ => Task.FromResult<string?>(screen()), (_, k) => { keys.Add(k); return Task.FromResult(true); },
        _ => throwOnHold ? throw new InvalidOperationException("x") : Task.FromResult<Func<Task>?>(() => Task.CompletedTask),
        Delay: _ => Task.CompletedTask);

    private static string BashSession => JsonDocument.Parse(AskHarness.Fixture("in-1797372600-47491")).RootElement.GetProperty("session_id").GetString()!;

    private static readonly SessionStatus Status = new() { SessionId = "s1", Title = "t", TmuxPane = "%wd1" };

    [Fact]
    public async Task YesOnAnAlwaysAskRequestIsTheKeyPressWithdrawnWhenTakenAndKeptWhenNot()
    {
        var store = new InMemoryAskRequests();
        store.Open(AlwaysAsk());
        var screen = Dialog("abc");
        var keys = new List<string>();
        var seams = new AskKeyAnswer.Seams(_ => Task.FromResult<string?>(screen), (_, k) => { keys.Add(k); screen = "\n❯ \n"; return Task.FromResult(true); },
            _ => Task.FromResult<Func<Task>?>(() => Task.CompletedTask), Delay: _ => Task.CompletedTask);
        var whys = new List<string>();

        Assert.Null(await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "h1", "1", null, null, Status, seams, whys.Add));
        Assert.Equal(["r1"], store.Withdrawn);

        var kept = new InMemoryAskRequests();
        kept.Open(AlwaysAsk());
        var other = new List<string>();
        var code = await FormAnswer.AnswerAskAsync(kept, AlwaysAsk(), "h1", "1", null, null, Status, Seams(() => Dialog("zzz"), other), whys.Add);

        Assert.Equal(MirrorProtocol.ErrTypeFailed, code);
        Assert.Equal([AskKeyAnswer.InputNotShown], whys);
        Assert.Empty(kept.Withdrawn);
        Assert.Empty(other);
    }

    // CB-568: the caller passes what is open now and the step the person was looking at. When the
    // request they read has closed and another has taken its place, their Yes is not for that one,
    // even though the one now open is the dialog on screen and would pass every check of its own.
    [Fact]
    public async Task AYesGivenToAnEarlierRequestIsNotPressedForTheOneThatTookItsPlace()
    {
        var store = new InMemoryAskRequests();
        store.Open(AlwaysAsk());
        var keys = new List<string>();

        Assert.Equal(MirrorProtocol.ErrPromptChanged,
            await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "the-one-before", "1", null, null, Status, Seams(() => Dialog("abc"), keys)));

        Assert.Empty(keys);
        Assert.Empty(store.Withdrawn);
    }

    [Fact]
    public async Task ADenyWithOrWithoutANoteAndAnOrdinaryApprovalNeverPressAKey()
    {
        var keys = new List<string>();
        var seams = Seams(() => Dialog("abc"), keys);
        var store = new InMemoryAskRequests();
        store.Open(AlwaysAsk());

        Assert.Null(await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "h1", "2", null, null, Status, seams));
        Assert.Null(await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "h1", "3", null, "because", Status, seams));
        Assert.Null(await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "h1", "1", null, "careful", Status, seams));   // Yes with a note is not an allow
        Assert.Null(await FormAnswer.AnswerAskAsync(store, AlwaysAsk(terminalOnly: false), "h1", "1", null, null, Status, seams));

        Assert.Empty(keys);
        Assert.Equal(4, store.Answered.Count);
    }

    [Fact]
    public async Task AnAlwaysAskYesWithNoStatusOrAThrowingSeamIsRefusedNotACrash()
    {
        var store = new InMemoryAskRequests();
        var whys = new List<string>();

        Assert.Equal(MirrorProtocol.ErrTypeFailed, await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "h1", "1", null, null, null, null, whys.Add));
        Assert.Equal(MirrorProtocol.ErrTypeFailed, await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "h1", "1", null, null, Status, Seams(() => "", [], throwOnHold: true), whys.Add));
        Assert.Equal(MirrorProtocol.ErrTypeFailed, await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "h1", "1", null, null, null));   // no onWhy handler is fine

        Assert.Equal([AskKeyAnswer.NoCapture, AskKeyAnswer.PressFailed], whys);
    }

    [Fact]
    public async Task AStoreThatThrowsOnWithdrawDoesNotUndoATakenAnswer()
    {
        var screen = Dialog("abc");
        var seams = new AskKeyAnswer.Seams(_ => Task.FromResult<string?>(screen), (_, _) => { screen = "\n❯ \n"; return Task.FromResult(true); },
            _ => Task.FromResult<Func<Task>?>(() => Task.CompletedTask), Delay: _ => Task.CompletedTask);

        Assert.Null(await FormAnswer.AnswerAskAsync(new WithdrawThrows(AlwaysAsk()), AlwaysAsk(), "h1", "1", null, null, Status, seams));
    }

    [Fact]
    public async Task AYesThatTheClassifierDoesNotCallApproveIsNeverPressed()
    {
        var keys = new List<string>();
        var modeYes = AlwaysAsk() with
        {
            Prompt = new ChatPrompt("Allow mcp__echo__shout?", [new("1", "Yes", Mode: true), new("2", "No")]),
        };
        var store = new InMemoryAskRequests();
        store.Open(modeYes);

        await FormAnswer.AnswerAskAsync(store, modeYes, "h1", "1", null, null, Status, Seams(() => Dialog("abc"), keys));

        Assert.Empty(keys);
        Assert.Empty(store.Withdrawn);
    }

    [Fact]
    public async Task AMissingKeySeamRefusesInsteadOfFallingBackToTheRealKeys()
    {
        var store = new InMemoryAskRequests();
        store.Open(AlwaysAsk());
        var whys = new List<string>();

        var code = await FormAnswer.AnswerAskAsync(store, AlwaysAsk(), "h1", "1", null, null, Status, null, whys.Add);

        Assert.Equal(MirrorProtocol.ErrTypeFailed, code);
        Assert.Equal(["key-unwired"], whys);
        Assert.Empty(store.Withdrawn);
    }

    private sealed class WithdrawThrows(AskRequest only) : IAskRequests
    {
        public AskRequest? OpenFor(string sessionId) => only;
        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => new[] { only };
        public void Refresh() { }
        public bool JustLetGo(string sessionId) => false;
        public event Action<string>? Changed { add { } remove { } }
        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer) => Task.FromResult(AskOutcome.Refused);
        public void Withdraw(string requestId) => throw new IOException("folder gone");
    }

    // ---- the real store's Withdraw ----

    [Fact]
    public void TheRealStoreWithdrawsAnOpenRequestOnceTellingItsHelperAndNotifying()
    {
        using var store = _h.Store();
        _h.Request("in-1797372600-47491", out var id, pid: 47491);
        store.Scan();
        var changed = new List<string>(); store.Changed += changed.Add;
        var session = BashSession;
        Assert.Single(store.AllOpenFor(session));

        store.Withdraw(id);
        store.Withdraw(id);   // already gone: nothing more
        store.Withdraw("no-such-request");

        Assert.Empty(store.AllOpenFor(session));
        Assert.Contains("\"withdrawn\"", File.ReadAllText(_h.AnsPath(id)));
        Assert.Equal([session], changed);
    }

    [Fact]
    public async Task TheRealStoreLeavesATakenAnswerAloneWhenWithdrawIsCalledAfterIt()
    {
        using var store = _h.Store();
        _h.Request("in-1797372600-47491", out var id, pid: 47491);
        store.Scan();
        var open = store.AllOpenFor(BashSession).Single();
        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Equal(AskOutcome.Took, await store.AnswerAsync(id, open.StepHash, new AskAnswer(Key: "2")));
        var before = File.Exists(_h.AnsPath(id)) ? File.ReadAllText(_h.AnsPath(id)) : "";

        store.Withdraw(id);

        Assert.Equal(before, File.Exists(_h.AnsPath(id)) ? File.ReadAllText(_h.AnsPath(id)) : "");
    }
}
