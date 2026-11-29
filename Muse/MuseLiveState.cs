using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Orbweaver
{
    // A pure reducer over the records `chat.subscribe` delivers (CB-521): which
    // Muse sessions are working right now. A background task owns the
    // subscription and calls PollNow when Apply says something changed.
    //
    // What is known and what is not. `delta.text_append`, `delta.message_done`
    // and `sessions.updated` are from muse-cli's notes and have not been
    // watched live here. `agent.status` and `task.status` were measured, but
    // only their idle values (`online`, `pending_init`), so the set of values
    // that mean "working" is EMPTY until a real exchange has been captured, and
    // an unknown value is idle. The worst case is therefore an orb that does not
    // animate, never one stuck generating; a generating state with no further
    // record for GeneratingTimeout falls back to idle as a second guard.
    internal sealed class MuseLiveState
    {
        // Filled from the capture of a real exchange (the lead clears the one
        // send that needs). Instances take their own set so the working path is
        // tested without guessing the production values.
        internal static readonly IReadOnlySet<string> KnownWorkingCodes = new HashSet<string>(StringComparer.Ordinal);

        internal static readonly TimeSpan GeneratingTimeout = TimeSpan.FromSeconds(120);

        private readonly IReadOnlySet<string> _working;
        private readonly Dictionary<string, DateTime> _generatingSince = new(StringComparer.Ordinal);
        private readonly object _gate = new();

        // True once sessions.updated has been seen and not yet consumed.
        private bool _refreshWanted;

        internal MuseLiveState(IReadOnlySet<string>? workingCodes = null) =>
            _working = workingCodes ?? KnownWorkingCodes;

        // Folds one record in. `primarySessionId` is the main chat's id, which
        // the delta records belong to (they carry no session of their own in
        // muse-cli's notes). Returns whether anything an orb draws, or the
        // session list, changed.
        internal bool Apply(JsonElement record, DateTime now, string? primarySessionId)
        {
            if (record.ValueKind != JsonValueKind.Object) return false;
            if (!record.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.String) return false;
            var payload = record.TryGetProperty("payload", out var p) ? p : default;

            lock (_gate)
            {
                switch (ev.GetString())
                {
                    case "delta.text_append":
                        return primarySessionId != null && Set(primarySessionId, true, now);
                    case "delta.message_done":
                        return primarySessionId != null && Set(primarySessionId, false, now);
                    case "sessions.updated":
                        _refreshWanted = true;
                        return true;
                    case "agent.status":
                        return Status(payload, "activity_code", now);
                    case "task.status":
                        return Status(payload, "status", now);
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

        // Generating as of `now`: a session with no record for GeneratingTimeout
        // is idle, whatever it last said.
        internal bool IsGenerating(string sessionId, DateTime now)
        {
            lock (_gate)
            {
                if (!_generatingSince.TryGetValue(sessionId, out var since)) return false;
                if (now - since <= GeneratingTimeout) return true;
                _generatingSince.Remove(sessionId);
                return false;
            }
        }

        private bool Status(JsonElement payload, string codeKey, DateTime now)
        {
            if (payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("session_id", out var sid) || sid.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(sid.GetString())
                || !payload.TryGetProperty(codeKey, out var code) || code.ValueKind != JsonValueKind.String)
                return false;
            return Set(sid.GetString()!, _working.Contains(code.GetString()!), now);
        }

        private bool Set(string sessionId, bool generating, DateTime now)
        {
            var was = _generatingSince.ContainsKey(sessionId);
            if (generating) _generatingSince[sessionId] = now;
            else _generatingSince.Remove(sessionId);
            return was != generating;
        }
    }
}
