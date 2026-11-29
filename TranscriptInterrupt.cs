using System.Globalization;
using System.Text.Json;

namespace Orbweaver
{
    // Whether a Claude Code session's own transcript says its turn was interrupted, with nothing since (CB-512).
    //
    // Claude Code fires NO hook when a turn is interrupted with Escape: not Stop, not StopFailure, not the tool's
    // PostToolUse. Measured on the Mac mini over tmux (Escape by `tmux send-keys`, the desk's own press) and on the
    // Windows PC: the status file kept saying `generating`, its mtime unmoved, at every 5 s sample for 60 s, while the
    // pane said "Interrupted · What should Claude do instead?". So the hook-owned status file, which is this app's only
    // source for "a turn is running", stays wrong until the next prompt or the session's end, and everything built on
    // it stays wrong with it: the orb, the phone's roster, and frames-v19's "the record has not changed" repeat-Stop
    // rule (after 5 s a second Stop passed every check and pressed Escape into an idle prompt, which opens Claude Code's
    // rewind list, the one thing the rule is there to prevent).
    //
    // The transcript does record it. The row Claude Code appends is a user message whose text begins
    // `[Request interrupted by user` (`…for tool use]` for a rejected tool), followed by a run of bookkeeping rows
    // (`last-prompt`, `custom-title`, `agent-name`, `mode`, `permission-mode`, `session-owner` …) that are not part of the
    // conversation. Captured off the mini and the PC, CLI 2.1.332; the fixture under tests is the mini's.
    //
    // Same standing and shape as TranscriptHandoff: the pure half takes lines, so the answer is asserted against rows
    // captured off a real machine; the I/O half reads a bounded tail.
    //
    // Claude Code only. Codex and Grok do not write this row, and what their transcripts record after a Stop has NOT been
    // measured, so nothing here applies to them and they keep whatever their hooks say.
    internal static class TranscriptInterrupt
    {
        // The row's text. Prefix-matched: `[Request interrupted by user]` and `[Request interrupted by user for tool use]`
        // are the two shapes seen, and a third phrasing would be one more row Claude Code appends to the same effect.
        internal const string RowPrefix = "[Request interrupted by user";

        // How much of the end of the file is read. The rows after the interrupted one are a handful of small bookkeeping
        // rows, so the interrupted row is within the last few kilobytes; 64 KB leaves room for several larger rows.
        internal const int TailBytes = 64 * 1024;

        // The message-bearing row types. Everything else (`attachment`, `api-request`, the bookkeeping rows above) is
        // not the conversation moving and is skipped, which is what lets "the last row" mean the last MESSAGE row.
        private static bool IsMessageRow(string? type) => type is "user" or "assistant" or "system";

        // True exactly when the NEWEST message row is the interrupted user row AND it is newer than the
        // hook's last write. Both halves matter:
        //
        //  - Newer than the hook write. A new turn writes `generating` (UserPromptSubmit), so an interrupted row older
        //    than that write belongs to a previous turn and the session is generating again.
        //  - Newest message row. Any message row after it (the next prompt, a reply) means the conversation moved on,
        //    whatever the hook says. A tail whose last message row is anything else (an assistant row, a tool call) is a
        //    turn still running, which is what an Escape that did not take looks like, so the desk may press again.
        //
        // The row's own `timestamp` is compared, not the file's mtime, because the bookkeeping rows that follow it move the
        // mtime without anyone speaking. A row with no timestamp that parses is not known to be newer, so not ended.
        internal static bool Ended(IEnumerable<string> tailLines, DateTime hookWrittenUtc)
        {
            // Walked backwards; the window is small, so a list is fine.
            var lines = tailLines as IList<string> ?? tailLines.ToList();
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                if (!TryMessageRow(lines[i], out var isInterrupt, out var at)) continue;
                // Strictly newer than the record's last write, as frames-v19 words it: a row exactly as old is not newer.
                return isInterrupt && at is { } t && t > hookWrittenUtc;
            }
            return false;
        }

