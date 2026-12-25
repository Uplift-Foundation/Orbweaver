using System.Text.Json.Nodes;
using Avalonia.Media;
using Xunit;

namespace Orbweaver.Tests;

// CB-593: the palette anchors for an account colour, and the two file shapes
// the mod reads. The expected hex values were computed outside this codebase,
// by a JavaScript copy of CSS hsl() (the arithmetic the generator itself uses),
// so these are a check on the C# rather than a copy of what it printed.
public class AccountLookPaletteTests
{
    private static string[] Hexes(IReadOnlyList<(string Role, string Hex)> anchors) => anchors.Select(a => a.Hex).ToArray();

    [Theory]
    [InlineData("#00AF5F", "#ECF3F0,#F3F7F5,#F9FBFA,#18211C,#364A41,#3C5348", "#121715,#18201C,#1D2622,#1F2924,#EAF0ED,#C4D4CD,#ACC3B9")]
    [InlineData("#5B7A94", "#ECF0F3,#F3F5F7,#F9FAFB,#181C21,#36414A,#3C4853", "#121517,#181C20,#1D2226,#1F2429,#EAEDF0,#C4CDD4,#ACB9C3")]
    [InlineData("#D787AF", "#F3ECF0,#F7F3F5,#FBF9FA,#21181C,#4A3640,#533C47", "#171214,#20181C,#261D21,#291F24,#F0EAED,#D4C4CC,#C3ACB8")]
    public void AnchorsCarryTheColoursHueAtTheContractsSteps(string accent, string light, string dark)
    {
        var p = AccountLookPalette.For(Color.Parse(accent));

        Assert.False(p.Neutral);
        Assert.Equal(accent, p.Accent);
        Assert.Equal(light.Split(','), Hexes(p.Light));
        Assert.Equal(dark.Split(','), Hexes(p.Dark));
        Assert.Equal(new[] { "surface-0", "surface-1", "surface-2", "text-primary", "text-secondary", "text-muted" },
            p.Light.Select(a => a.Role));
        Assert.Equal(new[] { "surface-0", "surface-1", "surface-2", "surface-3", "text-primary", "text-secondary", "text-muted" },
            p.Dark.Select(a => a.Role));
    }

    // Every colour a profile can have carries its hue: none is neutral.
    [Fact]
    public void NoColourAProfileCanHaveIsNeutral()
    {
        foreach (var colour in ClaudeDesktopColors.EveryColourAProfileCanGet)
            Assert.False(AccountLookPalette.For(colour).Neutral, colour.ToString());
    }

    [Theory]
    [InlineData("#808080")] // pure grey
    [InlineData("#FFFFFF")] // white
    [InlineData("#F5F2F2")] // near white
    [InlineData("#000000")] // black
    [InlineData("#120F0F")] // near black
    public void AColourWithNoHueWorthCarryingIsNeutralAndItsAnchorsGrey(string accent)
    {
        var p = AccountLookPalette.For(Color.Parse(accent));

        Assert.True(p.Neutral);
        Assert.Equal(accent, p.Accent);
        Assert.Equal("#F0F0F0", p.Light[0].Hex);
        Assert.Equal("#141414", p.Dark[0].Hex);
        Assert.All(p.Light.Concat(p.Dark), a => Assert.True(a.Hex[1..3] == a.Hex[3..5] && a.Hex[3..5] == a.Hex[5..7], a.Hex));
    }

    // The threshold is chroma, max minus min of the channels: 25/255 is under
    // 0.10, 26/255 is over it.
    [Fact]
    public void TheNeutralLineIsAtATenthOfFullChroma()
    {
        Assert.True(AccountLookPalette.For(Color.FromRgb(100, 100, 125)).Neutral);
        Assert.False(AccountLookPalette.For(Color.FromRgb(100, 100, 126)).Neutral);
    }

    [Theory]
    [InlineData("#808080", 0)]
    [InlineData("#FF0000", 0)]
    [InlineData("#00FF00", 120)]
    [InlineData("#0000FF", 240)]
    [InlineData("#FF00FF", 300)] // red is max and green below blue: the wrap past 360
    [InlineData("#FF0080", 329.882)]
    public void HueIsTheCssHue(string colour, double expected)
    {
        Assert.Equal(expected, AccountLookPalette.Hue(Color.Parse(colour)), 3);
    }

    // CSS rounds a channel half up; Math.Round's default (to even) would turn
    // 127.5 into 128 here and 126.5 into 126 elsewhere.
    [Fact]
    public void ChannelsRoundHalfUp()
    {
        Assert.Equal("#808080", AccountLookPalette.FromHsl(0, 0, 50));
        Assert.Equal("#7F7F7F", AccountLookPalette.FromHsl(0, 0, 49.9));
    }

