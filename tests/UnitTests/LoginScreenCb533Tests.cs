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
}
