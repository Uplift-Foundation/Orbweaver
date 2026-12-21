using Orbweaver;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-582: a Terminal.app tab opened from a tmux pane inherits TMUX_PANE, and the
// hook records it next to the tab's own tty. The session's tty is ground truth; the
// pane is a hint that must agree with it, and a pane that fell back to a shell is
// never typed into. In both cases the message goes by the next route, the tty one.
public class TmuxPaneByTtyTests
{
    private static SessionStatus Tab(string tty = "ttys003") => new()
    {
        Cli = "claude",
        TmuxPane = "%0",
        TermProgram = "Apple_Terminal",
        Tty = tty,
    };

    private static TerminalTyping.Tools Tmux(string paneTty, string command) =>
        new(Tmux: true, Kitty: false, WezTerm: false, new TerminalTyping.PaneFacts(paneTty, command));

    [Fact]
    public void PaneWithAnotherTtyFallsThroughToTheTerminalTab() =>
        Assert.Equal(TerminalTyping.Route.TerminalApp,
            TerminalTyping.RouteFor(Tab(), onMacOS: true, onWindows: false, Tmux("/dev/ttys007", "claude")));

    [Fact]
    public void PaneWithTheSessionsTtyIsStillTyped() =>
        Assert.Equal(TerminalTyping.Route.Tmux,
            TerminalTyping.RouteFor(Tab("/dev/ttys007"), onMacOS: true, onWindows: false, Tmux("/dev/ttys007", "claude")));

    [Theory]
    [InlineData("zsh")]
    [InlineData("-zsh")]
    [InlineData("bash")]
    [InlineData("fish")]
    public void PaneWhoseForegroundIsAShellIsNeverTypedInto(string command) =>
        Assert.Equal(TerminalTyping.Route.TerminalApp,
            TerminalTyping.RouteFor(Tab("ttys007"), onMacOS: true, onWindows: false, Tmux("/dev/ttys007", command)));

    [Fact]
    public void UnknownPaneFactsKeepTheRecordedPane() =>
        Assert.Equal(TerminalTyping.Route.Tmux,
            TerminalTyping.RouteFor(Tab(), onMacOS: true, onWindows: false, new(true, false, false)));

    [Fact]
    public void NoRecordedTtyKeepsThePaneUnlessItIsAShell()
    {
        Assert.True(TerminalTyping.PaneIsUsable("", new("/dev/ttys007", "node")));
        Assert.False(TerminalTyping.PaneIsUsable("", new("/dev/ttys007", "zsh")));
    }

    [Fact]
    public void ParsesTmuxOutput()
    {
        Assert.Equal(new TerminalTyping.PaneFacts("/dev/ttys007", "claude"), TerminalTyping.PaneFacts.Parse("/dev/ttys007 claude\n"));
        Assert.Null(TerminalTyping.PaneFacts.Parse(""));
        Assert.Null(TerminalTyping.PaneFacts.Parse("error"));
    }
}
