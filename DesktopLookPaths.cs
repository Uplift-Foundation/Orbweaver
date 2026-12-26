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
        // The rule exists to keep a path inside state/ and a read from
        // throwing, nothing else (CB-598, the lead's final rule), so a folder
        // name the system can hold always passes there. Refused everywhere:
        // empty, `.` and `..`, a control character (NUL included), either
        // separator. Refused on Windows only: `: * ? " < > |` (there "C:x"
        // makes the last Path.Combine argument rooted and drops the folder
        // before it) and a trailing space or dot, which Windows strips, so two
        // ids would name one file. The mod's isProfileId (register.tsx) is the
        // same rule; DesktopLookStateFileTests runs both over one table.
        internal static bool IsProfileId(string profileId) =>
            IsProfileId(profileId, OperatingSystem.IsWindows());

        internal static bool IsProfileId(string profileId, bool windows)
        {
            if (string.IsNullOrEmpty(profileId) || profileId is "." or "..")
            {
                return false;
            }

            foreach (var c in profileId)
            {
                if (char.IsControl(c) || c is '/' or '\\')
                {
                    return false;
                }

                if (windows && c is ':' or '*' or '?' or '"' or '<' or '>' or '|')
                {
                    return false;
                }
            }

            return !windows || profileId[^1] is not (' ' or '.');
        }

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
