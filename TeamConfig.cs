using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Orbweaver
{
    // CB-568: what a team's own config.json says about who is in it: the lead's session
    // id, which is the only thing that ties a mailbox to an orb, the lead's process, and
    // the members. The folder's name is not used for that: `session-` and eight
    // characters of the lead's id was true of every recording and is still only an
    // observation, and eight characters are not an id.
    internal sealed record TeamConfig(string LeadSessionId, int LeadPid, IReadOnlyList<TeamConfig.Member> Members)
    {
        // Backend is "in-process" for the lead and for a teammate inside its process,
        // and "tmux" for one in its own pane.
        internal sealed record Member(string Name, string Backend);

        internal const string FileName = "config.json";
        internal const long MaxBytes = 1 << 20;

        // Null when the text is not a config or names no usable lead. LeadPid is 0 when
        // it names none: 13 of the 45 configs on one Mac had no `leadProcess`.
        internal static TeamConfig? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                var lead = TeamMailbox.Str(root, "leadSessionId");
                if (!AskRequestFile.SessionShape.IsMatch(lead)) return null;

                var pid = root.TryGetProperty("leadProcess", out var process) && process.ValueKind == JsonValueKind.Object
                    && process.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) && n > 0 ? n : 0;

                var members = new List<Member>();
                if (root.TryGetProperty("members", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var m in list.EnumerateArray())
                    {
                        var name = m.ValueKind == JsonValueKind.Object ? TeamMailbox.Str(m, "name") : "";
                        if (name.Length > 0) members.Add(new Member(name, TeamMailbox.Str(m, "backendType")));
                    }
                return new TeamConfig(lead, pid, members);
            }
            catch (JsonException) { return null; }
        }

        // Reads a team folder's config, again only when the file has changed. Every rule
        // that asks runs each two seconds, and a config changes when a member joins.
        internal sealed class Reader
        {
            private readonly object _gate = new();
            private readonly Dictionary<string, (long Length, DateTime Written, TeamConfig? Config)> _seen = new(StringComparer.Ordinal);

            // Null when there is none or it cannot be read just now. Those are different things to
            // whoever decides that a team is over, which is what Exists is for.
            internal TeamConfig? Read(string teamFolder)
            {
                var file = new FileInfo(Path.Combine(teamFolder, FileName));
                if (!file.Exists) { lock (_gate) _seen.Remove(teamFolder); return null; }
                var (length, written) = (file.Length, file.LastWriteTimeUtc);
                lock (_gate)
                    if (_seen.TryGetValue(teamFolder, out var seen) && seen.Length == length && seen.Written == written) return seen.Config;
                // A failed read is not remembered: the file is the same next time and may be readable.
                if (TeamMailboxWatch.ReadShared(file.FullName) is not { } text) return null;
                var config = Parse(text);
                lock (_gate) _seen[teamFolder] = (length, written, config);
                return config;
            }

            internal static bool Exists(string teamFolder) => File.Exists(Path.Combine(teamFolder, FileName));

            // Every team under a `teams` folder whose lead is still running. Dozens of finished
            // teams pile up in there; each costs a look at one file's date, and no more.
            internal IReadOnlyList<(string Folder, TeamConfig Config)> LiveTeams(string teamsFolder, Func<int, bool> alive)
            {
                var live = new List<(string, TeamConfig)>();
                try
                {
                    foreach (var team in Directory.GetDirectories(teamsFolder))
                        if (Read(team) is { LeadPid: > 0 } config && alive(config.LeadPid)) live.Add((team, config));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* none, until the next look */ }
                return live;
            }
        }
    }
}
