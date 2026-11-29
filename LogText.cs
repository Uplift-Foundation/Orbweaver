namespace Orbweaver
{
    // CB-525: how free text reaches a log line. The mirror log is something people paste into
    // bug reports, so a reason goes in as one quoted line of bounded length, and only ever the
    // app's own sentence or an exception's type and message: never a folder, a first message
    // or an account path, none of which any caller hands to these.
    internal static class LogText
    {
        internal const int Limit = 200;

        // Every run of whitespace (line breaks included) becomes one space, the ends are
        // trimmed, and what is left is cut at Limit characters with an ellipsis, never in the
        // middle of a surrogate pair.
        internal static string OneLine(string? text)
        {
            var folded = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (folded.Length <= Limit) return folded;
            var cut = Limit - 1;
            if (char.IsHighSurrogate(folded[cut - 1])) cut--;
            return folded[..cut] + "…";
        }

        // ` why="..."` for a line that has a reason, nothing when it has none. A double quote
        // inside is turned into a single one so the quoting stays unambiguous.
        internal static string Why(string? why) =>
            string.IsNullOrWhiteSpace(why) ? "" : " why=\"" + OneLine(why).Replace('"', '\'') + "\"";

        // `cli= account= resume=`: the non-sensitive shape of a launch request. "default" is no account named
        // (or the CLI's own, spelled out); "named" says an account was asked for, not which; the folder, the message and the id never appear.
        internal static string Shape(LaunchFields f) =>
            $"cli={(f.Cli is "claude" or "codex" or "grok" ? f.Cli : "other")} account={(f.Account.Length == 0 || f.Account == RelayAccounts.Default ? "default" : "named")} resume={(f.ResumeSessionId.Length == 0 ? "no" : "yes")}";
    }
}
