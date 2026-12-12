using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Xunit;

namespace Orbweaver.Tests;

// CB-437: "End this session" on a remote-control orb, as a user meets it.
// Which orbs offer it, what the row says while the request is out and
// afterwards, that a second click sends nothing, and that neither a scan nor a
// local orb is disturbed. Driven through the orb's RemoteEndAction and
// PeerOnline seams: the wire is covered in the PeerEnd suites, the rule in
// SessionPresenceTests, the sentences in PeerEndCopyTests.
//
// [Collection("Settings")]: constructing an OrbWindow reads a colour setting.
[Collection("Settings")]
public class OrbWindowRemoteEndTests
{
    private const string Key = "rc:.claude:sid:abc";

    private static SessionStatus Remote(int end = 1, string cli = "claude") => new()
    {
        Source = SessionSource.RemoteControl,
        RemoteCli = cli,
        RemoteMachine = "mini",
        RemoteRoute = "sid:abc",
        RemoteEnd = end,
        State = "idle",
        Title = "job-hunter",
    };

    private static SessionStatus Local() => new()
    {
        Source = SessionSource.ClaudeCode, State = "idle", SessionPid = 4321, Cwd = "/Users/user/project",
    };

    private static (OrbWindow Orb, List<(string Machine, string Route)> Calls) OrbWith(
        Func<Task<PeerEndResult>>? answer = null, bool online = true, SessionStatus? status = null)
    {
        var calls = new List<(string, string)>();
        var orb = new OrbWindow(Key)
        {
            PeerOnline = machine => online && machine == "mini",
            RemoteEndAction = (machine, route, _) =>
            {
                calls.Add((machine, route));
                return answer?.Invoke() ?? Task.FromResult(new PeerEndResult(true, PeerEndCodes.Ended));
            },
        };

        orb.UpdateFrom(status ?? Remote());
        return (orb, calls);
    }

    private static MenuItem Row(OrbWindow orb) => orb.FindControl<MenuItem>("EndSessionItem")!;

    private static string Tip(OrbWindow orb) => (string)ToolTip.GetTip(Row(orb))!;

    // --- which orbs offer it ---

    [AvaloniaFact]
    public void ARemoteOrbWhoseFarDeskCanEndItOffersTheRowInItsPlainWords()
    {
        var (orb, _) = OrbWith();

        Assert.True(Row(orb).IsVisible);
        Assert.True(Row(orb).IsEnabled);
        Assert.True(Row(orb).StaysOpenOnClick);
        Assert.Equal("End this session", Row(orb).Header);
        Assert.Contains("background teammates", Tip(orb));
    }

    [AvaloniaFact]
    public void AnOlderFarDeskNeverGetsTheRow()
    {
        var (orb, calls) = OrbWith(status: Remote(end: 0));

        Assert.False(Row(orb).IsVisible);
        Assert.Empty(calls);
    }

    [AvaloniaFact]
    public void AnOfflinePeerNeverGetsTheRow()
    {
        var (orb, _) = OrbWith(online: false);

        Assert.False(Row(orb).IsVisible);
    }

    [AvaloniaFact]
    public void AMuseOrbNeverGetsTheRow()
    {
        var (orb, _) = OrbWith(status: Remote(cli: "muse"));

        Assert.False(Row(orb).IsVisible);
    }

    // The control: a local orb keeps its own row, wired to the local End, and
    // the remote path does not claim it.
    [AvaloniaFact]
    public async Task ALocalOrbKeepsItsOwnRowAndNeverAsksThePeer()
    {
        var (orb, calls) = OrbWith(status: Local());

        Assert.True(Row(orb).IsVisible);
        Assert.False(Row(orb).StaysOpenOnClick);

        orb.EndSession_Click(null, new RoutedEventArgs());
        await orb.EndSessionRecordingFailureAsync();

        Assert.Empty(calls);
    }

    // --- the request ---

    [AvaloniaFact]
    public async Task ClickingSendsTheMachineAndRouteAndSaysItIsWorkingMeanwhile()
    {
        var answer = new TaskCompletionSource<PeerEndResult>();
        var (orb, calls) = OrbWith(() => answer.Task);

        var pending = orb.EndRemoteAsync();

        Assert.Equal(("mini", "sid:abc"), Assert.Single(calls));
        Assert.Equal("Ending on mini…", Row(orb).Header);
        Assert.False(Row(orb).IsEnabled);

        answer.SetResult(new PeerEndResult(true, PeerEndCodes.Ended, Stopped: 2));
        await pending;
    }

