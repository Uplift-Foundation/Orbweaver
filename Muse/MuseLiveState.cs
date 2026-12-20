using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Orbweaver
{
    // A pure reducer over the records `chat.subscribe` delivers (CB-521): which
    // Muse sessions are working right now. A background task owns the
    // subscription and calls PollNow when Apply says something changed.
    //
    // Measured 2026-11-28 on one real exchange (one message into the main chat,
    // see docs/muse-findings.md): agent.status went online -> working ->
    // responding -> working -> online; task.status pending_init -> running ->
    // completed; delta.message_start, delta.text_append and delta.message_done
    // arrived in that order with the session's id in the payload. So a session is
    // generating while ANY of three sources says so: its agent status is
    // working or responding, its task status is running, or a delta message has
    // started and not finished. Each source is tracked on its own because they
    // overlap and finish at different instants (agent.status went idle 45 ms
    // before task.status completed).
    //
    // What is still assumed: those words came from one run of one account, and
    // a failed, cancelled or waiting run has never been seen. An unknown value
    // is idle, so the worst case is an orb that does not animate, never one
    // stuck generating; a source with no record for GeneratingTimeout falls back
    // to idle as a second guard.
    internal sealed class MuseLiveState
    {
        internal static readonly IReadOnlySet<string> AgentWorking =
            new HashSet<string>(StringComparer.Ordinal) { "working", "responding" };

        internal static readonly IReadOnlySet<string> TaskWorking =
            new HashSet<string>(StringComparer.Ordinal) { "running" };

        internal static readonly TimeSpan GeneratingTimeout = TimeSpan.FromSeconds(120);

        private readonly IReadOnlySet<string> _agentWorking;
        private readonly IReadOnlySet<string> _taskWorking;
        private readonly Dictionary<(string Session, string Source), DateTime> _since = new();
        private readonly object _gate = new();

        // True once sessions.updated has been seen and not yet consumed.
        private bool _refreshWanted;

        internal MuseLiveState(IReadOnlySet<string>? agentWorking = null, IReadOnlySet<string>? taskWorking = null)
        {
            _agentWorking = agentWorking ?? AgentWorking;
            _taskWorking = taskWorking ?? TaskWorking;
        }

        // Folds one record in. `primarySessionId` is the main chat's id, used
        // when a delta record carries no session of its own. Returns whether
        // anything an orb draws, or the session list, changed.
        internal bool Apply(JsonElement record, DateTime now, string? primarySessionId)
        {
            if (record.ValueKind != JsonValueKind.Object) return false;
            if (!record.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.String) return false;
            var payload = record.TryGetProperty("payload", out var p) ? p : default;

            lock (_gate)
            {
                switch (ev.GetString())
                {
                    case "delta.message_start":
                    case "delta.text_append":
                        return Delta(payload, primarySessionId, true, now);
                    case "delta.message_done":
                        return Delta(payload, primarySessionId, false, now);
                    case "sessions.updated":
                        _refreshWanted = true;
                        return true;
                    case "agent.status":
                        return Status(payload, "activity_code", "agent", _agentWorking, now);
                    case "task.status":
                        return Status(payload, "status", "task", _taskWorking, now);
                    default:
                        return false;
                }
            }
        }

        // Whether the session list should be re-read now; reading clears it.
        internal bool TakeRefreshWanted()
        {
            lock (_gate) { var w = _refreshWanted; _refreshWanted = false; return w; }
        }

        // Generating as of `now`: a source with no record for GeneratingTimeout
        // no longer counts, whatever it last said.
        internal bool IsGenerating(string sessionId, DateTime now)
        {
            lock (_gate)
            {
                var live = false;
                foreach (var key in _since.Keys.Where(k => k.Session == sessionId).ToList())
                {
                    if (now - _since[key] <= GeneratingTimeout) live = true;
                    else _since.Remove(key);
                }
                return live;
            }
        }

        private bool Delta(JsonElement payload, string? primary, bool generating, DateTime now)
        {
            var session = SessionOf(payload) ?? primary;
            return session != null && Set(session, "delta", generating, now);
        }

        private bool Status(JsonElement payload, string codeKey, string source, IReadOnlySet<string> working, DateTime now)
        {
            var session = SessionOf(payload);
            if (session == null
                || !payload.TryGetProperty(codeKey, out var code) || code.ValueKind != JsonValueKind.String)
                return false;
            return Set(session, source, working.Contains(code.GetString()!), now);
        }

        private static string? SessionOf(JsonElement payload) =>
            payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(sid.GetString()) ? sid.GetString() : null;

        private bool Set(string session, string source, bool generating, DateTime now)
        {
            var key = (session, source);
            var was = _since.ContainsKey(key);
            if (generating) _since[key] = now;
            else _since.Remove(key);
            return was != generating;
        }
    }
}
