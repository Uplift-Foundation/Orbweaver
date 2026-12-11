using System.Diagnostics;

namespace Orbweaver
{
    // Which of the three local CLIs CB-168's "start a new chat" dialog can
    // launch. OpenClaw is a fourth entry in the dialog itself, but it never
    // reaches this file: it has no binary to shell out to and no terminal to
    // open — see NewChatAvailability and the OpenClaw arm of the plan.
    internal enum NewChatCli
    {
        ClaudeCode,
        Codex,
        Grok
    }

    // What happened when NewChatLauncher.Launch tried to start one.
    //
    // A launch is reported, never silent (CB-168's acceptance criterion): a
    // click that opens nothing and says nothing is indistinguishable from the
    // app being broken, which is the exact complaint AgentTeamViewer's whole
    // click-ladder history is about.
    internal enum LaunchOutcome
    {
        Launched,
        NotFound,
        SpawnFailed,

        // CB-361: the CLI is installed but this launch can't be made — its
        // version has no resume flag, the session's folder is gone, or the id
        // is not one this app will put on a command line. Nothing was started.
        Unsupported
    }

    // Outcome plus the message the dialog shows inline. Message is always
    // present — even Launched carries one, which is what lets the dialog
    // print an inline confirmation instead of asking the caller to invent
    // wording for the success case.
    internal sealed record LaunchResult(LaunchOutcome Outcome, string Message);

    // The command line and the Windows launch description for one CLI — the
    // parts of "start a new chat" that are pure and decide nothing about the
    // OS. Built on TerminalScripts.ShellQuote/ShellCommandLine, the same
    // quoting rule AgentTeamViewer has carried since `claude attach` was first
    // wired up, so a directory or CLI install path with a space or an
    // apostrophe in it is handled once rather than reinvented here.
    internal static class NewChatCommand
    {
        // The shell command that starts a fresh conversation: the bare binary,
        // quoted, with no verb — `claude attach <id>` names a session to
        // rejoin, and starting a new chat names nothing, it just runs the CLI.
        //
        // configDir null (the default account — see
        // NewChatLauncher.ConfigDirFor) leaves the command exactly as it was:
        // the quoted binary alone, never anything that names the default
        // directory (CB-42's whole point). Set, it becomes
        // `env <VAR>='<dir>' '<binary>'` — CLAUDE_CONFIG_DIR, CODEX_HOME or
        // GROK_HOME, whichever NewChatAccountHome says this CLI reads (CB-203).
        //
        // **Always a program first, never a variable assignment** (CB-232).
        // This used to be `CLAUDE_CONFIG_DIR='<dir>' '<binary>'`, a POSIX
        // prefix assignment — fine on its own, but RealLaunch prefixed it with
        // "exec ", and `exec CLAUDE_CONFIG_DIR=… claude` hands the assignment
        // to exec as the program name. Every named-account launch on macOS
        // died at once: exit 127 in zsh, dash and ksh, 126 in sh and bash,
        // measured on this repo's MacBook, while the default account (no
        // assignment) worked, which is why it shipped. `env` keeps the first
        // word a program whatever is put in front of it, and it does not
        // depend on how a given shell exports an assignment written before
        // the `exec` builtin. Both forms were measured working in sh, bash,
        // zsh, dash and ksh; this one was chosen for not having a grammar to
        // get wrong. env then execs the CLI itself, so the process a terminal
        // ends up running is the CLI, the same as the default account's.
        internal static string For(NewChatCli cli, string binaryPath, string? configDir = null) =>
            configDir is null
                ? TerminalScripts.ShellQuote(binaryPath)
                : "env " + NewChatAccountHome.For(cli).EnvVar + "=" + TerminalScripts.ShellQuote(configDir)
                    + " " + TerminalScripts.ShellQuote(binaryPath);

