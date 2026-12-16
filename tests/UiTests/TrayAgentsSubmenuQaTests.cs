using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-355 edge cases around the tray's "Agents (N)" submenu: the shape of the
// top level after Rebuild, and the submenu contents AgentsItem hands back.
// Click handlers are never invoked — they reach TerminalFocuser.
[Collection("Settings")]
public class TrayAgentsSubmenuQaTests
{
    private static TrayController? NewController()
    {
        try { return new TrayController(); }
        catch { return null; } // no TrayIcon under the headless platform
    }

    private static NativeMenu MenuOf(TrayController tray) =>
        (NativeMenu)typeof(TrayController)
            .GetField("_menu", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(tray)!;

    private static TrayController.SessionEntry Entry(
        string id, string state = "idle", string title = "") =>
        new(id, new SessionStatus { State = state, Title = title });

    private static List<string> TopLabels(NativeMenu menu) =>
        menu.Items.OfType<NativeMenuItem>().Select(i => i.Header ?? "").ToList();

    private static List<string> SubLabels(NativeMenuItem agents) =>
        agents.Menu!.Items.OfType<NativeMenuItem>().Select(i => i.Header ?? "").ToList();

    private static NativeMenuItem Agents(NativeMenu menu) =>
        menu.Items.OfType<NativeMenuItem>().Single(i => (i.Header ?? "").StartsWith("Agents"));

    [AvaloniaFact]
    public void OneSessionIsCountedAsOneAndListedInsideTheSubmenu()
    {
        var item = TrayController.AgentsItem(new[] { Entry("id-1", title: "solo") }, _ => { });

        Assert.Equal("Agents (1)", item.Header);
        Assert.True(item.IsEnabled);
        Assert.Equal(new[] { "solo — idle" }, SubLabels(item));
    }

    [AvaloniaFact]
    public void TheCountMatchesExactlyForManySessionsAndKeepsOrder()
    {
        var sessions = Enumerable.Range(1, 7)
            .Select(n => Entry($"id-{n}", title: $"s{n}")).ToArray();

        var item = TrayController.AgentsItem(sessions, _ => { });

        Assert.Equal("Agents (7)", item.Header);
        Assert.Equal(
            Enumerable.Range(1, 7).Select(n => $"s{n} — idle").ToList(),
            SubLabels(item).Where(l => l.EndsWith("— idle")).ToList());
    }

    [AvaloniaFact]
    public void RebuildHasExactlyOneAgentsItemAtTopLevelAndNoSessionRowsBesideIt()
    {
        var tray = NewController();
        if (tray is null) return;

        tray.Update(new[] { Entry("id-1", title: "first"), Entry("id-2", state: "waiting", title: "second") });
        var menu = MenuOf(tray);
        var top = TopLabels(menu);

        Assert.Single(top, h => h.StartsWith("Agents"));
        Assert.Equal("Agents (2)", top[0]);
        Assert.DoesNotContain("first — idle", top);
        Assert.DoesNotContain("second — needs you", top);
        Assert.DoesNotContain("No sessions", top);
        // CB-570: sorted by state with no header rows, bulk item last.
        Assert.Equal(new[] { "second — needs you", "first — idle", "-", "Hide all idle" },
            SubLabels(Agents(menu)));
    }

    [AvaloniaFact]
    public void EmptyRebuildShowsDisabledAgentsAtTopAndNoNoSessionsRow()
    {
        var tray = NewController();
        if (tray is null) return;

        var menu = MenuOf(tray);
        var agents = Agents(menu);

        Assert.Equal("Agents", agents.Header);
        Assert.False(agents.IsEnabled);
        Assert.Null(agents.Menu);
        Assert.DoesNotContain("No sessions", TopLabels(menu));
    }

    [AvaloniaFact]
    public void ThePermanentTopLevelItemsStayTopLevelAfterAgentsWithAndWithoutSessions()
    {
        var tray = NewController();
        if (tray is null) return;

        string[] stayers = { "Show orbs", "Reset all sessions to idle", "Pair phone…", "New chat…", "Settings…", $"Quit {Brand.DisplayName}" };

        foreach (var sessions in new[]
        {
            Array.Empty<TrayController.SessionEntry>(),
            new[] { Entry("id-1", title: "first") },
        })
        {
            tray.Update(sessions);
            var top = TopLabels(MenuOf(tray));
            var agentsAt = top.FindIndex(h => h.StartsWith("Agents"));
            Assert.Equal(0, agentsAt);
            foreach (var label in stayers)
            {
                Assert.Contains(label, top);
                Assert.True(top.IndexOf(label) > agentsAt, label);
            }
            // Quit stays last.
            Assert.Equal($"Quit {Brand.DisplayName}", top[^1]);
        }
    }

    [AvaloniaFact]
    public void GoingFromSessionsBackToNoneDropsTheSubmenu()
    {
        var tray = NewController();
        if (tray is null) return;

        tray.Update(new[] { Entry("id-1", title: "first") });
        Assert.NotNull(Agents(MenuOf(tray)).Menu);

        tray.Update(Array.Empty<TrayController.SessionEntry>());
        var agents = Agents(MenuOf(tray));
        Assert.Equal("Agents", agents.Header);
        Assert.Null(agents.Menu);
        Assert.False(agents.IsEnabled);
    }

    // CB-436: a hide clicked while the menu is open reaches the scan before the
    // menu closes. The open menu is left alone, and Closed replays the change
    // so the next open is right.
    [AvaloniaFact]
    public void AHideWhileTheMenuIsOpenIsHeldBackAndReplayedOnClose()
    {
        var tray = NewController();
        if (tray is null) return;
        var menu = MenuOf(tray);
        tray.Update(new[] { Entry("id-1", title: "solo") });
        Assert.Equal(new[] { "solo — idle", "-", "Hide all idle" }, SubLabels(Agents(menu)));
        if (!Raise(menu, "RaiseOpening")) return;

        tray.Update(new[] { new TrayController.SessionEntry("id-1", new SessionStatus { State = "idle", Title = "solo" }, Hidden: true) });
        Assert.Equal(new[] { "solo — idle", "-", "Hide all idle" }, SubLabels(Agents(menu)));

        if (!Raise(menu, "RaiseClosed")) return;
        Assert.Equal(new[] { "-", "Hidden (1)" }, SubLabels(Agents(menu)));

        // The entries are wired to the manager. No manager is started under the
        // headless host, so these run the Rebuild lambdas against a null Instance:
        // nothing may throw.
        var hiddenList = Agents(menu).Menu!.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Hidden (1)");
        Assert.Equal(new[] { "Show all (1)", "-", "solo — idle" }, SubLabels(hiddenList));
        Fire(hiddenList.Menu!.Items.OfType<NativeMenuItem>().First());
        var row = hiddenList.Menu!.Items.OfType<NativeMenuItem>().Single(i => i.Menu != null);
        foreach (var entry in row.Menu!.Items.OfType<NativeMenuItem>()) Fire(entry);
        tray.Update(new[] { Entry("id-1", title: "solo") });
        Fire(Agents(menu).Menu!.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Hide all idle"));
        foreach (var entry in Agents(menu).Menu!.Items.OfType<NativeMenuItem>().Single(i => i.Menu != null)
                     .Menu!.Items.OfType<NativeMenuItem>()) Fire(entry);
    }

    [AvaloniaFact]
    public void AStateChangeRebuildsTheMenuAndDropsHideAllIdle()
    {
        var tray = NewController();
        if (tray is null) return;
        var menu = MenuOf(tray);
        tray.Update(new[] { Entry("id-1", title: "solo") });
        Assert.Equal(new[] { "solo — idle", "-", "Hide all idle" }, SubLabels(Agents(menu)));
        tray.Update(new[] { Entry("id-1", state: "waiting", title: "solo") });
        Assert.Equal(new[] { "solo — needs you" }, SubLabels(Agents(menu)));
    }

    private static void Fire(NativeMenuItem item) =>
        typeof(NativeMenuItem).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .First(x => x.Name.EndsWith("RaiseClick") || x.Name.EndsWith("RaiseClicked")).Invoke(item, null);

    private static bool Raise(NativeMenu menu, string method)
    {
        var raise = typeof(NativeMenu)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name.EndsWith(method, StringComparison.Ordinal)
                                 && m.GetParameters().Length == 0);
        if (raise is null) return false;
        raise.Invoke(menu, null);
        return true;
    }
}
