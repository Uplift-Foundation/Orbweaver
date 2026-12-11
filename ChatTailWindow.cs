using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbweaver
{
    // CB-552: how far back a chat's first load reads, one rule for the local panel and the peer mirror.
    //
    // A transcript is mostly rows no panel shows, and since CB-552 a picture Read row alone is 500-600 KB (the
    // bytes are written twice), so a fixed tail window can hold nothing but the newest picture's row and lose the
    // reply under it. The window therefore doubles while it is short of conversation, up to 8 MiB, which is the
    // mirror's long-standing rule (RemoteMirrorServer's Grow) lifted out so both readers share it.
    //
    // Picture turns do not count toward "enough": a reply naming ten pictures is one turn of conversation, and a
    // window counted in pictures opens a picture-heavy session on two replies of text.
    internal static class ChatTailWindow
    {
        internal const int EnoughTurnsToOpenOn = 40;
        internal const long MaxTailBytes = 8L * 1024 * 1024;

        // A row that is only a picture: a path picture, or inline bytes with no words.
        internal static bool IsPictureTurn(ChatTurn turn) =>
            turn.PicturePath is not null || (turn.ImageBytes is not null && string.IsNullOrEmpty(turn.Text));

        internal static int ConversationTurns(IEnumerable<ChatTurn> turns) => turns.Count(t => !IsPictureTurn(t));

        // Doubles `span` from `best` while the window is short of conversation, has not reached the start of the
        // file and is under the cap. `fits` lets a reader with its own limit (the mirror's chunk) stop early and keep
        // the last window that fitted.
        internal static T Grow<T>(long span, T best, Func<long, T> read, Func<T, long> from, Func<T, int> conversation,
            Func<T, bool>? fits = null)
        {
            while (span < MaxTailBytes && from(best) > 0 && conversation(best) < EnoughTurnsToOpenOn)
            {
                span = Math.Min(span * 2, MaxTailBytes);
                var bigger = read(span);
                if (fits is not null && !fits(bigger)) break;
                best = bigger;
            }
            return best;
        }
    }
}