    // ---- the file shapes ----------------------------------------------------

    private static DesktopLookEntry Entry(string id = "Claude-work", string? logo = null, string colour = "teal") =>
        new(id, "/tmp/profiles/" + id,
            new AccountLook("Acme", colour, ClaudeDesktopColors.ByName(colour), "AC", null, null, false),
            logo);

    [Fact]
    public void TheLookFileIsTheContractsShapeInItsOrder()
    {
        var text = DesktopLookFiles.LookJson(Entry(logo: "/tmp/icons/a.png"), new DesktopLookLayers());
        var root = JsonNode.Parse(text)!.AsObject();

        Assert.Equal(new[] { "version", "profile", "name", "initials", "logo", "accent", "neutral", "anchors", "layers" },
            root.Select(p => p.Key));
        Assert.Equal(1, root["version"]!.GetValue<int>());
        Assert.Equal("Claude-work", root["profile"]!.GetValue<string>());
        Assert.Equal("Acme", root["name"]!.GetValue<string>());
        Assert.Equal("AC", root["initials"]!.GetValue<string>());
        Assert.Equal("/tmp/icons/a.png", root["logo"]!.GetValue<string>());
        Assert.Equal("#00AFAF", root["accent"]!.GetValue<string>());
        Assert.False(root["neutral"]!.GetValue<bool>());
        Assert.Equal(6, root["anchors"]!["light"]!.AsObject().Count);
        Assert.Equal(7, root["anchors"]!["dark"]!.AsObject().Count);
        Assert.Equal(new[] { "palette", "badge", "backdrop", "style", "sound" }, root["layers"]!.AsObject().Select(p => p.Key));
        Assert.False(root["layers"]!["sound"]!.GetValue<bool>());
        Assert.True(root["layers"]!["palette"]!.GetValue<bool>());
        Assert.EndsWith("\n", text);
    }

    [Fact]
    public void NoLogoIsWrittenAsNull()
    {
        var root = JsonNode.Parse(DesktopLookFiles.LookJson(Entry(), new DesktopLookLayers(Sound: true)))!.AsObject();

        Assert.True(root.ContainsKey("logo"));
        Assert.Null(root["logo"]);
        Assert.True(root["layers"]!["sound"]!.GetValue<bool>());
    }

    // Palette off is the mod's to act on: the file still carries the anchors,
    // so turning it back on needs no other change.
    [Fact]
    public void PaletteOffStillWritesTheAnchors()
    {
        var root = JsonNode.Parse(DesktopLookFiles.LookJson(Entry(), new DesktopLookLayers(Palette: false)))!;
        Assert.False(root["layers"]!["palette"]!.GetValue<bool>());
        Assert.NotEmpty(root["anchors"]!["light"]!.AsObject());
        Assert.NotEmpty(root["anchors"]!["dark"]!.AsObject());
        Assert.Equal(DesktopLookFiles.LookJson(Entry(), new DesktopLookLayers())
                .Replace("\"palette\": true", "\"palette\": false"),
            DesktopLookFiles.LookJson(Entry(), new DesktopLookLayers(Palette: false)));
    }

    // The entry carries its own profile's switches; an entry with none writes
    // the contract's defaults.
    [Fact]
    public void AnEntryWritesItsOwnLayersOrTheDefaults()
    {
        var own = JsonNode.Parse(DesktopLookFiles.LookJson(Entry() with { Layers = new DesktopLookLayers(Palette: false, Sound: true) }))!["layers"]!;
        Assert.False(own["palette"]!.GetValue<bool>());
        Assert.True(own["sound"]!.GetValue<bool>());

        Assert.Equal(DesktopLookFiles.LookJson(Entry(), new DesktopLookLayers()), DesktopLookFiles.LookJson(Entry()));
    }

    [Fact]
    public void TheIndexListsEachProfileInIdOrderWithItsLookFile()
    {
        var settings = Path.Combine(Path.GetTempPath(), "cb593-index");
        var root = JsonNode.Parse(DesktopLookFiles.IndexJson(settings, new[] { Entry("Claude-zed"), Entry("Claude") }))!.AsObject();

        Assert.Equal(1, root["version"]!.GetValue<int>());
        var profiles = root["profiles"]!.AsArray();
        Assert.Equal(new[] { "Claude", "Claude-zed" }, profiles.Select(p => p!["id"]!.GetValue<string>()));
        Assert.Equal("/tmp/profiles/Claude", profiles[0]!["userData"]!.GetValue<string>());
        Assert.Equal(DesktopLookPaths.LookFile(settings, "Claude"), profiles[0]!["look"]!.GetValue<string>());
        Assert.Equal(new[] { "id", "userData", "look" }, profiles[0]!.AsObject().Select(p => p.Key));
    }
}
