using System;
using System.Linq;
using Xunit;

namespace Orbweaver.Tests;

// CB-436: the "Agents (N)" submenu's shape, as data.
public class TrayAgentsMenuTests
{
    private static TrayController.SessionEntry E(string id, string title, bool hidden = false, string state = "idle") =>
        new(id, new SessionStatus { Title = title, State = state }, hidden);

    private static string[] Labels(System.Collections.Generic.IEnumerable<TrayAgentsMenu.Spec> specs) =>
        specs.Select(s => s.Label).ToArray();

    [Fact]
    public void MixedSessionsGiveRowsSeparatorAndBothLists()
    {
        var specs = TrayAgentsMenu.Build(new[] { E("id-1", "alpha"), E("id-2", "beta", hidden: true) }, _ => false);

        Assert.Equal(new[] { "alpha — idle", "beta — idle (hidden)", "", "Hide", "Show hidden (1)" }, Labels(specs));
        Assert.Equal(new[] { TrayAgentsMenu.Kind.Row, TrayAgentsMenu.Kind.Row, TrayAgentsMenu.Kind.Separator,
            TrayAgentsMenu.Kind.HideList, TrayAgentsMenu.Kind.ShowList }, specs.Select(s => s.Kind).ToArray());
        Assert.Equal(new[] { "alpha" }, Labels(specs[3].Children!));
        Assert.Equal("id-1", specs[3].Children![0].SessionId);
        Assert.Equal(new[] { "beta" }, Labels(specs[4].Children!));
        Assert.Equal("id-2", specs[4].Children![0].SessionId);
    }

    [Fact]
    public void NoVisibleAgentOmitsHide()
    {
        var specs = TrayAgentsMenu.Build(new[] { E("id-1", "alpha", true), E("id-2", "beta", true) }, _ => false);
        Assert.Equal(new[] { "alpha — idle (hidden)", "beta — idle (hidden)", "", "Show hidden (2)" }, Labels(specs));
    }

    [Fact]
    public void NoHiddenAgentOmitsShowHidden()
    {
        var specs = TrayAgentsMenu.Build(new[] { E("id-1", "alpha") }, _ => false);
        Assert.Equal(new[] { "alpha — idle", "", "Hide" }, Labels(specs));
    }

    [Fact]
    public void ALeadsHideEntrySaysItTakesTheTeamToo()
    {
        var specs = TrayAgentsMenu.Build(new[] { E("lead", "boss"), E("solo", "one") }, id => id == "lead");
        Assert.Equal(new[] { "boss and its team", "one" }, Labels(specs.Single(s => s.Kind == TrayAgentsMenu.Kind.HideList).Children!));
    }

    [Fact]
    public void AmbiguousNamesKeepTheIdSuffixAndLongNamesAreCutInBothLists()
    {
        var longName = new string('x', 30) + " " + new string('y', 40);
        var specs = TrayAgentsMenu.Build(new[]
        {
            E("aaaa1111", "same"), E("bbbb2222", "same", hidden: true), E(("cccc3333"), longName),
        }, _ => false);

        Assert.Equal("same (aaaa)", specs.Single(s => s.Kind == TrayAgentsMenu.Kind.HideList).Children![0].Label);
        Assert.Equal("same (bbbb)", specs.Single(s => s.Kind == TrayAgentsMenu.Kind.ShowList).Children![0].Label);
        Assert.EndsWith("…", specs.Single(s => s.Kind == TrayAgentsMenu.Kind.HideList).Children![1].Label);
    }
}
