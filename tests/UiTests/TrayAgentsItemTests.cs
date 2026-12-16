using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-570: the tray's "Hidden orbs (N)" entry. HiddenOrbsItem is the pure
// builder; these pin its shape without a TrayController, so no click ever
// reaches TerminalFocuser or a real SessionManager.
public class TrayAgentsItemTests
{
    private static TrayController.SessionEntry Entry(string id, string title, string state = "idle", bool hidden = false) =>
        new(id, new SessionStatus { State = state, Title = title }, hidden);

    private static List<NativeMenuItem> Children(NativeMenuItem item) =>
        item.Menu!.Items.OfType<NativeMenuItem>().ToList();

    private static string[] Headers(NativeMenuItem item) =>
        Children(item).Select(c => c.Header ?? "").ToArray();

    // NativeMenuItem exposes no public way to fire Click; the platform exporter
    // calls this internal bridge method when the user picks the item.
    private static void Click(NativeMenuItem item)
    {
        var m = typeof(NativeMenuItem).GetMethods(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .First(x => x.Name.EndsWith("RaiseClick") || x.Name.EndsWith("RaiseClicked"));
        m.Invoke(item, null);
    }

    private static readonly Action<IReadOnlyList<TrayController.SessionEntry>> NoBulk = _ => { };

    [AvaloniaFact]
    public void NothingRunningGivesOneDisabledNoHiddenOrbsRow()
    {
        var item = TrayController.HiddenOrbsItem(Array.Empty<TrayController.SessionEntry>(), _ => { }, NoBulk, NoBulk);

        Assert.Equal("Hidden orbs (0)", item.Header);
        Assert.True(item.IsEnabled);
        Assert.Equal(new[] { "No hidden orbs" }, Headers(item));
        Assert.False(Children(item)[0].IsEnabled);
    }

    [AvaloniaFact]
    public void OnlyHiddenAgentsAreListedNeedsYouFirstWithBulkActionsAroundThem()
    {
        var item = TrayController.HiddenOrbsItem(new[]
        {
            Entry("v", "visible"),
            Entry("h1", "idle-one", hidden: true),
            Entry("h2", "needy", "waiting", hidden: true),
        }, _ => { }, NoBulk, NoBulk);

        Assert.Equal("Hidden orbs (2 · 1 need you)", item.Header);
        Assert.Equal(
            new[] { "Hide all idle orbs (1)", "-", "needy — needs you", "idle-one — idle", "-", "Show all (2)" },
            Headers(item));
        Assert.All(Children(item), c => Assert.Null(c.Menu)); // plain rows, no submenus
        Assert.Equal(2, item.Menu!.Items.OfType<NativeMenuItemSeparator>().Count());
    }

    [AvaloniaFact]
    public void ClickingAHiddenRowShowsThatSessionOnly()
    {
        var shown = new List<string>();
        var item = TrayController.HiddenOrbsItem(new[]
        {
            Entry("h1", "first", hidden: true), Entry("h2", "second", hidden: true),
        }, e => shown.Add(e.SessionId), NoBulk, NoBulk);

        Click(Children(item).Single(c => c.Header == "second — idle"));
        Assert.Equal(new[] { "h2" }, shown);
        Click(Children(item).Single(c => c.Header == "first — idle"));
        Assert.Equal(new[] { "h2", "h1" }, shown);
    }

    [AvaloniaFact]
    public void HideAllIdleHandsOverOnlyVisibleIdleSessionsAndShowAllOnlyHiddenOnes()
    {
        IReadOnlyList<TrayController.SessionEntry>? idleSeen = null, shownAll = null;
        var item = TrayController.HiddenOrbsItem(new[]
        {
            Entry("a", "a"), Entry("b", "b", "waiting"), Entry("c", "c", "generating"), Entry("d", "d"),
            Entry("h", "hid", hidden: true),
        }, _ => { }, idle => idleSeen = idle, hidden => shownAll = hidden);

        Click(Children(item).Single(c => c.Header == "Hide all idle orbs (2)"));
        Click(Children(item).Single(c => c.Header == "Show all (1)"));

        Assert.Equal(new[] { "a", "d" }, idleSeen!.Select(e => e.SessionId).ToArray());
        Assert.Equal(new[] { "h" }, shownAll!.Select(e => e.SessionId).ToArray());
    }

    [AvaloniaFact]
    public void NothingHiddenButIdleVisibleKeepsHideAllIdleAndTheDisabledPlaceholder()
    {
        var item = TrayController.HiddenOrbsItem(new[] { Entry("a", "a") }, _ => { }, NoBulk, NoBulk);
        Assert.Equal(new[] { "Hide all idle orbs (1)", "-", "No hidden orbs" }, Headers(item));
        Assert.False(Children(item)[^1].IsEnabled);
    }

    [AvaloniaFact]
    public void WithoutCallbacksTheBulkItemsAndTheirSeparatorsAreOmittedAndRowsDoNothing()
    {
        var sessions = new[] { Entry("a", "a"), Entry("h", "hid", hidden: true) };
        var item = TrayController.HiddenOrbsItem(sessions);
        Assert.Equal(new[] { "hid — idle" }, Headers(item));
        Click(Children(item)[0]); // no onShow: a click must be harmless

        var onlyHide = TrayController.HiddenOrbsItem(sessions, null, NoBulk);
        Assert.Equal(new[] { "Hide all idle orbs (1)", "-", "hid — idle" }, Headers(onlyHide));
        var onlyShowAll = TrayController.HiddenOrbsItem(sessions, null, null, NoBulk);
        Assert.Equal(new[] { "hid — idle", "-", "Show all (1)" }, Headers(onlyShowAll));
        var nothing = TrayController.HiddenOrbsItem(new[] { Entry("a", "a") });
        Assert.Equal(new[] { "No hidden orbs" }, Headers(nothing));
    }

    [AvaloniaFact]
    public void ARemoteHiddenRowNamesItsMachine()
    {
        var far = new TrayController.SessionEntry("far",
            new SessionStatus { Title = "Paperclip org", Source = SessionSource.RemoteControl, RemoteMachine = "macmini" }, true);
        var item = TrayController.HiddenOrbsItem(new[] { far }, _ => { }, NoBulk, NoBulk);
        Assert.Contains("Paperclip org — idle — on macmini", Headers(item));
    }

    [AvaloniaFact]
    public void EighteenVisibleAndFifteenHiddenGiveSeventeenRowsInTheSubmenu()
    {
        var sessions = Enumerable.Range(0, 18).Select(n => Entry($"v{n}", $"v{n}"))
            .Concat(Enumerable.Range(0, 15).Select(n => Entry($"h{n}", $"h{n}", hidden: true))).ToArray();
        var item = TrayController.HiddenOrbsItem(sessions, _ => { }, NoBulk, NoBulk);

        Assert.Equal("Hidden orbs (15)", item.Header);
        Assert.Equal(17, item.Menu!.Items.Count(i => i is not NativeMenuItemSeparator));
    }
}