    [AvaloniaFact]
    public async Task TheClickHandlerReachesTheRemoteRequest()
    {
        var answer = new TaskCompletionSource<PeerEndResult>();
        var (orb, calls) = OrbWith(() => answer.Task);

        orb.EndSession_Click(null, new RoutedEventArgs());

        Assert.Single(calls);
        answer.SetResult(new PeerEndResult(true, PeerEndCodes.Ended));
        await Task.Yield();
    }

    [AvaloniaFact]
    public async Task ASecondClickWhileOneIsOutSendsNothing()
    {
        var answer = new TaskCompletionSource<PeerEndResult>();
        var (orb, calls) = OrbWith(() => answer.Task);

        var first = orb.EndRemoteAsync();
        await orb.EndRemoteAsync();

        Assert.Single(calls);
        answer.SetResult(new PeerEndResult(true, PeerEndCodes.Ended));
        await first;
    }

    [AvaloniaFact]
    public async Task AnEndedAnswerPutsThePlainRowBackAndClosesTheMenu()
    {
        var (orb, _) = OrbWith();

        await orb.EndRemoteAsync();

        Assert.Equal("End this session", Row(orb).Header);
        Assert.True(Row(orb).IsEnabled);
    }

    [AvaloniaFact]
    public async Task ARefusalIsReadOnTheRowWithTheFarDesksOwnWords()
    {
        var (orb, _) = OrbWith(() => Task.FromResult(
            PeerEndResult.Fail(PeerEndCodes.HostingDaemon, "it hosts 2 background jobs.")));

        await orb.EndRemoteAsync();

        Assert.Equal("Couldn't end: it hosts 2 background jobs.", Row(orb).Header);
        Assert.Equal("Couldn't end: it hosts 2 background jobs.", Tip(orb));
        Assert.True(Row(orb).IsEnabled);
    }

    // The scan runs every two seconds; the sentence being read must survive it.
    [AvaloniaFact]
    public async Task TheScanLeavesARefusalAloneUntilTheMenuCloses()
    {
        var (orb, _) = OrbWith(() => Task.FromResult(PeerEndResult.Fail(PeerEndCodes.NoAnswer)));

        await orb.EndRemoteAsync();
        orb.UpdateFrom(Remote());
        Assert.Equal("Couldn't end: mini didn't answer; it may need updating.", Row(orb).Header);

        orb.SessionMenu_Closed(null, new RoutedEventArgs());
        Assert.Equal("End this session", Row(orb).Header);

        orb.UpdateFrom(Remote());
        Assert.Equal("End this session", Row(orb).Header);
    }

    // Closed while the request is out: nobody is left to read the answer.
    [AvaloniaFact]
    public async Task AnAnswerAfterTheMenuClosedIsNotLeftOnTheRow()
    {
        var answer = new TaskCompletionSource<PeerEndResult>();
        var (orb, _) = OrbWith(() => answer.Task);

        var pending = orb.EndRemoteAsync();
        orb.SessionMenu_Closed(null, new RoutedEventArgs());
        Assert.Equal("Ending on mini…", Row(orb).Header);

        answer.SetResult(PeerEndResult.Fail(PeerEndCodes.LinkLost));
        await pending;

        Assert.Equal("End this session", Row(orb).Header);
    }

    [AvaloniaFact]
    public async Task AThrowingRequestIsRecordedAndReadAsAFailure()
    {
        var (orb, _) = OrbWith(() => throw new InvalidOperationException("boom"));

        await orb.EndRemoteAsync();

        Assert.StartsWith("Couldn't end:", (string)Row(orb).Header!);
    }

    // The local guard read must not run for a remote orb: it would overwrite
    // the row with a verdict about a process this machine does not have.
    [AvaloniaFact]
    public async Task OpeningTheMenuDoesNotRunTheLocalEndGuardForARemoteOrb()
    {
        var (orb, _) = OrbWith();
        var asked = false;

        await orb.RefreshEndSessionGuardAsync(_ =>
        {
            asked = true;
            return Task.FromResult(SessionDependents.Nothing);
        });

        Assert.False(asked);
        Assert.Equal("End this session", Row(orb).Header);
    }

    [AvaloniaFact]
    public async Task ClickingBeforeAnyStatusArrivedDoesNothing()
    {
        var calls = 0;
        var orb = new OrbWindow(Key) { RemoteEndAction = (_, _, _) => { calls++; return Task.FromResult(PeerEndResult.Fail("x")); } };

        await orb.EndRemoteAsync();

        Assert.Equal(0, calls);
    }
}
