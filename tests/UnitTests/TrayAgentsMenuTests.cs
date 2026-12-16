using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Orbweaver.Tests;

// CB-570: the tray's "Hidden orbs (N)" submenu, as data.
public class TrayAgentsMenuTests
{
    private static TrayController.SessionEntry E(string id, string title, bool hidden = false, string state = "idle") =>
        new(id, new SessionStatus { Title = title, State = state }, hidden);

    private static TrayAgentsMenu.Menu Build(params TrayController.SessionEntry[] s) => TrayAgentsMenu.Build(s);

    private static string[] Labels(TrayAgentsMenu.Menu m) => m.Items.Select(i => i.Label).ToArray();

    [Fact]
    public void NothingHiddenAndNothingIdleIsJustADisabledNoHiddenOrbsRow()
    {
        var m = Build(E("1", "w", state: "generating"), E("2", "n", state: "waiting"));
        Assert.Equal("Hidden orbs (0)", m.Header);
        Assert.Equal(new[] { "No hidden orbs" }, Labels(m));
        Assert.Equal(TrayAgentsMenu.Kind.NoHidden, m.Items[0].Kind);
    }

    [Fact]
    public void NoSessionsAtAllGivesTheSameShape()
    {
        var m = Build();
        Assert.Equal("Hidden orbs (0)", m.Header);
        Assert.Equal(new[] { "No hidden orbs" }, Labels(m));
    }

    [Fact]
    public void NothingHiddenButIdleVisibleOffersHideAllIdleWithItsCountThenNoHidden()
    {
        var m = Build(E("1", "a"), E("2", "b"), E("3", "c", state: "generating"));
        Assert.Equal(new[] { "Hide all idle orbs (2)", "", "No hidden orbs" }, Labels(m));
        Assert.Equal(new[] { TrayAgentsMenu.Kind.HideAllIdle, TrayAgentsMenu.Kind.Separator, TrayAgentsMenu.Kind.NoHidden },
            m.Items.Select(i => i.Kind).ToArray());
    }

    [Fact]
    public void HiddenRowsListNeedsYouFirstThenWorkingThenIdleKeepingScanOrderInAGroup()
    {
        var m = Build(
            E("1", "i1", hidden: true), E("2", "w1", hidden: true, state: "generating"),
            E("3", "n1", hidden: true, state: "waiting"), E("4", "i2", hidden: true),
            E("5", "n2", hidden: true, state: "waiting"), E("6", "odd", hidden: true, state: "weird"));

        Assert.Equal(new[]
        {
            "n1 — needs you", "n2 — needs you", "w1 — working", "i1 — idle", "i2 — idle", "odd — idle",
            "", "Show all (6)",
        }, Labels(m));
        Assert.Equal("Hidden orbs (6 · 2 need you)", m.Header);
        Assert.All(m.Items.Take(6), i => Assert.Equal(TrayAgentsMenu.Kind.Hidden, i.Kind));
        Assert.Equal("3", m.Items[0].SessionId); // n1 is the third session handed in
    }

    [Fact]
    public void TheHeaderOmitsTheNeedYouCountWhenNoHiddenOrbNeedsYou()
    {
        Assert.Equal("Hidden orbs (2)", Build(E("1", "a", hidden: true), E("2", "b", hidden: true, state: "generating")).Header);
    }

    [Fact]
    public void AVisibleOrbThatNeedsYouIsNotCountedInTheHeader()
    {
        Assert.Equal("Hidden orbs (1)", Build(E("1", "a", hidden: true), E("2", "b", state: "waiting")).Header);
    }

    [Fact]
    public void HideAllIdleThenSeparatorThenRowsThenSeparatorThenShowAll()
    {
        var m = Build(E("1", "v"), E("2", "h", hidden: true));
        Assert.Equal(new[]
        {
            TrayAgentsMenu.Kind.HideAllIdle, TrayAgentsMenu.Kind.Separator,
            TrayAgentsMenu.Kind.Hidden, TrayAgentsMenu.Kind.Separator, TrayAgentsMenu.Kind.ShowAll,
        }, m.Items.Select(i => i.Kind).ToArray());
        Assert.Equal(new[] { "Hide all idle orbs (1)", "", "h — idle", "", "Show all (1)" }, Labels(m));
    }

    [Fact]
    public void HiddenIdleAloneDoesNotOfferHideAllIdle()
    {
        var m = Build(E("1", "a", hidden: true));
        Assert.DoesNotContain(m.Items, i => i.Kind == TrayAgentsMenu.Kind.HideAllIdle);
        Assert.Equal(new[] { "a — idle", "", "Show all (1)" }, Labels(m));
    }