        // The line a terminal or tmux window actually runs: For's command with
        // "exec " in front, so the terminal's own shell becomes the CLI rather
        // than waiting behind it — see AgentTeamViewer.AttachSession for the
        // pattern. The one place a new chat's `exec` is written (CB-232):
        // RealLaunch used to add it itself, out of sight of the tests that
        // pinned For, which is how an assignment ended up after it.
        internal static string ExecLine(NewChatCli cli, string binaryPath, string? configDir = null) =>
            "exec " + For(cli, binaryPath, configDir);

        // CB-361: the same line with arguments after the binary, each one
        // shell-quoted — the CB-232 `env VAR=dir` form kept intact, so a resume
        // under a named account is exactly a new chat's line plus its args.
        internal static string ExecLine(NewChatCli cli, string binaryPath, string? configDir, IReadOnlyList<string> args) =>
            ExecLine(cli, binaryPath, configDir) + string.Concat(args.Select(a => " " + TerminalScripts.ShellQuote(a)));

        // CB-361: the arguments that resume one past session by id, in each
        // CLI's own spelling, read off its --help: `claude --resume <id>`,
        // `codex resume <SESSION_ID>` (a subcommand; with no id it opens a
        // picker instead), `grok --resume <id>`. All three keep the id, so the
        // orb that comes back is the one that was there before.
        //
        // Null for an id that is not plain letters, digits and dashes. Every
        // id these CLIs write is a UUID; anything else came from somewhere it
        // should not have, and would otherwise reach a shell or a cmd /k line.
        internal static IReadOnlyList<string>? ResumeArgs(NewChatCli cli, string id, string firstMessage = "")
        {
            if (!PastSessions.IsSafeId(id)) return null;
            List<string> args = cli == NewChatCli.Codex ? ["resume", id] : ["--resume", id];
            // CB-434: a phone's first message on a resume. Codex and Grok take it
            // as the prompt after `--` (frames-v4's rule, so a message starting
            // with '-' is a prompt and never a flag); Claude's is typed after
            // check-in, as a new chat's is.
            if (firstMessage.Length > 0 && PromptAsArgument(cli))
            {
                args.Add("--");
                args.Add(firstMessage);
            }
            return args;
        }

        // The general Windows launch shape: wt.exe when it's installed
        // (`-d <cwd> cmd.exe /k <exe> [args...]`, which gives the CLI an
        // ordinary tab), cmd.exe when it isn't (`/k <exe> [args...]`, still a
        // visible window). Both pass the exe and its arguments separately,
        // never through a shell string, so a directory or CLI path containing
        // spaces remains one argument — the same guarantee
        // AgentTeamViewer.WindowsAttachStartInfo already gave for `claude
        // attach`.
        //
        // General rather than copied: AgentTeamViewer.WindowsAttachStartInfo
        // now calls this with extraArgs = ["attach", jobId], and
        // WindowsProcessStartInfo below calls it with extraArgs = null (a new
        // chat has no verb) — one argument-layout builder instead of two.
        //
        // Pure: it only builds a ProcessStartInfo and starts nothing, so a
        // test can assert on FileName/ArgumentList/WorkingDirectory directly,
        // the way WindowsAttachLaunchTests already does for the attach case.
        // CB-316: the arguments a phone's launch adds after the binary — the
        // model, and for Claude Code the lead it joins. Each CLI's own spelling
        // (claude --model, codex -m, grok -m, all verified against their
        // --help), and nothing for an empty value, so a launch with neither is
        // exactly the desk's New Chat. --parent-session-id is the flag
        // AgentTeam reads off the process to link the new orb to its lead
        // (measured on a hand launch, CB-316); the gate refuses it for the
        // other two CLIs before this is reached.
        // Codex and Grok take the phone's first message as their positional
        // [PROMPT] instead of having it typed (CB-316, PM decision): Codex fires
        // no hook until a turn is submitted, so a launch waiting to type could
        // never see it check in, and Grok opens on its home menu, where the
        // typing gate rightly refuses. Behind `--`, so a message starting with
        // "-" (or naming a subcommand, like "exec ...") is a prompt and never a
        // flag. Measured in tmux on the MacBook: `codex -- '-n reply…'` and
        // `grok -- '-n reply…'` each ran it as the first turn, Grok straight
        // into the chat (after a new folder's trust prompt).
        internal static bool PromptAsArgument(NewChatCli cli) => cli is NewChatCli.Codex or NewChatCli.Grok;

