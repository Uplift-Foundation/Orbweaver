using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Orbweaver
{
    // CB-552: which paths in a CLI agent's reply name a picture, and the picture turns that follow the reply.
    //
    // Pure: text in, paths and turns out, no disk. Whether the file exists and decodes is decided later, on the
    // machine that owns the path, by ChatPictureSource; that check is what lets this rule accept a safe path
    // anywhere in assistant text rather than only in the positions OpenClaw restricts itself to (OpenClaw cannot
    // see the gateway's disk, so position is all it has).
    //
    // A sibling of OpenClaw's predicate, never a widening of it: the rooted arm is ImagePathRules, the very rule
    // OpenClawSessions.LooksLikeAnImagePath forwards to, and the Windows drive arm is added only here, so neither
    // OpenClaw's media recovery nor its cron trigger changes behaviour.
    internal static class ChatPicturePaths
    {
        // A reply listing more than this many paths keeps the rest as links: a picture each is a row each, and a
        // reply that names a whole directory listing is not asking for a gallery.
        internal const int MaxPerText = 24;

        // Same ceiling OpenClawSessions.LongestPath puts on a token it tests.
        internal const int LongestPath = 4096;

        // Inline base64 (a Read result) longer than this, about 6 MB decoded, is not decoded at all.
        internal const int MaxInlineBase64Chars = 8_000_000;

        private static readonly Regex Drive = new(@"^[A-Za-z]:[\\/]", RegexOptions.Compiled);
        private static readonly Regex BacktickSpan = new(@"`([^`\n]+)`", RegexOptions.Compiled);
        private static readonly Regex ListMarker = new(@"^(?:[-*+]|\d+[.)])\s+", RegexOptions.Compiled);

        private const string LeadingWrappers = "`\"'([<*_";
        private const string TrailingWrappers = "`\"')]>,.;:!?*_";

        // A single token: rooted (`/`, `~/`) as OpenClaw reads it, or a Windows drive path.
        internal static bool IsImagePath(string token) => IsImagePath(token, allowSpaces: false);

        // `C:\a\b.png` or `C:/a/b.png`, any drive letter. A UNC `\\host\share` never matches the drive shape, and
        // a fetch from a network share started by transcript text is not something to begin. No traversal.
        internal static bool IsWindowsImagePath(string token) =>
            Drive.IsMatch(token)
            && ImagePathRules.HasImageExtension(token)
            && !token.Contains("..", StringComparison.Ordinal)
            && !token.Contains(' ') && !token.Contains('\n') && !token.Contains('\r') && !token.Contains('\t');

        // Whether a path starts with a drive (`C:\` or `C:/`), whatever follows: the resolver's question, which is
        // asked of a path already matched (spaces and all), not of a token.
        internal static bool HasDrive(string path) => Drive.IsMatch(path);

        private static bool IsImagePath(string candidate, bool allowSpaces)
        {
            if (candidate.Length == 0 || candidate.Length > LongestPath) return false;
            if (candidate.IndexOfAny(['\n', '\r', '\t']) >= 0) return false;
            // A space is allowed only where the whole candidate is known to be one path (its own line, or a
            // backtick span). Testing the shape with the spaces stood in for keeps every other refusal of the
            // shared rule in force rather than writing a second, space-tolerant copy of it.
            if (allowSpaces)
            {
                if (candidate.Trim().Length != candidate.Length) return false;
                candidate = candidate.Replace(' ', '_');
            }
            return ImagePathRules.LooksLikeAnImagePath(candidate) || IsWindowsImagePath(candidate);
        }

        // One value known to be a whole path (a tool's own path field, a file:// url), spaces allowed.
        internal static bool IsWholeImagePath(string candidate) => IsImagePath(candidate, allowSpaces: true);

        // A tool's path field as a picture path: a plain path, or a local `file://` url percent-decoded. Decoded by
        // hand rather than through Uri, which folds `..` segments away before anything could refuse them and reads
        // `file:///C:/…` differently on each OS. A url with a host (`file://server/…`) is a network fetch: refused.
        internal static string? FromToolPath(string? value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            var path = value;
            if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                var rest = value["file://".Length..];
                if (!rest.StartsWith('/')) return null;
                // An invalid escape (`%ZZ`) is left as written, which is how a file of that name would be spelled.
                path = Uri.UnescapeDataString(rest);
                // file:///C:/a.png names C:/a.png.
                if (path.Length > 3 && path[0] == '/' && Drive.IsMatch(path[1..])) path = path[1..];
            }
            else if (value.Contains("://", StringComparison.Ordinal)) return null;
            return IsWholeImagePath(path) ? path : null;
        }

        // Every picture path in the text, in order of first appearance, each once, at most MaxPerText.
        internal static IReadOnlyList<string> PathsIn(string? text)
        {
            var found = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return found;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                var inLine = new List<(int At, string Path)>();

                // Whole-line arm: a line that is nothing but a path, spaces allowed (`/Users/w/My Pictures/a.png`).
                var whole = Unwrap(ListMarker.Replace(line.Trim(), ""));
                if (whole.Contains(' ') && IsImagePath(whole, allowSpaces: true))
                    inLine.Add((0, whole));
                else
                {
                    // Backtick arm: a code span is one value, spaces allowed.
                    foreach (Match m in BacktickSpan.Matches(line))
                    {
                        var inner = m.Groups[1].Value.Trim();
                        if (IsImagePath(inner, allowSpaces: true)) inLine.Add((m.Index, inner));
                    }

                    // Token arm.
                    var at = 0;
                    foreach (var raw in line.Split(' ', '\t'))
                    {
                        var position = at;
                        at += raw.Length + 1;
                        if (raw.Length == 0 || raw.Length > LongestPath) continue;
                        var token = raw;
                        // A markdown link's target: `[label](/a/b.png)`.
                        var link = token.LastIndexOf("](", StringComparison.Ordinal);
                        if (link >= 0) token = token[(link + 2)..];
                        token = Unwrap(token);
                        if (IsImagePath(token)) inLine.Add((position, token));
                    }
                }

                inLine.Sort((a, b) => a.At.CompareTo(b.At));
                foreach (var (_, path) in inLine)
                {
                    if (!seen.Add(path)) continue;
                    found.Add(path);
                    if (found.Count == MaxPerText) return found;
                }
            }
            return found;
        }

        // The picture turns that follow an assistant text turn: one per path, empty text, the file name as alt.
        // The text turn itself is left as it was, so each path is still a clickable link in it.
        internal static List<ChatTurn> PictureTurns(string? text, DateTimeOffset at)
        {
            var turns = new List<ChatTurn>();
            foreach (var path in PathsIn(text))
            {
                turns.Add(new ChatTurn
                {
                    Role = ChatRole.Assistant,
                    Text = FileName(path),
                    IsComplete = true,
                    At = at,
                    ImageAlt = FileName(path),
                    PicturePath = path,
                    IsPicture = true
                });
            }
            return turns;
        }

        // A picture turn shares its row's key with the text (or tool line) it follows, and a reader that drops a row
        // it has already seen by key would drop the picture as a repeat. Each picture turn whose key was already used
        // in this batch gets `key#pic<n>`, stable because a row is always parsed whole. Only picture turns are
        // re-keyed, so no other row's behaviour moves.
        internal static List<ChatTranscript.Row> KeyPictureRows(List<ChatTranscript.Row> rows)
        {
            var used = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Uuid is not { } key) continue;
                var n = used.GetValueOrDefault(key);
                used[key] = n + 1;
                if (n == 0) continue;
                var turn = rows[i].Turn;
                if (!turn.IsPicture) continue;
                rows[i] = rows[i] with { Uuid = key + "#pic" + n };
            }
            return rows;
        }

        // The caption a picture turn carries when nothing names it.
        internal const string UnnamedCaption = "image";

        // CB-552: a Read result row does not name its file; the tool call written before it does. Parsers remember
        // a tool call's path by its id when they see the call and look it up when the picture arrives, which may be a
        // later read of the live tail. Ids are unique per CLI session, so one bounded map serves every transcript;
        // an id it never saw (a window that starts between the two rows) captions the picture "image".
        private const int RememberedCalls = 1024;
        private static readonly object CallGate = new();
        private static readonly Dictionary<string, string> CallPaths = new(StringComparer.Ordinal);
        private static readonly Queue<string> CallOrder = new();

        internal static void RememberCall(string? id, string? path)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(path) || !ImagePathRules.HasImageExtension(path)) return;
            lock (CallGate)
            {
                if (CallPaths.ContainsKey(id)) return;
                CallPaths[id] = path;
                CallOrder.Enqueue(id);
                while (CallOrder.Count > RememberedCalls) CallPaths.Remove(CallOrder.Dequeue());
            }
        }

        internal static string CaptionForCall(string? id)
        {
            if (string.IsNullOrEmpty(id)) return UnnamedCaption;
            lock (CallGate) return CallPaths.TryGetValue(id, out var path) ? FileName(path) : UnnamedCaption;
        }

        // A caption from a name that may be missing or a file:// url.
        internal static string CaptionFor(string? pathOrUrl)
        {
            if (string.IsNullOrWhiteSpace(pathOrUrl)) return UnnamedCaption;
            var name = FileName(pathOrUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? Uri.UnescapeDataString(pathOrUrl) : pathOrUrl);
            return name.Length == 0 ? UnnamedCaption : name;
        }

        internal static string FileName(string path)
        {
            var cut = path.LastIndexOfAny(['/', '\\']);
            return cut < 0 ? path : path[(cut + 1)..];
        }

        // Inline base64 from a transcript, bounded. Null when over the cap or not base64.
        internal static byte[]? DecodeInline(string? base64)
        {
            if (string.IsNullOrEmpty(base64) || base64.Length > MaxInlineBase64Chars) return null;
            try
            {
                var bytes = Convert.FromBase64String(base64);
                return bytes.Length == 0 ? null : bytes;
            }
            catch (FormatException) { return null; }
        }

        private static string Unwrap(string token)
        {
            var start = 0;
            var end = token.Length;
            while (start < end && LeadingWrappers.IndexOf(token[start]) >= 0) start++;
            while (end > start && TrailingWrappers.IndexOf(token[end - 1]) >= 0) end--;
            return token[start..end];
        }
    }
}
