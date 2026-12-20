using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-569: a remote New Chat into a folder Claude Code v2.1.353 has never
/// trusted failed with "never started; its terminal says: enter to confirm ·
/// esc to cancel". The screen is the real capture (Captures/cb569/trust-v2.1.353.txt, Claude Code 2.1.353),
/// read by the same runner; the negative control is a screen that is not the
/// trust question and must press nothing.
/// </summary>
public class LaunchRunnerTrustCapturedTests
{
    // The folder the capture was taken in; the capture names it on its heading.
    private static readonly string Capture = Cb569Captures.Screen("trust-v2.1.353");
    private const string Folder = "/private/tmp/cb569cap.Fs2r/proj";

    private static LaunchFields F() => new(Folder, "claude", "", "", "", "", "n", 0, "");

    [Fact]
    public void The_captured_screen_reads_as_an_answerable_prompt()
    {
        var r = TrustPrompt.Read(Capture, Folder, NewChatCli.ClaudeCode);
        Assert.Equal(TrustPrompt.Kind.Answerable, r.Kind);
        Assert.Equal(TrustPrompt.Option.No, r.Marker);
    }

    [Fact]
    public async Task Ask_hands_the_captured_prompt_back_as_trust_needed_and_presses_nothing()
    {
        var d = new LaunchRunnerTests.Desk { TrustOn = true, Screen = _ => Capture };
        var outcome = await d.Runner().RunAsync(F(), LaunchRunner.TrustPolicy.Ask);
        Assert.Equal(PeerLaunchCodes.TrustNeeded, outcome.Code);
        Assert.Empty(d.Presses);
    }

    [Fact]
    public async Task A_screen_that_is_not_the_trust_question_presses_nothing()
    {
        var d = new LaunchRunnerTests.Desk { TrustOn = true, Screen = _ => "$ \nenter to confirm · esc to cancel" };
        var outcome = await d.Runner().RunAsync(F(), LaunchRunner.TrustPolicy.Ask);
        Assert.NotEqual(PeerLaunchCodes.TrustNeeded, outcome.Code);
        Assert.Empty(d.Presses);
    }

    // A trust screen the reader does not recognise as answerable (here the folder differs, and
    // the policy is Report) is never "never started": it says the folder is not trusted yet.
    [Fact]
    public async Task A_trust_screen_the_launch_never_checked_in_on_says_the_folder_is_not_trusted()
    {
        var d = new LaunchRunnerTests.Desk { TrustOn = true, Screen = _ => Capture };
        var outcome = await d.Runner().NeverCheckedInAsync(F(), "pane");
        Assert.Equal(RelayReplies.LaunchFailed, outcome.Code);
        Assert.Contains("not trusted on that machine yet", outcome.Why);
        Assert.DoesNotContain("never started", outcome.Why);
    }
}
