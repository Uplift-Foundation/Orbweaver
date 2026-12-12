using System.Linq;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-535: the pure rules behind Group > Colour.
public class GroupColourMenuTests
{
    [Fact]
    public void SwatchesCoverThePaletteOnceEachWithNames()
    {
        Assert.Equal(GroupColour.Palette.OrderBy(x => x), GroupColourMenu.Swatches.Select(s => s.Hex).OrderBy(x => x));
        Assert.Equal(GroupColourMenu.Swatches.Count, GroupColourMenu.Swatches.Select(s => s.Name).Distinct().Count());
        Assert.Equal("Red", GroupColourMenu.Swatches[0].Name);
    }

    [Fact]
    public void WithOutlineTouchesOnlyStrokeAndCreatesAStyleFromNull()
    {
        Assert.Equal(new GroupStyle("#E5484D", null, null, null), GroupColourMenu.WithOutline(null, "#E5484D"));
        var kept = new GroupStyle("#000000", 0.4, "#111111", 0.2);
        Assert.Equal(kept with { Stroke = "#E5484D" }, GroupColourMenu.WithOutline(kept, "#E5484D"));
    }

    [Fact]
    public void WithFillTouchesOnlyFillAndCreatesAStyleFromNull()
    {
        Assert.Equal(new GroupStyle(null, null, "#E5484D", null), GroupColourMenu.WithFill(null, "#E5484D"));
        var kept = new GroupStyle("#000000", 0.4, "#111111", 0.2);
        Assert.Equal(kept with { Fill = "#E5484D" }, GroupColourMenu.WithFill(kept, "#E5484D"));
    }

    [Fact]
    public void ClearsTouchOnlyTheirFieldAndNullStaysNull()
    {
        Assert.Null(GroupColourMenu.ClearOutline(null));
        Assert.Null(GroupColourMenu.ClearFill(null));
        var both = new GroupStyle("#000000", 0.4, "#111111", 0.2);
        Assert.Equal(both with { Stroke = null }, GroupColourMenu.ClearOutline(both));
        Assert.Equal(both with { Fill = null }, GroupColourMenu.ClearFill(both));
    }

    [Fact]
    public void AStyleWithAllFourFieldsNullBecomesNull()
    {
        Assert.Null(GroupColourMenu.ClearOutline(new GroupStyle("#000000", null, null, null)));
        Assert.Null(GroupColourMenu.ClearFill(new GroupStyle(null, null, "#111111", null)));
    }

    [Fact]
    public void AnOpacityKeepsTheStyleAlive()
    {
        Assert.NotNull(GroupColourMenu.ClearOutline(new GroupStyle("#000000", 0.4, null, null)));
        Assert.NotNull(GroupColourMenu.ClearFill(new GroupStyle(null, null, "#111111", 0.2)));
    }

    [Fact]
    public void IsCurrentIgnoresCaseAndAlphaFormAndNull()
    {
        var red = GroupColourMenu.Swatches[0];
        Assert.True(GroupColourMenu.IsCurrent(red.Hex.ToLowerInvariant(), red));
        Assert.True(GroupColourMenu.IsCurrent(red.Hex, red));
        Assert.False(GroupColourMenu.IsCurrent(GroupColourMenu.Swatches[1].Hex, red));
        Assert.False(GroupColourMenu.IsCurrent(null, red));
        Assert.False(GroupColourMenu.IsCurrent("not a colour", red));
    }

    [Fact]
    public void AnOpacityOnlyStyleKeepsBothOpacitiesWhenAColourIsPicked()
    {
        var opacityOnly = new GroupStyle(null, 0.4, null, 0.2);

        Assert.Equal(new GroupStyle("#E5484D", 0.4, null, 0.2), GroupColourMenu.WithOutline(opacityOnly, "#E5484D"));
        Assert.Equal(new GroupStyle(null, 0.4, "#E5484D", 0.2), GroupColourMenu.WithFill(opacityOnly, "#E5484D"));
    }

    [Fact]
    public void PickingAFillLeavesANullFillOpacityNullSoTheDefaultApplies()
    {
        var picked = GroupColourMenu.WithFill(new GroupStyle("#000000", 0.4, null, null), "#E5484D")!;

        Assert.Null(picked.FillOpacity);
        Assert.Equal(0.4, picked.StrokeOpacity);
    }

    // NormalizeColor drops the alpha byte of an #AARRGGBB value, so a stored
    // 8-digit colour whose RGB part is a swatch still ticks that swatch.
    [Fact]
    public void IsCurrentMatchesAnEightDigitValueOnItsRgbPart()
    {
        var red = GroupColourMenu.Swatches[0];
        Assert.True(GroupColourMenu.IsCurrent("#80" + red.Hex[1..].ToLowerInvariant(), red));
        Assert.True(GroupColourMenu.IsCurrent("#80e5484d", red));
        Assert.False(GroupColourMenu.IsCurrent("#80" + GroupColourMenu.Swatches[1].Hex[1..], red));
        Assert.False(GroupColourMenu.IsCurrent("#zzzzzz", red));   // invalid normalises to null
    }
}
