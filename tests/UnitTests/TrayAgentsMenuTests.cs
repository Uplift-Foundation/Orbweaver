using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Orbweaver.Tests;

// CB-436 / CB-570: the "Agents (N)" submenu's shape, as data.
public class TrayAgentsMenuTests
{
    private static TrayController.SessionEntry E(string id, string title, bool hidden = false, string state = "idle") =>
        new(id, new SessionStatus { Title = title, State = state }, hidden);

    private static string[] Labels(IEnumerable<TrayAgentsMenu.Spec> specs) =>
        specs.Select(s => s.Label).ToArray();

    private static IReadOnlyList<TrayAgentsMenu.Spec> Build(params TrayController.SessionEntry[] s) =>
        TrayAgentsMenu.Build(s, _ => false);

    private static TrayAgentsMenu.Spec HiddenList(IEnumerable<TrayAgentsMenu.Spec> specs) =>
        specs.Single(s => s.Kind == TrayAgentsMenu.Kind.HiddenList);

    [Fact]
    public void VisibleRowsAreSortedNeedsYouWorkingIdleWithNoHeaderRows()
    {
        var specs = Build(
            E("1", "i1"), E("2", "w1", state: "generating"), E("3", "n1", state: "waiting"),
            E("4", "i2"), E("5", "n2", state: "waiting"), E("6", "odd", state: "weird"));

        Assert.Equal(new[]
        {
            "n1 — needs you", "n2 — needs you", "w1 — working",
            "i1 — idle", "i2 — idle", "odd — idle",
            "", "Hide all idle",
        }, Labels(specs));
        Assert.All(specs.Take(6), s => Assert.Equal(TrayAgentsMenu.Kind.Row, s.Kind));
    }

    [Fact]
    public void WithNothingIdleOrHiddenTheMenuIsJustTheRows()
    {
        var specs = Build(E("1", "w", state: "generating"), E("2", "n", state: "waiting"));
        Assert.Equal(new[] { "n — needs you", "w — working" }, Labels(specs));
    }

    [Fact]
    public void HiddenSessionsLiveInOneCountedSubmenuSortedTheSameWayShowAllFirst()
    {
        var specs = Build(
            E("1", "vis", state: "waiting"),
            E("2", "h-idle", hidden: true), E("3", "h-wait", hidden: true, state: "waiting"),
            E("4", "h-work", hidden: true, state: "generating"));

        Assert.Equal(new[] { "vis — needs you", "", "Hidden (3)" }, Labels(specs));
        Assert.Equal(TrayAgentsMenu.Kind.HiddenList, specs[2].Kind);
        var inner = HiddenList(specs).Children!;
        Assert.Equal(new[] { "Show all (3)", "", "h-wait — needs you", "h-work — working", "h-idle — idle" }, Labels(inner));
        Assert.Equal(new[] { TrayAgentsMenu.Kind.BulkShowAll, TrayAgentsMenu.Kind.Separator },
            inner.Take(2).Select(s => s.Kind).ToArray());
    }

    [Fact]
    public void AllHiddenHasNoVisibleRowsAndNoHideAllIdle()
    {
        var specs = Build(E("1", "a", hidden: true), E("2", "b", hidden: true, state: "waiting"));
        Assert.Equal(new[] { "", "Hidden (2)" }, Labels(specs));
        Assert.DoesNotContain(specs, s => s.Kind == TrayAgentsMenu.Kind.BulkHideIdle);
    }

    [Fact]
    public void NoHiddenSessionsMeansNoHiddenSubmenu()
    {
        Assert.DoesNotContain(Build(E("1", "a")), s => s.Kind == TrayAgentsMenu.Kind.HiddenList);
    }

    [Fact]
    public void BottomOfTheTopLevelIsSeparatorHiddenThenHideAllIdle()
    {
        var specs = Build(E("1", "a"), E("2", "b", hidden: true));
        Assert.Equal(new[] { TrayAgentsMenu.Kind.Separator, TrayAgentsMenu.Kind.HiddenList, TrayAgentsMenu.Kind.BulkHideIdle },
            specs.Skip(specs.Count - 3).Select(s => s.Kind).ToArray());
    }

    [Fact]
    public void ThirtyThreeAgentsGiveAtMostTwentyOneTopLevelItems()
    {
        var sessions = Enumerable.Range(0, 18).Select(n => E($"v{n}", $"v{n}", state: n % 3 == 0 ? "waiting" : "idle"))
            .Concat(Enumerable.Range(0, 15).Select(n => E($"h{n}", $"h{n}", hidden: true))).ToArray();
        var specs = Build(sessions);
        Assert.True(specs.Count <= 21, $"{specs.Count} top-level items");
        Assert.Equal(15, HiddenList(specs).Children!.Count(c => c.Kind == TrayAgentsMenu.Kind.Row));
    }

    [Fact]
    public void HiddenIdleAloneDoesNotOfferHideAllIdle()
    {
        Assert.DoesNotContain(Build(E("1", "a", hidden: true)), s => s.Kind == TrayAgentsMenu.Kind.BulkHideIdle);
    }

