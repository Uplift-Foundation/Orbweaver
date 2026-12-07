using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-534: the one rule for a re-read of the newest events that has to reach back to what a holder already has. A
    // read that stops short of it (more events since the last one than the page held) would leave a silent hole, so it
    // pages back with before_seq until it reaches what is held, or gives up at GapReadLimit messages and says Reset:
    // the caller then starts over from the newest page. before_seq, not a larger limit, because Muse returns at most 200
    // events whatever the limit. MuseRemoteThread (phones) and MuseChatSession (the desktop panel) both read through it.
    internal static class MuseCatchUp
    {
        // A re-read that does not reach back to what is held is widened until it does, up to this many events.
        internal const int GapReadLimit = 800;

        internal readonly record struct Result(List<MuseMessage> Messages, bool More, long RawOldest, bool Reset);

        // `messages`, `more` and `rawOldest` are the newest page as already read; `heldNewest` is the newest seq the
        // holder has (negative when it holds nothing, which needs no reaching back).
        internal static async Task<Result> ReachBackAsync(
            IMuseGateway gw, string? muse, int pageSize, long heldNewest,
            List<MuseMessage> messages, bool more, long rawOldest, CancellationToken ct)
        {
            var newestPage = messages;
            var newestRaw = rawOldest;
            while (heldNewest >= 0 && more && messages.Count > 0 && messages.Min(m => m.Seq) > heldNewest)
            {
                if (messages.Count >= GapReadLimit) return new Result(newestPage, true, newestRaw, true);
                var back = (await gw.RequestAsync(MuseRoutes.ChatHistory(muse, pageSize, rawOldest), ct).ConfigureAwait(false)).Result();
                var page = MuseHistory.Parse(back, out var pageMore);
                var pageOldest = MuseHistory.OldestSeq(back);
                if (pageOldest == long.MaxValue) { more = false; break; }
                messages = page.Concat(messages).ToList();
                rawOldest = pageOldest;
                more = pageMore;
            }
            return new Result(messages, more, rawOldest, false);
        }
    }
}
