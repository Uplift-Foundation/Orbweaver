using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Orbweaver
{
    // The "open a terminal window and run this in it" mechanism, extracted out
    // of AgentTeamViewer so a second feature that needs it — CB-168's "start a
    // new chat" — does not grow its own copy.
    //
    // AgentTeamViewer needed this to attach an existing session to a terminal;
    // this file is the same four operations with no session-attach vocabulary
    // baked in, so a caller that only wants "run this command, in this
    // directory, in a terminal" doesn't have to go through `claude attach`.
    // AgentTeamViewer itself is repointed at these methods with no behaviour
    // change — see the comment on each one for what moved and why it is safe.
    //
    // Everything here shells out to `ps`, `osascript`, tmux or `wt.exe`/
    // `cmd.exe`, so it is excluded from coverage the same way AgentTeamViewer
    // was: as a class, because a field initializer belongs to the type
    // initializer rather than any method and is reported unhit whenever
    // nothing touches the class at all.
    [ExcludeFromCodeCoverage]
    internal static class TerminalLauncher
    {
        // Whichever terminal is already running, so a new window opens where
        // the user's other terminals are rather than waking a second app.
        // Ordered by specificity: Terminal.app is last because it's the
        // fallback that always exists, not a preference.
        //
        // Moved verbatim from AgentTeamViewer.TerminalApp, which is now a
        // one-line forwarder — the candidate list and the `ps` scan are
        // unchanged, so every caller sees the same terminal it saw before.
        [ExcludeFromCodeCoverage]
        public static string TerminalApp()
        {
            string[] candidates =
            {
                "/Applications/iTerm.app",
                "/Applications/Ghostty.app",
                "/Applications/WezTerm.app"
            };

            if (TryRun("/bin/ps", out var listing, "-eo", "args="))
            {
                foreach (var candidate in candidates)
                {
                    if (listing.Contains(candidate, StringComparison.Ordinal)
                        && System.IO.Directory.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return "/System/Applications/Utilities/Terminal.app";
        }

        // Runs `command` in a brand-new window of `app`, on the directory
        // `cwd` names.
        //
        // Moved verbatim from AgentTeamViewer.LaunchInTerminal — see CB-80 in
        // that file's history for why this goes through
        // TerminalScripts.RunScriptFor's AppleScript "run this" verb for
        // iTerm2 and Terminal.app rather than `open -a <app> <script file>`,
        // and a GUID-named script file for the two terminals with no
        // comparable scripting surface.
        [ExcludeFromCodeCoverage]
        public static bool LaunchInTerminal(string app, string? cwd, string command)
        {
            if (TerminalScripts.RunScriptFor(app, cwd, command) is { } appleScript)
            {
                return TryRun("/usr/bin/osascript", out _, "-e", appleScript);
            }

            try
            {
                System.IO.Directory.CreateDirectory(OrbweaverSettings.Directory);
                var script = Path.Combine(OrbweaverSettings.Directory, Guid.NewGuid() + ".sh");

                File.WriteAllText(script,
                    "#!/bin/sh\n" + TerminalScripts.ShellCommandLine(cwd, command) + "\n");
                File.SetUnixFileMode(script,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                psi.ArgumentList.Add("-a");
                psi.ArgumentList.Add(app);
                psi.ArgumentList.Add(script);
                Process.Start(psi);

                return true;
            }
            catch
            {
                // Same contract as everything else on this path: failing to
                // open a window is a click that did nothing, never a crash.
                return false;
            }
        }

        // Runs the attach beside the user in tmux — split into the window their
        // most recent client is showing, or a new window in its session when
        // that window cannot be resolved — and hands back its pane.
        //
        // Moved verbatim from AgentTeamViewer.PlaceInTmux, including its
        // reliance on TerminalScripts.PlacementFor/TmuxSplitArgs/
        // TmuxNewWindowArgs and ResolveTmux, both of which stayed put in
        // AgentTeamViewer since they are private helpers this file would
        // otherwise have to duplicate — see the note on ResolveTmux below.
        // Every AgentTeamViewer launch and orb attach comes through here.
        public static string? PlaceInTmux(string command, string cwd) =>
            Place(command, cwd, TerminalScripts.OrbAttachPlacement);

        // Runs a new chat in a tmux window of its own, in the session of the
        // user's most recent client, and hands back its pane — never a split.
        // TerminalScripts.NewChatPlacementFor has the reasoning.
        public static string? PlaceInOwnTmuxWindow(string command, string cwd) =>
            Place(command, cwd, TerminalScripts.NewChatPlacement);

        [ExcludeFromCodeCoverage]
        private static string? Place(
            string command, string cwd, Func<string?, string?, TerminalScripts.AttachPlacement> rule)
        {
            var tmux = ResolveTmux();
            if (tmux is null) return null;

            var session = TerminalScripts.MostRecentClient(AttachedClients(tmux, ""))?.Session;
            var activeWindow = session is null ? null : CurrentWindowOf(tmux, "", session);

            var args = TerminalScripts.TmuxPlacementArgs(rule(session, activeWindow), session, activeWindow, cwd, command);
            if (args is null) return null;

            if (!TryRun(tmux, out var pane, args)) return null;

            var id = pane.Trim();
            return id.StartsWith('%') ? id : null;
        }

        // Where tmux actually is. The app can't count on PATH — launched from
        // Finder it gets the bare system one.
        //
        // Moved verbatim from AgentTeamViewer.ResolveTmux.
        // CB-316: a phone's launch on the Mac — tmux, always, never Terminal.app
        // (refinement decision 2). A new window in the attached client's
        // session, the desk's own New Chat rule; with no attached client, the
        // detached `orbweaver` session. The pane id, or a why for the phone.
        // Excluded: every line runs tmux; the decisions are TerminalScripts'.
        [ExcludeFromCodeCoverage]
        public static (string? Pane, string? Why) PlaceForPhone(string command, string cwd)
        {
            var tmux = ResolveTmux();
            if (tmux is null) return (null, TerminalScripts.NoTmuxWhy);
            // CB-514: an attached client's server only when that server can reach the login
            // keychain (AttachedPlacement); a server an ssh login started cannot, and a claude
            // placed in it is "Not logged in". Anything else goes to the desk's own server.
            var route = AttachedPlacement.Decide(
                OperatingSystem.IsMacOS(), AttachedClients(tmux, "").Count > 0,
                () => AttachedPlacement.Read(
                    TerminalFocuser.TryRun(tmux, AttachedPlacement.ProbeTimeoutMs, out var probed, AttachedPlacement.ProbeArgs()), probed));
            if (route == AttachedPlacement.Route.Attached && PlaceInOwnTmuxWindow(command, cwd) is { } pane) return (pane, null);

            return StartOnDeskServer(tmux, command, cwd);
        }

        // CB-514: the desk's own server, so what is decided here does not depend on
        // whatever default server exists (see TerminalScripts.DetachedSession).
        [ExcludeFromCodeCoverage]
        private static (string? Pane, string? Why) StartOnDeskServer(string tmux, string command, string cwd)
        {
            var exists = TryRun(tmux, out _, TerminalScripts.TmuxDetachedHasSessionArgs());
            if (!TryRun(tmux, out var id, TerminalScripts.TmuxDetachedArgs(exists, cwd, command)))
                return (null, "tmux could not start a session");
            return DeskTmuxPane.FromTmuxOutput(id) is { } desk ? (desk, null) : (null, "tmux did not name the new pane");
        }

        // CB-521: a macOS New Chat or resume. An attached client gets a window of its own in
        // its session (unchanged); otherwise the chat starts on the desk's own server and the
        // user's terminal app opens attached to it, so claude runs inside tmux and uses its
        // tmux teammate backend. No tmux at all, or a desk server that will not start, is the
        // bare terminal window as before. Returns what NewChatLauncher.Decide takes.
        [ExcludeFromCodeCoverage]
        public static (string? Pane, bool? TerminalLaunched) PlaceNewChat(string command, string cwd)
        {
            var tmux = ResolveTmux();
            var route = TerminalScripts.NewChatRouteFor(tmux is not null, tmux is not null && AttachedClients(tmux, "").Count > 0);

            return TerminalScripts.ResolveNewChat(
                route,
                () => PlaceInOwnTmuxWindow(command, cwd),
                () => StartOnDeskServer(tmux!, command, cwd).Pane,
                desk => LaunchInTerminal(TerminalApp(), cwd, TerminalScripts.DeskAttachCommand(tmux!, desk)),
                () => LaunchInTerminal(TerminalApp(), cwd, command));
        }

        // CB-316: a phone's launch on Windows — its own conhost through
        // cmd.exe /k, never wt.exe (whose single-instance handoff drops the
        // launching process's environment). The started process's id, or null.
        //
        // CB-525: the reason a start failed goes to note instead of being thrown away. The
        // bare `catch { return null; }` that used to be here hid CB-413's throw on every
        // default-account launch behind a launch_failed that said nothing about why.
        [ExcludeFromCodeCoverage]
        public static int? StartConsole(ProcessStartInfo start, Action<string>? note = null)
        {
            try { return Process.Start(AgentEnvironment.Scrubbed(start))?.Id; }
            catch (Exception e)
            {
                note?.Invoke(StartFailure(e, start));
                return null;
            }
        }

        // One line a log can carry: the exception's type and message, folded to a single line
        // and cut. .NET words a Win32Exception from Process.Start as "An error occurred trying
        // to start process '<exe>' with working directory '<folder>'. <system text>" (measured on
        // the Windows PC: the folder is in it), so that one is reduced to its error number and
        // the system's own text, and any other message has the folder taken out of it.
        internal static string StartFailure(Exception e, ProcessStartInfo? start)
        {
            var text = e is Win32Exception w
                ? $"{nameof(Win32Exception)}: {w.NativeErrorCode} {new Win32Exception(w.NativeErrorCode).Message}"
                : e.GetType().Name + ": " + e.Message;
            if (start is { WorkingDirectory.Length: > 0 })
                text = text.Replace(start.WorkingDirectory, "<folder>", StringComparison.OrdinalIgnoreCase);
            return LogText.OneLine(text);
        }

        [ExcludeFromCodeCoverage]
        public static string? ResolveTmux()
        {
            string[] candidates =
            {
                "/opt/homebrew/bin/tmux",
                "/usr/local/bin/tmux",
                "/usr/bin/tmux",
                "/opt/local/bin/tmux"
            };

            return candidates.FirstOrDefault(File.Exists);
        }

        [ExcludeFromCodeCoverage]
        private static List<TerminalScripts.TmuxClient> AttachedClients(string tmux, string socket)
        {
            if (!TryRun(tmux, out var listing, TerminalScripts.TmuxArgs(
                    socket, "list-clients", "-F", TerminalScripts.ClientListFormat)))
            {
                return new List<TerminalScripts.TmuxClient>();
            }

            return TerminalScripts.ParseClients(listing);
        }

        [ExcludeFromCodeCoverage]
        private static string? CurrentWindowOf(string tmux, string socket, string session)
        {
            if (string.IsNullOrEmpty(session)) return null;

            return TryRun(tmux, out var found, TerminalScripts.TmuxArgs(
                    socket, "display-message", "-p",
                    "-t", TerminalScripts.PaneTargetForSession(session),
                    "#{session_name}:#{window_index}"))
                ? FirstLine(found)
                : null;
        }

        private static string? FirstLine(string output)
        {
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0) return trimmed;
            }

            return null;
        }

        // Windows launch of a Windows ProcessStartInfo built by
        // NewChatCommand.WindowsProcessStartInfo/
        // AgentTeamViewer.WindowsAttachStartInfo — wt.exe first, cmd.exe if
        // that throws (no Windows Terminal installed). Both callers used to
        // inline this try/wt/catch/cmd shape; this is the one copy of it.
        [ExcludeFromCodeCoverage]
        public static bool StartWindowsProcess(Func<bool, ProcessStartInfo?> startInfoFor, Action<string>? note = null)
        {
            ProcessStartInfo? wt = null;
            try
            {
                wt = startInfoFor(true);
                if (wt is null) return false;
                Process.Start(AgentEnvironment.Scrubbed(wt));
                return true;
            }
            catch (Exception e)
            {
                note?.Invoke("wt.exe: " + StartFailure(e, wt));
                ProcessStartInfo? cmd = null;
                try
                {
                    cmd = startInfoFor(false);
                    if (cmd is null) return false;
                    Process.Start(AgentEnvironment.Scrubbed(cmd));
                    return true;
                }
                catch (Exception e2)
                {
                    note?.Invoke("cmd.exe: " + StartFailure(e2, cmd));
                    return false;
                }
            }
        }

        [ExcludeFromCodeCoverage]
        private static bool TryRun(string exe, out string stdout, params string[] args)
        {
            stdout = "";

            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                // CB-413: never target a tmux server by inheritance (TMUX) or
                // hand a launched session this app's inherited agent identity.
                AgentEnvironment.Scrubbed(psi);
                TmuxChildEnv.Apply(psi);
                foreach (var arg in TerminalScripts.TmuxProcessArgs(exe, args)) psi.ArgumentList.Add(arg);

                using var process = Process.Start(psi);
                if (process is null) return false;

                stdout = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(3000)) return false;

                return process.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
