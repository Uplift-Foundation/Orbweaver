using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-514: a pane started on the desk's own tmux server is spelled with its socket.
public class DeskTmuxPaneTests
{
    private const string Sock = "/private/tmp/tmux-501/orbweaver";

    [Fact]
    public void A_launch_answer_becomes_a_pane_that_carries_its_socket()
    {
        Assert.Equal("tmux:" + Sock + "|%3", DeskTmuxPane.FromTmuxOutput(Sock + "|%3\n"));
        Assert.Equal((Sock, "%3"), DeskTmuxPane.Split(DeskTmuxPane.For(Sock, "%3")));
    }

    [Fact]
    public void A_socket_path_with_a_space_survives_the_round_trip()
    {
        var spaced = "/Users/some one/tmux dir/orbweaver";
        Assert.Equal((spaced, "%12"), DeskTmuxPane.Split(DeskTmuxPane.FromTmuxOutput(spaced + "|%12")!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("%3")]                       // the old answer: no socket
    [InlineData("|%3")]                      // an empty socket
    [InlineData("/private/tmp/x|")]          // no pane
    [InlineData("/private/tmp/x|%")]         // not a pane id
    [InlineData("/private/tmp/x|3")]         // not tmux's "%N"
    [InlineData("error creating /private/tmp/x (No such file or directory)")]
    public void Anything_that_is_not_a_socket_and_a_pane_is_not_a_pane(string? output) =>
        Assert.Null(DeskTmuxPane.FromTmuxOutput(output));

    [Theory]
    [InlineData("%12")]
    [InlineData("con:4242")]                 // a Windows console is not ours
    [InlineData("tmux:")]
    [InlineData("tmux:|%3")]                 // empty socket: left as it came
    [InlineData("tmux:no-bar")]
    public void A_default_pane_and_anything_malformed_has_no_socket(string pane) =>
        Assert.Equal((null, pane), DeskTmuxPane.Split(pane));

    [Fact]
    public void The_desk_pane_is_not_a_windows_console_pane()
    {
        Assert.Null(WindowsConsolePane.Host(DeskTmuxPane.For(Sock, "%3")));
    }

    [Fact]
    public void The_same_pane_id_on_two_servers_stays_two_panes()
    {
        Assert.NotEqual(DeskTmuxPane.For("/a", "%0"), DeskTmuxPane.For("/b", "%0"));
        Assert.NotEqual(DeskTmuxPane.For("/a", "%0"), "%0");
    }
}
