using Avalonia.Headless.XUnit;
using System.Reflection;
using Xunit;

namespace Orbweaver.Tests;

// Switching "Show my Muse agent" on has to start the poll loop and off has to stop
// it (CB-521): with the setting off there is no loop at all, so a toggle that only
// nudged one would do nothing.
[Collection("Settings")]
public class MuseToggleLoopTests : IDisposable
{
    private readonly Func<MuseRuntime> _was = MuseSessions.RuntimeFactory;

    public MuseToggleLoopTests()
    {
        OrbweaverSettings.MuseEnabled = false;
        MuseSessions.Stop();
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    public void Dispose()
    {
        MuseSessions.Stop();
        MuseSessions.RuntimeFactory = _was;
        OrbweaverSettings.MuseEnabled = false;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    private static SettingsWindow NewWindow() =>
        (SettingsWindow)(typeof(SettingsWindow).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, types: Type.EmptyTypes)
            ?? throw new MissingMethodException("SettingsWindow", ".ctor()")).Invoke(null);

    [AvaloniaFact]
    public async Task The_switch_starts_the_loop_when_turned_on_and_stops_it_when_turned_off()
    {
        var connects = 0;
        var asked = new TaskCompletionSource();
        MuseSessions.RuntimeFactory = () => new MuseRuntime(
            () => OrbweaverSettings.MuseEnabled,
            _ => { Interlocked.Increment(ref connects); asked.TrySetResult(); return Task.FromResult<(IMuseGateway?, MuseLinkState)>((null, MuseLinkState.Waking)); },
            () => "stamp", () => DateTime.UtcNow);
        var w = NewWindow();

        w.OnMuseToggled(false);
        await Task.Delay(100);
        Assert.Equal(0, connects);

        w.OnMuseToggled(true);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(OrbweaverSettings.MuseEnabled);
        Assert.True(connects >= 1);

        w.OnMuseToggled(false);
        Assert.False(OrbweaverSettings.MuseEnabled);
        Assert.Same(MuseSnapshot.Empty, MuseSessions.Snapshot());
    }

    // The order that used to be left to the scheduler: a connect already in flight when the switch goes off
    // returns afterwards, and its answer (still waking) must not overwrite the Empty snapshot the stop
    // published. The connect is held on a gate so the order is forced, not hoped for.
    private static (Task Loop, TaskCompletionSource Entered, TaskCompletionSource Release) StartHeldConnect()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MuseSessions.RuntimeFactory = () => new MuseRuntime(
            () => OrbweaverSettings.MuseEnabled,
            async _ => { entered.TrySetResult(); await release.Task; return ((IMuseGateway?)null, MuseLinkState.Waking); },
            () => "stamp", () => DateTime.UtcNow);
        OrbweaverSettings.MuseEnabled = true;
        return (MuseSessions.Restart(), entered, release);
    }

    [AvaloniaFact]
    public async Task A_connect_that_returns_after_the_switch_went_off_does_not_undo_the_off()
    {
        var (loop, entered, release) = StartHeldConnect();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        OrbweaverSettings.MuseEnabled = false;
        await MuseSessions.Restart();            // the switch going off: cancels the loop, publishes Empty
        Assert.Same(MuseSnapshot.Empty, MuseSessions.Snapshot());

        release.SetResult();                     // only now does the held connect answer "waking"
        await loop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Same(MuseSnapshot.Empty, MuseSessions.Snapshot());
    }

    [AvaloniaFact]
    public async Task The_same_held_connect_does_publish_waking_when_the_switch_stays_on()
    {
        var (_, entered, release) = StartHeldConnect();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        release.SetResult();

        await WaitForAsync(() => MuseSessions.Snapshot().Link == MuseLinkState.Waking);   // control: the rig can show the answer
        MuseSessions.Stop();
    }

    private static async Task WaitForAsync(Func<bool> done)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!done())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }
}