    [Fact]
    public void InputOrderIsKeptInsideAGroup()
    {
        var rows = Build(E("1", "zeta"), E("2", "alpha"), E("3", "mid")).Where(s => s.Kind == TrayAgentsMenu.Kind.Row);
        Assert.Equal(new[] { "zeta — idle", "alpha — idle", "mid — idle" }, Labels(rows));
    }

    [Fact]
    public void EachRowHasFocusAndACheckedOrUncheckedShowOrbToggle()
    {
        var specs = Build(E("v", "vis"), E("h", "hid", hidden: true));
        var rows = new[] { specs[0], HiddenList(specs).Children!.Single(c => c.Kind == TrayAgentsMenu.Kind.Row) };

        foreach (var row in rows)
        {
            Assert.Equal(new[] { TrayAgentsMenu.Kind.Focus, TrayAgentsMenu.Kind.Toggle },
                row.Children!.Select(c => c.Kind).ToArray());
            Assert.Equal("Focus terminal", row.Children![0].Label);
            Assert.Equal(row.SessionId, row.Children[1].SessionId);
        }

        Assert.True(rows[0].Children![1].Checked);
        Assert.False(rows[1].Children![1].Checked);
        Assert.Equal("Show orb", rows[0].Children![1].Label);
    }

    [Fact]
    public void ALeadsToggleSaysItTakesTheTeamToo()
    {
        var specs = TrayAgentsMenu.Build(new[] { E("lead", "boss"), E("solo", "one") }, id => id == "lead");
        var toggles = specs.Where(s => s.Kind == TrayAgentsMenu.Kind.Row)
            .Select(r => r.Children!.Single(c => c.Kind == TrayAgentsMenu.Kind.Toggle).Label).ToArray();
        Assert.Equal(new[] { "Show orb (and its team)", "Show orb" }, toggles);
    }

    [Fact]
    public void AHiddenLeadAndANonLeadBesideItGetTheirOwnToggleWording()
    {
        var specs = TrayAgentsMenu.Build(new[] { E("lead", "boss", hidden: true), E("solo", "one", hidden: true) }, id => id == "lead");
        var toggles = HiddenList(specs).Children!.Where(s => s.Kind == TrayAgentsMenu.Kind.Row)
            .Select(r => r.Children![1].Label).ToArray();
        Assert.Equal(new[] { "Show orb (and its team)", "Show orb" }, toggles);
    }

    [Fact]
    public void AMemberHiddenViaItsLeadSaysItRestoresTheTeamAndAPlainHiddenOneDoesNot()
    {
        var specs = TrayAgentsMenu.Build(
            new[] { E("member", "m", hidden: true), E("plain", "p", hidden: true), E("vis", "v") },
            _ => false, id => id == "member" || id == "vis");
        var rows = specs.Where(s => s.Kind == TrayAgentsMenu.Kind.Row)
            .Concat(HiddenList(specs).Children!.Where(s => s.Kind == TrayAgentsMenu.Kind.Row));
        var toggles = rows.ToDictionary(r => r.SessionId!, r => r.Children![1].Label);
        Assert.Equal("Show orb (and its team)", toggles["member"]);
        Assert.Equal("Show orb", toggles["plain"]);
        Assert.Equal("Show orb", toggles["vis"]); // only a hidden row reads the hider fact
    }

    [Fact]
    public void AmbiguousNamesKeepTheIdSuffixAndLongNamesAreCut()
    {
        var longName = new string('x', 30) + " " + new string('y', 40);
        var specs = Build(E("aaaa1111", "same"), E("bbbb2222", "same", hidden: true), E("cccc3333", longName));
        var rows = specs.Where(s => s.Kind == TrayAgentsMenu.Kind.Row)
            .Concat(HiddenList(specs).Children!.Where(s => s.Kind == TrayAgentsMenu.Kind.Row)).Select(s => s.Label).ToArray();

        Assert.Contains("same (aaaa) — idle", rows);
        Assert.Contains("same (bbbb) — idle", rows);
        Assert.Contains(rows, l => l.Contains("…"));
        Assert.DoesNotContain(rows, l => l.Contains("(hidden)"));
    }

    [Fact]
    public void DuplicateSessionIdsDoNotThrow()
    {
        var specs = Build(E("same", "a"), E("same", "b"), E("x", "c", hidden: true));
        Assert.Equal(2, specs.Count(s => s.Kind == TrayAgentsMenu.Kind.Row));
    }

    // CB-570: the rebuild signature must see a team form or dissolve.
    [Fact]
    public void TheSignatureChangesWithLeadershipAndIsStableWithout()
    {
        var sessions = new[] { E("lead", "boss"), E("solo", "one") };
        var plain = TrayController.SessionsSignature(sessions, _ => false);
        var led = TrayController.SessionsSignature(sessions, id => id == "lead");
        Assert.NotEqual(plain, led);
        Assert.Equal(led, TrayController.SessionsSignature(sessions, id => id == "lead"));
        Assert.NotEqual(plain, TrayController.SessionsSignature(
            new[] { E("lead", "boss", state: "waiting"), E("solo", "one") }, _ => false));
    }
}