        internal static List<string> LaunchArgs(NewChatCli cli, string model, string parentSessionId, string firstMessage = "")
        {
            var args = new List<string>();
            if (model.Length > 0)
            {
                args.Add(cli == NewChatCli.ClaudeCode ? "--model" : "-m");
                args.Add(model);
            }
            if (parentSessionId.Length > 0 && cli == NewChatCli.ClaudeCode)
            {
                args.Add("--parent-session-id");
                args.Add(parentSessionId);
            }
            if (firstMessage.Length > 0 && PromptAsArgument(cli))
            {
                args.Add("--");
                args.Add(firstMessage);
            }
            return args;
        }

        // The Mac command line for a phone's launch: the binary and its
        // arguments, each shell-quoted, run by the user's login shell so a
        // tmux server this app started (with launchd's bare PATH) still finds
        // node for Codex and whatever else the user's profile puts on PATH.
        internal static string LaunchLine(string shell, string binaryPath, IReadOnlyList<string> args, (NewChatCli Cli, string ConfigDir)? account = null, string? cwd = null)
        {
            // An account is the CLI's own profile variable in front of the binary, the same
            // `env VAR=dir binary` the New Chat dialog runs (For above).
            var head = account is { } a
                ? "env " + NewChatAccountHome.For(a.Cli).EnvVar + "=" + TerminalScripts.ShellQuote(a.ConfigDir) + " " + TerminalScripts.ShellQuote(binaryPath)
                : TerminalScripts.ShellQuote(binaryPath);
            var inner = (cwd is not null && ReadsRcFile(shell) ? EnterFolder(shell, cwd) : "") + "exec " + head + string.Concat(args.Select(w => " " + TerminalScripts.ShellQuote(w)));
            return TerminalScripts.ShellQuote(shell) + (ReadsRcFile(shell) ? " -lic " : " -lc ") + TerminalScripts.ShellQuote(inner);
        }

        // CB-550: the folder is entered INSIDE the rc-reading shell, after it has read its rc
        // file, never before. A shell started in a project folder reads .zshrc there, and
        // oh-my-zsh's dotenv plugin stops on a `.env` there with "Source it? [y/N/a/e]",
        // reading the terminal itself (not stdin), so the pane sat on that question with no
        // error anywhere. zsh: `builtin cd -q` because zoxide's `cd` replacement fell through
        // to "no match found" on the plain form, and -q skips chpwd hooks (dotenv is one).
        // bash has neither problem and no -q. Measured on the mini.
        internal static string EnterFolder(string shell, string cwd) =>
            (shell.Substring(shell.LastIndexOf('/') + 1) == "zsh" ? "builtin cd -q -- " : "cd -- ")
            + TerminalScripts.ShellQuote(cwd) + " || exit 1; ";

        // Where tmux and the outer `sh -c` start such a launch: the home folder, so the rc
        // file is read outside the project. A shell that does not read rc keeps the folder.
        internal static string StartFolder(string shell, string cwd, string home) => ReadsRcFile(shell) ? home : cwd;

        // CB-518: a terminal's shell is interactive, so it reads .zshrc / .bashrc, where
        // many people put tools on PATH (the Grok CLI, say). `-lc` is a login shell that
        // is not interactive and never reads them, so a phone's session lacked those tools.
        // `-lic` reads them. Only zsh and bash: any other shell (fish, sh) keeps `-lc`.
        // An rc file's own output goes to the pane, not to the command, which `exec`
        // starts after the file has been read.
        internal static bool ReadsRcFile(string shell)
        {
            var name = shell.Substring(shell.LastIndexOf('/') + 1);
            return name is "zsh" or "bash";
        }

