using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-542: the stub's shared wait budget. Once earlier waits have spent it, Next
/// fails naming the budget instead of waiting again.
/// </summary>
public class RelayStubWaitBudgetTests
{
    [Fact]
    public async Task Next_with_the_budget_spent_throws_a_TimeoutException_naming_it()
    {
        await using var stub = new RelayStub { WaitBudget = TimeSpan.FromMilliseconds(200) };

        // No frame is queued: this wait is cut at the budget (not at its own 60 s) and spends all of it.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stub.NextT("never"));

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => stub.NextT("never"));
        Assert.Contains("no wait budget left", ex.Message);
    }

    // The order that failed on Windows, forced: the deadline's timer fires
    // before the stopwatch reaches the budget (a 15.6 ms timer tick early).
    // The wait cut at the budget must still spend all of it, so the next Next
    // names the spent budget instead of waiting out a sliver of it.
    [Fact]
    public async Task A_wait_cut_at_the_budget_spends_all_of_it_even_when_the_timer_fires_early()
    {
        await using var stub = new RelayStub
        {
            WaitBudget = TimeSpan.FromMilliseconds(200),
            MeasureWait = measured => measured - TimeSpan.FromMilliseconds(16)
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stub.NextT("never"));

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => stub.NextT("never"));
        Assert.Contains("no wait budget left", ex.Message);
    }

    // The control: a wait that is not cut is charged what it measured, so a
    // frame that arrives leaves the rest of the budget for the next wait.
    [Fact]
    public async Task A_wait_a_frame_ends_is_charged_only_what_it_took()
    {
        await using var stub = new RelayStub { WaitBudget = TimeSpan.FromMilliseconds(200) };
        await stub.Received.Writer.WriteAsync("{\"t\":\"here\"}");

        await stub.NextT("here");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stub.NextT("never"));
        await Assert.ThrowsAsync<TimeoutException>(() => stub.NextT("never"));
    }
}
