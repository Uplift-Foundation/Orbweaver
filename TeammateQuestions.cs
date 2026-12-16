using System;
using System.Collections.Generic;
using System.IO;

namespace Orbweaver
{
    // CB-562, first commit: the shape the tests are written against, with no behaviour yet.
    internal sealed class TeammateQuestions
    {
        internal static TeammateQuestions? Shared { get; set; }
        internal static readonly TimeSpan UnverifiedFor = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan KeptFor = TimeSpan.FromDays(1);
        internal const long MaxBytes = 1 << 20;

        internal TeammateQuestions(string statusDir, Func<DateTimeOffset> now, Func<string, SessionStatus?> statusFor,
            Func<string, IReadOnlyList<string>?> tailLines) { }

        internal static void StartShared(string statusDir) { }

        internal sealed record Note(string ToolUseId, string SessionId, string? TranscriptPath, string? Name,
            long At, AskFormTranscript.Call Call);

        internal AskFormTranscript.Call? PendingFor(string leadSessionId) => null;

        internal static Note? Parse(string json, string idFromName) => null;
    }
}
