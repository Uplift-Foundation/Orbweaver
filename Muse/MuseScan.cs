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

        // The main chat's orb is keyed by a fixed name, not by its session id: the
        // id is only known once a list has been read, and an expired, sleeping or
        // unreachable first connect has none. ChatHistory(null) and ChatStream(null)
        // already mean "the main chat", so the panel needs no id either.
        internal const string MainKey = "muse:main";

        internal static string KeyFor(string sessionId) => KeyPrefix + sessionId;
        internal static string TaskKeyFor(string taskId) => TaskKeyPrefix + taskId;

        internal const string ExpiredLine = "Muse sign-in expired. Sign in again in Settings";
        internal const string NotSignedInLine = "Not signed in. Sign in from Settings";
        internal const string WakingLine = "Waking your Muse…";

        // The scan's rows for one pass. `sideChats` and `cronMode` are the
        // museSideChats and museCronMode settings.
        internal static IReadOnlyList<SessionManager.ScanEntry> Entries(
            MuseSnapshot snapshot, bool sideChats, ClusterMode cronMode, DateTime now, bool signedIn = true)
        {
            var expired = snapshot.Link == MuseLinkState.SignInExpired;
            var main = snapshot.Chats.FirstOrDefault(c => c.IsPrimary);
            var rows = new List<SessionManager.ScanEntry>();

            // With no list read yet (a cold start that met a dead, sleeping or
            // unreachable link) the main orb is still drawn, from a stand-in, so the
            // user sees why there is nothing else. Off draws nothing at all.
            if (main == null && snapshot.Link != MuseLinkState.Off)
                main = new MuseChat("", "Muse", true, false, false, "idle", "", 0, DateTime.MinValue);

            if (main != null)
            {
                var status = Chat(main, parked: expired, lead: "", snapshot.Link, now, signedIn);
                status.KeptRegardlessOfAge = true;
                // The agent's own name, when /identity gave one, is what the orb and the panel
                // header call it; its picture is the orb's face.
                var identity = snapshot.Identity;
                if (!string.IsNullOrWhiteSpace(identity?.Name)) status.Title = identity!.Name;
                else if (string.IsNullOrWhiteSpace(main.Title)) status.Title = "Muse";
                status.MuseClipState = ClipState(snapshot, main);
                rows.Add(new SessionManager.ScanEntry(MainKey, status, main.LastActivityUtc));
            }

            // A dead sign-in leaves the main orb, dimmed and saying why, and
            // nothing else: the rest would be a picture of a session nobody can
            // reach, which reads as live.
            if (expired) return rows;

            if (sideChats)
            {
                var lead = main != null ? MainKey : "";
                foreach (var chat in snapshot.Chats.Where(c => !c.IsPrimary && !c.Archived))
                {
                    var status = Chat(chat, parked: false, lead, snapshot.Link, now, signedIn);
                    status.KeptRegardlessOfAge = chat.Pinned;
                    status.MuseClipState = ClipState(snapshot, chat);   // a side chat is the same agent, so it wears the same face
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
                        // A schedule is durable: a daily or monthly task whose last run is
                        // older than "Keep orbs for", or one that has never run, is not a husk.
                        KeptRegardlessOfAge = true,
                    };
                    status.StatusDetail = status.HoverLines.Count > 0 ? status.HoverLines[0] : null;
                    rows.Add(new SessionManager.ScanEntry(
                        TaskKeyFor(task.Id), status, task.LastRunUtc ?? DateTime.MinValue));
                }
            }
            return rows;
        }

        // Which clip a chat's face plays. The main orb is waking while the VM wakes, working while
        // it generates, waiting_for_subagents while it is idle but a side chat is generating (the
        // helpers it started), and idle otherwise. A side chat is working or idle.
        internal static string ClipState(MuseSnapshot s, MuseChat c)
        {
            if (!c.IsPrimary) return c.State == "generating" ? "working" : "idle";
            if (s.Link == MuseLinkState.Waking) return "waking";
            if (c.State == "generating") return "working";
            return s.Chats.Any(o => !o.IsPrimary && !o.Archived && o.State == "generating") ? "waiting_for_subagents" : "idle";
        }

        private static SessionStatus Chat(MuseChat c, bool parked, string lead, MuseLinkState link, DateTime now, bool signedIn)
        {
            var lines = new List<string>();
            // An empty store and a lapsed sign-in both arrive as SignInExpired; the
            // store is what tells them apart, and "expired" is wrong for one never made.
            if (parked) lines.Add(signedIn ? ExpiredLine : NotSignedInLine);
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

        // The cadence word as a user reads it; one this app does not know is shown as sent.
        internal static string CadenceWords(string kind) => kind.ToLowerInvariant() switch
        {
            "runonce" => "runs once",
            "interval" => "repeats on an interval",
            "cron" => "on a schedule",
            _ => kind,
        };

        // The line Settings shows: the snapshot's own text, except that an empty
        // sign-in store is "Not signed in" whatever the link last said.
        internal static string StatusLine(MuseSnapshot snapshot, bool signedIn) =>
            !signedIn ? "Not signed in" : snapshot.StatusText;

        // Cadence, next run, then the last run's status and summary; each line
        // omitted when there is nothing to say.
        internal static IReadOnlyList<string> TaskLines(MuseTask t, DateTime now)
        {
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(t.CadenceKind)) lines.Add(CadenceWords(t.CadenceKind));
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
