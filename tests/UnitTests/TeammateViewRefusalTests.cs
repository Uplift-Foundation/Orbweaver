using Orbweaver;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-527: a refusal for a teammate's view names the teammate and the way back,
// and the log can say what the screen looked like. Screens are the real
// captures in tests/TranscriptTests/Captures/cb527.
public class TeammateViewRefusalTests
{
    private static readonly SessionStatus Status = new() { Title = "lead" };

    private static Task<TypingVerdict> Judge(string screen) =>
        TypingGate.JudgeAsync(Status, _ => "idle", _ => Task.FromResult<string?>(screen), paneReadable: true);

    [Theory]
    [InlineData("view-w47", "sleep-one")]
    [InlineData("view5-w47", "sleep-five")]
    public async Task ATeammatesViewIsRefusedByName(string capture, string teammate)
    {
        var verdict = await Judge(Cb527Captures.Load(capture));

        Assert.False(verdict.Allowed);
        Assert.Equal($"it is showing teammate {teammate}'s view", verdict.Why);
        Assert.Contains("check=teammate-view", verdict.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("@" + teammate, verdict.ScreenShape, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AViewWithNoReadableNameStillSaysATeammate()
    {
        // The title cut out, and no filled footer row left: the rule still refuses.
        var lines = Cb527Captures.Load("view5-w47").Split('\n')
            .Where(l => !l.Contains("@sleep-five", StringComparison.Ordinal) && !l.Contains('⏺'))
            .Prepend("").ToArray();

        var verdict = await Judge(string.Join('\n', lines));

        Assert.False(verdict.Allowed);
        Assert.NotNull(verdict.Why);
    }

    [Fact]
    public void AnUnnamedTeammateReadsAsATeammate()
    {
        Assert.Equal("it is showing teammate a teammate's view", TypingGate.TeammateViewWhy(null));
        Assert.Equal("it is showing teammate a teammate's view", TypingGate.TeammateViewWhy(""));
    }

    [Fact]
    public async Task TheLeadAtItsPromptIsStillAllowedAndCarriesNoShape()
    {
        var verdict = await Judge(Cb527Captures.Load("idle5-w47"));

        Assert.True(verdict.Allowed);
        Assert.Null(verdict.ScreenShape);
    }

    [Fact]
    public async Task AnUnreadableScreenCarriesItsShapeAndNoWords()
    {
        var verdict = await Judge(Cb527Captures.Load("background-tasks-dialog-w47"));

        Assert.False(verdict.Allowed);
        Assert.NotNull(verdict.ScreenShape);
        Assert.DoesNotContain("Shells", verdict.ScreenShape, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLocalNoteNamesTheTeammateAndTheWayBack()
    {
        var note = LocalCliChatSession.NotAtPromptNote(TypingGate.TeammateViewWhy("sleep-one"));

        Assert.Equal(
            "Not sent: this terminal is showing teammate sleep-one's view, not the lead. "
            + "In the terminal, press ↑ or ↓ until main is selected in the footer, then Enter, then send again. "
            + "Your message is still in the box.", note);
    }

    [Fact]
    public void TheRemoteNoteNamesTheTeammateAndTheWayBack()
    {
        var said = RemoteControlChatSession.TypingRefusal(
            MirrorProtocol.ErrNotAtPrompt, "mini", TypingGate.TeammateViewWhy("sleep-one"));

        Assert.Equal(
            "mini's terminal is showing teammate sleep-one's view, not the lead. "
            + "In the terminal, press ↑ or ↓ until main is selected in the footer, then Enter there, then send again. Nothing was typed.",
            said);
    }

    [Fact]
    public void TheLogCallsItATeammateViewAndCarriesTheShape()
    {
        var verdict = new TypingVerdict(false, TypingGate.TeammateViewWhy("x")) { Diagnostic = "lines=9 check=teammate-view", ScreenShape = "◯ main|⏺ x" };

        Assert.Equal(
            "session=s1 kind=teammate-view diag=lines=9 check=teammate-view screen=◯ main|⏺ x",
            LocalCliChatSession.RefusalLogDetail("s1", verdict));
    }
}
