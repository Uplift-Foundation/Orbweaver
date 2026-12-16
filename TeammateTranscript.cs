using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Orbweaver
{
    // CB-568: what a teammate's own transcript says of its tool calls, by the calls' ids. Pure.
    internal static class TeammateTranscript
    {
        // A result for exactly this call. Written for a Yes and for a No alike: a refused call
        // gets a result row too (two of two refusals on Claude Code 2.1.348).
        internal static bool HasResult(IEnumerable<string> lines, string toolUseId) =>
            // The id is rare and the rows are long, so almost none is parsed.
            lines.Where(l => l.Contains(toolUseId, StringComparison.Ordinal)).SelectMany(Calls).Any(c => c.IsResult && c.Id == toolUseId);

        // This call is there and has no result. False also when it is not there at all: these rows
        // are the end of a file, and what is not in them has not been seen.
        internal static bool IsOpen(IEnumerable<string> lines, string toolUseId)
        {
            var seen = lines.Where(l => l.Contains(toolUseId, StringComparison.Ordinal)).SelectMany(Calls).Where(c => c.Id == toolUseId).ToList();
            return seen.Count > 0 && !seen.Any(c => c.IsResult);
        }

        // Whether a call in its latest message that made any is still without a result: a call
        // waiting for approval, or one that is running, which a transcript cannot tell apart.
        // The whole message, because it can carry several calls and any of them may be the one.
        internal static bool HasOpenCall(IEnumerable<string> lines)
        {
            var all = lines.SelectMany(Calls).ToList();
            if (all.FindLast(c => !c.IsResult) is not { } last) return false;
            var done = all.Where(c => c.IsResult).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            return all.Any(c => !c.IsResult && c.Message == last.Message && !done.Contains(c.Id));
        }

        private sealed record Call(string Message, string Id, bool IsResult);

        private static IReadOnlyList<Call> Calls(string line)
        {
            if (!line.Contains("\"tool_", StringComparison.Ordinal)) return [];
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("message", out var message)
                    || message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content)
                    || content.ValueKind != JsonValueKind.Array) return [];
                var id = TeamMailbox.Str(message, "id");
                var found = new List<Call>();
                foreach (var block in content.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object))
                    switch (TeamMailbox.Str(block, "type"))
                    {
                        case "tool_use": found.Add(new Call(id, TeamMailbox.Str(block, "id"), false)); break;
                        case "tool_result": found.Add(new Call(id, TeamMailbox.Str(block, "tool_use_id"), true)); break;
                    }
                return found;
            }
            catch (JsonException) { return []; }   // a torn row says nothing
        }
    }
}
