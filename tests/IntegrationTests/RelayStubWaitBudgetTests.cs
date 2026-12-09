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
}
