using System;
using System.Collections.Generic;

namespace Orbweaver
{
    // What the Muse poll loop publishes and the scan, the chat panels and the
    // Settings status line read (CB-521). Declared here, not in MuseContracts.cs,
    // because the plan makes Engineer C the owner of these four.
    internal enum MuseLinkState { Off, Connecting, Connected, Waking, SignInExpired, Unreachable }

    internal sealed record MuseChat(
        string SessionId, string Title, bool IsPrimary, bool Pinned, bool Archived,
        string State,                      // "idle" | "generating"
        string Snippet, int Unread, DateTime LastActivityUtc);

    internal sealed record MuseTask(
        string Id, string Title, bool Enabled, bool IsHeartbeat, string CadenceKind,
        DateTime? NextRunUtc, string? LastRunStatus, string? LastRunSummary, DateTime? LastRunUtc);

    internal sealed record MuseSnapshot(
        MuseLinkState Link, string StatusText,
        IReadOnlyList<MuseChat> Chats, IReadOnlyList<MuseTask> Tasks, MuseIdentity? Identity = null)
    {
        internal static readonly MuseSnapshot Empty =
            new(MuseLinkState.Off, "", Array.Empty<MuseChat>(), Array.Empty<MuseTask>());
    }
}
