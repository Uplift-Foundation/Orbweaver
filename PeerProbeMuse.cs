namespace Orbweaver
{
    // The decisions of `peer-probe ... muse-chat` (CB-521): what it asks, when a send is allowed, and what a
    // run prints. Pure, so each is a unit case; the tool only drives the shipped client and prints these lines.
    //
    // **It prints counts, indexes, sizes and hashes and never a word of the chat.** Its output is pasted into
    // tickets, and a Muse conversation is somebody's private content.
    internal static class PeerProbeMuse
    {
        internal const string AllowSendEnv = "PEER_PROBE_ALLOW_MUSE_SEND";

        internal const string Usage =
            "muse-chat [<route>|main] [--send <text>]\n" +
            "  opens a far Muse chat through the same near-side client the panel uses and prints counts only:\n" +
            "  the turns in the first window and their row indexes, how many name a picture, the first picture's\n" +
            "  size and sha256 (fetched with MEDIA), and a load of older pages down to row 0.\n" +
            "  <route> is a roster route (muse:main, muse:<id>, muse:task:<id>); `main` is muse:main.\n" +
            "  --send sends one message and prints only the outcome code. It does nothing unless the environment\n" +
            "  variable " + AllowSendEnv + "=1 is set, because a send is a real message on a real account.";

        internal readonly record struct Request(string Route, string? SendText);

        // Arguments after "muse-chat". A null request is a usage error, with the reason.
        internal static (Request? Request, string? Error) Parse(IReadOnlyList<string> args, Func<string, string?> env)
        {
            string? route = null, send = null;
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == "--send")
                {
                    if (i + 1 >= args.Count) return (null, "--send needs the text to send");
                    send = args[++i];
                }
                else if (route is null) route = args[i];
                else return (null, "muse-chat takes at most one route");
            }

            route = route is null or "main" ? MuseScan.MainKey : route;
            if (!route.StartsWith("muse:", StringComparison.Ordinal)) return (null, $"'{route}' is not a Muse route (muse:main, muse:<id> or muse:task:<id>)");

            if (send is not null && env(AllowSendEnv) != "1")
                return (null, $"--send is refused: set {AllowSendEnv}=1 to send a real message on the far desktop's account");

            return (new Request(route, send), null);
        }

        // Everything the first window says, by number.
        internal static IReadOnlyList<string> DescribeWindow(long from, IReadOnlyList<MirrorProtocol.MirrorTurn> turns) =>
        [
            $"window turns={turns.Count} first_index={(turns.Count == 0 ? "none" : from.ToString())} last_index={(turns.Count == 0 ? "none" : (from + turns.Count - 1).ToString())}",
            $"window pictures={turns.Count(t => !string.IsNullOrEmpty(t.Picture))}",
            $"window roles user={turns.Count(t => t.Role == "user")} assistant={turns.Count(t => t.Role == "assistant")} system={turns.Count(t => t.Role == "system")}",
        ];

        internal static string DescribePicture(byte[]? bytes) =>
            bytes is null ? "picture fetched=no" : $"picture fetched=yes bytes={bytes.Length} sha256={PeerProbeFile.Sha256(bytes)}";

        // One line for the whole walk back through older pages.
        internal static string DescribeOlder(int pages, int rows, int renumbers, bool reachedStart, long startIndex) =>
            $"older pages={pages} rows={rows} renumbers={renumbers} reached_start={(reachedStart ? "yes" : "no")} oldest_index={startIndex}";

        // What a send came back as: the code the far desktop answered with, or "sent".
        internal static string DescribeSend(string? errorCode) => $"send outcome={(errorCode ?? "sent")}";
    
        // The run itself, against the shipped client the panel uses. `print` gets the report lines (counts,
        // indexes, sizes and hashes, never chat text) and `fail` the reasons. A send happens only when Parse
        // allowed it, and prints only its outcome code. Returns the exit code.
        internal static async Task<int> RunAsync(
            RemoteMirrorClient client, Request request, Action<string> print, Action<string> fail,
            Func<TimeSpan, Task>? pause = null)
        {
            var route = request.Route;
            var entry = client.Known().Select(k => k.Entry).FirstOrDefault(e => e.Route == route);
            if (entry is null || !string.Equals(entry.Cli, MirrorProtocol.CliMuse, StringComparison.OrdinalIgnoreCase))
            {
                fail("that route is not a Muse entry on this machine's roster.");
                return 1;
            }

            print($"entry kind={entry.Muse?.Kind ?? "chat"} send={(entry.Muse?.Send == true ? "on" : "off")} parked={(entry.Parked == true ? "yes" : "no")}");

            var windows = new List<RemoteMirrorClient.MirrorRows>();
            client.Delivered += rows => { if (rows.Mode == RemoteMirrorClient.MirrorDelivery.Window) lock (windows) windows.Add(rows); };

            var started = DateTime.UtcNow;
            if (!await client.OpenAsync(route).ConfigureAwait(false))
            {
                fail($"no live view of {route} after {(DateTime.UtcNow - started).TotalMilliseconds:0}ms");
                return 1;
            }

            RemoteMirrorClient.MirrorRows first;
            lock (windows)
            {
                if (windows.Count == 0) { fail("opened, but no window was delivered."); return 1; }
                first = windows[^1];
            }

            print($"opened in {(DateTime.UtcNow - started).TotalMilliseconds:0}ms gen={first.Gen}");
            foreach (var line in DescribeWindow(first.From, first.Turns)) print(line);

            print(first.Turns.FirstOrDefault(t => !string.IsNullOrEmpty(t.Picture)) is { } picture
                ? DescribePicture(await client.FetchMuseMediaAsync(route, picture.Picture!).ConfigureAwait(false))
                : "picture none on the first window");

            // Older pages until there are none. A load that reaches the start renumbers the chat, which the
            // client answers by refetching the tail (a new window), so a null page with a new window is a
            // renumber and the rows then held are the whole chat.
            int pages = 0, rowsHeld = first.Turns.Count, renumbers = 0;
            for (var guard = 0; guard < 60 && client.HasMore(route); guard++)
            {
                int windowsBefore;
                lock (windows) windowsBefore = windows.Count;
                var page = await client.LoadOlderAsync(route).ConfigureAwait(false);
                if (page is not null) { pages++; rowsHeld += page.Count; continue; }

                var until = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < until)
                {
                    lock (windows) { if (windows.Count > windowsBefore) break; }
                    await (pause ?? Task.Delay)(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
                }

                lock (windows)
                {
                    if (windows.Count > windowsBefore) { renumbers++; rowsHeld = windows[^1].Turns.Count; }
                }

                break;
            }

            var start = client.BacklogOf(route);
            print(DescribeOlder(pages, rowsHeld, renumbers, !client.HasMore(route) && start == 0, start));

            if (request.SendText is { } text)
            {
                var outcome = await client.SendInputDetailedAsync(route, text).ConfigureAwait(false);
                print(DescribeSend(outcome.Error));
                return outcome.Error is null ? 0 : 1;
            }

            return 0;
        }
    }
}
