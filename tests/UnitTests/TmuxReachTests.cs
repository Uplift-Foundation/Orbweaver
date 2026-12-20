using Xunit;

namespace Orbweaver.Tests;

// CB-556: when a session is "unreachable", and the words. An empty tmux_bin
// beside a pane already means "the app's guess", so only the hook's own
// tmux_missing key counts, and only for a Claude Code session in a pane.
public class TmuxReachTests
{
    private static SessionStatus Status(bool missing = true, string pane = "%3", SessionSource source = SessionSource.ClaudeCode) =>
        new() { TmuxMissing = missing, TmuxPane = pane, Source = source };

    [Fact]
    public void A_claude_code_session_in_a_pane_that_cannot_find_tmux_is_unreachable() =>
        Assert.Equal(TmuxReach.Unreachable, TmuxReach.Code(Status()));

    [Fact]
    public void A_session_whose_tmux_was_found_is_not() =>
        Assert.Null(TmuxReach.Code(Status(missing: false)));

    [Theory]
    [InlineData(SessionSource.Codex)]
    [InlineData(SessionSource.Grok)]
    [InlineData(SessionSource.OpenClaw)]
    public void Another_cli_is_not(SessionSource source) =>
        Assert.Null(TmuxReach.Code(Status(source: source)));

    [Fact]
    public void An_adopted_pane_with_no_bin_is_not_unreachable()
    {
        var adopted = new SessionStatus { TmuxPane = "%3", TmuxBin = "", Source = SessionSource.ClaudeCode };

        Assert.Null(TmuxReach.Code(adopted));
    }

    [Fact]
    public void No_pane_is_not() =>
        Assert.Null(TmuxReach.Code(Status(pane: "")));

    [Fact]
    public void A_remote_orb_shows_the_far_desks_code_when_this_build_knows_it()
    {
        Assert.Equal(TmuxReach.Unreachable,
            TmuxReach.CodeOf(new SessionStatus { Source = SessionSource.RemoteControl, RemoteWarn = "tmux_unreachable" }));
        Assert.Null(TmuxReach.CodeOf(new SessionStatus { Source = SessionSource.RemoteControl, RemoteWarn = "disk_full" }));
        Assert.Null(TmuxReach.CodeOf(new SessionStatus { Source = SessionSource.RemoteControl }));
    }

    [Fact]
    public void A_local_orb_derives_its_own_and_ignores_a_stray_remote_code() =>
        Assert.Null(TmuxReach.CodeOf(new SessionStatus { Source = SessionSource.ClaudeCode, RemoteWarn = "tmux_unreachable" }));

    [Fact]
    public void The_fix_names_the_machine_only_when_there_is_one()
    {
        Assert.EndsWith("in Orbweaver's Settings on Warrens-Mini and start it again.", TmuxReach.Fix(" Warrens-Mini "));
        Assert.EndsWith("in Orbweaver's Settings and start it again.", TmuxReach.Fix("  "));
        Assert.Equal(TmuxReach.Headline + "\n" + TmuxReach.Fix("far"), TmuxReach.PanelText("far"));
    }

    [Fact]
    public void Known_keeps_only_the_one_code()
    {
        Assert.Equal("tmux_unreachable", TmuxReach.Known("tmux_unreachable"));
        Assert.Null(TmuxReach.Known(""));
        Assert.Null(TmuxReach.Known(null));
        Assert.Null(TmuxReach.Known("TMUX_UNREACHABLE"));
    }
}
