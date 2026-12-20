namespace Orbweaver
{
    // The Settings switch "Let SSH commands find tmux" (CB-556): one marked
    // block in ~/.zshenv, written and taken out by tools/headless-path.sh. The
    // switch is macOS only: the shells that need it are zsh over sshd, and
    // Win32-OpenSSH starts a session with the user's registry PATH already.
    //
    // This is only the app's half of the dispatch and the words. The block
    // itself, the refusals and the byte-for-byte undo are the script's, which
    // install-hooks.sh runs too, so the two cannot write different blocks.
    internal static class HeadlessShellPath
    {
        internal const string Script = "headless-path.sh";

        internal const string Label = "Let SSH commands find tmux";

        internal const string Help =
            "Adds a marked block to ~/.zshenv so commands run over ssh find tmux and agent CLIs.";

        // The script's verb for the switch's new value.
        internal static string Verb(bool on) => on ? "add" : "remove";

        // The real runner, and the default of the seam the Settings window
        // takes. environment is Run's, so a test can aim it at a scratch file.
        internal static HookInstallResult Run(bool on, IReadOnlyDictionary<string, string?>? environment = null) =>
            HookInstaller.RunScript(Script, environment: environment, extraArguments: new[] { Verb(on) });

        // One line for the card's status row, on success and on every way it
        // can fail, so a failure is never a dialog and never silent.
        internal static string StatusMessage(HookInstallResult result, bool on)
        {
            if (result.Outcome == HookInstallOutcome.Ok)
                return on ? "Added the block to ~/.zshenv." : "Removed the block from ~/.zshenv.";

            var reason = result.Outcome switch
            {
                HookInstallOutcome.ScriptNotFound => $"{result.Script} was not found",
                HookInstallOutcome.TimedOut => $"it did not finish within {HookInstaller.TimeoutMs / 1000} seconds",
                HookInstallOutcome.Failed => $"it exited with code {result.ExitCode}"
                    + HookInstaller.Detail(result.Error),
                _ => result.Error
            };

            return $"Couldn't {(on ? "add the block to" : "remove the block from")} ~/.zshenv: {reason}. "
                + $"Details: {HookInstallerLog.Path_}";
        }
    }
}