    [Fact]
    public void EighteenVisibleAndFifteenHiddenGiveExactlySeventeenRows()
    {
        var sessions = Enumerable.Range(0, 18).Select(n => E($"v{n}", $"v{n}", state: n < 3 ? "waiting" : "idle"))
            .Concat(Enumerable.Range(0, 15).Select(n => E($"h{n}", $"h{n}", hidden: true, state: n < 2 ? "waiting" : "idle")))
            .ToArray();
        var m = Build(sessions);

        // Hide all idle orbs, fifteen hidden rows, Show all; separators are not rows.
        Assert.Equal(17, m.Items.Count(i => i.Kind != TrayAgentsMenu.Kind.Separator));
        Assert.Equal(19, m.Items.Count);
        Assert.Equal("Hide all idle orbs (15)", m.Items[0].Label);
        Assert.Equal("Hidden orbs (15 · 2 need you)", m.Header);
        // Fewer than the 33 rows the flat Agents list needed.
        Assert.True(m.Items.Count < sessions.Length);
    }

    [Fact]
    public void TheDeletedAgentsListLeavesNoHeaderFocusOrToggleKinds()
    {
        var kinds = Enum.GetNames<TrayAgentsMenu.Kind>();
        Assert.DoesNotContain(kinds, k => k is "Header" or "Focus" or "Toggle" or "Row");
        Assert.DoesNotContain(Labels(Build(E("a", "a"), E("h", "h", hidden: true))), l => l.StartsWith("Agents"));
    }

    [Fact]
    public void TwoRemoteMachinesEachNameTheirOwn()
    {
        static TrayController.SessionEntry Far(string id, string machine) => new(id,
            new SessionStatus { Title = "org", Source = SessionSource.RemoteControl, RemoteMachine = machine }, true);
        var m = TrayAgentsMenu.Build(new[] { Far("a", "macmini"), Far("b", "windows") });
        Assert.Contains("org — idle — on macmini", Labels(m));
        Assert.Contains("org — idle — on windows", Labels(m));
    }

    [Fact]
    public void ARemoteRowNamesItsMachineAndALocalOneDoesNot()
    {
        var remote = new TrayController.SessionEntry("far",
            new SessionStatus
            {
                Title = "Paperclip org", State = "idle",
                Source = SessionSource.RemoteControl, RemoteMachine = "macmini",
            }, Hidden: true);
        var noMachine = new TrayController.SessionEntry("far2",
            new SessionStatus { Title = "other", State = "idle", Source = SessionSource.RemoteControl }, Hidden: true);
        var m = TrayAgentsMenu.Build(new[] { remote, E("loc", "local", hidden: true), noMachine });

        Assert.Contains("Paperclip org — idle — on macmini", Labels(m));
        Assert.Contains("local — idle", Labels(m));
        Assert.Contains("other — idle", Labels(m));
    }

    [Fact]
    public void AmbiguousNamesKeepTheIdSuffixAndHiddenRowsCarryNoHiddenSuffix()
    {
        var m = Build(E("aaaa1111", "same", hidden: true), E("bbbb2222", "same", hidden: true));
        Assert.Equal(new[] { "same (aaaa) — idle", "same (bbbb) — idle" }, Labels(m).Take(2).ToArray());
        Assert.DoesNotContain(Labels(m), l => l.Contains("(hidden)"));
    }

    [Fact]
    public void DuplicateSessionIdsDoNotThrow()
    {
        var m = Build(E("same", "a", hidden: true), E("same", "b", hidden: true));
        Assert.Equal(2, m.Items.Count(i => i.Kind == TrayAgentsMenu.Kind.Hidden));
    }

    // The rebuild signature must see a hide, a state change and a machine.
    [Fact]
    public void TheSignatureChangesWithHiddenStateAndMachineAndIsStableWithout()
    {
        var a = new[] { E("x", "one") };
        var sig = TrayController.SessionsSignature(a);
        Assert.Equal(sig, TrayController.SessionsSignature(new[] { E("x", "one") }));
        Assert.NotEqual(sig, TrayController.SessionsSignature(new[] { E("x", "one", hidden: true) }));
        Assert.NotEqual(sig, TrayController.SessionsSignature(new[] { E("x", "one", state: "waiting") }));
        var moved = new TrayController.SessionEntry("x", new SessionStatus { Title = "one", RemoteMachine = "mini" });
        Assert.NotEqual(sig, TrayController.SessionsSignature(new[] { moved }));
    }
}
