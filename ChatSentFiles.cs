using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // CB-545: what Claude Code's SendUserFile tool call becomes in a chat transcript.
    //
    // The call carries a list of paths (absolute, or relative to the session's working folder) and an optional
    // caption. It is turned into ordinary assistant text: the caption, a blank line, then one bullet per file,
    // each an inline file link. That text is the whole contract. Every hop (peer link, relay, both phones)
    // already carries turn text, and every surface already opens a Markdown file link through CB-363, so no
    // frame, field or protocol number changes.
    //
    // Pure — no disk, no OS, no settings. Whether a path is Windows or POSIX is decided by the path (and, for a
    // relative one, by the working folder it is joined to), never by the OS running this code, because the
    // transcript may have been written on the other kind of machine. Whether the file may be opened is
    // FileLinkPolicy's question, as for every file link.
    internal static class ChatSentFiles
    {
        internal readonly record struct Call(string? Caption, IReadOnlyList<string> Files);

        // The caption and the file strings of one SendUserFile input. "status" and "display" are read by nobody:
        // a proactive send raises no new alert and render/attach both draw links. A caption that is not a string
        // is none; entries of "files" that are not strings are skipped.
        internal static Call Read(JsonElement input)
        {
            string? caption = null;
            var files = new List<string>();
            if (input.ValueKind != JsonValueKind.Object) return new Call(null, files);

            if (input.TryGetProperty("caption", out var c) && c.ValueKind == JsonValueKind.String) caption = c.GetString();

            if (input.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) files.Add(item.GetString()!);
                }
            }

            return new Call(caption, files);
        }

        // The absolute path one file string names, or null when it names none the transcript can vouch for.
        internal static FileLink? Resolve(string? raw, string? cwd)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (raw[0] == '~') return null;

            if (IsRooted(raw)) return FileLink.FromDecodedPath(raw);

            // A relative path is the working folder's, and only an absolute working folder is one to join to.
            if (string.IsNullOrEmpty(cwd) || !IsRooted(cwd)) return null;

            var separator = HasDrivePrefix(cwd) ? '\\' : '/';
            return FileLink.FromDecodedPath(cwd.TrimEnd(separator) + separator + raw);
        }

        // The turn text, or null when there is neither a caption nor a file to show.
        internal static string? Compose(string? caption, IReadOnlyList<string> files, string? cwd)
        {
            var text = new StringBuilder(caption?.Trim() ?? "");

            var items = new List<string>();
            foreach (var raw in files)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                items.Add("- " + Item(raw, cwd));
            }

            if (items.Count == 0) return text.Length == 0 ? null : text.ToString();

            if (text.Length > 0) text.Append("\n\n");
            text.Append(string.Join('\n', items));
            return text.ToString();
        }

        // One bullet's body: a link when the file resolved and the chat's own Markdown reads it back as exactly
        // that link, otherwise the string as the agent gave it, so nothing is ever drawn as a link that opens
        // something other than what it says.
        private static string Item(string raw, string? cwd)
        {
            if (Resolve(raw, cwd) is not { } link) return raw;

            var name = NameOf(link.Path);
            var item = "[" + name + "](" + Destination(link) + ")";

            // Run, not reimplemented: the same parser the panel and both phones' vectors use decides.
            var spans = ChatMarkdown.Inline(item);
            return spans.Count == 1
                && spans[0] is { Style: ChatMarkdown.MdStyle.Link } span
                && span.Text == name
                && FileLink.TryParse(span.Url)?.Path == link.Path
                    ? item
                    : raw;
        }

        private static string NameOf(string path) => path[(path.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];

        private static string Destination(FileLink link) =>
            link.IsWindowsPath
                ? "file:///" + link.Path[..2] + Encode(link.Path[2..].Replace('\\', '/'))
                : "file://" + Encode(link.Path);

        // UTF-8 bytes; letters, digits and - . _ ~ / stay as written, and
        // every other byte is %XX in upper-case hex.
        private static string Encode(string path)
        {
            var o = new StringBuilder();
            foreach (var b in Encoding.UTF8.GetBytes(path))
            {
                var c = (char)b;
                if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '/')) o.Append(c);
                else o.Append('%').Append(b.ToString("X2"));
            }
            return o.ToString();
        }

        private static bool IsRooted(string path) =>
            path[0] == '/' || path.StartsWith("\\\\", StringComparison.Ordinal) || HasDrivePrefix(path);

        private static bool HasDrivePrefix(string s) =>
            s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && (s[2] == '\\' || s[2] == '/');
    }
}
