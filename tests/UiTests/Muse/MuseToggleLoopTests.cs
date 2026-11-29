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
}
