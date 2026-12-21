using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-583: what the machine that owns a session does with a message that arrives with
    // pictures: check them, keep the good ones as files, and hand the caption and the file
    // paths to the session the way a local paste does.
    //
    // **Deliberately free of anything that draws.** No window, no panel, no settings, no
    // Avalonia: it takes bytes and a pair of delivery routes and answers with a result. The
    // phone follow-up reuses it as it is, behind a relay frame instead of the peer link's PICS,
    // and a handler that reached for the desktop's UI would have to be pulled apart first.
    //
    // The text always gets through (CLAUDE.md, "A message always gets through"). A picture that
    // fails the check is named in the result and the caption and the other pictures still go;
    // a session that cannot take pictures (hosted by Claude Desktop) gets the caption alone;
    // and a route that fails hands the same line to the next one.
    internal static class PictureSendHandler
    {
        // One way of getting a line to the session. Ok, or a code from MirrorProtocol (the same
        // ones INPUT answers with) and the far reason where there is one.
        internal readonly record struct RouteResult(
            bool Ok, string? Code = null, string? Why = null, string? AgentStatus = null, string? Via = null);

        // The two routes the far side already has for text, in the order it tries them: typed
        // into the session's terminal, then handed to its own messaging socket. A null route is
        // one this session does not have.
        internal sealed record Routes(
            Func<string, Task<RouteResult>>? Type,
            Func<string, Task<RouteResult>>? Message);

        // Error is null when the line was delivered. Via is the route that carried it (a
        // MirrorProtocol.Via* word). Rejected lists the pictures that did not arrive by their
        // position in the message, and Paths holds the files that were kept, in order.
        internal sealed record Result(
            string? Error, string? Why, string? Via, string? AgentStatus,
            IReadOnlyList<(int Index, string Code)> Rejected, IReadOnlyList<string> Paths)
        {
            public bool Delivered => Error is null;
        }

        // Whether a session is one that can read a picture from a path: a claude, codex or grok this machine runs in
        // its own terminal. Claude Desktop's own sessions have no terminal and take no path. One answer for the
        // peer roster's `pic`, the phone roster's `pics` and every handler call, so they cannot drift (CB-584).
        internal static bool TakesPictures(SessionStatus status) => status.IsLocalCli && !status.IsDesktopHosted;

        // takesPictures is false for a session that cannot read a path (Claude Desktop's own):
        // every picture is then refused as no_pictures and the caption goes alone. save writes
        // one picture's bytes under the kind KindOf named and returns its path, or null.
        public static async Task<Result> HandleAsync(
            string caption, IReadOnlyList<byte[]> pictures, bool takesPictures,
            Func<byte[], string, string?> save, Routes routes)
        {
            var rejected = new List<(int, string)>();
            var paths = new List<string>();

            var reasons = PeerPictures.Screen(Sizes(pictures));
            for (var i = 0; i < pictures.Count; i++)
            {
                if (!takesPictures) { rejected.Add((i, PeerPictures.NoPictures)); continue; }
                if (reasons[i] is { } over) { rejected.Add((i, over)); continue; }

                // The bytes decide, never a name or a type that came with them.
                if (PeerPictures.KindOf(pictures[i]) is not { } kind) { rejected.Add((i, PeerPictures.NotPicture)); continue; }

                string? kept;
                try { kept = save(pictures[i], kind); }
                catch { kept = null; }

                if (kept is null) rejected.Add((i, PeerPictures.Unsaved));
                else paths.Add(kept);
            }

            var line = PeerPictures.TypedLine(caption, paths);

            // Nothing a person wrote and nothing usable attached: there is nothing to type, and
            // typing an empty line into a terminal would press Enter on whatever is there.
            if (line.Length == 0)
                return new Result(MirrorProtocol.ErrBadPicture, null, null, null, rejected, paths);

            RouteResult? failed = null;
            foreach (var route in new[] { routes.Type, routes.Message })
            {
                if (route is null) continue;

                RouteResult attempt;
                try { attempt = await route(line).ConfigureAwait(false); }
                catch { attempt = new RouteResult(false, MirrorProtocol.ErrDeliverFailed); }

                if (attempt.Ok) return new Result(null, null, attempt.Via, attempt.AgentStatus, rejected, paths);

                // The first refusal is the one the person is told: it is from the route that
                // would have been used had the next one not been there.
                failed ??= attempt;
            }

            return new Result(failed?.Code ?? MirrorProtocol.ErrNoPane, failed?.Why, null, null, rejected, paths);
        }

        private static IReadOnlyList<long> Sizes(IReadOnlyList<byte[]> pictures)
        {
            var sizes = new long[pictures.Count];
            for (var i = 0; i < sizes.Length; i++) sizes[i] = pictures[i].LongLength;
            return sizes;
        }
    }
}
