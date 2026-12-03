using System.Runtime.CompilerServices;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-533: the /login URL step of the current Claude Code CLI, read off a real pane
// capture (tests/TranscriptTests/Captures/cb533, made by `tmux capture-pane -p` in a
// detached session on mini with a scratch CLAUDE_CONFIG_DIR, left pending).
// The captures are not committed yet: until QA makes them these tests fail on the
// missing files, which is the point of the draft.
public class LoginScreenCb533Tests
{
    private static string Where([CallerFilePath] string path = "") => path;

    private static string Capture(string name) => File.ReadAllText(Path.Combine(
        Path.GetDirectoryName(Where())!, "..", "TranscriptTests", "Captures", "cb533", name + ".txt"));

    [Theory]
    [InlineData("login-url-w80")]
    [InlineData("login-url-w60")]
    public void Real_url_step_reads_as_url_with_the_full_link(string name)
    {
        var s = LoginScreen.Read(Capture(name));
        Assert.NotNull(s);
        Assert.Equal(LoginStep.Url, s!.Step);
        Assert.StartsWith("https://", s.Url);
        Assert.DoesNotContain("\n", s.Url);
        Assert.True(s.FieldEmpty);
    }

    [Fact]
    public void Url_is_the_same_at_both_widths()
    {
        // Two real sessions, so two tokens: the scrub kept the length, the prefix and the wrap point.
        var wide = LoginScreen.Read(Capture("login-url-w80"))?.Url;
        var narrow = LoginScreen.Read(Capture("login-url-w60"))?.Url;
        Assert.NotNull(wide);
        Assert.NotNull(narrow);
        Assert.Equal(wide!.Length, narrow!.Length);
        Assert.StartsWith("https://claude.ai/oauth/authorize?z-", narrow);
    }

    [Fact]
    public void Url_step_prompt_has_link_and_code_box_when_input_can_be_taken()
    {
        var p = LoginScreen.ToPrompt(LoginScreen.Read(Capture("login-url-w80"))!, canPress: true);
        Assert.NotNull(p.Link);
        Assert.True(p.CodeEntry);
    }

    [Fact]
    public void Wrapped_url_is_rejoined_whole_at_sixty_columns()
    {
        var s = LoginScreen.Read(Capture("login-url-w60"))!;
        Assert.Equal(79, s.Url!.Length);
        Assert.Empty(s.Options);
        Assert.Equal(new[] { LoginScreen.DeskSentence }, s.Preview);
    }

    [Fact]
    public void Url_step_prompt_has_no_code_box_when_input_cannot_be_taken()
    {
        var p = LoginScreen.ToPrompt(LoginScreen.Read(Capture("login-url-w80"))!, canPress: false);
        Assert.NotNull(p.Link);
        Assert.False(p.CodeEntry);
    }

    // Negative control: the welcome banner and the method picker of a fresh config
    // dir are not the URL step, so no link and no code box.
    [Fact]
    public void A_screen_without_the_url_step_gives_no_link_and_no_code_box()
    {
        var shown = string.Join("\n", Capture("login-url-w80").Split('\n').TakeWhile(l => !l.Contains("Browser didn't open")));
        Assert.Null(LoginScreen.Read(shown));
        Assert.Null(LoginScreen.UnreadablePrompt(shown));
        Assert.Null(LoginScreen.Read("Welcome to Claude Code v2.1.335\n\n Select login method:\n 1. Claude account\n"));
        Assert.Null(LoginScreen.Read(null));
        Assert.Null(LoginScreen.UnreadablePrompt(null));
    }

    // The code prompt is up but the link is cut off (no blank row ends it): never a
    // truncated link, and the panel says where to finish.
    [Fact]
    public void A_url_step_that_cannot_be_read_tells_the_user_to_finish_at_the_terminal()
    {
        var lines = Capture("login-url-w60").Split('\n').ToList();
        lines.RemoveAt(lines.FindIndex(l => l.StartsWith("https://")) + 2);
        var cut = string.Join("\n", lines);
        Assert.Null(LoginScreen.Read(cut));
        var p = LoginScreen.UnreadablePrompt(cut)!;
        Assert.Null(p.Link);
        Assert.False(p.CodeEntry);
        Assert.Equal(new[] { LoginScreen.TerminalSentence }, p.Body);
    }
}
