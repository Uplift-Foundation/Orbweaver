using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Orbweaver.RemoteControlChatSession;

namespace Orbweaver.Tests;

// CB-414: after a slash line is sent from the remote panel, the far screen is read
// for a short window even though the far roster never says `waiting`. The seams
// stand in for the link; the real exchange is MirrorRoundTripTests'.
[Collection("Settings")]
public class RemoteSlashWatchTests
{
    private static readonly ChatPrompt Menu = new("Background work is running", new[] { new ChatPromptOption("1", "Exit") });

    private static (RemoteControlChatSession Session, Func<int> Asks) Panel(
        Func<int, PromptReply> reply, bool open = true, Func<bool>? waiting = null)
    {
        var asks = 0;
        var session = new RemoteControlChatSession("rc:.claude:evidence", ".claude", "evidence")
        {
            WaitingNow = waiting ?? (() => false),
            PromptLog = (_, _) => { },
            Delay = (_, _) => Task.Delay(1),
            Ask = _ => Task.FromResult(reply(asks++)),
        };
        session.AssumeMirroringForTests();
        if (open) session.PanelOpened();
        return (session, () => asks);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(5);
    }

    [Fact]
    public async Task AMenuFoundAfterASentSlashLineIsShownThenDroppedWhenTheScreenIsBackAtItsPrompt()
    {
        var menuUp = true;
        var (session, _) = Panel(_ => menuUp
            ? new PromptReply(PromptReplyKind.Prompt, Menu, "fp")
            : new PromptReply(PromptReplyKind.NoPrompt));

        session.ApplySlashOutcome(new ChatTurn { Role = ChatRole.User, Text = "/exit", IsComplete = true }, "/exit",
            new RemoteMirrorClient.InputOutcome(null, null, null));
        await Until(() => session.Prompt is not null);
        Assert.Equal("Background work is running", session.Prompt!.Title);

        menuUp = false;
        await Until(() => session.Prompt is null);
        Assert.Null(session.Prompt);
        session.PanelClosed();
    }

    [Fact]
    public async Task APromptlessScreenIsReadForTheWholeWindowAndShowsNothing()
    {
        var (session, asks) = Panel(_ => new PromptReply(PromptReplyKind.NoPrompt));

        await session.WatchForDialogAfterSlashAsync();

        Assert.Equal(SlashWatchReads, asks());
        Assert.Null(session.Prompt);
        session.PanelClosed();
    }

    [Fact]
    public async Task NothingIsReadForAClosedPanelOrASessionTheRosterSaysIsWaiting()
    {
        var (closed, closedAsks) = Panel(_ => new PromptReply(PromptReplyKind.Prompt, Menu, "fp"), open: false);
        await closed.WatchForDialogAfterSlashAsync();
        Assert.Equal(0, closedAsks());
        Assert.Null(closed.Prompt);

        // Waiting only once the watch is under way: the ordinary poll owns it from then.
        var isWaiting = false;
        var (waiting, waitingAsks) = Panel(_ => new PromptReply(PromptReplyKind.NoPrompt), waiting: () => isWaiting);
        isWaiting = true;
        await waiting.WatchForDialogAfterSlashAsync();
        Assert.Equal(0, waitingAsks());
        waiting.PanelClosed();
    }
}
