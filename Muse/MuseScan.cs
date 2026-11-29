using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbweaver
{
    // What the scan draws for Muse (CB-521), as a pure function of the poll
    // loop's snapshot. SessionManager only calls Entries; every rule about which
    // orb exists and what it says lives here so each one is a unit test.
    //
    // Three kinds of orb, all keyed "muse:...": the main chat, a side chat
    // (a thread, drawn as a member of the main chat's team) and a scheduled
    // task (a cron orb, or a heartbeat orb for the heartbeat schedule).
    internal static class MuseScan
    {
        internal const string KeyPrefix = "muse:";
        internal const string TaskKeyPrefix = "muse:task:";

        internal static string KeyFor(string sessionId) => KeyPrefix + sessionId;
        internal static string TaskKeyFor(string taskId) => TaskKeyPrefix + taskId;

        internal const string ExpiredLine = "Muse sign-in expired. Re-import in Settings";
        internal const string WakingLine = "Waking your Muse…";

        // The scan's rows for one pass. `sideChats` and `cronMode` are the
        // museSideChats and museCronMode settings.
        internal static IReadOnlyList<SessionManager.ScanEntry> Entries(
            MuseSnapshot snapshot, bool sideChats, ClusterMode cronMode, DateTime now)
        {
            var expired = snapshot.Link == MuseLinkState.SignInExpired;
            var main = snapshot.Chats.FirstOrDefault(c => c.IsPrimary);
            var rows = new List<SessionManager.ScanEntry>();

            if (main != null)
            {
                var status = Chat(main, parked: expired, lead: "", snapshot.Link, now);
                status.KeptRegardlessOfAge = true;
                if (string.IsNullOrWhiteSpace(main.Title)) status.Title = "Muse";
                rows.Add(new SessionManager.ScanEntry(KeyFor(main.SessionId), status, main.LastActivityUtc));
            }

            // A dead sign-in leaves the main orb, dimmed and saying why, and
            // nothing else: the rest would be a picture of a session nobody can
            // reach, which reads as live.
            if (expired) return rows;

            if (sideChats)
            {
                var lead = main != null ? KeyFor(main.SessionId) : "";
                foreach (var chat in snapshot.Chats.Where(c => !c.IsPrimary && !c.Archived))
                {
                    var status = Chat(chat, parked: false, lead, snapshot.Link, now);
                    status.KeptRegardlessOfAge = chat.Pinned;
                    rows.Add(new SessionManager.ScanEntry(KeyFor(chat.SessionId), status, chat.LastActivityUtc));
                }
            }

            if (cronMode != ClusterMode.Hidden)
            {
                foreach (var task in snapshot.Tasks.Where(t => t.Enabled))
                {
                    var status = new SessionStatus
                    {
                        Source = SessionSource.Muse,
                        Kind = SessionKind.Cron,
                        Heartbeat = task.IsHeartbeat,
                        State = "idle",
                        Title = task.Title,
                        Cwd = "",
                        Presence = OrbPresence.Present,
                        HoverLines = TaskLines(task, now),
                    };
                    status.StatusDetail = status.HoverLines.Count > 0 ? status.HoverLines[0] : null;
                    rows.Add(new SessionManager.ScanEntry(
                        TaskKeyFor(task.Id), status, task.LastRunUtc ?? DateTime.MinValue));
                }
            }
            return rows;
        }

        private static SessionStatus Chat(MuseChat c, bool parked, string lead, MuseLinkState link, DateTime now)
        {
            var lines = new List<string>();
            if (parked) lines.Add(ExpiredLine);
            else if (link == MuseLinkState.Waking && c.IsPrimary) lines.Add(WakingLine);
            else if (!string.IsNullOrWhiteSpace(c.Snippet)) lines.Add(c.Snippet);

            var status = new SessionStatus
            {
                Source = SessionSource.Muse,
                Kind = SessionKind.Unknown,
                State = parked ? "idle" : c.State == "generating" ? "generating" : "idle",
                Title = c.Title,
                Cwd = "",
                Lead = lead,
                Presence = parked ? OrbPresence.Parked : OrbPresence.Present,
                HoverLines = lines,
            };
            status.StatusDetail = lines.Count > 0 ? lines[0] : null;
            return status;
        }

        // Cadence, next run, then the last run's status and summary; each line
        // omitted when there is nothing to say.
        internal static IReadOnlyList<string> TaskLines(MuseTask t, DateTime now)
        {
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(t.CadenceKind)) lines.Add(t.CadenceKind);
            if (t.NextRunUtc is { } next)
                lines.Add(next > now ? "next run in " + PaperclipHover.Span(next - now) : "next run due");
            if (!string.IsNullOrEmpty(t.LastRunStatus))
            {
                var when = t.LastRunUtc is { } ran ? " " + PaperclipHover.Ago(now - ran) : "";
                lines.Add($"last run {t.LastRunStatus}{when}");
            }
            if (!string.IsNullOrWhiteSpace(t.LastRunSummary)) lines.Add(t.LastRunSummary!);
            return lines;
        }
    }
}
