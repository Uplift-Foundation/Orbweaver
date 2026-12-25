using Avalonia.Media;

namespace Orbweaver
{
    // One top-level window as the taskbar sees it. Handles are longs so the
    // pure rules below never touch IntPtr.
    internal sealed record TaskbarWindow(long Handle, int Pid, string ClassName, bool Visible);

    // What to write on one Claude Desktop window so Windows gives its profile a
    // taskbar button of its own: a distinct AppUserModelID, the profile's name,
    // and (when the tinted icon could be made) its icon. IconPath is null when
    // the package's artwork could not be found; the id and name are still
    // worth writing then, and the button keeps Claude's own icon.
    internal sealed record TaskbarIdentity(
        string Aumid, string DisplayName, string? IconPath, string RelaunchCommand);

    // What a profile looks like: the name and colour every other surface uses.
    internal interface IProfileLook
    {
        (string DisplayName, Color Colour) Look(string profileFolder);
    }

    // Makes (or finds) the tinted .ico for a profile.
    internal interface ITaskbarIconStore
    {
        string? Ensure(string profileFolder, Color colour, string? claudeExecutablePath);
    }

    // Everything the service needs from the shell, so the decisions are testable
    // with no desktop behind them. The real implementation is
    // WindowsTaskbarShell; tests use a fake.
    internal interface ITaskbarShell
    {
        // Claude Desktop's main processes (packaged install, no --type=), with
        // the --user-data-dir each was started on, or null for the default.
        IReadOnlyList<ClaudeInstance> Instances();

        IReadOnlyList<TaskbarWindow> TopLevelWindows();

        string? ExecutablePath(int pid);

        // The window's AppUserModel.ID, or null when it has none.
        string? ReadAumid(long handle);

        // The id, relaunch command, relaunch display name and (if present)
        // relaunch icon, in one property-store commit.
        bool WriteIdentity(long handle, TaskbarIdentity identity);

        // WM_SETICON, big and small, from an .ico file.
        bool SetIcon(long handle, string iconPath);
    }

    // The decisions, kept pure. Measured on a Windows PC (CB-601): the shell
    // accepts these writes from another process on a packaged app's window, the
    // button splits per id, and a relaunched window starts empty, so the rule
    // for "does this window need applying" is just "does it read back with the
    // id we want".
    internal static class TaskbarIdentityRules
    {
        internal const string WindowClass = "Chrome_WidgetWin_1";
        internal const string AumidPrefix = "Orbweaver.Claude.";
        internal const string DefaultFolder = "Claude";

        // A visible Chromium top-level window owned by one of Claude Desktop's
        // main processes. Helper and tray windows are either invisible or have
        // another class.
        internal static bool IsClaudeWindow(TaskbarWindow window, IReadOnlySet<int> mainPids) =>
            window.Visible
            && string.Equals(window.ClassName, WindowClass, StringComparison.Ordinal)
            && mainPids.Contains(window.Pid);

        // The profile folder name (last segment of --user-data-dir), or null for
        // the default profile: no flag at all, or the flag pointing at the
        // default folder. The default is left on the package's own button so a
        // pin the user already has keeps working.
        internal static string? ProfileFolder(string? userDataDir)
        {
            if (string.IsNullOrWhiteSpace(userDataDir)) return null;

            var trimmed = userDataDir.TrimEnd('\\', '/');
            var cut = trimmed.LastIndexOfAny(['\\', '/']);
            var folder = cut < 0 ? trimmed : trimmed[(cut + 1)..];

            if (folder.Length == 0 || string.Equals(folder, DefaultFolder, StringComparison.OrdinalIgnoreCase)) return null;
            return folder;
        }

        // AppUserModelIDs are limited to 128 characters and conventionally have
        // no spaces, so anything unusual in a folder name becomes an underscore.
        internal static string Aumid(string profileFolder)
        {
            var chars = profileFolder.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_').ToArray();
            var id = AumidPrefix + new string(chars);
            return id.Length > 128 ? id[..128] : id;
        }

        internal static string RelaunchCommand(string aliasPath, string userDataDir) =>
            $"\"{aliasPath}\" --user-data-dir=\"{userDataDir}\"";

        internal static TaskbarIdentity Build(
            string profileFolder, string userDataDir, string displayName, string? iconPath, string aliasPath) =>
            new(Aumid(profileFolder), $"Claude ({displayName})", iconPath, RelaunchCommand(aliasPath, userDataDir));

        // Apply when the window does not already read back with our id. A new
        // window handle (first sight, restart, window reopened) reads empty, so
        // that one test covers all three cases; no state is kept between ticks.
        internal static bool NeedsApply(string? readBackAumid, string wantedAumid) =>
            !string.Equals(readBackAumid, wantedAumid, StringComparison.Ordinal);

        // The package's own artwork sits next to its app folder:
        // <package>\app\claude.exe and <package>\assets\Square44x44Logo.*.
        internal static string? AssetsDirectory(string? claudeExecutablePath)
        {
            if (string.IsNullOrEmpty(claudeExecutablePath)) return null;

            var trimmed = claudeExecutablePath.TrimEnd('\\', '/');
            var file = trimmed.LastIndexOfAny(['\\', '/']);
            if (file <= 0) return null;
            var app = trimmed[..file].TrimEnd('\\', '/');
            var parent = app.LastIndexOfAny(['\\', '/']);
            if (parent <= 0) return null;
            return app[..parent] + trimmed[file] + "assets";
        }

        // "off" or "0" or "false" switch the service off; anything else, and
        // unset, leave it on.
        internal static bool EnabledFrom(string? value) =>
            !(value is { Length: > 0 } && value.Trim().ToLowerInvariant() is "0" or "off" or "false" or "no");
    }

    // One pass over the desktop: find Claude windows that need an identity and
    // give them one. Everything it touches comes through the seams.
    internal static class TaskbarIdentityWatcher
    {
        internal sealed record Result(int Applied, int Failed);

        internal static Result Tick(
            ITaskbarShell shell, IProfileLook look, ITaskbarIconStore icons, string aliasPath)
        {
            var applied = 0;
            var failed = 0;

            var dirs = new Dictionary<int, string?>();
            foreach (var instance in shell.Instances()) dirs[instance.Pid] = instance.UserDataDir;
            if (dirs.Count == 0) return new Result(0, 0);

            var pids = dirs.Keys.ToHashSet();

            foreach (var window in shell.TopLevelWindows())
            {
                if (!TaskbarIdentityRules.IsClaudeWindow(window, pids)) continue;

                try
                {
                    var userDataDir = dirs[window.Pid];
                    var folder = TaskbarIdentityRules.ProfileFolder(userDataDir);
                    if (folder is null || userDataDir is null) continue;

                    var wanted = TaskbarIdentityRules.Aumid(folder);
                    if (!TaskbarIdentityRules.NeedsApply(shell.ReadAumid(window.Handle), wanted)) continue;

                    var (name, colour) = look.Look(folder);
                    var icon = icons.Ensure(folder, colour, shell.ExecutablePath(window.Pid));
                    var identity = TaskbarIdentityRules.Build(folder, userDataDir, name, icon, aliasPath);

                    if (!shell.WriteIdentity(window.Handle, identity)) { failed++; continue; }
                    if (icon is not null) shell.SetIcon(window.Handle, icon);
                    applied++;
                }
                catch
                {
                    // A window that closed mid-pass, or a profile the look
                    // source cannot name. Next tick tries again.
                    failed++;
                }
            }

            return new Result(applied, failed);
        }
    }
}
