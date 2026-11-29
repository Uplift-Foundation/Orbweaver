namespace Orbweaver
{
    // CB-521 round 2: how the near desktop draws another desktop's Muse orb. Pure, so each rule has a
    // case per outcome without a window or settings behind it.
    internal static class MuseOverPeer
    {
        // A peer's Muse orbs are drawn only while this desktop has no Muse link of its own. The same
        // account signed in on both would otherwise draw every orb twice.
        internal static bool ShouldDraw(MuseLinkState ownLink) => ownLink == MuseLinkState.Off;

        // A task wears the cron mark a local one does (a heartbeat is a task too); a chat wears the
        // "another machine" mark every remote orb has.
        internal static SessionKind KindFor(MirrorProtocol.PeerMuse? muse) =>
            muse?.Kind is MirrorProtocol.MuseKindCron or MirrorProtocol.MuseKindHeartbeat
                ? SessionKind.Cron
                : SessionKind.Remote;

        // What the far desktop sent as the orb's detail line, then, for a task, its countdown worded here
        // against this clock (2.14), as the desktop's own hover words it: "next run in <span>" or
        // "next run due", "last run <status> <ago>", then the last run's summary.
        internal static List<string> HoverLines(MirrorProtocol.PeerMuse? muse, DateTime now)
        {
            var lines = new List<string>();
            if (muse is null) return lines;
            if (!string.IsNullOrWhiteSpace(muse.Detail)) lines.Add(muse.Detail!);
            if (muse.Kind == MirrorProtocol.MuseKindChat) return lines;

            if (muse.NextRun is { } nextSeconds)
            {
                var next = DateTimeOffset.FromUnixTimeSeconds(nextSeconds).UtcDateTime;
                lines.Add(next > now ? "next run in " + PaperclipHover.Span(next - now) : "next run due");
            }

            if (!string.IsNullOrEmpty(muse.LastStatus))
            {
                var when = muse.LastRun is { } ranSeconds
                    ? " " + PaperclipHover.Ago(now - DateTimeOffset.FromUnixTimeSeconds(ranSeconds).UtcDateTime)
                    : "";
                lines.Add($"last run {muse.LastStatus}{when}");
            }

            if (!string.IsNullOrWhiteSpace(muse.LastSummary)) lines.Add(muse.LastSummary!);
            return lines;
        }
    }
}
