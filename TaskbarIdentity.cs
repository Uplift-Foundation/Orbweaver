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

        // The window's System.AppUserModel.RelaunchIconResource, or null when it
        // has none. What the service wrote there names the icon file the window
        // was last given, which is how a changed colour is told from a steady one
        // even after Orbweaver itself has restarted.
        string? ReadIconResource(long handle);

        // Makes the shell build the window's taskbar button again (ITaskbarList
        // DeleteTab then AddTab), because a button that already exists keeps the
        // icon it first drew and WM_SETICON alone never repaints it (measured,
        // CB-601). The button moves to the end of its group.
        bool RefreshButton(long handle);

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

        // How the relaunch icon property names a file: the path, then ",0".
        internal static string IconResource(string iconPath) => iconPath + ",0";

        // Whether a window that already carries our id is about to be given a
        // different icon file than the one it was last given: only then does its
        // existing button need rebuilding. First sight (no id yet), a steady state
        // and a name-only change all leave it alone.
        internal static bool NeedsButtonRefresh(string? carriedAumid, string? carriedIcon, TaskbarIdentity desired) =>
            desired.IconPath is { } icon
            && string.Equals(carriedAumid, desired.Aumid, StringComparison.Ordinal)
            && carriedIcon is { Length: > 0 }
            && !string.Equals(carriedIcon, IconResource(icon), StringComparison.OrdinalIgnoreCase);

        internal enum Action { Skip, Write, SendIcon }

        // What was last put on a window: the whole identity, and whether its
        // icon actually went on (a refused icon is retried, an accepted one is not
        // re-sent).
        internal sealed record Applied(TaskbarIdentity Identity, bool IconSent);

        // The apply decision. A window that does not read back our id gets the
        // whole identity (first sight, restart and reopen all read empty). One
        // that does is compared with what was last applied to that handle: a
        // changed name, colour (a new icon file), artwork or command writes it
        // again, an icon the shell refused is sent again, and anything else is
        // left alone so a steady state costs one property read per window.
        // With no memory of the handle (Orbweaver restarted under a window that
        // already carries the id) the identity is written again, which is
        // harmless and makes the state ours.
        internal static Action Decide(string? readBackAumid, TaskbarIdentity desired, Applied? last)
        {
            if (!string.Equals(readBackAumid, desired.Aumid, StringComparison.Ordinal)) return Action.Write;
            if (last is null || last.Identity != desired) return Action.Write;
            if (desired.IconPath is not null && !last.IconSent) return Action.SendIcon;
            return Action.Skip;
        }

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

        // Whether Start() may create the thread: only on Windows, only when not
        // switched off, and only once.
        internal static bool ShouldStart(bool isWindows, string? envValue, bool alreadyRunning) =>
            isWindows && !alreadyRunning && EnabledFrom(envValue);

        // "off" or "0" or "false" switch the service off; anything else, and
        // unset, leave it on.
        internal static bool EnabledFrom(string? value) =>
            !(value is { Length: > 0 } && value.Trim().ToLowerInvariant() is "0" or "off" or "false" or "no");
    }

    // One pass over the desktop at a time: find Claude windows whose identity is
    // missing or out of date and fix them. Everything it touches comes through the
    // seams. The only state is what was last applied to each live window handle,
    // dropped the moment the handle stops being a Claude window, so it cannot
    // grow and a recycled handle value starts fresh.
    internal sealed class TaskbarIdentityWatcher
    {
        internal sealed record Result(int Applied, int Failed);

        private readonly Dictionary<long, TaskbarIdentityRules.Applied> _applied = [];

        // Why windows failed on the last tick (exception messages), for the log.
        internal IReadOnlyList<string> LastErrors { get; private set; } = [];

        internal int Tracked => _applied.Count;

        internal Result Tick(ITaskbarShell shell, IProfileLook look, ITaskbarIconStore icons, string aliasPath)
        {
            var applied = 0;
            var failed = 0;

            var dirs = new Dictionary<int, string?>();
            foreach (var instance in shell.Instances()) dirs[instance.Pid] = instance.UserDataDir;

            var pids = dirs.Keys.ToHashSet();
            var live = new HashSet<long>();
            var errors = new List<string>();

            foreach (var window in dirs.Count == 0 ? [] : shell.TopLevelWindows())
            {
                if (!TaskbarIdentityRules.IsClaudeWindow(window, pids)) continue;

                try
                {
                    var userDataDir = dirs[window.Pid];
                    var folder = TaskbarIdentityRules.ProfileFolder(userDataDir);
                    if (folder is null || userDataDir is null) continue;

                    live.Add(window.Handle);

                    var (name, colour) = look.Look(folder);
                    var icon = icons.Ensure(folder, colour, shell.ExecutablePath(window.Pid));
                    var desired = TaskbarIdentityRules.Build(folder, userDataDir, name, icon, aliasPath);
                    _applied.TryGetValue(window.Handle, out var last);

                    var carried = shell.ReadAumid(window.Handle);
                    switch (TaskbarIdentityRules.Decide(carried, desired, last))
                    {
                        case TaskbarIdentityRules.Action.Skip:
                            break;

                        case TaskbarIdentityRules.Action.SendIcon:
                            if (icon is not null && shell.SetIcon(window.Handle, icon))
                            {
                                _applied[window.Handle] = new(desired, true);
                                applied++;
                            }
                            else failed++;
                            break;

                        default:
                            // Read before the write replaces it.
                            var carriedIcon = carried == desired.Aumid ? shell.ReadIconResource(window.Handle) : null;
                            if (!shell.WriteIdentity(window.Handle, desired)) { failed++; break; }
                            var sent = icon is null || shell.SetIcon(window.Handle, icon);
                            if (sent && TaskbarIdentityRules.NeedsButtonRefresh(carried, carriedIcon, desired))
                            {
                                shell.RefreshButton(window.Handle);
                            }

                            _applied[window.Handle] = new(desired, sent);
                            applied++;
                            if (!sent) failed++;
                            break;
                    }
                }
                catch (Exception e)
                {
                    // A window that closed mid-pass, or a profile the look
                    // source cannot name. Next tick tries again.
                    failed++;
                    errors.Add(e.GetType().Name + ": " + e.Message);
                }
            }

            foreach (var gone in _applied.Keys.Where(h => !live.Contains(h)).ToList()) _applied.Remove(gone);

            LastErrors = errors;
            return new Result(applied, failed);
        }
    }

    // What reaches the log, and how often. A tick runs every two seconds, so a
    // persistent failure must be said once, not once per tick: a count that goes
    // from none to some is one line, and each distinct error text is one line
    // (capped, so a changing message cannot fill the file).
    internal sealed class TaskbarIdentityLog(Action<string> sink)
    {
        internal const int MaxDistinctErrors = 20;

        private readonly HashSet<string> _said = new(StringComparer.Ordinal);
        private int _lastFailed;

        internal void Report(TaskbarIdentityWatcher.Result result, IReadOnlyList<string> errors)
        {
            if (result.Failed > 0 && _lastFailed == 0)
            {
                sink($"taskbar identity: {result.Failed} Claude window(s) could not be updated; retrying every tick");
            }

            _lastFailed = result.Failed;

            foreach (var error in errors)
            {
                if (_said.Count < MaxDistinctErrors && _said.Add(error)) sink("taskbar identity: " + error);
            }
        }

        internal void Crashed(Exception e)
        {
            var text = "tick threw " + e.GetType().Name + ": " + e.Message;
            if (_said.Count < MaxDistinctErrors && _said.Add(text)) sink("taskbar identity: " + text);
        }
    }
}
