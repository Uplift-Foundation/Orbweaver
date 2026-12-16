using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-355: the session rows moved out of the tray's top level into one
// "Agents (N)" submenu, because 17+ sessions pushed Show orbs, Settings and
// Quit off the screen. AgentsItem is the pure builder; these pin its shape
// without a TrayController, so no click ever reaches TerminalFocuser.
public class TrayAgentsItemTests
{
    private static TrayController.SessionEntry Entry(string id, string title, string state = "idle") =>
        new(id, new SessionStatus { State = state, Title = title });

    private static List<NativeMenuItem> Children(NativeMenuItem item) =>
        item.Menu!.Items.OfType<NativeMenuItem>().ToList();

    // NativeMenuItem exposes no public way to fire Click; the platform exporter
    // calls this internal bridge method when the user picks the item.
    private static void Click(NativeMenuItem item)
    {
        var m = typeof(NativeMenuItem).GetMethods(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .First(x => x.Name.EndsWith("RaiseClick") || x.Name.EndsWith("RaiseClicked"));
        m.Invoke(item, null);
    }

    [AvaloniaFact]
    public void NoSessionsGivesADisabledAgentsItemWithNoSubmenu()
    {
        var item = TrayController.AgentsItem(Array.Empty<TrayController.SessionEntry>(), _ => { });

        Assert.Equal("Agents", item.Header);
        Assert.False(item.IsEnabled);
        Assert.Null(item.Menu);
    }

    [AvaloniaFact]
    public void SessionsGoInASubmenuLabelledWithTheCountInOrder()
    {
        var item = TrayController.AgentsItem(new[]
        {
            Entry("id-1", "first"),
            Entry("id-2", "second", "waiting"),
            Entry("id-3", "third", "generating"),
        }, _ => { });

        Assert.Equal("Agents (3)", item.Header);
        Assert.True(item.IsEnabled);
        Assert.Equal(
            new[] { "Needs you", "second — needs you", "Working", "third — working", "Idle", "first — idle" },
            item.Menu!.Items.Select(i => (i as NativeMenuItem)?.Header ?? "-").ToArray());
        Assert.False(Children(item)[0].IsEnabled);
    }

    [AvaloniaFact]
    public void CollidingNamesKeepTheirIdSuffixInsideTheSubmenu()
    {
        var item = TrayController.AgentsItem(new[]
        {
            Entry("aaaa1111", "evidence"),
            Entry("bbbb2222", "evidence"),
            Entry("cccc3333", "unique"),
        }, _ => { });

        Assert.Equal(
            new[] { "Idle", "evidence (aaaa) — idle", "evidence (bbbb) — idle", "unique — idle" },
            Children(item).Select(c => c.Header).ToArray());
    }

    private static List<NativeMenuItem> Rows(NativeMenuItem item) =>
        Children(item).Where(c => c.Menu != null).ToList();

    [AvaloniaFact]
    public void FocusTerminalPassesThatSessionToTheCallbackAndTheRowItselfDoesNothing()
    {
        var a = Entry("id-1", "first");
        var b = Entry("id-2", "second");
        var clicked = new List<TrayController.SessionEntry>();
        var item = TrayController.AgentsItem(new[] { a, b }, clicked.Add);

        var rows = Rows(item);
        Click(Children(rows[1])[0]);
        Assert.Equal(new[] { b }, clicked);
        Click(Children(rows[0])[0]);
        Assert.Equal(new[] { b, a }, clicked);
        Assert.Equal("Focus terminal", Children(rows[0])[0].Header);
        // No hide/show callbacks: Focus is the only entry.
        Assert.Single(Children(rows[0]));
    }

    [AvaloniaFact]
    public void ShowOrbIsACheckboxThatHidesWhenCheckedAndShowsWhenNot()
    {
        var visible = Entry("id-1", "first");
        var hidden = new TrayController.SessionEntry("id-2", new SessionStatus { Title = "second" }, true);
        var rows = new List<string>(); var hides = new List<string>(); var shows = new List<string>();
        var item = TrayController.AgentsItem(new[] { visible, hidden }, e => rows.Add(e.SessionId),
            e => hides.Add(e.SessionId), e => shows.Add(e.SessionId));

        var r = Rows(item);
        var onToggle = Children(r[0])[1]; var offToggle = Children(r[1])[1];
        Assert.Equal(MenuItemToggleType.CheckBox, onToggle.ToggleType);
        Assert.True(onToggle.IsChecked);
        Assert.False(offToggle.IsChecked);
        Click(onToggle);
        Click(offToggle);

        Assert.Equal(new[] { "id-1" }, hides);
        Assert.Equal(new[] { "id-2" }, shows);
        Assert.Empty(rows);
        Assert.Equal("Hidden (1)", Children(item).Single(c => (c.Header ?? "").StartsWith("Hidden")).Header);
    }

    [AvaloniaFact]
    public void ALeadWordingAndTheBulkItemsReachTheMenuAndRunTheirCallbacks()
    {
        var idleA = Entry("id-1", "first");
        var idleB = Entry("id-3", "third");
        var busy = Entry("id-4", "busy", "generating");
        var hidden = new TrayController.SessionEntry("id-2", new SessionStatus { Title = "second" }, true);
        IReadOnlyList<TrayController.SessionEntry>? idleSeen = null; IReadOnlyList<TrayController.SessionEntry>? shownAll = null; var showAll = 0;
        var item = TrayController.AgentsItem(new[] { idleA, hidden, idleB, busy }, _ => { },
            _ => { }, _ => { }, id => id == "id-1", idle => idleSeen = idle, h => { shownAll = h; showAll++; });

        Assert.Equal("Show orb (and its team)", Children(Rows(item).Single(r => r.Header == "first — idle"))[1].Header);
        Click(Children(item).Single(c => c.Header == "Hide all idle"));
        Click(Children(item).Single(c => c.Header == "Show all (1)"));

        Assert.Equal(new[] { "id-1", "id-3" }, idleSeen!.Select(e => e.SessionId).ToArray());
        Assert.Equal(1, showAll);
        Assert.Equal(new[] { "id-2" }, shownAll!.Select(e => e.SessionId).ToArray());
        Assert.Single(item.Menu!.Items.OfType<NativeMenuItemSeparator>());
    }

    [AvaloniaFact]
    public void WithoutCallbacksNoToggleOrBulkItemsAreBuilt()
    {
        var hidden = new TrayController.SessionEntry("id-2", new SessionStatus { Title = "second" }, true);
        var item = TrayController.AgentsItem(new[] { Entry("id-1", "first"), hidden }, _ => { });
        Assert.DoesNotContain(Children(item), c => (c.Header ?? "").StartsWith("Hide all") || (c.Header ?? "").StartsWith("Show all"));
        Assert.All(Rows(item), r => Assert.Single(Children(r)));
        var onlyHide = TrayController.AgentsItem(new[] { Entry("id-1", "first"), hidden }, _ => { }, onHide: _ => { });
        var r2 = Rows(onlyHide);
        Assert.Equal(2, Children(r2[0]).Count);   // visible: checked toggle uses onHide
        Assert.Single(Children(r2[1]));            // hidden: unchecked toggle needs onShow
    }

    [AvaloniaFact]
    public void HeadersAreDisabledAndOldHideListsAreGone()
    {
        var hidden = new TrayController.SessionEntry("id-2", new SessionStatus { Title = "second" }, true);
        var item = TrayController.AgentsItem(new[] { Entry("id-1", "first"), hidden }, _ => { },
            _ => { }, _ => { }, null, _ => { }, _ => { });
        Assert.False(Children(item)[0].IsEnabled);
        Assert.Equal(new[] { "Idle", "Hidden (1)" }, Children(item).Where(c => !c.IsEnabled).Select(c => c.Header).ToArray());
        Assert.DoesNotContain(Children(item), c => c.Header == "Hide" || (c.Header ?? "").StartsWith("Show hidden"));
    }

    [AvaloniaFact]
    public void BulkHideAllIdleHandsOverOnlyVisibleIdleSessions()
    {
        var hiddenIdle = new TrayController.SessionEntry("h", new SessionStatus { Title = "hid" }, true);
        IReadOnlyList<TrayController.SessionEntry>? seen = null;
        var item = TrayController.AgentsItem(
            new[] { Entry("a", "a"), Entry("b", "b", "waiting"), hiddenIdle, Entry("c", "c", "generating") },
            _ => { }, _ => { }, _ => { }, null, idle => seen = idle, _ => { });
        Click(Children(item).Single(c => c.Header == "Hide all idle"));
        Assert.Equal(new[] { "a" }, seen!.Select(e => e.SessionId).ToArray());
    }
}
