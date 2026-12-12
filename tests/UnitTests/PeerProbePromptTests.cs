using Xunit;

namespace Orbweaver.Tests;

// `peer-probe ... prompt` (CB-373): arguments, what a poll prints, and the exit code.
public class PeerProbePromptTests
{
    private static RemoteMirrorClient.PromptOutcome Err(string code) => new(null, code);

    private static RemoteMirrorClient.PromptOutcome Ok(MirrorProtocol.WirePrompt p) => new(p, null);

    private static readonly MirrorProtocol.WirePrompt Dialog = new(
        "Which colour?", [new("1", "Red"), new("2", "Blue")], "fp123");

    [Fact]
    public void ASessionAloneIsOnePoll()
    {
        var (request, error) = PeerProbePrompt.Parse(["s1"]);
        Assert.Null(error);
        Assert.Equal(new PeerProbePrompt.Request("s1", 0), request);
    }

    [Fact]
    public void WatchIsRead()
    {
        Assert.Equal(new PeerProbePrompt.Request("s1", 30), PeerProbePrompt.Parse(["--watch", "30", "s1"]).Request);
    }

    [Theory]
    [InlineData("--watch")]
    [InlineData("--watch", "x", "s1")]
    [InlineData("--watch", "-1", "s1")]
    public void ABadWatchIsRefused(params string[] args) =>
        Assert.Equal("--watch needs a number of seconds", PeerProbePrompt.Parse(args).Error);

    [Fact]
    public void UsageErrorsNameTheirReason()
    {
        Assert.Equal("unknown option --bogus", PeerProbePrompt.Parse(["--bogus"]).Error);
        Assert.Equal("prompt takes one session name", PeerProbePrompt.Parse(["a", "b"]).Error);
        Assert.Equal("prompt needs a session name", PeerProbePrompt.Parse([]).Error);
        Assert.Equal("prompt needs a session name", PeerProbePrompt.Parse([" "]).Error);
    }

    [Fact]
    public void APromptPrintsQuestionOptionsAndFingerprint()
    {
        Assert.Equal(
            ["question=Which colour?", "  option 1: Red", "  option 2: Blue", "fingerprint=fp123"],
            PeerProbePrompt.Describe(Ok(Dialog)));
    }

    [Fact]
    public void TabsArePrintedWhenTheFormHasThem()
    {
        var form = Dialog with { Tabs = [new("Colour", "active"), new("Size", "todo")] };
        Assert.Contains("tabs=Colour (active) | Size (todo)", PeerProbePrompt.Describe(Ok(form)));
    }

    [Fact]
    public void AnErrorPrintsItsCodeAndAMissingOneIsNoReply()
    {
        Assert.Equal(["error=no-prompt"], PeerProbePrompt.Describe(Err("no-prompt")));
        Assert.Equal([$"error={MirrorProtocol.ErrNoReply}"], PeerProbePrompt.Describe(new(null, null)));
    }

    [Fact]
    public async Task OnePollThatReturnsAPromptExitsZero()
    {
        var said = new List<string>();
        var code = await PeerProbePrompt.RunAsync(
            new(() => Task.FromResult("roster: s1 status=waiting"), () => Task.FromResult(Ok(Dialog)), _ => Task.CompletedTask, () => []),
            new("s1", 0), said.Add);

        Assert.Equal(0, code);
        Assert.Equal("[1/1] roster: s1 status=waiting", said[0]);
        Assert.Contains("fingerprint=fp123", said);
    }

    [Fact]
    public async Task OnePollThatErrorsExitsOne()
    {
        var code = await PeerProbePrompt.RunAsync(
            new(() => Task.FromResult("r"), () => Task.FromResult(Err("no-prompt")), _ => Task.CompletedTask, () => []),
            new("s1", 0), _ => { });

        Assert.Equal(1, code);
    }

    [Fact]
    public async Task WatchPollsEveryTwoSecondsAndAnyHitIsZero()
    {
        var pauses = new List<TimeSpan>();
        var replies = new Queue<RemoteMirrorClient.PromptOutcome>([Err("no-prompt"), Ok(Dialog), Err("no-prompt")]);

        var code = await PeerProbePrompt.RunAsync(
            new(() => Task.FromResult("r"), () => Task.FromResult(replies.Dequeue()), d => { pauses.Add(d); return Task.CompletedTask; }, () => []),
            new("s1", 4), _ => { });

        Assert.Equal(0, code);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], pauses);
        Assert.Empty(replies);
    }

    [Fact]
    public async Task NoSessionPrintsTheOfferedRosterTitles()
    {
        var said = new List<string>();
        var code = await PeerProbePrompt.RunAsync(
            new(() => Task.FromResult("r"), () => Task.FromResult(Err(MirrorProtocol.ErrNoSession)), _ => Task.CompletedTask,
                () => ["alpha", "beta"]),
            new("typo", 0), said.Add);

        Assert.Equal(1, code);
        Assert.Contains("the argument is the roster title; offered: alpha, beta", said);
    }

    [Fact]
    public void AnEmptyRosterIsSaidSo() =>
        Assert.Equal("the far roster offers no sessions", PeerProbePrompt.NoSessionHint([]));
}
