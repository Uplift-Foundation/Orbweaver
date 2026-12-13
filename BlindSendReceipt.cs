using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-554 reopened: did a message typed into a pane the gate could not read actually
    // arrive as a message?
    //
    // A short pane is typed into without its prompt box being seen (TypingGate.JudgeBlind).
    // The session record and the dialog marks on the few visible rows catch every modal
    // dialog, a permission prompt at every height included, but three non-modal views leave
    // no trace in either: the transcript view (ctrl+o), history search (ctrl+r) and a
    // teammate's view. Measured by the architect in a 2-row pane: in the transcript view the
    // text was discarded, and in history search it was lost and Enter recalled an old prompt
    // into the input box, unsent. So after a blind send this watches the session's own
    // transcript for the message, and says so plainly when it never arrives.
    //
    // What counts as arrived: a new `user` row that is not a peer's or Claude Code's own
    // (isMeta), or a `queue-operation` enqueue (a busy session holds the message for the end
    // of its turn), whose text carries the first line of what was typed. Only rows written
    // after the send are read, from the transcript's length just before typing.
    //
    // The latch: an unconfirmed send refuses further blind sends to that pane, because the
    // next Enter in history search would submit the prompt it recalled. It lets go when the
    // transcript grows (something happened there), when the pane is next read as a prompt,
    // or after LatchFor.
    internal static class BlindSendReceipt
    {
        // Three times the arrival time, as CLAUDE.md sizes every observation window. Measured
        // 2026-12-13, Claude Code 2.1.346 in a detached 3-row tmux pane, timed from the paste
        // with the app's own 0.3 s pause before Enter: an idle session wrote its human row in
        // 0.56-0.58 s (5 of 5), and a busy one wrote its enqueue in 0.56 s.
        internal static readonly TimeSpan Window = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);
        internal static readonly TimeSpan LatchFor = TimeSpan.FromSeconds(60);

        // Length is the transcript's size now, or null when there is no transcript to watch
        // (not a Claude Code session, no path, no file): no receipt is possible, and the send
        // counts as taken. ReadFrom returns the complete lines written at or after an offset.
        internal sealed record Seams(
            Func<SessionStatus, long?> Length,
            Func<SessionStatus, long, string[]> ReadFrom,
            Func<TimeSpan, Task> Delay,
            Func<DateTimeOffset> Now)
        {
            internal static readonly Seams Real = new(RealLength, RealReadFrom, t => Task.Delay(t), () => DateTimeOffset.UtcNow);
        }

        [ExcludeFromCodeCoverage]
        private static long? RealLength(SessionStatus status) => LengthOf(status, path =>
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        });

        // Where a Claude Code session's transcript stands, or null when there is none to watch
        // (another CLI, or no path). A path whose file does not exist yet is length 0, not
        // "nothing to watch": Claude Code creates the .jsonl with the session's first message
        // (seen by QA on 2.1.346), so a fresh session's first blind send is confirmed by the file
        // appearing with its row, and one that never arrives is still reported (CB-554 QA batch).
        internal static long? LengthOf(SessionStatus status, Func<string, long?> fileLength)
        {
            if (status.Source != SessionSource.ClaudeCode || string.IsNullOrEmpty(status.TranscriptPath)) return null;
            try { return fileLength(status.TranscriptPath) ?? 0; }
            catch (Exception) { return null; }
        }

        // Bounded: a blind send is one short message, so the rows after it are a few
        // kilobytes. 256 KB is far past that and caps the read if something wrote a lot.
        [ExcludeFromCodeCoverage]
        private static string[] RealReadFrom(SessionStatus status, long offset)
        {
            try
            {
                using var stream = new FileStream(status.TranscriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (offset >= stream.Length) return [];
                stream.Seek(offset, SeekOrigin.Begin);
                var buffer = new byte[(int)Math.Min(stream.Length - offset, 256 * 1024)];
                var read = stream.Read(buffer, 0, buffer.Length);
                return CompleteLines(Encoding.UTF8.GetString(buffer, 0, read));
            }
            catch { return []; }
        }

        // The lines of a chunk that ends in a newline. A row still being written has none yet,
        // so it is left for the next poll instead of being parsed half-written.
        internal static string[] CompleteLines(string chunk)
        {
            var end = chunk.LastIndexOf('\n');
            return end < 0 ? [] : chunk[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        // Whether one transcript row is the typed message arriving. Pure.
        internal static bool Confirms(string row, string typed)
        {
            var needle = Needle(typed);
            if (needle.Length == 0) return false;

            try
            {
                using var doc = JsonDocument.Parse(row);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                var type = Str(root, "type");

                if (type == "queue-operation")
                    return Str(root, "operation") == "enqueue" && Carries(Str(root, "content"), needle);

                if (type != "user") return false;
                if (Bool(root, "isSidechain") || Bool(root, "isMeta")) return false;
                if (root.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.Object
                    && Str(origin, "kind") is { } kind && kind != "human") return false;
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                    || !message.TryGetProperty("content", out var content)) return false;

                if (content.ValueKind == JsonValueKind.String) return Carries(content.GetString(), needle);
                if (content.ValueKind != JsonValueKind.Array) return false;
                foreach (var block in content.EnumerateArray())
                    if (block.ValueKind == JsonValueKind.Object && Str(block, "type") == "text" && Carries(Str(block, "text"), needle))
                        return true;
                return false;
            }
            catch (JsonException) { return false; }
        }

        // The first non-blank line of what was typed, trimmed: a pasted message's line endings
        // and surrounding space are Claude Code's to normalise, its first line is not.
        internal static string Needle(string typed)
        {
            foreach (var line in typed.Replace("\r\n", "\n").Split('\n'))
                if (line.Trim() is { Length: > 0 } t) return t;
            return "";
        }

        private static bool Carries(string? text, string needle) =>
            text is not null && text.Replace("\r\n", "\n").Contains(needle, StringComparison.Ordinal);

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static bool Bool(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

        // Where the transcript stood before typing: the offset Await reads from. Null when
        // there is nothing to watch, which Await takes as "taken".
        internal static long? Mark(SessionStatus status, Seams seams)
        {
            try { return seams.Length(status); }
            catch (Exception) { return null; }
        }

        // True when the message arrived within Window, or when there was nothing to watch.
        // False sets the latch on the pane.
        internal static async Task<bool> AwaitAsync(SessionStatus status, string typed, long? start, Seams seams)
        {
            if (start is not { } from) return true;

            for (var spent = TimeSpan.Zero; ; spent += Poll)
            {
                string[] rows;
                try { rows = seams.ReadFrom(status, from); }
                catch (Exception) { rows = []; }
                foreach (var row in rows)
                    if (Confirms(row, typed))
                    {
                        Clear(status);
                        return true;
                    }

                if (spent >= Window) break;
                await seams.Delay(Poll).ConfigureAwait(false);
            }

            Latches[Key(status)] = (seams.Now(), Mark(status, seams));
            return false;
        }

        // ---- the latch ------------------------------------------------------------------

        private static readonly ConcurrentDictionary<string, (DateTimeOffset At, long? Length)> Latches = new();

        internal static string Key(SessionStatus status) => (status.TmuxSocket ?? "") + "|" + status.TmuxPane;

        // Whether a blind send to this pane must wait. Lets go of a latch whose time is up or
        // whose transcript has moved since it was set.
        internal static bool IsLatched(SessionStatus status, Seams seams)
        {
            var key = Key(status);
            if (!Latches.TryGetValue(key, out var latch)) return false;
            if (seams.Now() - latch.At < LatchFor && Mark(status, seams) == latch.Length) return true;
            Latches.TryRemove(key, out _);
            return false;
        }

        // A pane read as a prompt, or a send confirmed: whatever latched it is over.
        internal static void Clear(SessionStatus status) => Latches.TryRemove(Key(status), out _);
    }
}
