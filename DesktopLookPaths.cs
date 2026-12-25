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
        // that must not throw (a launch) asks this first.
        internal static bool IsProfileId(string profileId) =>
            !string.IsNullOrWhiteSpace(profileId)
            && profileId is not ("." or "..")
            && profileId.IndexOfAny(new[] { '/', '\\' }) < 0;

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
