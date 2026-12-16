using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-355 / CB-570: the tray's top level after Rebuild, and what stays top level
// now that the Agents list is gone. Click handlers are never invoked except the
// ones that run against a null SessionManager.Instance.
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
        string id, string state = "idle", string title = "", bool hidden = false) =>
        new(id, new SessionStatus { State = state, Title = title }, hidden);

    private static List<string> TopLabels(NativeMenu menu) =>
        menu.Items.OfType<NativeMenuItem>().Select(i => i.Header ?? "").ToList();

    private static List<string> SubLabels(NativeMenuItem item) =>
        item.Menu!.Items.OfType<NativeMenuItem>().Select(i => i.Header ?? "").ToList();

    private static NativeMenuItem HiddenItem(NativeMenu menu) =>
        menu.Items.OfType<NativeMenuItem>().Single(i => (i.Header ?? "").StartsWith("Hidden orbs"));

    [AvaloniaFact]
    public void RebuildHasOneHiddenOrbsItemAtTopAndNoAgentRowsOrAgentsItem()
    {
        var tray = NewController();
        if (tray is null) return;

        tray.Update(new[] { Entry("id-1", title: "first"), Entry("id-2", state: "waiting", title: "second") });
        var menu = MenuOf(tray);
        var top = TopLabels(menu);

        Assert.Single(top, h => h.StartsWith("Hidden orbs"));
        Assert.Equal("Hidden orbs (0)", top[0]);
        Assert.DoesNotContain(top, h => h.StartsWith("Agents"));
        Assert.DoesNotContain("first — idle", top);
        Assert.Equal(new[] { "Hide all idle orbs (1)", "-", "No hidden orbs" }, SubLabels(HiddenItem(menu)));
    }

    [AvaloniaFact]
    public void TheTopLevelDoesNotGrowWithTheNumberOfAgents()
    {
        var tray = NewController();
        if (tray is null) return;

        tray.Update(Array.Empty<TrayController.SessionEntry>());
        var empty = MenuOf(tray).Items.Count;
        tray.Update(Enumerable.Range(0, 33).Select(n => Entry($"id-{n}", title: $"s{n}", hidden: n >= 18)).ToArray());
        // 33 agents used to add 33 rows plus separators to a submenu behind
        // "Agents (N)"; now the top level is the same size however many there are.
        Assert.Equal(empty, MenuOf(tray).Items.Count);
        Assert.Equal("Hidden orbs (15)", HiddenItem(MenuOf(tray)).Header);
    }

    [AvaloniaFact]
    public void EmptyRebuildShowsHiddenOrbsAtTopWithOnlyTheDisabledPlaceholder()
    {
        var tray = NewController();
        if (tray is null) return;

        var item = HiddenItem(MenuOf(tray));
        Assert.Equal("Hidden orbs (0)", item.Header);
        Assert.Equal(new[] { "No hidden orbs" }, SubLabels(item));
    }

    [AvaloniaFact]
    public void ThePermanentTopLevelItemsStayTopLevelAfterHiddenOrbsWithAndWithoutSessions()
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
            var at = top.FindIndex(h => h.StartsWith("Hidden orbs"));
            Assert.Equal(0, at);
            foreach (var label in stayers)
            {
                Assert.Contains(label, top);
                Assert.True(top.IndexOf(label) > at, label);
            }
            // Quit stays last.
            Assert.Equal($"Quit {Brand.DisplayName}", top[^1]);
        }
    }

    // CB-436: a hide that reaches the scan while the menu is open is held back
    // and replayed on close, so the open menu is not rebuilt under the pointer.
    [AvaloniaFact]
    public void AHideWhileTheMenuIsOpenIsHeldBackAndReplayedOnClose()
    {
        var tray = NewController();
        if (tray is null) return;
        var menu = MenuOf(tray);
        tray.Update(new[] { Entry("id-1", title: "solo") });
        Assert.Equal(new[] { "Hide all idle orbs (1)", "-", "No hidden orbs" }, SubLabels(HiddenItem(menu)));
        if (!Raise(menu, "RaiseOpening")) return;

        tray.Update(new[] { Entry("id-1", title: "solo", hidden: true) });
        Assert.Equal("Hidden orbs (0)", HiddenItem(menu).Header);

        if (!Raise(menu, "RaiseClosed")) return;
        var item = HiddenItem(menu);
        Assert.Equal("Hidden orbs (1)", item.Header);
        Assert.Equal(new[] { "solo — idle", "-", "Show all (1)" }, SubLabels(item));

        // The rows and bulk items are wired to the manager. No manager is
        // started under the headless host, so these run the Rebuild lambdas
        // against a null Instance: nothing may throw.
        foreach (var entry in item.Menu!.Items.OfType<NativeMenuItem>()) Fire(entry);
        tray.Update(new[] { Entry("id-1", title: "solo") });
        foreach (var entry in HiddenItem(menu).Menu!.Items.OfType<NativeMenuItem>()) Fire(entry);
    }

    [AvaloniaFact]
    public void AStateChangeRebuildsTheMenuAndTheNeedYouCountFollowsIt()
    {
        var tray = NewController();
        if (tray is null) return;
        var menu = MenuOf(tray);
        tray.Update(new[] { Entry("id-1", title: "solo", hidden: true) });
        Assert.Equal("Hidden orbs (1)", HiddenItem(menu).Header);
        tray.Update(new[] { Entry("id-1", state: "waiting", title: "solo", hidden: true) });
        Assert.Equal("Hidden orbs (1 · 1 need you)", HiddenItem(menu).Header);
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
