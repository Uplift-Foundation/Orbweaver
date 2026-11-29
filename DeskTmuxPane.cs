namespace Orbweaver
{
    // CB-514: a pane a phone's launch started on the desk's own tmux server.
    //
    // A tmux pane id ("%3") is unique within one server only, and the launch seams
    // (read the pane for a trust prompt, press a key, close it) hand around nothing but
    // that string. A pane on the desk's server is therefore spelled with its socket in
    // front, "tmux:<socket path>|%3", the way WindowsConsolePane spells a console
    // ("con:<pid>"). A plain "%3" is a pane on the default server, as before. Pure: the
    // launch encodes what tmux printed, the seams decode it, and nothing is remembered
    // between them, so a held trust question carries its own socket and an id that
    // another server also uses can never be aimed at the wrong one.
    internal static class DeskTmuxPane
    {
        internal const string Prefix = "tmux:";

        internal static string For(string socket, string pane) => Prefix + socket + "|" + pane;

        // `#{socket_path}|#{pane_id}` as the desk's new-session / new-window printed it, to
        // the spelling above. Null for anything else: an empty answer, no socket, or a
        // pane id that is not tmux's "%N".
        internal static string? FromTmuxOutput(string? output)
        {
            var line = (output ?? "").Trim();
            var bar = line.LastIndexOf('|');
            if (bar <= 0) return null;
            var socket = line[..bar];
            var pane = line[(bar + 1)..];
            return pane.StartsWith('%') && pane.Length > 1 ? For(socket, pane) : null;
        }

        // The socket (null for the default server) and the tmux pane id out of a launch's pane.
        internal static (string? Socket, string Pane) Split(string pane)
        {
            if (!pane.StartsWith(Prefix, StringComparison.Ordinal)) return (null, pane);
            var rest = pane[Prefix.Length..];
            var bar = rest.LastIndexOf('|');
            return bar <= 0 ? (null, pane) : (rest[..bar], rest[(bar + 1)..]);
        }
    }
}
