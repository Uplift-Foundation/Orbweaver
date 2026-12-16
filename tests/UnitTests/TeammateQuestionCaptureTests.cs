using Xunit;

namespace Orbweaver.Tests;

// CB-562: the capture this fix is proved on. Class 4 of the cb-bugfix skill: the capture is made on the
// mini, in tmux agent-team mode, by QA, and committed here unedited as the fixture. Until it is, this fails
// on purpose, so the draft pull request cannot be taken out of draft with the proof missing.
//
// What must be captured: in tmux agent-team mode on the mini, a teammate's PreToolUse payload for
// AskUserQuestion, the lead's session record and Notification payload, the teammate's session record, and
// `tmux capture-pane -p` of the lead's pane at 24x23 while the teammate's form is up.
public class TeammateQuestionCaptureTests
{
    // The fixture folder in the repository, found from the test's output folder.
    internal static string Dir
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, "tests", "TranscriptTests")))
                    return Path.Combine(d.FullName, "tests", "TranscriptTests", "Captures", "cb562");
            return Path.Combine(AppContext.BaseDirectory, "cb562-not-found");
        }
    }

    [Fact]
    public void The_real_capture_of_a_teammates_form_is_committed_as_the_fixture()
    {
        Assert.True(Directory.Exists(Dir) && Directory.GetFiles(Dir).Length > 0,
            "capture pending: tests/TranscriptTests/Captures/cb562/ holds no capture yet (CB-562, QA makes it on the mini)");
    }
}
