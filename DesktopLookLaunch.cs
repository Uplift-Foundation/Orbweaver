using System.Diagnostics;

namespace Orbweaver
{
    // How a Claude Desktop that Orbweaver launches comes to wear its profile's
    // look (CB-594, look contract v1 section 4).
    //
    // Two variables on the app: the orbweaver-account-look mod's folder appended
    // to CLAUDE_CODE_PLUGIN_DIRS, so every session the app starts loads the mod,
    // and ORBWEAVER_DESKTOP_LOOK naming the profile's look file, which is the only
    // thing that tells the mod which profile it is in. CB-581 measured both kinds
    // of variable set on the app reaching every session it started, and the same
    // profile relaunched without them loading nothing
    // (docs/claude-desktop-theming-findings.md).
    //
    // Every decision here is a pure function with its inputs as arguments: where
    // the mod is, what the environment becomes, where Windows' execution alias is
    // and the command line it is started with. ClaudeDesktopManager does the
    // launching, and when the mod cannot be found it launches exactly as it did
    // before this existed.
    internal static class DesktopLookLaunch
    {
        public const string ModName = "orbweaver-account-look";
        public const string LookVariable = BrandEnv.Prefix + BrandEnv.DesktopLook;
        public const string PluginDirsVariable = "CLAUDE_CODE_PLUGIN_DIRS";

        // The package's execution alias, the one route into the MSIX app that
        // carries an environment (measured on the Windows PC by CB-581; AUMID
        // activation carries arguments only).
        public const string WindowsAliasName = "claude-desktop.exe";

        // Where the mod ships, in the three layouts the app runs from, first match
        // wins:
        //   <app>.app/Contents/MacOS  ->  ../Resources/mods/<mod>   (macOS bundle)
        //   {app}                     ->  mods\<mod>                (Inno install)
        //   bin/<cfg>/<tfm>[/<rid>]   ->  walk up to the repo's mods/<mod>
        //                                                           (a loose dotnet run)
        // Installed beats the repository walk for the reason HookInstaller.Resolve
        // gives: a stale checkout above an installed app must not be what loads.
        // A folder counts only when it holds the mod's manifest, since a folder
        // without one loads nothing and would set CLAUDE_CODE_PLUGIN_DIRS to a
        // folder that does nothing.
        internal static string? LocateMod(string? baseDirectory = null, Func<string, bool>? fileExists = null)
        {
            baseDirectory ??= AppContext.BaseDirectory;
            fileExists ??= File.Exists;

            bool IsMod(string folder) => fileExists(Path.Combine(folder, ".claude-plugin", "plugin.json"));

            var bundled = Path.GetFullPath(Path.Combine(baseDirectory, "..", "Resources", "mods", ModName));
            if (IsMod(bundled)) return bundled;

            var alongside = Path.GetFullPath(Path.Combine(baseDirectory, "mods", ModName));
            if (IsMod(alongside)) return alongside;

            var dir = new DirectoryInfo(baseDirectory);
            for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "mods", ModName);
                if (IsMod(candidate)) return candidate;
            }

            return null;
        }

        // The variables a launch adds, or none at all when there is no mod to load:
        // without the mod a look file means nothing, and an app launched with a
        // plugin folder that is not there is a change from today for no gain.
        //
        // CLAUDE_CODE_PLUGIN_DIRS keeps whatever the person already has, because
        // the app hands its own environment on to its sessions and a user's own
        // plugin folders must still load. The mod is appended with the platform's
        // path-list separator, and not appended twice if it is already listed.
        internal static IReadOnlyList<KeyValuePair<string, string>> Environment(
            string? modFolder, string lookFile, string? existingPluginDirs, char pathSeparator)
        {
            if (modFolder is not { Length: > 0 }) return Array.Empty<KeyValuePair<string, string>>();

            var existing = existingPluginDirs ?? "";
            var listed = existing.Split(pathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Any(entry => string.Equals(entry.Trim(), modFolder, StringComparison.Ordinal));

            var pluginDirs = listed
                ? existing
                : existing.Trim().Length == 0
                    ? modFolder
                    : existing.TrimEnd(pathSeparator) + pathSeparator + modFolder;

            return new[]
            {
                new KeyValuePair<string, string>(LookVariable, lookFile),
                new KeyValuePair<string, string>(PluginDirsVariable, pluginDirs),
            };
        }

        // The profile id the look contract names files by: the profile's folder
        // name, which is `Claude` for the default profile on both platforms.
        internal static string ProfileId(string directory) =>
            Path.GetFileName(directory.TrimEnd('/', '\\'));

        // What a launch of `directory` carries, read from this machine: the mod
        // beside the running app, the profile's look file under the settings
        // directory, and this process's own CLAUDE_CODE_PLUGIN_DIRS.
        internal static IReadOnlyList<KeyValuePair<string, string>> EnvironmentFor(
            string directory,
            string? modFolder,
            string settingsDirectory,
            string? existingPluginDirs)
        {
            // A folder named "..", or a blank name, has no look file under the
            // contract; such a launch carries nothing and goes ahead as today
            // rather than throwing out of CheckedId.
            var id = ProfileId(directory);
            if (!DesktopLookPaths.IsProfileId(id)) return Array.Empty<KeyValuePair<string, string>>();

            return Environment(
                modFolder,
                DesktopLookPaths.LookFile(settingsDirectory, id),
                existingPluginDirs,
                Path.PathSeparator);
        }

        internal static IReadOnlyList<KeyValuePair<string, string>> EnvironmentFor(string directory) =>
            EnvironmentFor(
                directory,
                LocateMod(),
                OrbweaverSettings.Directory,
                System.Environment.GetEnvironmentVariable(PluginDirsVariable));

        // `%LOCALAPPDATA%\Microsoft\WindowsApps\claude-desktop.exe` when it is
        // there, else null, and the launch falls back to AUMID activation.
        internal static string? WindowsAlias(string? localAppData, Func<string, bool>? fileExists = null)
        {
            if (localAppData is not { Length: > 0 }) return null;
            fileExists ??= File.Exists;

            var alias = Path.Combine(localAppData, "Microsoft", "WindowsApps", WindowsAliasName);
            return fileExists(alias) ? alias : null;
        }

        // The execution alias started directly, with the look's variables added to
        // the environment it inherits. The same arguments LaunchWindows hands the
        // activation manager: none for the default profile, --user-data-dir for a
        // created one. ArgumentList quotes a path with spaces itself.
        internal static ProcessStartInfo WindowsStartInfo(
            string alias, string directory, bool isDefault, IReadOnlyList<KeyValuePair<string, string>> environment)
        {
            var startInfo = new ProcessStartInfo(alias) { UseShellExecute = false };
            if (!isDefault && directory is { Length: > 0 })
            {
                startInfo.ArgumentList.Add("--user-data-dir=" + directory);
            }

            foreach (var (name, value) in environment) startInfo.Environment[name] = value;
            return startInfo;
        }
    }
}
