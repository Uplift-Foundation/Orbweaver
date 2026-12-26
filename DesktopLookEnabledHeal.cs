using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-597: at every start, re-enable the account-look mod where it is
    // installed and its enabledPlugins entry has gone missing.
    //
    // **Why at start.** The installer that adds and refreshes the mod runs only
    // at install and update. On the mini a refresh once left the default
    // directory's entry missing, which `claude plugin list` shows as disabled,
    // and the likeliest cause is a live session writing its in-memory plugin
    // state back over the file after the installer had finished. No check of
    // the installer's own can see a write that lands after it exits; the next
    // start can.
    //
    // **Why only the enabled check.** It runs the bundled installer with
    // --check-enabled (-CheckEnabled on Windows), which never refreshes: no
    // marketplace call, no file comparison, nothing written by the script
    // itself. A refresh at every start would be the remove-add-install that
    // races a live session in the first place. An explicit false is the
    // person's own `claude plugin disable` and is left off.
    //
    // **Where.** Program.cs runs it beside the keep-alive repair, ahead of the
    // screen-lock wait, so the always-locked mini gets it too; on a pool
    // thread, so a slow claude never holds startup; never throws. Skipped
    // when a data-directory override is set, as the keep-alive repair is,
    // which every suite sets, and when the process is not an installed app
    // (no bundle on macOS, no tools\ beside the exe on Windows). One line per
    // start goes to the log beside the crash log: that it ran and how many
    // directories it enabled, a count and no paths.
    internal static class DesktopLookEnabledHeal
    {
        internal const string MacScript = "install-desktop-look.sh";
        internal const string WindowsScript = "install-desktop-look.ps1";
        internal const string MacArgument = "--check-enabled";
        internal const string WindowsArgument = "-CheckEnabled";

        // The line the scripts print for each directory they enabled.
        internal const string EnabledMarker = "had the mod installed but not enabled; enabled it";

        // Each claude call inside the script is bounded at 30 s; this bounds
        // the whole run across a few directories.
        internal static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(150);

        internal sealed record Command(string File, IReadOnlyList<string> Arguments, string Script);

        // The command for this platform, or null when there is nothing to run
        // from: macOS needs the process inside an .app bundle (the script is in
        // Contents/Resources), Windows needs tools\ beside the exe, where the
        // installer puts it. Path arithmetic only.
        internal static Command? CommandFor(bool onMac, bool onWindows, string? processPath, string systemDirectory)
        {
            if (onMac)
            {
                var keepAliveScript = KeepAliveRepair.BundledScript(processPath);
                if (keepAliveScript is null) return null;
                var script = Path.Combine(Path.GetDirectoryName(keepAliveScript)!, MacScript);
                return new Command("/bin/bash", [script, MacArgument], script);
            }
            if (onWindows && !string.IsNullOrEmpty(processPath) && Path.GetDirectoryName(processPath) is { } exeDir)
            {
                var script = Path.Combine(exeDir, "tools", WindowsScript);
                var powershell = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                return new Command(powershell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, WindowsArgument], script);
            }
            return null;
        }

        // The log line for one finished run: how many directories the output
        // says were enabled, and the exit code only when it was not 0.
        internal static string Summary(int exitCode, string output)
        {
            var healed = output.Split('\n').Count(line => line.Contains(EnabledMarker, StringComparison.Ordinal));
            var line = $"desktop look enabled check ran: {healed} director{(healed == 1 ? "y" : "ies")} enabled";
            return exitCode == 0 ? line : line + $" (script exited {exitCode.ToString(CultureInfo.InvariantCulture)})";
        }

        // Excluded from coverage: the real process path, the real OS and the
        // real pool thread. Every test drives the overload below.
        [ExcludeFromCodeCoverage]
        internal static void StartInBackground() =>
            Start(skip: DataDirMigration.OverrideSet(Environment.GetEnvironmentVariable),
                command: () => CommandFor(OperatingSystem.IsMacOS(), OperatingSystem.IsWindows(), Environment.ProcessPath, Environment.SystemDirectory),
                exists: File.Exists,
                exec: command => Exec(command, RunTimeout),
                background: work => Task.Run(work),
                log: line => DataDirMigration.AppendLog(CrashLog.Directory, line));

        // Every effect injectable. Never throws to the caller: a failure to
        // schedule, a runner that throws and a log that throws all end here.
        internal static void Start(
            bool skip,
            Func<Command?> command,
            Func<string, bool> exists,
            Func<Command, (int ExitCode, string Output)> exec,
            Action<Action> background,
            Action<string> log)
        {
            if (skip) return;
            try
            {
                background(() => RunOnce(command, exists, exec, log));
            }
            catch (Exception error)
            {
                Log(log, $"desktop look enabled check not started: {error.GetType().Name}: {error.Message}");
            }
        }

        private static void RunOnce(
            Func<Command?> command,
            Func<string, bool> exists,
            Func<Command, (int ExitCode, string Output)> exec,
            Action<string> log)
        {
            string line;
            try
            {
                var run = command();
                if (run is null) return;
                if (!exists(run.Script))
                {
                    line = "desktop look enabled check skipped: the installer script is not beside the app";
                }
                else
                {
                    var (exitCode, output) = exec(run);
                    line = Summary(exitCode, output);
                }
            }
            catch (Exception error)
            {
                line = $"desktop look enabled check stopped: {error.GetType().Name}: {error.Message}";
            }
            Log(log, line);
        }

        private static void Log(Action<string> log, string line)
        {
            try { log(line); }
            catch
            {
                // A diagnostic that can break startup is worse than none.
            }
        }

        // Runs the command with no window, bounded, and hands back its exit
        // code and output; a run past the timeout is killed with its tree and
        // reported as exit -1. Excluded from coverage: it starts a real
        // process, which no suite does for this hook; Start's runner is a
        // seam and every test passes a fake.
        [ExcludeFromCodeCoverage]
        internal static (int ExitCode, string Output) Exec(Command command, TimeSpan timeout)
        {
            var start = new ProcessStartInfo(command.File)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);

            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                ProcessTreeKill.Kill(process);
                process.WaitForExit();
                return (-1, stdout.Result + stderr.Result);
            }
            return (process.ExitCode, stdout.Result + stderr.Result);
        }
    }
}
