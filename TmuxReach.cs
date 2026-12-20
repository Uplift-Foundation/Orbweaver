namespace Orbweaver
{
    // CB-556: "this session cannot find tmux", as one code and one set of words.
    //
    // The hook answers it under the session's own PATH (tmux_missing in the
    // status file). Everything that crosses a wire carries only the code, and
    // each surface words it from here, so no free text travels between desks
    // and a phone: the same two sentences are pinned in the relay contract
    // (frames-v29.json, `words`) and copied verbatim by iOS and Android.
    internal static class TmuxReach
    {
        // The only code today. A desk that meets one it does not know ignores it.
        internal const string Unreachable = "tmux_unreachable";

        internal const string Headline = "Can't find tmux, so teammates won't start";

        // {machine} is dropped locally, along with its " on " in front of it.
        internal const string FixTemplate =
            "This session started without tmux on its PATH. Start it again from a login shell, "
            + "or turn on \"Let SSH commands find tmux\" in Orbweaver's Settings{on} and start it again.";

        // The code for a status read from this machine's own file: only a
        // Claude Code session in a pane (a Codex or Grok one, or one with no
        // pane, never starts a teammate by tmux, and an adopted pane has an
        // empty bin without being unreachable).
        internal static string? Code(SessionStatus status) =>
            status.Source == SessionSource.ClaudeCode && status.TmuxMissing && !string.IsNullOrEmpty(status.TmuxPane)
                ? Unreachable
                : null;

        // The code to show for any orb: a remote orb carries the far desk's
        // (RemoteWarn), a local one derives its own.
        internal static string? CodeOf(SessionStatus status) =>
            status.Source == SessionSource.RemoteControl ? Known(status.RemoteWarn) : Code(status);

        // Only codes this build can word.
        internal static string? Known(string? code) => code == Unreachable ? code : null;

        // The sentence that explains how to put it right, naming the far machine
        // when there is one.
        internal static string Fix(string? machine) =>
            FixTemplate.Replace("{on}", string.IsNullOrWhiteSpace(machine) ? "" : " on " + machine.Trim());

        // The chat panel's block: headline, then the fix.
        internal static string PanelText(string? machine) =>
            Headline + "\n" + Fix(machine);
    }
}