        // CB-316: a phone's launch on Windows, in a console window conhost
        // itself owns: `conhost.exe cmd.exe /k <cli> <args>`. Not a bare
        // `cmd.exe /k`: where Windows' default terminal is set to Windows
        // Terminal, that hands the console to WT through a pseudo console, so
        // cmd owns no window, WT is not an ancestor and WT_SESSION is not in
        // the CLI's environment. The hook's walk then finds no terminal,
        // records term_pid 0, and the scan drops the session as NoTerminal —
        // a launch that always ends `no_session` (QA, CB-316). Measured in
        // session 2 on the Windows box: cmd's window handle was 0 under a bare
        // cmd.exe and non-zero under conhost.exe. Naming conhost.exe is also
        // what the contract's "conhost, not wt.exe" means in practice.
        //
        // viaCmd false (Codex and Grok, whose argv carries the user's message)
        // drops the `cmd.exe /k`: cmd re-parses its command line, so & | > %
        // in a message would be commands. conhost hands the rest of its command
        // line to CreateProcess untouched, and ArgumentList quotes each word the
        // way the CLI's own argv parser reads it back. The window then closes
        // when the CLI exits (accepted, PM).
        //
        // CB-525: UseShellExecute is false. TerminalLauncher.StartConsole scrubs the start's
        // environment (CB-413), reading Environment, and .NET refuses a shell-execute start
        // once that block exists, so the true this builder used to carry made every
        // default-account launch throw before conhost started. conhost is a console-subsystem
        // child of a GUI parent, so CreateProcess gives it a fresh console window on the
        // parent's desktop either way, exactly as ConsoleStartInfoForAccount already runs.
        internal static ProcessStartInfo ConsoleStartInfo(string exe, string cwd, IReadOnlyList<string> args, bool viaCmd = true)
        {
            var start = new ProcessStartInfo("conhost.exe") { UseShellExecute = false, WorkingDirectory = cwd };
            if (viaCmd)
            {
                start.ArgumentList.Add("cmd.exe");
                start.ArgumentList.Add("/k");
            }
            start.ArgumentList.Add(exe);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return start;
        }

        // A launch under a named account on Windows (phone, or the desktop machine picker).
        // The account's folder is set on the process's own environment, never inside the cmd
        // line: conhost hands cmd its command line with the quotes taken off, so CB-432's
        // `set "VAR=dir" && "exe"` reached cmd as `set VAR=dir && exe`, and the variable ended
        // in a trailing space. Claude Code read that as a different, empty folder and started
        // signed out (CB-474, measured on the Windows PC). The environment carries any path,
        // spaces included, and is inherited conhost -> cmd -> CLI unchanged.
        //
        // UseShellExecute is false because ShellExecute ignores Environment. The window is
        // still conhost's own (CB-316's reason for naming conhost): conhost is what owns the
        // console either way. Since CB-525 the default-account builder is false too.
        // viaCmd keeps Claude's `cmd /k`, exactly as the default-account launch does, so the
        // window behaves the same either way (stays open when the CLI exits). cmd still
        // re-parses the exe and args, so those stay held to CmdSafe; the folder never meets
        // cmd now, so it only has to be a folder a Windows path can name (not empty, no quote,
        // no line break or NUL) — % & ( ) and spaces arrive intact. Null when a value is not
        // safe to carry.
        internal static ProcessStartInfo? ConsoleStartInfoForAccount(NewChatCli cli, string exe, string cwd, IReadOnlyList<string> args, string configDir, bool viaCmd = true)
        {
            if (configDir.Length == 0 || configDir.IndexOfAny(['"', '\r', '\n', '\0']) >= 0) return null;
            if (viaCmd && (!CmdSafe(exe) || args.Any(a => !CmdSafe(a)))) return null;
            var start = new ProcessStartInfo("conhost.exe") { UseShellExecute = false, WorkingDirectory = cwd };
            if (viaCmd)
            {
                start.ArgumentList.Add("cmd.exe");
                start.ArgumentList.Add("/k");
            }
            start.ArgumentList.Add(exe);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.Environment[NewChatAccountHome.For(cli).EnvVar] = configDir;
            return start;
        }

