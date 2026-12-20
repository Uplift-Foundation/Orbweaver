using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-560 slice C: the mirror and the panel answer a multi-select one key at a time (each key
// toggles a box) and then `commit`. This drives that exact sequence through FormAnswer.AnswerAskAsync,
// the procedure both use, into the real store, and reads the verdict it writes.
public class AskMultiSelectThroughStoreTests : IDisposable
{
    private readonly AskHarness _h = new();
    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ToggleOneToggleThreeCommitAnswersWithTheTwoLabelsJoined()
    {
        using var store = _h.Store();
        _h.Request("in-1797372452-40565", out var id, pid: 40565);   // Which fruit? then Which tools? (multi-select)
        store.Scan();

        async Task<string?> Send(string? key, string? action = null)
        {
            var current = store.OpenFor(AskHarness.Session1)!;
            return await FormAnswer.AnswerAskAsync(store, current, current.StepHash, key, action, text: null);
        }

        Assert.Null(await Send("2"));                                      // first question: Pear
        Assert.Null(await Send("1"));                                      // toggles Saw on
        var afterFirstTick = store.OpenFor(AskHarness.Session1)!;
        Assert.Equal(new[] { "1" }, afterFirstTick.Form!.Checked);
        Assert.Null(await Send("3"));                                      // toggles Tape on
        var afterSecondTick = store.OpenFor(AskHarness.Session1)!;
        Assert.Equal(new[] { "1", "3" }, afterSecondTick.Form!.Checked);
        Assert.NotEqual(afterFirstTick.StepHash, afterSecondTick.StepHash);   // the ticks are part of the step
        Assert.Null(await Send(null, MirrorProtocol.ActionCommit));        // on to the review

        var review = store.OpenFor(AskHarness.Session1)!;
        Assert.True(review.Form!.IsReview);
        Assert.Equal("Saw, Tape", review.Form.Review![1].Answer);

        _h.OnDelay = _ => _h.HelperEnds(id);
        Assert.Null(await Send(AskPrompts.SubmitKey));
        Assert.Contains("\"Which tools?\":\"Saw, Tape\"", File.ReadAllText(_h.AnsPath(id)));
    }

    [Fact]
    public async Task ACommitWithNothingTickedIsRefusedAsBadKey()
    {
        using var store = _h.Store();
        _h.Request("in-1797372452-40565", out _, pid: 40565);
        store.Scan();
        var q1 = store.OpenFor(AskHarness.Session1)!;
        await FormAnswer.AnswerAskAsync(store, q1, q1.StepHash, "2", null, null);
        var q2 = store.OpenFor(AskHarness.Session1)!;

        Assert.Equal(MirrorProtocol.ErrBadKey,
            await FormAnswer.AnswerAskAsync(store, q2, q2.StepHash, null, MirrorProtocol.ActionCommit, null));
    }
}