        // False when the line is not a message row (bookkeeping, a partial first line of the window, or not JSON at all).
        private static bool TryMessageRow(string line, out bool isInterrupt, out DateTime? at)
        {
            isInterrupt = false;
            at = null;
            if (string.IsNullOrWhiteSpace(line) || line[0] != '{') return false;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (!IsMessageRow(type)) return false;

                if (root.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.String
                    && DateTime.TryParse(ts.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
                    at = parsed;

                // CB-515: a refusal Claude Code writes itself (not logged in, and by the same path any API error) is a
                // synthetic assistant row flagged `isApiErrorMessage`, with no API call and no Stop hook after it. It ends
                // the turn the way the interrupted row does. Keyed on the flag, not the text.
                isInterrupt = type == "user" ? StartsWithRow(root)
                    : type == "assistant" && root.TryGetProperty("isApiErrorMessage", out var apiErr) && apiErr.ValueKind == JsonValueKind.True;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        // message.content is a string for a typed prompt and an array of {type, text} parts for most others.
        private static bool StartsWithRow(JsonElement root)
        {
            if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return false;
            if (!message.TryGetProperty("content", out var content)) return false;
            if (content.ValueKind == JsonValueKind.String)
                return (content.GetString() ?? "").StartsWith(RowPrefix, StringComparison.Ordinal);
            if (content.ValueKind != JsonValueKind.Array) return false;
            foreach (var part in content.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                    && (text.GetString() ?? "").StartsWith(RowPrefix, StringComparison.Ordinal))
                    return true;
            return false;
        }

        // ---- the I/O half ---------------------------------------------------------------------

        // The answer is held per file state, so a scan that finds the transcript unchanged does not read it again: a
        // generating session's transcript is written continuously, and without this every scan would re-read the tail of
        // every one of them.
        private static readonly object Gate = new();
        private static readonly Dictionary<string, (long Length, long Ticks, DateTime Hook, bool Ended)> Memo = new(StringComparer.Ordinal);

        // For a Claude Code session whose hook last wrote at hookWrittenUtc: did its turn end by interrupt since? Cheap
        // when the answer is no: a missing file, or one not written since the hook, is not read at all.
        internal static bool EndedAfter(string? transcriptPath, DateTime hookWrittenUtc)
        {
            if (string.IsNullOrEmpty(transcriptPath)) return false;
            try
            {
                var info = new FileInfo(transcriptPath);
                if (!info.Exists || info.LastWriteTimeUtc <= hookWrittenUtc) return false;

                var key = info.FullName;
                lock (Gate)
                    if (Memo.TryGetValue(key, out var m) && m.Length == info.Length && m.Ticks == info.LastWriteTimeUtc.Ticks && m.Hook == hookWrittenUtc)
                        return m.Ended;

                var ended = Ended(ReadTail(info), hookWrittenUtc);
                lock (Gate)
                {
                    if (Memo.Count > 256) Memo.Clear();
                    Memo[key] = (info.Length, info.LastWriteTimeUtc.Ticks, hookWrittenUtc, ended);
                }
                return ended;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A transcript that cannot be read tells us nothing, and "nothing" is the status file's word.
                return false;
            }
        }

        // The status's own answer: a Claude Code session whose hook says `generating` and whose transcript says it ended.
        internal static bool EndedSinceHook(SessionStatus status) =>
            status.Source == SessionSource.ClaudeCode
            && status.HookWrittenUtc is { } written
            && EndedAfter(status.TranscriptPath, written);

        // The last TailBytes of the file as lines, the first dropped when the window began mid-line.
        private static List<string> ReadTail(FileInfo info)
        {
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - TailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            var lines = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null) lines.Add(line);
            if (start > 0 && lines.Count > 0) lines.RemoveAt(0);
            return lines;
        }

        internal static void ForgetForTests()
        {
            lock (Gate) Memo.Clear();
        }
    }
}