        // A path or word safe to put inside one cmd command line: no quote, percent, caret,
        // ampersand, pipe, redirect, parenthesis or line break.
        internal static bool CmdSafe(string text) => text.Length > 0 && text.IndexOfAny(['"', '%', '^', '&', '|', '<', '>', '\r', '\n', '(', ')']) < 0;

        internal static ProcessStartInfo? GeneralWindowsStartInfo(
            string? exe, string cwd, IReadOnlyList<string>? extraArgs, bool useWindowsTerminal)
        {
            if (string.IsNullOrEmpty(exe)) return null;

            // CB-525: false, never ShellExecute. TerminalLauncher.StartWindowsProcess scrubs the
            // start's environment, which .NET refuses on a shell-execute start, so true made
            // wt and the cmd fallback both throw and every default-account New Chat fail.
            var start = new ProcessStartInfo(useWindowsTerminal ? "wt.exe" : "cmd.exe")
            {
                UseShellExecute = false,
                WorkingDirectory = cwd
            };

            if (useWindowsTerminal)
            {
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(cwd);
                start.ArgumentList.Add("cmd.exe");
            }

            start.ArgumentList.Add("/k");
            start.ArgumentList.Add(exe);

            if (extraArgs is not null)
            {
                foreach (var arg in extraArgs) start.ArgumentList.Add(arg);
            }

            return start;
        }

        // The Windows launch for a new chat specifically: the general builder
        // with no extra arguments, since there is no verb and no session id —
        // just the CLI, in the chosen folder.
        //
        // configDir null reproduces the general builder's output byte for
        // byte. Set, the start info additionally carries the CLI's own account
        // variable (NewChatAccountHome — CLAUDE_CONFIG_DIR, CODEX_HOME or
        // GROK_HOME) on Environment — which only a UseShellExecute = false start
        // honours (ShellExecuteEx ignores ProcessStartInfo.Environment entirely,
        // so the variable would silently never leave this process). The general
        // builder is false for every launch since CB-525.
        //
        // **Measured on the `windows` box (192.168.1.24), 26 Sep 2026,
        // confirmed rather than assumed:** a scheduled task run in the
        // logged-on interactive session (console, session 2 — an SSH session
        // lands in session 0 and can start no visible window, so this could
        // not be read directly off an SSH-launched process) set
        // CLAUDE_CONFIG_DIR on its own environment and launched `wt.exe -d
        // ... cmd.exe /c "echo %CLAUDE_CONFIG_DIR%> file"`. The file showed
        // the real value, twice, with two different values across two runs —
        // and a WindowsTerminal.exe/OpenConsole.exe pair was already running
        // (since 23 Sep, well before this test), so the result covers the
        // case that actually worried this ticket: wt.exe's single-instance
        // model, where a new invocation hands its request to an
        // already-running "monarch" process over IPC rather than becoming the
        // tab's parent itself. CLAUDE_CONFIG_DIR was not set as a User or
        // Machine environment variable, which rules out the file simply
        // showing an ambient value that had nothing to do with this
        // mechanism. wt.exe does carry the launching process's environment
        // through to a new tab, monarch delegation included, so a profiled
        // launch keeps exactly the same wt-first-then-cmd.exe preference an
        // unprofiled one already has — no separate routing decision was
        // needed here after all.
        //
        // extraArgs (CB-361) is the resume verb and id, handed to the general
        // builder as separate argv words; null is a new chat, unchanged.
        internal static ProcessStartInfo? WindowsProcessStartInfo(
            NewChatCli cli, string? binaryPath, string cwd, bool useWindowsTerminal, string? configDir = null,
            IReadOnlyList<string>? extraArgs = null)
        {
            var start = GeneralWindowsStartInfo(binaryPath, cwd, extraArgs, useWindowsTerminal);

            if (start is not null && configDir is not null)
            {
                start.Environment[NewChatAccountHome.For(cli).EnvVar] = configDir;
            }

            return start;
        }
    }
}
