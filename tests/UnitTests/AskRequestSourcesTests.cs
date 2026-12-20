using Xunit;

namespace Orbweaver.Tests;

// CB-568: two stores behind one IAskRequests.
public class AskRequestSourcesTests
{
    private static AskRequest Req(string id, int second, string session = "lead") =>
        new(id, session, "Bash", AskRequest.PermissionKind, null, new ChatPrompt("Allow Bash?", []), [], "hash-" + id, null)
        {
            AskedAt = DateTimeOffset.UnixEpoch.AddSeconds(second),
        };

    private readonly InMemoryAskRequests _hook = new(), _team = new();
    private readonly AskRequestSources _all;
    private readonly List<string> _changed = [];

    public AskRequestSourcesTests()
    {
        _all = new AskRequestSources(_hook, _team);
        _all.Changed += _changed.Add;
    }

    [Fact]
    public void RequestsFromBothComeInTheOrderTheyWereAsked()
    {
        Assert.Null(_all.OpenFor("lead"));
        _hook.Open(Req("h", 2));
        _team.Open(Req("t1", 1));
        _team.Open(Req("t3", 3));
        _team.Open(Req("x", 0, "another"));

        Assert.Equal(["t1", "h", "t3"], _all.AllOpenFor("lead").Select(r => r.Id));
        Assert.Equal("t1", _all.OpenFor("lead")!.Id);
        Assert.Equal(["lead", "lead", "lead", "another"], _changed);
    }

    // A request whose verdict is written waits for its helper: still open for the typing
    // check, no longer on show. Merging AllOpenFor would put it back on the card.
    [Fact]
    public async Task WhatASourceNoLongerShowsIsNotShownHere()
    {
        using var h = new AskHarness();
        using var store = h.Store();
        h.Request("in-1797372478-41197", out var id);
        _team.Open(Req("t", int.MaxValue, AskHarness.Session1));
        var all = new AskRequestSources(store, _team);
        all.Refresh();
        var first = all.OpenFor(AskHarness.Session1)!;
        Assert.Equal(id, first.Id);

        // Between the verdict being written and the helper taking it.
        (string? Shown, int Open) during = default;
        h.OnDelay = _ =>
        {
            during = (all.OpenFor(AskHarness.Session1)?.Id, all.AllOpenFor(AskHarness.Session1).Count);
            h.HelperEnds(id);
        };
        await all.AnswerAsync(first.Id, first.StepHash, new AskAnswer(Key: "1"));
        Assert.Equal(("t", 2), during);
    }

    [Fact]
    public async Task AnAnswerReachesTheSourceThatHasTheRequestAndNoOther()
    {
        _hook.Open(Req("h", 1));
        _team.Open(Req("t", 2));
        _team.NextOutcome = AskOutcome.Refused;

        Assert.Equal(AskOutcome.Took, await _all.AnswerAsync("h", "hash-h", new AskAnswer(Key: "1")));
        Assert.Equal(AskOutcome.Refused, await _all.AnswerAsync("t", "hash-t", new AskAnswer(Key: "1")));
        Assert.Equal(AskOutcome.Changed, await _all.AnswerAsync("gone", "hash", new AskAnswer(Key: "1")));
        Assert.Single(_hook.Answered);
        Assert.Single(_team.Answered);
    }

    [Fact]
    public void TheRestAsksEverySource()
    {
        _team.Open(Req("t", 2));
        _all.Withdraw("t");
        Assert.Empty(_all.AllOpenFor("lead"));
        _all.Refresh();
        Assert.Equal((1, 1), (_hook.Refreshes, _team.Refreshes));

        Assert.False(_all.JustLetGo("lead"));
        _team.LetGo.Add("lead");
        Assert.True(_all.JustLetGo("lead"));

        Assert.False(_all.Answers("s", DateTimeOffset.UnixEpoch));
        _hook.MarkHooked("s");
        Assert.True(_all.Answers("s", DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void WithNobodyListeningAChangeIsFine()
    {
        var quiet = new AskRequestSources(_team);
        _team.Open(Req("t", 1));
        Assert.Single(quiet.AllOpenFor("lead"));
    }
}
