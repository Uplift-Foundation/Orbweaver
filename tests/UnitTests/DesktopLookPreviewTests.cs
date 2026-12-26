using Avalonia.Media;
using Xunit;

namespace Orbweaver.Tests;

// CB-598: the Settings preview as numbers. The expected values are not copied
// from the port: they are what node computes from the mod's own scene.ts
// (`sceneFor`) and style.ts (`styleFor`) for the same accents, read off the
// serialised scene and style on develop (origin/develop at 8b43e63bb, node 26.8.2 with --experimental-strip-types), so a change to the mod this port does
// not follow is a red test here.
public class DesktopLookPreviewTests
{
    private static DesktopLookView View(
        string colour = "#3B82F6", string initials = "AB", string name = "Acme", DesktopLookLayers? layers = null,
        string? logo = null)
    {
        var entry = new DesktopLookEntry("Claude-Acme", "/tmp/profiles/Claude-Acme",
            new AccountLook(name, "x", Color.Parse(colour), initials, null, null, false), logo, layers);
        return DesktopLookPreview.Parse(DesktopLookFiles.LookJson(entry))!;
    }

    [Fact]
    public void ParseReadsEverythingTheLookFileCarries()
    {
        var view = View(logo: "/tmp/logo.png", layers: new DesktopLookLayers(Badge: false, Sound: true));

        Assert.Equal("Claude-Acme", view.Profile);
        Assert.Equal("Acme", view.Name);
        Assert.Equal("AB", view.Initials);
        Assert.Equal("/tmp/logo.png", view.Logo);
        Assert.Equal("#3B82F6", view.Accent);
        Assert.False(view.Neutral);
        Assert.Equal(6, view.Light.Count);
        Assert.Equal(7, view.Dark.Count);
        Assert.Equal(new DesktopLookLayers(Badge: false, Sound: true), view.Layers);
        Assert.Null(View().Logo);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"profile\":\"p\",\"name\":\"n\",\"initials\":\"i\",\"accent\":\"#000000\",\"neutral\":false,\"anchors\":5,\"layers\":{}}")]
    public void ParseReturnsNullForAnythingThatIsNotALookFile(string text) =>
        Assert.Null(DesktopLookPreview.Parse(text));

    // scene.ts: opacity 0.18, 0.13, 0.10 in light, and one rule for all three
    // in dark (0.24); the monogram 0.08 and 0.12; the monogram's nested
    // viewport scales by 4, so (360, 170) size 150 is (1440, 680) size 600.
    [Fact]
    public void TheBackdropIsTheScenesDiscsAndMonogram()
    {
        var light = DesktopLookPreview.Compose(View(), dark: false);
        var dark = DesktopLookPreview.Compose(View(), dark: true);

        Assert.Equal(new PreviewDisc[] { new(320, 260, 340, 0.18), new(1280, 780, 420, 0.13), new(1200, 170, 180, 0.10) }, light.Discs);
        Assert.Equal(new PreviewDisc[] { new(320, 260, 340, 0.24), new(1280, 780, 420, 0.24), new(1200, 170, 180, 0.24) }, dark.Discs);
        Assert.Equal(new PreviewMonogram("AB", 1440, 680, 600, 0.08), light.Monogram);
        Assert.Equal(new PreviewMonogram("AB", 1440, 680, 600, 0.12), dark.Monogram);
        Assert.Equal("#3b82f6", light.Accent);
    }

    [Fact]
    public void BackdropOffDrawsNoDiscsAndNoMonogram()
    {
        var frame = DesktopLookPreview.Compose(View(layers: new DesktopLookLayers(Backdrop: false)), dark: false);

        Assert.Empty(frame.Discs);
        Assert.Null(frame.Monogram);
    }

    // scene.ts draws no monogram for empty initials or more than 8 UTF-16 units.
    [Theory]
    [InlineData("", false)]
    [InlineData("12345678", true)]
    [InlineData("123456789", false)]
    public void TheMonogramFollowsTheScenesLengthRule(string initials, bool drawn) =>
        Assert.Equal(drawn, DesktopLookPreview.Compose(View(initials: initials), dark: false).Monogram is not null);

    // scene.ts falls back to slate for an accent that is not six-digit hex.
    [Fact]
    public void AnAccentThatIsNotAColourDrawsSlate()
    {
        var view = View() with { Accent = "nope" };

        Assert.Equal("#64748b", DesktopLookPreview.Compose(view, dark: false).Accent);
        Assert.Equal("#64748b", DesktopLookPreview.NeutralAccent);
    }

    // style.ts: UserMessage backgroundColor is the raw accent, radius 14,
    // paddingX 14, paddingY 10; AssistantMessage surface-1, text-primary,
    // border-accent 1, radius 12, padding 12; ToolUse surface-2, text-secondary,
    // radius 8, paddingX 8, paddingY 4.
    [Fact]
    public void TheBubblesAreTheStyleFunctionsRules()
    {
        var view = View();
        var frame = DesktopLookPreview.Compose(view, dark: false);

        Assert.Equal(new PreviewBubble("#3B82F6", "#000000", null, 14, 14, 10), frame.User);
        Assert.Equal(new PreviewBubble(view.Light["surface-1"], view.Light["text-primary"], "#3B82F6", 12, 12, 12), frame.Assistant);
        Assert.Equal(new PreviewBubble(view.Light["surface-2"], view.Light["text-secondary"], null, 8, 8, 4), frame.Tool);
    }

    [Fact]
    public void TheDarkBubblesUseTheDarkAnchors()
    {
        var view = View();
        var frame = DesktopLookPreview.Compose(view, dark: true);

        Assert.Equal(view.Dark["surface-0"], frame.Background);
        Assert.Equal(view.Dark["surface-1"], frame.Assistant.Fill);
        Assert.Equal(view.Dark["text-secondary"], frame.Tool.Text);
    }

    [Fact]
    public void StyleOffDrawsTheAppsOwnNeutralBubbles()
    {
        var frame = DesktopLookPreview.Compose(View(layers: new DesktopLookLayers(Style: false)), dark: false);

        Assert.NotEqual("#3B82F6", frame.User.Fill);
        Assert.Null(frame.Assistant.Border);
        Assert.Equal(frame.Background, frame.Assistant.Fill);
        Assert.Equal(14 - 6, frame.User.Radius);

        var dark = DesktopLookPreview.Compose(View(layers: new DesktopLookLayers(Style: false)), dark: true);
        Assert.NotEqual(frame.User.Fill, dark.User.Fill);
    }

    [Fact]
    public void PaletteOffDrawsTheAppsOwnColoursAndKeepsTheRest()
    {
        var view = View(layers: new DesktopLookLayers(Palette: false));
        var light = DesktopLookPreview.Compose(view, dark: false);
        var dark = DesktopLookPreview.Compose(view, dark: true);

        Assert.Equal(DesktopLookPreview.AppLightBackground, light.Background);
        Assert.Equal(DesktopLookPreview.AppDarkBackground, dark.Background);
        Assert.NotEqual(view.Light["surface-1"], light.Assistant.Fill);
        Assert.Equal("#3B82F6", light.User.Fill);
        Assert.NotEmpty(light.Discs);
    }

    [Fact]
    public void AnAnchorThatIsNotAColourFallsBackToo()
    {
        var view = View() with { Light = new Dictionary<string, string> { ["surface-0"] = "zzz" } };

        Assert.Equal(DesktopLookPreview.AppLightBackground, DesktopLookPreview.Compose(view, dark: false).Background);
    }

    [Fact]
    public void TheBadgeShowsTheNameInTheAccentOrNothingWhenOff()
    {
        var frame = DesktopLookPreview.Compose(View(logo: "/tmp/logo.png"), dark: false);

        Assert.Equal(new PreviewBadge("AB", "Acme", "#3B82F6", "/tmp/logo.png"), frame.Badge);
        Assert.Null(DesktopLookPreview.Compose(View(layers: new DesktopLookLayers(Badge: false)), dark: false).Badge);
    }

    // register.tsx: the badge names the profile when the look has no name.
    [Fact]
    public void ABadgeWithNoNameShowsTheProfile() =>
        Assert.Equal("Claude-Acme", DesktopLookPreview.Compose(View(name: ""), dark: false).Badge!.Name);

    // register.tsx's initialsOf: the look's initials, else the name's first
    // letter in capitals, else a question mark.
    [Theory]
    [InlineData("AB", "Acme", "AB")]
    [InlineData("", "acme", "A")]
    [InlineData("  ", "  éclair", "É")]
    [InlineData("", "", "?")]
    public void BadgeInitialsFollowTheModsRule(string initials, string name, string expected) =>
        Assert.Equal(expected, DesktopLookPreview.BadgeInitials(View() with { Initials = initials, Name = name }));

    // `xMidYMid slice`: scale to cover, centre, crop the overflow equally.
    [Fact]
    public void SliceCoversTheBoxAndCentresTheField()
    {
        var (wide, wx, wy) = DesktopLookPreview.Slice(1600, 500);
        Assert.Equal(1.0, wide);
        Assert.Equal(0, wx);
        Assert.Equal(-250, wy);

        var (tall, tx, ty) = DesktopLookPreview.Slice(500, 1000);
        Assert.Equal(1.0, tall);
        Assert.Equal(-550, tx);
        Assert.Equal(0, ty);

        var (_, ex, ey) = DesktopLookPreview.Slice(1600, 1000);
        Assert.Equal((0, 0), (ex, ey));
    }

    [Theory]
    [InlineData("#FFFFFF", "#000000")]
    [InlineData("#000000", "#FFFFFF")]
    [InlineData("#3B82F6", "#000000")]
    [InlineData("#1E3A8A", "#FFFFFF")]
    public void TextOnPicksTheHigherContrast(string background, string expected) =>
        Assert.Equal(expected, DesktopLookPreview.TextOn(background));

    [Theory]
    [InlineData("#3B82F6", true)]
    [InlineData("#3b82f6", true)]
    [InlineData("3B82F6", false)]
    [InlineData("#3B82F", false)]
    [InlineData("#3B82FG", false)]
    public void IsHexIsSixDigitHexWithAHash(string value, bool expected) =>
        Assert.Equal(expected, DesktopLookPreview.IsHex(value));

    // Every string the parser reads falls back to "" for a JSON null, and the
    // look still parses (the writer never writes one; a hand-edited file might).
    [Fact]
    public void ANullStringInTheLookFileReadsAsEmpty()
    {
        const string json = """
            { "profile": null, "name": null, "initials": null, "accent": null, "neutral": true,
              "anchors": { "light": {}, "dark": {} },
              "layers": { "palette": true, "badge": true, "backdrop": true, "style": true, "sound": false } }
            """;

        var view = DesktopLookPreview.Parse(json);

        Assert.NotNull(view);
        Assert.Equal(("", "", "", ""), (view!.Profile, view.Name, view.Initials, view.Accent));
    }
}
