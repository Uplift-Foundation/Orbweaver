namespace Orbweaver
{
    // Where the per-profile Claude Desktop look lives (CB-580, look contract v1).
    //
    // Everything sits in one `desktop-look` folder under Orbweaver's settings
    // directory, the one ORBWEAVER_SETTINGS_DIR overrides, so a test or a second
    // instance pointed at a scratch settings directory gets scratch looks too and
    // never touches a real profile's. Inside it: `<id>.json`, the look file
    // Orbweaver writes for a profile, and `state/<id>.json`, the state file the
    // orbweaver-account-look mod writes back from inside that profile's sessions.
    // `id` is the profile's folder name, `Claude` for the default profile.
    //
    // Pure on purpose: the paths are the seam between this process and a mod
    // running in someone else's process, and a wrong one fails silently on both
    // sides (the mod finds no file and does nothing, Orbweaver waits for a state
    // file that is being written somewhere else). The settings directory is an
    // argument so the rule is tested without one; the overloads without it read
    // the real one.
    internal static class DesktopLookPaths
    {
        public const string DirectoryName = "desktop-look";
        public const string StateDirectoryName = "state";

        public static string Directory(string settingsDirectory) =>
            Path.Combine(settingsDirectory, DirectoryName);

        public static string Directory() => Directory(OrbweaverSettings.Directory);

        public static string LookFile(string settingsDirectory, string profileId) =>
            Path.Combine(Directory(settingsDirectory), CheckedId(profileId) + ".json");

        public static string LookFile(string profileId) => LookFile(OrbweaverSettings.Directory, profileId);

        public static string StateFile(string settingsDirectory, string profileId) =>
            Path.Combine(Directory(settingsDirectory), StateDirectoryName, CheckedId(profileId) + ".json");

        public static string StateFile(string profileId) => StateFile(OrbweaverSettings.Directory, profileId);

        // Whether `profileId` is a plain folder name CheckedId accepts; a caller
        // that must not throw (a launch, the state reader) asks this first.
        //
        // An allow-list, not a deny-list (CB-598). In ASCII: letters, digits,
        // the space and the punctuation a folder name holds on both macOS and
        // Windows. Outside ASCII: letters, marks, numbers, symbols (an emoji,
        // with its joiner and variation selector), punctuation (a curly
        // apostrophe as macOS smart punctuation types it, quotes, an ellipsis,
        // a middle dot) and space separators (a no-break space). Refused: the
        // two separators, `:` (on Windows "C:x" makes the last Path.Combine
        // argument rooted and drops the folder before it), `* ? " < > |`, NUL
        // and every other control character, line and paragraph separators,
        // other format characters, private-use and unassigned code points, and
        // a lone surrogate. A profile is a Claude-<name> folder whose name the
        // person chose, so anything such a name can hold must pass.
        internal static bool IsProfileId(string profileId)
        {
            if (string.IsNullOrWhiteSpace(profileId) || profileId is "." or "..")
            {
                return false;
            }

            for (var i = 0; i < profileId.Length;)
            {
                // A lone surrogate is refused, not read as U+FFFD.
                if (System.Text.Rune.DecodeFromUtf16(profileId.AsSpan(i), out var rune, out var used) != System.Buffers.OperationStatus.Done
                    || !AllowedInId(rune))
                {
                    return false;
                }

                i += used;
            }

            return true;
        }

        private const string AllowedPunctuation = " -_.,'()[]{}&+!@#$%^=~;";

        private static bool AllowedInId(System.Text.Rune rune)
        {
            if (rune.IsAscii)
            {
                var c = (char)rune.Value;
                return char.IsAsciiLetterOrDigit(c) || AllowedPunctuation.Contains(c);
            }

            if (rune.Value is 0x200D or 0xFE0F)
            {
                return true;
            }

            return System.Text.Rune.GetUnicodeCategory(rune) switch
            {
                System.Globalization.UnicodeCategory.UppercaseLetter
                    or System.Globalization.UnicodeCategory.LowercaseLetter
                    or System.Globalization.UnicodeCategory.TitlecaseLetter
                    or System.Globalization.UnicodeCategory.ModifierLetter
                    or System.Globalization.UnicodeCategory.OtherLetter
                    or System.Globalization.UnicodeCategory.NonSpacingMark
                    or System.Globalization.UnicodeCategory.SpacingCombiningMark
                    or System.Globalization.UnicodeCategory.EnclosingMark
                    or System.Globalization.UnicodeCategory.DecimalDigitNumber
                    or System.Globalization.UnicodeCategory.LetterNumber
                    or System.Globalization.UnicodeCategory.OtherNumber
                    or System.Globalization.UnicodeCategory.MathSymbol
                    or System.Globalization.UnicodeCategory.CurrencySymbol
                    or System.Globalization.UnicodeCategory.ModifierSymbol
                    or System.Globalization.UnicodeCategory.OtherSymbol
                    or System.Globalization.UnicodeCategory.DashPunctuation
                    or System.Globalization.UnicodeCategory.ConnectorPunctuation
                    or System.Globalization.UnicodeCategory.OpenPunctuation
                    or System.Globalization.UnicodeCategory.ClosePunctuation
                    or System.Globalization.UnicodeCategory.InitialQuotePunctuation
                    or System.Globalization.UnicodeCategory.FinalQuotePunctuation
                    or System.Globalization.UnicodeCategory.OtherPunctuation
                    or System.Globalization.UnicodeCategory.SpaceSeparator => true,
                _ => false,
            };
        }

        // A profile id is a folder name, never a path. One holding a separator or
        // naming a parent would put a look file, or a mod's state file, outside
        // this folder, and the mod writes wherever the look file's path says.
        internal static string CheckedId(string profileId)
        {
            if (!IsProfileId(profileId))
            {
                throw new ArgumentException($"not a profile folder name: \"{profileId}\"", nameof(profileId));
            }

            return profileId;
        }
    }
}
