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

        // What the row says about the run. Unknown is a row with no evidence
        // either way: not every row carries the flags, and a gateway that sent
        // none of them must not leave finished helpers on screen for ever.
        internal enum Run { Running, Unknown, Finished }

        // A true flag wins over everything, because an orchestrator's own turn
        // can be "done" while its run waits on helpers of its own. Then an end
        // time or a historical run state; then an active status, which is real
        // evidence even beside two false flags; then those false flags, or any
        // other status. An absent flag or status says nothing.
        internal static Run RowSays(JsonElement row)
        {
            var sub = Flag(row, "hasActiveSubagentRun");
            var run = Flag(row, "hasActiveRun");
            if (sub == true || run == true) return Run.Running;

            if (EndedAt(row) is not null) return Run.Finished;
            if (string.Equals(Str(row, "subagentRunState"), "historical", StringComparison.OrdinalIgnoreCase))
                return Run.Finished;

            var status = Str(row, "status")?.ToLowerInvariant();
            if (status is "running" or "queued" or "pending" or "starting") return Run.Running;
            if (sub == false && run == false) return Run.Finished;

            return status is null ? Run.Unknown : Run.Finished;
        }

        internal static DateTime? EndedAt(JsonElement row) => Time(row, "endedAt");

        // A live event counts only for a row that says nothing at all about its
        // run. Otherwise the row alone decides: events are stamped by this
        // desktop's clock and rows by the gateway's, so comparing the two kept a
        // finished helper drawn when the clocks differed and its end event was
        // missed. A helper started again shows on the next poll.
        internal static Run StateOf(JsonElement row, DateTime? lastWorkEvent) =>
            lastWorkEvent is not null && SaysNothing(row) ? Run.Running : RowSays(row);

        private static bool SaysNothing(JsonElement row) =>
            Flag(row, "hasActiveSubagentRun") is null && Flag(row, "hasActiveRun") is null
            && Str(row, "subagentRunState") is null && Str(row, "status") is null && EndedAt(row) is null;

        // "Mags: team check-in" -> ("Mags", "mags"). The part before the colon
        // is taken as a name only if it is letters, digits, spaces, hyphens and
        // apostrophes; anything else keeps the whole label, rather than having
        // the junk stripped and landing on somebody's persona. The slug goes into
        // a path on the gateway, so it is letters, digits and hyphens.
        internal static (string Name, string Slug)? NameFromLabel(string? label)
        {
            if (label is null) return null;

            var colon = label.IndexOf(':');
            if (colon <= 0) return null;

            var name = label[..colon].Trim();
            if (!name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '\'' or '\u2019')) return null;

            var slug = new StringBuilder();
            foreach (var c in name.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) slug.Append(c);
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
        // `notVisible` are orbs the user hid by hand: still the parent to link to
        // (the helper hides with its lead) but never the fallback.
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
            IReadOnlyList<(string Key, DateTime Activity)> drawn,
            IReadOnlySet<string>? notVisible = null)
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
                .Where(d => OpenClawSessions.AgentIdOf(d.Key) == agent && notVisible?.Contains(d.Key) != true)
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
