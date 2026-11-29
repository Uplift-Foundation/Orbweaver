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

        // What the far desktop says about a dimmed orb ("sign-in expired", ...), as the hover line a
        // local one shows. A live orb has none.
        internal static List<string> HoverLines(MirrorProtocol.PeerMuse? muse) =>
            string.IsNullOrWhiteSpace(muse?.Detail) ? new List<string>() : new List<string> { muse!.Detail! };
    }
}
