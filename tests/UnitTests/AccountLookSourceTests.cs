using Avalonia.Media;
using Xunit;

namespace Orbweaver.Tests;

// CB-592: the one identity source for a Claude Desktop profile. Resolve is pure,
// so every outcome of its precedence is one case here with no settings behind
// it. Colour and name have separate precedences (the orb had no colour before
// CB-592), so each is walked on its own.
public class AccountLookSourceTests
{
    private const string Folder = "Claude-work";          // derives teal (#00AFAF)
    private const string Key = "account:/tmp/cb592-work";

    private static AccountLook Resolve(
        string? profileColour = null, string? accountKey = null, string? derivedLabel = null,
        AccountOrbOverride? over = null, bool isDefault = false, string fallbackName = "work") =>
        AccountLookSource.Resolve(Folder, isDefault, fallbackName, profileColour, accountKey, derivedLabel, over, twoLetter: true);

    // ---- a profile linked to nothing: exactly what it wore before ---------

    [Fact]
    public void UnlinkedWithNothingChosen_WearsItsFolderColourAndItsOwnName()
    {
        var look = Resolve();

        Assert.Equal("teal", look.ColourName);
        Assert.Equal(Color.Parse("#00AFAF"), look.Colour);
        Assert.Equal("work", look.Name);
        Assert.Equal(OrbGlyph.For("work", twoLetter: true), look.Glyph);
        Assert.Null(look.IconFile);
        Assert.Null(look.AccountKey);
        Assert.False(look.ColourChosen);
    }

    [Fact]
    public void UnlinkedDefaultProfile_WearsTheReservedSlate()
    {
        var look = Resolve(isDefault: true);

        Assert.Equal("slate", look.ColourName);
        Assert.False(look.ColourChosen);
    }

    [Fact]
    public void UnlinkedWithAChosenColour_WearsIt()
    {
        var look = Resolve(profileColour: "RED");

        Assert.Equal("red", look.ColourName);
        Assert.True(look.ColourChosen);
    }

    [Fact]
    public void UnlinkedWithAColourThisVersionDoesNotOffer_FallsBackToItsFolderColour()
    {
        var look = Resolve(profileColour: "vantablack");

        Assert.Equal("teal", look.ColourName);
        Assert.False(look.ColourChosen);
    }

    // An override handed in for an unlinked profile is not its identity: only
    // the link says whose look a profile wears.
    [Fact]
    public void UnlinkedIgnoresAnyAccountOverride()
    {
        var look = Resolve(profileColour: "red", over: new AccountOrbOverride("ZZ", "Zed", null, Color: "blue"));

        Assert.Equal("red", look.ColourName);
        Assert.Equal("work", look.Name);
    }

    // ---- a linked profile: the account's look --------------------------------

    [Fact]
    public void LinkedWithAnAccountColour_WearsItOverItsOwn()
    {
        var look = Resolve(profileColour: "red", accountKey: Key, over: new AccountOrbOverride(null, null, null, Color: "purple"));

        Assert.Equal("purple", look.ColourName);
        Assert.True(look.ColourChosen);
        Assert.Equal(Key, look.AccountKey);
    }

    // One store: once linked, the profile's own colour is not an answer. (The
    // link copies it into the account when the account has none; see
    // AccountLookUiTests. An account whose colour was cleared afterwards falls
    // to the folder colour, never back to the profile's old one.)
    [Fact]
    public void LinkedWithNoAccountColour_WearsTheFolderColourNotItsOwn()
    {
        var look = Resolve(profileColour: "red", accountKey: Key, derivedLabel: "acme");

        Assert.Equal("teal", look.ColourName);
        Assert.False(look.ColourChosen);
    }

    [Fact]
    public void LinkedWithNoColourAnywhere_WearsItsFolderColour()
    {
        var look = Resolve(accountKey: Key, derivedLabel: "acme");

        Assert.Equal("teal", look.ColourName);
        Assert.False(look.ColourChosen);
    }

    [Fact]
    public void LinkedWithAnAccountColourNotOffered_WearsTheFolderColour()
    {
        var look = Resolve(profileColour: "red", accountKey: Key, over: new AccountOrbOverride(null, "Acme", null, Color: "vantablack"));

        Assert.Equal("teal", look.ColourName);
    }

    [Fact]
    public void ALinkedDefaultProfileWithNoAccountColourWearsSlate()
    {
        Assert.Equal("slate", Resolve(accountKey: Key, isDefault: true).ColourName);
    }

    [Fact]
    public void LinkedWithNoOverride_WearsTheOrbsDerivedName()
    {
        var look = Resolve(accountKey: Key, derivedLabel: "acme-work");

        Assert.Equal("acme-work", look.Name);
        Assert.Equal(OrbGlyph.For("acme-work", twoLetter: true), look.Glyph);
        Assert.Null(look.IconFile);
    }

    // Until the account answers a poll there is no derived label; the profile's
    // own name stands in rather than nothing.
    [Fact]
    public void LinkedBeforeTheAccountHasAnswered_KeepsItsOwnName()
    {
        var look = Resolve(accountKey: Key, derivedLabel: null);

        Assert.Equal("work", look.Name);
        Assert.Equal(Key, look.AccountKey);
    }

