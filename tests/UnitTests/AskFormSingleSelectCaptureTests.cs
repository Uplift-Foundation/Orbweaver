using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-373: a peer asked for the prompt of a session showing a single-select AskUserQuestion
/// (a header, three options each with a description) and was answered no-prompt every time.
/// The screen is a real tmux capture of that dialog taken on the Mac mini by QAF-214
/// (Captures/cb373), committed unedited; the tests pin the parser on it, and the negative
/// controls show the same screen without its dialog rows gives no prompt.
/// </summary>
public class AskFormSingleSelectCaptureTests
{
    private const string Question = "Which database should the project use?";

    private static string Screen => Cb373Captures.Screen("askform-single-100x40");
    private static string Rows => Cb373Captures.PathOf("askform-single-pending.jsonl");

    [Fact]
    public void The_screen_alone_offers_the_question_and_its_three_options()
    {
        var prompt = MirrorProtocol.PromptFromScreen(Screen);

        Assert.NotNull(prompt);
        Assert.Contains(Question, prompt!.Title);
        Assert.False(prompt.MultiSelect);
        foreach (var label in new[] { "Postgres", "SQLite", "MySQL" })
            Assert.Contains(prompt.Options, o => o.Label.Contains(label));
    }

    [Fact]
    public void With_the_pending_call_the_form_is_offered_with_words_from_the_transcript()
    {
        var call = AskFormTranscript.CallFor(Screen, Rows);
        Assert.NotNull(call);

        var prompt = MirrorProtocol.PromptFromScreen(Screen, call);

        Assert.NotNull(prompt);
        Assert.Contains(Question, prompt!.Title);
        Assert.False(prompt.MultiSelect);
        foreach (var label in new[] { "Postgres", "SQLite", "MySQL" })
            Assert.Contains(prompt.Options, o => o.Label.Contains(label));
    }

    // The same capture with the dialog rows (from the header line down) removed: the pane a
    // session shows with no question pending.
    private static string ScreenWithoutDialog()
    {
        var lines = Screen.Split('\n');
        var at = Array.FindIndex(lines, l => l.Contains("\u2610 Database"));
        Assert.True(at > 0);
        return string.Join('\n', lines.Take(at - 1));
    }

    [Fact]
    public void The_same_screen_without_the_dialog_rows_offers_no_prompt()
    {
        Assert.Null(MirrorProtocol.PromptFromScreen(ScreenWithoutDialog()));
    }

    [Fact]
    public void The_pending_call_does_not_make_a_prompt_out_of_a_screen_with_no_dialog()
    {
        var screen = ScreenWithoutDialog();

        Assert.Null(AskFormTranscript.CallFor(screen, Rows));
        Assert.Null(MirrorProtocol.PromptFromScreen(screen, AskFormTranscript.CallFor(screen, Rows)));
    }
}
