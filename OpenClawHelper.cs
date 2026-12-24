using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // CB-591: the decisions about an OpenClaw helper, a session another session
    // started with sessions_spawn. Pure: no statics, no settings, no socket.
    // Which rows are helpers, whether one is still running, whose it is, where
    // it hangs on the board, and what its label says its name is.
    internal static class OpenClawHelper
    {
        // The row says so, or the key does: `agent:<id>:subagent:<uuid>`.
        internal static bool Is(string key, string? classification)
        {
            if (string.Equals(classification, "subagent", StringComparison.OrdinalIgnoreCase)) return true;

            var parts = key.Split(':');
            return parts.Length >= 4 && parts[0] == "agent"
                && string.Equals(parts[2], "subagent", StringComparison.OrdinalIgnoreCase);
        }

        // Who started it, as the key of that session's orb. A cron's run is
        // listed as `…:cron:<id>:run:<run>` but drawn as `…:cron:<id>`.
        internal static string? ParentOf(JsonElement row)
        {
            var key = Str(row, "spawnedBy") ?? Str(row, "parentSessionKey") ?? Str(row, "controlOwnerSessionKey");
            if (string.IsNullOrEmpty(key)) return null;

            var run = key.IndexOf(":run:", StringComparison.Ordinal);
            return run > 0 ? key[..run] : key;
        }

        // Whether the run is still going. A true flag wins over everything,
        // because an orchestrator's own turn can be "done" while its run waits
        // on helpers of its own. Without one, anything that says the run ended
        // is believed, and two flags that are present and false are too. A row
        // with none of that (the flags are not on every row) is taken as running,
        // unless it names a status that is not an active one.
        internal static bool RowSaysRunning(JsonElement row)
        {
            var sub = Flag(row, "hasActiveSubagentRun");
            var run = Flag(row, "hasActiveRun");
            if (sub == true || run == true) return true;

            if (EndedAt(row) is not null) return false;
            if (string.Equals(Str(row, "subagentRunState"), "historical", StringComparison.OrdinalIgnoreCase))
                return false;
            if (sub == false && run == false) return false;

            return Str(row, "status")?.ToLowerInvariant() is null or "running" or "queued" or "pending" or "starting";
        }

        internal static DateTime? EndedAt(JsonElement row) => Time(row, "endedAt");

        // The run tracker (fed by live events) may still call a helper working
        // while the list says it has finished. The newer of the two is right:
        // an event after the row's end is a run that has started since.
        internal static bool IsRunning(JsonElement row, DateTime? lastWorkEvent)
        {
            if (RowSaysRunning(row)) return true;
            if (lastWorkEvent is not { } seen) return false;

            var ended = EndedAt(row) ?? Time(row, "lastActivityAt") ?? Time(row, "updatedAt");
            return ended is not null && seen > ended;
        }

        // "Mags: team check-in" -> ("Mags", "mags"). The slug goes into a path
        // on the gateway, so it is letters, digits and hyphens and nothing else.
        // A label with no colon, or nothing usable before it, names nobody.
        internal static (string Name, string Slug)? NameFromLabel(string? label)
        {
            if (label is null) return null;

            var colon = label.IndexOf(':');
            if (colon <= 0) return null;

            var name = label[..colon].Trim();
            var slug = new StringBuilder();
            foreach (var c in name.ToLowerInvariant())
            {
                if (char.IsAsciiLetterOrDigit(c)) slug.Append(c);
                else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
            }

            var text = slug.ToString().TrimEnd('-');
            return text.Length is 0 or > MaxSlug ? null : (name, text);
        }

        internal const int MaxSlug = 48;

        // Where a running helper hangs. `parents` maps each helper to who started
        // it; `finished` are helpers whose run is over; `hidden` are sessions the
        // user's heartbeat/cron/native settings keep off the board; `drawn` are
        // the non-helper sessions that have an orb.
        //
        // Hidden anywhere up the chain hides the helper, because that setting is
        // the user's choice. Otherwise the nearest ancestor that is not a finished
        // helper, if it has an orb; otherwise that agent's most recently active
        // orb; otherwise nothing, and the helper is drawn unlinked. A helper that
        // is itself running and holds an orb counts as one of `drawn`.
        internal static (bool Hidden, string? Lead) Place(
            string key,
            IReadOnlyDictionary<string, string?> parents,
            IReadOnlySet<string> finished,
            IReadOnlySet<string> hidden,
            IReadOnlySet<string> runningHelpers,
            IReadOnlyList<(string Key, DateTime Activity)> drawn)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { key };
            string? link = null;

            for (var p = parents.GetValueOrDefault(key); p is not null && seen.Add(p); p = parents.GetValueOrDefault(p))
            {
                if (hidden.Contains(p)) return (true, null);
                if (link is null && !finished.Contains(p)) link = p;
            }

            if (link is not null && (runningHelpers.Contains(link) || drawn.Any(d => d.Key == link)))
                return (false, link);

            var agent = OpenClawSessions.AgentIdOf(link ?? parents.GetValueOrDefault(key) ?? key);
            var fallback = drawn
                .Where(d => OpenClawSessions.AgentIdOf(d.Key) == agent)
                .OrderByDescending(d => d.Activity)
                .ThenBy(d => d.Key, StringComparer.Ordinal)
                .Select(d => d.Key)
                .FirstOrDefault();

            return (false, fallback);
        }

        // Every session some running helper descends from.
        internal static HashSet<string> Ancestors(
            IEnumerable<string> runningHelpers, IReadOnlyDictionary<string, string?> parents)
        {
            var held = new HashSet<string>(StringComparer.Ordinal);
            foreach (var helper in runningHelpers)
                for (var p = parents.GetValueOrDefault(helper); p is not null && held.Add(p); p = parents.GetValueOrDefault(p))
                {
                }

            return held;
        }

        private static bool? Flag(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.ValueKind == JsonValueKind.True
                : null;

        private static DateTime? Time(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt64(out var ms) && ms > 0 && ms < 253402300800000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                : null;

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.SafeString() : null;
    }
}
