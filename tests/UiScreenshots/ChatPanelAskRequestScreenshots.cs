using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: what the panel draws for a question or approval Claude Code's PermissionRequest
// hook handed to the app. The session is the real LocalCliChatSession fed by a request from
// the in-memory store, so the picture is the prompt production builds (the approval's tool
// and input under its title, no option preselected), through real Skia.
public class ChatPanelAskRequestScreenshots : IDisposable
{
    private readonly List<string> _toClean = new();

    public void Dispose()
    {
        foreach (var id in _toClean) ChatPanel.HideFor(id);
    }

    private void Capture(string name, AskRequest request)
    {
        var id = "screenshot-ask-" + Guid.NewGuid();
        _toClean.Add(id);
        var store = new InMemoryAskRequests();
        var status = new SessionStatus { SessionId = id, Source = SessionSource.ClaudeCode, State = "waiting", Title = "orbweaver" };
        var session = new LocalCliChatSession(id, status) { Ask = store };
        store.Open(request with { SessionId = id });
        session.UpdateStatus(status);

        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        ScreenshotHelper.Flush();
        ScreenshotHelper.CaptureAlreadyShown(ChatPanelTestAccess.Instance!, name);
    }

    [AvaloniaFact]
    public void AnApprovalShowsTheCommandItWillRun() =>
        Capture("chat-panel-ask-approval.png", new AskRequest("r1", "", "Bash", AskRequest.PermissionKind, null,
            new ChatPrompt("Claude wants to use Bash", [
                new("1", "Yes"), new("2", "No"), new("3", "No, and tell Claude what to do differently", FreeText: true)]),
            ["rm -rf build && git clean -fdx"], "h1", null));

    // CB-568: on the lead's panel, for a teammate, as the store builds it: whose it is, the
    // whole command, and only the two answers the dialog's own keys can give.
    [AvaloniaFact]
    public void ATeammatesApprovalNamesTheTeammateAndShowsTheWholeCommand()
    {
        var input = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            command = "git fetch origin && git rebase origin/develop && dotnet test tests/UnitTests --filter \"FullyQualifiedName~Orbs\"",
            description = "Bring the branch up to date and run the orb tests",
        });
        Capture("chat-panel-ask-teammate.png", AskPrompts.BuildTeammate("tm-1", "lead",
            new TeamMailbox.Request("1", "tina", "Bash", "toolu_1", "", input, null, null), DateTimeOffset.UnixEpoch));
    }

    // CB-568: the card for a request nobody heard, with no command and no buttons.
    [AvaloniaFact]
    public void ATeammateWaitingUnheardIsSaidInWordsOnly()
    {
        var now = DateTimeOffset.UnixEpoch;
        var config = new TeamConfig("lead", 1, [new("tina", "tmux"), new("omar", "tmux")]);
        var cards = new TeammateWaitCards(new TeammateWaitSeams(() => now, () => [("team", config)], _ => true, _ => false,
            (_, _) => ["{\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"t\"}]}}"], _ => TeammateWaitCards.Screen.MayShow, _ => { }));
        cards.Pass();
        now += TimeSpan.FromSeconds(2);
        cards.Pass();
        Capture("chat-panel-ask-teammate-unheard.png", cards.OpenFor("lead")!);
    }

    [AvaloniaFact]
    public void AQuestionIsDrawnFromTheStore()
    {
        var options = new List<ChatPromptOption> { new("1", "Postgres"), new("2", "SQLite"), new("3", "Type something.", FreeText: true) };
        var prompt = new ChatPrompt("Which database should the project use?", options);
        Capture("chat-panel-ask-question.png", new AskRequest("r2", "", "AskUserQuestion", AskRequest.QuestionKind,
            new AskForm(prompt, [], -1, "3", null), prompt, [], "h1", null));
    }
}
