using Xunit;

namespace Orbweaver.Tests;

// CB-560: text from a phone goes through RelayInput, whose typing check falls back to the shared
// store. With a hook request open the session is a dialog, so nothing is typed; with none open the
// same text goes through. AskRequests.Shared is process-wide, so these run serialised with the
// other tests that set it (the AskShared collection).
[Collection("AskShared")]
public class AskRelayInputTests
{
    private static SessionStatus Status() => new()
    {
        SessionId = "s1", Title = "t", State = "idle", Source = SessionSource.ClaudeCode, SessionPid = Environment.ProcessId,
    };

    private static (RelayInput Input, List<string> Typed) Input()
    {
        var typed = new List<string>();
        var input = new RelayInput(new RelayInput.Seams(
            _ => TerminalTyping.Route.Tmux,
            _ => Task.FromResult<string?>(PaneFixtures.MacPromptStartup),
            (_, t) => { typed.Add(t); return Task.FromResult(true); },
            _ => Task.CompletedTask));
        return (input, typed);
    }

    private static AskRequest Question() =>
        new("r1", "s1", "AskUserQuestion", AskRequest.QuestionKind, null,
            new ChatPrompt("Which?", [new ChatPromptOption("1", "Red")]), ["Which?"], "h1", null);

    [Fact]
    public async Task With_a_request_open_text_from_a_phone_is_refused_and_nothing_is_typed()
    {
        var before = AskRequests.Shared;
        try
        {
            var store = new InMemoryAskRequests();
            store.Open(Question());
            AskRequests.Shared = store;
            var (input, typed) = Input();
            var outcome = await input.TypeAsync(Status(), "hello");
            Assert.False(outcome.Typed);
            Assert.NotNull(outcome.Code);
            Assert.Empty(typed);
        }
        finally { AskRequests.Shared = before; }
    }

    [Fact]
    public async Task With_none_open_the_same_text_is_typed()
    {
        var before = AskRequests.Shared;
        try
        {
            AskRequests.Shared = new InMemoryAskRequests();
            var (input, typed) = Input();
            var outcome = await input.TypeAsync(Status(), "hello");
            Assert.True(outcome.Typed, outcome.Code + " / " + outcome.Why);
            Assert.Equal(["hello"], typed);
        }
        finally { AskRequests.Shared = before; }
    }
}
