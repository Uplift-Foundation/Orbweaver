using Avalonia.Media;
using Xunit;

namespace Orbweaver.Tests;

// CB-592: DockRecolour, the rule RecolourDockIcon applies, against a stand-in
// clone that records every rebuild and how many ran at once. Three of the five
// fail on the code before CB-592's fix, which rebuilt on every change,
// unserialised: no rebuild when the colour matches, two picks fired together,
// and a pick during a rebuild. The other two pin behaviour the old code also
// had: one rebuild for a new colour, and another profile not held behind the
// lock.
public class DockRecolourTests
{
    private static readonly Color Red = Color.Parse("#D75F5F");
    private static readonly Color Purple = Color.Parse("#875FD7");
    private static readonly Color Teal = Color.Parse("#00AFAF");

    private sealed class StandInClone
    {
        private readonly object _gate = new();
        private int _inside;
        public readonly Dictionary<string, Color> Wearing = new();
        public readonly List<(string Folder, Color Tint)> Rebuilds = new();
        public int MostAtOnce;
        public ManualResetEventSlim? HoldFirst;
        public readonly ManualResetEventSlim FirstStarted = new();

        public bool Wears(string folder, Color tint)
        {
            lock (_gate) return Wearing.TryGetValue(folder, out var c) && c == tint;
        }

        public void Rebuild(string folder, Color tint)
        {
            var now = Interlocked.Increment(ref _inside);
            lock (_gate)
            {
                MostAtOnce = Math.Max(MostAtOnce, now);
                Rebuilds.Add((folder, tint));
            }

            if (Rebuilds.Count == 1 && HoldFirst is { } hold)
            {
                FirstStarted.Set();
                hold.Wait(TimeSpan.FromSeconds(10));
            }
            else
            {
                Thread.Sleep(20); // long enough for an unserialised second rebuild to overlap
            }

            lock (_gate) Wearing[folder] = tint;
            Interlocked.Decrement(ref _inside);
        }
    }

    private static readonly string Folder = "Claude-cb592-dock";

    [Fact]
    public void NoRebuildWhenTheCloneAlreadyWearsTheColour()
    {
        var clone = new StandInClone();
        clone.Wearing[Folder] = Purple;

        DockRecolour.Run(Folder, () => Purple, clone.Wears, clone.Rebuild);

        Assert.Empty(clone.Rebuilds);
    }

    [Fact]
    public void AColourTheCloneDoesNotWearIsRebuiltOnce()
    {
        var clone = new StandInClone();
        clone.Wearing[Folder] = Red;

        DockRecolour.Run(Folder, () => Purple, clone.Wears, clone.Rebuild);

        Assert.Equal(new[] { (Folder, Purple) }, clone.Rebuilds);
    }

    // Two picks land before either recolour runs (link copies red, then purple
    // is picked): both recolours read the colour inside the lock, so the first
    // builds purple and the second finds it already worn. One rebuild, never
    // one in the first colour, never two at once.
    [Fact]
    public void TwoPicksFiredTogetherEndInTheSecondColourWithOneRebuild()
    {
        var clone = new StandInClone();
        clone.Wearing[Folder] = Red;
        var colour = Red;
        colour = Purple;

        using var start = new Barrier(2);
        var calls = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            start.SignalAndWait();
            DockRecolour.Run(Folder, () => colour, clone.Wears, clone.Rebuild);
        })).ToArray();
        Task.WaitAll(calls);

        Assert.Equal(new[] { (Folder, Purple) }, clone.Rebuilds);
        Assert.Equal(1, clone.MostAtOnce);
        Assert.Equal(Purple, clone.Wearing[Folder]);
    }

    // A pick that arrives while a rebuild is running waits for it, then reads
    // the colour as it is by then: the later pick wins, the rebuilds never
    // overlap, and a third recolour for the same colour rebuilds nothing.
    [Fact]
    public void APickDuringARebuildWaitsAndTheLaterColourWins()
    {
        var clone = new StandInClone { HoldFirst = new ManualResetEventSlim() };
        var colour = Red;

        var first = Task.Run(() => DockRecolour.Run(Folder, () => colour, clone.Wears, clone.Rebuild));
        Assert.True(clone.FirstStarted.Wait(TimeSpan.FromSeconds(10)));

        colour = Purple;
        var second = Task.Run(() => DockRecolour.Run(Folder, () => colour, clone.Wears, clone.Rebuild));
        var third = Task.Run(() => DockRecolour.Run(Folder, () => colour, clone.Wears, clone.Rebuild));
        Assert.False(Task.WaitAll(new[] { second, third }, TimeSpan.FromMilliseconds(200))); // held behind the first
        Assert.Single(clone.Rebuilds);

        clone.HoldFirst.Set();
        Task.WaitAll(first, second, third);

        Assert.Equal(new[] { (Folder, Red), (Folder, Purple) }, clone.Rebuilds);
        Assert.Equal(1, clone.MostAtOnce);
        Assert.Equal(Purple, clone.Wearing[Folder]);
    }

    // The lock is per folder: another profile's recolour is not held up.
    [Fact]
    public void AnotherProfileIsNotHeldBehindTheLock()
    {
        var clone = new StandInClone { HoldFirst = new ManualResetEventSlim() };
        var held = Task.Run(() => DockRecolour.Run(Folder, () => Red, clone.Wears, clone.Rebuild));
        Assert.True(clone.FirstStarted.Wait(TimeSpan.FromSeconds(10)));

        var other = Task.Run(() => DockRecolour.Run("Claude-cb592-other", () => Teal, clone.Wears, clone.Rebuild));
        Assert.True(other.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(held.IsCompleted);

        clone.HoldFirst.Set();
        held.Wait();
        Assert.Equal(Teal, clone.Wearing["Claude-cb592-other"]);
    }
}
