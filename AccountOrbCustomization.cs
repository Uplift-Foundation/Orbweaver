using System;

namespace Orbweaver
{
    // CB-287: the one write path for usage-orb overrides. The orb's right-click
    // editor and the Settings rows both call this and nothing else, so they
    // cannot disagree about clipping, trimming or what "clear" means, and
    // Changed is raised from one place.
    internal static class AccountOrbCustomization
    {
        // Static and shared by the whole process: a test that subscribes must
        // unsubscribe. Argument is the position key that was written.
        internal static event Action<string>? Changed;

        // What stamps an override's UpdatedAt (CB-340). A seam so a test can pin
        // the second a write happened without sleeping.
        internal static Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

        internal static AccountOrbOverride? Current(string positionKey) =>
            string.IsNullOrEmpty(positionKey) ? null : OrbweaverSettings.AccountOrbOverrideFor(positionKey);

        // Stored clipped to what the setting allows (two graphemes, always — the
        // two-letter *display* setting is applied at draw time so flipping it
        // does not lose what was typed). Blank clears.
        internal static void SetInitials(string positionKey, string? initials)
        {
            var clipped = OrbGlyph.Clip(initials, twoLetter: true);
            Write(positionKey, o => o with { Initials = clipped.Length == 0 ? null : clipped });
        }

        internal static void SetName(string positionKey, string? name) =>
            Write(positionKey, o => o with { Name = name });

        // CB-592: a palette name, or blank to clear. Normalise drops a name
        // that is not one of ours.
        internal static void SetColour(string positionKey, string? colourName) =>
            Write(positionKey, o => o with { Color = colourName });

        // Import the new file, point settings at it, and only then delete the
        // old one — so a failure at any step leaves the previous icon working.
        // A failed import changes nothing: no file, no setting, no event.
        internal static IconImport SetIcon(string positionKey, string sourcePath)
        {
            if (string.IsNullOrEmpty(positionKey)) return new(null, IconImportError.Unreadable);

            var dir = AccountOrbIcons.IconsDirectory;
            var imported = AccountOrbIcons.Import(sourcePath, positionKey, dir);
            if (imported.FileName is null) return imported;

            var old = Current(positionKey)?.IconFile;
            Write(positionKey, o => o with { IconFile = imported.FileName });
            if (old != imported.FileName) AccountOrbIcons.Delete(dir, old);
            return imported;
        }

        internal static void RemoveIcon(string positionKey)
        {
            var old = Current(positionKey)?.IconFile;
            Write(positionKey, o => o with { IconFile = null });
            AccountOrbIcons.Delete(AccountOrbIcons.IconsDirectory, old);
        }

        internal static void Reset(string positionKey)
        {
            if (string.IsNullOrEmpty(positionKey)) return;
            var old = Current(positionKey)?.IconFile;
            OrbweaverSettings.SetAccountOrbOverride(positionKey, null);
            AccountOrbIcons.Delete(AccountOrbIcons.IconsDirectory, old);
            Changed?.Invoke(positionKey);
        }

        internal static AccountOrbLook Preview(AccountOrbIdentity account) =>
            AccountOrbLooks.Resolve(
                account.DerivedLabel, Current(account.PositionKey), OrbweaverSettings.TwoLetterGlyphs);

        private static void Write(string positionKey, Func<AccountOrbOverride, AccountOrbOverride> edit)
        {
            if (string.IsNullOrEmpty(positionKey)) return;
            var current = Current(positionKey);
            var next = edit(current ?? new AccountOrbOverride(null, null, null));
            // Stamped only when the look actually changed, and not for a write
            // that empties the override (which removes it: a PC with no override
            // reports none, so another PC's older one stands).
            if (!AccountOrbOverride.SameLook(current, next))
                next = next with { UpdatedAt = Clock().ToUnixTimeSeconds() };
            OrbweaverSettings.SetAccountOrbOverride(positionKey, next);
            Changed?.Invoke(positionKey);
        }
    }

    internal enum IconImportError { Unreadable, Empty, TooLarge, NotAnImage, UnsupportedFormat, SvgReferencesExternalContent, ImageDimensionsTooLarge }

    internal sealed record IconImport(string? FileName, IconImportError? Error);
}
