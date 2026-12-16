using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Orbweaver
{
    // CB-560: the production seams of the ask store, kept apart from AskRequests so the
    // store itself never touches the app's own folders. What the app knows of a session
    // is its status file (<status dir>/<session id>.txt, in either the current or the
    // legacy folder) and the process that file names.
    internal static class AskSessionFacts
    {
        // Gone: no status file in either folder. Idle: the file says so (not an ending,
        // see AskOverRule.IdleEndsRequest). ProcessDead: the file names a session process
        // and it is not running. A file that cannot be read says nothing: not gone, not dead.
        internal static AskOverRule.Facts Read(IEnumerable<string> statusDirs, string sessionId, Func<int, bool> alive)
        {
            if (!AskRequestFile.SessionShape.IsMatch(sessionId)) return new(true, false, false, null);
            foreach (var dir in statusDirs)
            {
                var file = Path.Combine(dir, sessionId + ".txt");
                if (!File.Exists(file)) continue;
                try
                {
                    var status = JsonSerializer.Deserialize<SessionStatus>(File.ReadAllText(file));
                    if (status is null) return new(false, false, false, null);
                    return new(false, status.State == "idle", status.SessionPid > 0 && !alive(status.SessionPid),
                        string.IsNullOrEmpty(status.TranscriptPath) ? null : status.TranscriptPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    return new(false, false, false, null);
                }
            }
            return new(true, false, false, null);
        }
    }
}
