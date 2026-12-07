using System.Runtime.CompilerServices;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests;

// CB-533: the panel over the real /login URL-step captures (Captures/cb533).
[Collection("Settings")]
public class LocalCliLoginCb533Tests
{
    private static string Where([CallerFilePath] string path = "") => path;

    private static string Capture(string name) => File.ReadAllText(Path.Combine(
        Path.GetDirectoryName(Where())!, "..", "TranscriptTests", "Captures", "cb533", name + ".txt"));

    private static SessionStatus Waiting() => new()
    {
        Source = SessionSource.ClaudeCode, State = "waiting", Title = "", TmuxPane = "%42",
    };

    private static async Task<LocalCliChatSession> On(string screen, bool canPress = true)
    {
        var session = new LocalCliChatSession("s1", Waiting())
        {
            Capture = _ => Task.FromResult<string?>(screen),
            PressKey = (_, _) => Task.FromResult(true),
            CanPress = _ => canPress,
            LoginDelay = _ => Task.CompletedTask,
        };
        session.UpdateStatus(Waiting());
        for (var i = 0; i < 200 && session.Prompt is null; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }

        Assert.NotNull(session.Prompt);
        return session;
    }

    [AvaloniaTheory]
    [InlineData("login-url-w80")]
    [InlineData("login-url-w60")]
    public async Task The_real_url_step_shows_the_whole_link_and_the_code_box(string name)
    {
        var session = await On(Capture(name));
        Assert.StartsWith("https://claude.ai/oauth/authorize?z-", session.Prompt!.Link);
        Assert.Equal(79, session.Prompt.Link!.Length);
        Assert.True(session.Prompt.CodeEntry);
    }

    [AvaloniaFact]
    public async Task A_url_step_that_cannot_be_read_says_to_finish_at_the_terminal()
    {
        var lines = Capture("login-url-w60").Split('\n').ToList();
        lines.RemoveAt(lines.FindIndex(l => l.StartsWith("https://")) + 2);
        var session = await On(string.Join("\n", lines));
        Assert.Null(session.Prompt!.Link);
        Assert.False(session.Prompt.CodeEntry);
        Assert.Equal(new[] { LoginScreen.TerminalSentence }, session.Prompt.Body);
    }
}
