using Avalonia.Media;

namespace Orbweaver
{
    // CB-592: everything a Claude Desktop profile wears to say whose it is: the
    // name, the colour, the letters and the logo. AccountKey is the usage
    // account it is linked to (a position key, as AccountOrbs.PositionKey
    // spells it), or null for a profile linked to none. ColourChosen says
    // whether somebody picked the colour, as against it being derived, which
    // is what decides whether the Default profile needs a tinted clone at all.
    internal sealed record AccountLook(
        string Name, string ColourName, Color Colour, string Glyph, string? IconFile,
        string? AccountKey, bool ColourChosen);

    // The one identity source for a profile, pure: no window, no settings read,
    // no disk. AccountLooks below gathers its inputs.
    //
    // A profile linked to a usage account wears what that account's orb wears
    // (AccountOrbLooks.Resolve, the CB-287 precedence), so a rename or a new
    // logo made in the orb's editor reaches the tray, the Dock and the overlay
    // with nothing else to keep in step. A profile linked to nothing wears
    // exactly what it wore before CB-592.
    //
    // One store: a linked profile's colour is the account's. Linking a profile
    // to an account that has no colour copies the profile's colour into the
    // account at that moment (SettingsWindow.ApplyProfileAccount), so linking
    // changes nothing on screen and the orb gains that colour as its rim. An
    // account whose colour was later cleared falls back to the folder-derived
    // colour, never to the profile's old one: two answers for one question is
    // what the link exists to end. An unlinked profile is exactly what it was
    // before CB-592, so an existing profile keeps its colour with no action.
    internal static class AccountLookSource
    {
        internal static AccountLook Resolve(
            string folder, bool isDefault, string fallbackName, string? profileColour,
            string? accountKey, string? derivedLabel, AccountOrbOverride? over, bool twoLetter)
        {
            var linked = accountKey is { Length: > 0 };
            var chosen = linked
                ? ClaudeDesktopColors.Canonical(over?.Normalise().Color)
                : ClaudeDesktopColors.Canonical(profileColour);
            var colourName = chosen ?? ClaudeDesktopColors.DerivedName(folder, isDefault);
            var colour = ClaudeDesktopColors.ByName(colourName);

            if (!linked)
            {
                return new AccountLook(
                    fallbackName, colourName, colour, OrbGlyph.For(fallbackName, twoLetter), null, null, chosen is not null);
            }

            // Until the account has answered a poll there is no derived label,
            // and the profile's own name stands in for it.
            var orb = AccountOrbLooks.Resolve(derivedLabel ?? fallbackName, over, twoLetter);
            return new AccountLook(orb.DisplayName, colourName, colour, orb.Glyph, orb.IconFile, accountKey, chosen is not null);
        }
    }

    // The impure half: reads the settings and the live labels AccountLookSource
    // needs, and nothing else.
    internal static class AccountLooks
    {
        private const string DefaultProfileFolder = "Claude";

        internal static AccountLook ForProfile(string folder, bool isDefault, string? fallbackName = null)
        {
            var settings = OrbweaverSettings.For(folder);
            var key = settings.Account;
            var linked = key is { Length: > 0 };
            return AccountLookSource.Resolve(
                folder, isDefault,
                fallbackName ?? (settings.Name is { Length: > 0 } chosen ? chosen : FolderDisplayName(folder)),
                settings.Color,
                key,
                linked ? AccountOrbs.LabelFor(key!) : null,
                linked ? OrbweaverSettings.AccountOrbOverrideFor(key!) : null,
                OrbweaverSettings.TwoLetterGlyphs);
        }

        // ClaudeDesktopManager.DisplayNameFor, made safe for a folder name that
        // is neither "Claude" nor "Claude-…" (it slices off the prefix blind).
        internal static string FolderDisplayName(string folder) =>
            folder == DefaultProfileFolder || folder.StartsWith("Claude-", StringComparison.Ordinal)
                ? ClaudeDesktopManager.DisplayNameFor(folder)
                : folder;

        // The profiles linked to one usage account, for repainting them when
        // that account's look changes.
        internal static IReadOnlyList<string> FoldersLinkedTo(string positionKey) =>
            OrbweaverSettings.ProfileFolders()
                .Where(folder => OrbweaverSettings.For(folder).Account == positionKey)
                .ToList();
    }
}
