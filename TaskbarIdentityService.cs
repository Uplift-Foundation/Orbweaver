using Avalonia.Media;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;

namespace Orbweaver
{
    // The two real inputs the watcher takes from the rest of the app: a
    // profile's name and colour. Today they come from the same place every
    // other surface reads them (settings, else derived from the folder name).
    internal sealed class SettingsProfileLook : IProfileLook
    {
        public (string DisplayName, Color Colour) Look(string profileFolder)
        {
            var chosen = OrbweaverSettings.For(profileFolder).Name;
            return (NameFor(profileFolder, chosen), ClaudeDesktopColors.For(profileFolder, isDefault: false));
        }

        // The chosen name, else the folder without its "Claude-" prefix, else the
        // folder itself. DisplayNameFor cuts the prefix without checking it is
        // there, so a profile at any other path (a hand-made --user-data-dir)
        // threw on every tick and never got an identity (measured on a PC, CB-601).
        internal static string NameFor(string profileFolder, string? chosen)
        {
            if (chosen is { Length: > 0 }) return chosen;

            const string prefix = "Claude-";
            return profileFolder.StartsWith(prefix, StringComparison.Ordinal) && profileFolder.Length > prefix.Length
                ? ClaudeDesktopManager.DisplayNameFor(profileFolder)
                : profileFolder;
        }
    }

    // CB-601: on Windows, every Claude Desktop profile shares one taskbar
    // button and one icon, because they are one packaged app. A window can be
    // given its own AppUserModelID from outside (measured, see
    // docs/windows-taskbar-identity-findings.md), which splits the button; this
    // keeps doing that for every Claude window it sees, since a restarted or
    // reopened window starts without it.
    //
    // Excluded from coverage: a thread, a sleep and the real shell. What it
    // decides is TaskbarIdentityWatcher.Tick; what it reaches is
    // WindowsTaskbarShell.
    [ExcludeFromCodeCoverage]
    internal static class TaskbarIdentityService
    {
        private const int IntervalMs = 2_000;
        private static Thread? _thread;

        public static void Start()
        {
            if (!TaskbarIdentityRules.ShouldStart(
                    OperatingSystem.IsWindows(), BrandEnv.Get(BrandEnv.TaskbarIdentity), _thread is not null)) return;

            _thread = new Thread(Run) { IsBackground = true, Name = "taskbar-identity" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        [SupportedOSPlatform("windows")]
        private static void Run()
        {
            var shell = new WindowsTaskbarShell();
            var look = new SettingsProfileLook();
            var icons = new TaskbarIconStore(
                Path.Combine(OrbweaverSettings.Directory, "taskbar-icons"),
                ClaudeDesktopBundles.WriteTinted);
            var alias = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "claude-desktop.exe");

            var watcher = new TaskbarIdentityWatcher();
            var log = new TaskbarIdentityLog(DiagnosticsLog.Write);

            while (true)
            {
                try { log.Report(watcher.Tick(shell, look, icons, alias), watcher.LastErrors); }
                catch (Exception e) { log.Crashed(e); }   // never into the UI thread, never out of this one

                Thread.Sleep(IntervalMs);
            }
        }
    }
}