    [Fact]
    public void LinkedWithAFullOverride_WearsTheOrbsNameLettersAndLogo()
    {
        const string icon = "0123456789ab-0123456789abcdef.png";
        var over = new AccountOrbOverride("AC", "Acme Corp", icon, Color: "orange");

        var look = Resolve(accountKey: Key, derivedLabel: "acme-work", over: over);
        var orb = AccountOrbLooks.Resolve("acme-work", over, twoLetter: true);

        Assert.Equal(orb.DisplayName, look.Name);
        Assert.Equal(orb.Glyph, look.Glyph);
        Assert.Equal(orb.IconFile, look.IconFile);
        Assert.Equal("Acme Corp", look.Name);
        Assert.Equal("AC", look.Glyph);
        Assert.Equal(icon, look.IconFile);
        Assert.Equal("orange", look.ColourName);
    }

    // ---- the colour data the source stands on ---------------------------------

    [Theory]
    [InlineData("green", "green")]
    [InlineData("GREEN", "green")]
    [InlineData("Slate", "slate")]
    [InlineData("chartreuse", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Canonical_IsTheStoredSpellingOrNothing(string? given, string? expected)
    {
        Assert.Equal(expected, ClaudeDesktopColors.Canonical(given));
    }

    // The palette is no longer a copy: each named colour is the orb palette's
    // own value under the same name.
    [Fact]
    public void EveryPaletteColourIsTheOrbPalettesOwn()
    {
        foreach (var name in ClaudeDesktopColors.Names.Where(n => n != "slate"))
            Assert.Equal(OrbWindow.AgentColors[name], ClaudeDesktopColors.ByName(name));
    }

    [Fact]
    public void DerivedName_IsSlateForDefaultAndFixedByFolderOtherwise()
    {
        Assert.Equal("slate", ClaudeDesktopColors.DerivedName("anything", isDefault: true));
        Assert.Equal("teal", ClaudeDesktopColors.DerivedName("Claude-work", isDefault: false));
        Assert.Equal("yellow", ClaudeDesktopColors.DerivedName("Claude-personal", isDefault: false));
    }

    [Theory]
    [InlineData("Claude", "Default")]
    [InlineData("Claude-work", "work")]
    [InlineData("Odd", "Odd")]
    public void FolderDisplayName_NeverSlicesAShortName(string folder, string expected)
    {
        Assert.Equal(expected, AccountLooks.FolderDisplayName(folder));
    }

    // ---- the override's colour field --------------------------------------------

    [Fact]
    public void AnOverrideColourIsStoredByItsCanonicalName()
    {
        Assert.Equal("blue", new AccountOrbOverride(null, null, null, Color: "Blue").Normalise().Color);
        Assert.Null(new AccountOrbOverride(null, null, null, Color: "chartreuse").Normalise().Color);
    }

    [Fact]
    public void AColourAloneIsAnOverride()
    {
        Assert.False(new AccountOrbOverride(null, null, null, Color: "red").IsEmpty);
        Assert.True(new AccountOrbOverride(null, null, null, Color: "nope").IsEmpty);
    }

    [Fact]
    public void AColourChangeIsALookChange()
    {
        Assert.False(AccountOrbOverride.SameLook(
            new AccountOrbOverride("AC", null, null, Color: "red"),
            new AccountOrbOverride("AC", null, null, Color: "blue")));
        Assert.True(AccountOrbOverride.SameLook(
            new AccountOrbOverride("AC", null, null, Color: "red"),
            new AccountOrbOverride("AC", null, null, Color: "RED")));
    }

    // ---- the live labels ----------------------------------------------------

    [Fact]
    public void PublishedLabelsAreFoundByPositionKey()
    {
        var reading = new AccountUsage("/tmp/cb592-labels", "acme-labels", true, "team", null, null, null, DateTimeOffset.UnixEpoch);
        AccountOrbs.PublishLabels(new[] { reading });

        Assert.Equal("acme-labels", AccountOrbs.LabelFor(AccountOrbs.PositionKey("/tmp/cb592-labels")));
        Assert.Null(AccountOrbs.LabelFor("account:/tmp/never-polled"));

        AccountOrbs.PublishLabels(Array.Empty<AccountUsage>());
    }

    // ---- the orb's rim -------------------------------------------------------

    [Fact]
    public void TheOrbsRimIsTheAccountColourAndAbsentWithoutOne()
    {
        Assert.Equal("#875FD7", AccountOrbLooks.Resolve("acme", new AccountOrbOverride(null, null, null, Color: "purple"), true).RimHex);
        Assert.Null(AccountOrbLooks.Resolve("acme", new AccountOrbOverride("AC", null, null), true).RimHex);
        Assert.Null(AccountOrbLooks.Resolve("acme", null, true).RimHex);
    }

    [Fact]
    public void HashHexIsUppercaseWithAHash()
    {
        Assert.Equal("#00AFAF", ClaudeDesktopColors.HashHexOf("teal"));
        Assert.Equal("#5B7A94", ClaudeDesktopColors.HashHexOf("slate"));
    }

    // ---- the Dock clone at launch ------------------------------------------------

    [Theory]
    [InlineData(true, false, false, true)]  // a created profile always runs from its clone
    [InlineData(true, true, false, false)]  // Default with no chosen colour runs the installed app
    [InlineData(true, true, true, true)]    // Default with a chosen colour (its own or its account's)
    [InlineData(false, false, true, false)] // tinting switched off: never a clone
    public void WantsCloneFollowsTheTintSwitchAndAChosenColour(bool tint, bool isDefault, bool chosen, bool expected)
    {
        Assert.Equal(expected, ClaudeDesktopManager.WantsClone(tint, isDefault, chosen));
    }
}
