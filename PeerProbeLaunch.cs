namespace Orbweaver
{
    // The decisions of `peer-probe ... launch` (CB-551): what it asks, when a
    // launch is allowed, and what a run prints. Pure and seam-driven, so each
    // step is a unit case; the tool only wires the shipped PeerLaunchClient and
    // RemoteMirrorClient into it.
    //
    // **Why it exists.** A remote launch signs its request with this desk's
    // peer identity and the far desk verifies it, which is exactly the path
    // CB-551 moved off the keychain. Proving it on a real pair of machines used
    // to need New Chat, a mouse and an awake display. This does it from a
    // terminal: start a scratch session on the named machine, wait for it to
    // appear in that machine's roster, print what happened, then end it.
    //
    // **It starts a real process on another machine**, so it does nothing
    // unless PEER_PROBE_ALLOW_LAUNCH=1 is set, as `muse-chat --send` is
    // guarded. And it ends what it started (unless --keep), with `/exit` sent
    // to that one session as a slash command over the mirror, which is the
    // same route the chat panel's own commands take.
    internal static class PeerProbeLaunch
    {
        internal const string AllowLaunchEnv = "PEER_PROBE_ALLOW_LAUNCH";

        internal const string Usage =
            "launch <folder> [--cli claude|codex|grok] [--account <id>] [--keep]\n" +
            "  starts a scratch session in <folder> (a path on the far machine) through the same signed\n" +
            "  launch New Chat sends, waits for it to appear in that machine's roster, then ends it with\n" +
            "  /exit. --keep leaves it running. --account defaults to the far desk's first account for that\n" +
            "  CLI, else \"default\". Does nothing unless " + AllowLaunchEnv + "=1 is set, because it starts\n" +
            "  a real process on another machine.";

        internal readonly record struct Request(string Cwd, string Cli, string? Account, bool Keep);

        // Arguments after "launch". A null request is a usage error, with the reason.
        internal static (Request? Request, string? Error) Parse(IReadOnlyList<string> args, Func<string, string?> env)
        {
            string? cwd = null, account = null;
            var cli = "claude";
            var keep = false;

            for (var i = 0; i < args.Count; i++)
            {
                switch (args[i])
                {
                    case "--cli":
                        if (i + 1 >= args.Count) return (null, "--cli needs claude, codex or grok");
                        cli = args[++i];
                        if (cli is not ("claude" or "codex" or "grok")) return (null, $"'{cli}' is not claude, codex or grok");
                        break;

                    case "--account":
                        if (i + 1 >= args.Count) return (null, "--account needs an account id");
                        account = args[++i];
                        break;

                    case "--keep":
                        keep = true;
                        break;

                    default:
                        if (args[i].StartsWith("--", StringComparison.Ordinal)) return (null, $"unknown option {args[i]}");
                        if (cwd is not null) return (null, "launch takes one folder");
                        cwd = args[i];
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(cwd)) return (null, "launch needs a folder on the far machine");

            if (env(AllowLaunchEnv) != "1")
                return (null, $"launch is refused: set {AllowLaunchEnv}=1 to start a real session on the far machine");

            return (new Request(cwd, cli, account, keep), null);
        }

        // The account to launch under: the one asked for, else the far desk's
        // first for that CLI, else "default" (PeerLaunchSpec is always explicit).
        internal static string AccountFor(Request request, PeerLaunchInfo info) =>
            request.Account
            ?? info.Accounts?.FirstOrDefault(a => string.Equals(a.Cli, request.Cli, StringComparison.OrdinalIgnoreCase))?.Id
            ?? "default";

        // The far desk's answer to launch-info, by fact rather than content:
        // whether it allows launches, its OS, which CLIs are installed and how
        // many accounts and recent folders it offered.
        internal static string DescribeInfo(PeerLaunchInfo info) =>
            $"info allowed={(info.Allowed ? "yes" : "no")} os={info.Os} " +
            $"clis={string.Join(",", (info.Clis ?? []).Where(c => c.Installed).Select(c => c.Cli))} " +
            $"accounts={info.Accounts?.Count ?? 0} recents={info.Recents?.Count ?? 0}";

        // The roster route a launched session is offered under. Not the bare
        // session id: the far desk prefixes it (RemoteMirrorServer.RouteFor),
        // and comparing against the bare id never matched, which QA caught on
        // the first real run (a live session reported as never listed).
        internal static string RouteOf(string sessionId) => RemoteMirrorServer.RouteFor(sessionId);

        internal static string DescribeResult(PeerLaunchResult result, TimeSpan took) =>
            $"launch ok={(result.Ok ? "yes" : "no")} code={result.Code} " +
            $"session={result.SessionId ?? "none"} took_ms={took.TotalMilliseconds:0}" +
            (result.Why is { Length: > 0 } why ? $" why={why}" : "");

        // Everything a run needs from the world. The tool supplies the shipped
        // clients; a test supplies fakes.
        internal sealed record Seams(
            Func<Task<PeerLaunchInfo?>> Info,
            Func<PeerLaunchSpec, Task<PeerLaunchResult>> Launch,
            // Whether the roster now offers this route (RouteOf the session
            // id); asked again until true or out of time.
            Func<string, Task<bool>> Listed,
            // Ends the session at this route; the error code, or null for sent.
            Func<string, Task<string?>> End,
            Func<TimeSpan, Task> Pause)
        {
            internal TimeSpan ListedWait { get; init; } = TimeSpan.FromSeconds(30);
            internal TimeSpan ListedEvery { get; init; } = TimeSpan.FromSeconds(1);
            internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;
        }

        // The run. `print` gets report lines, `fail` the reasons. Returns the
        // exit code: 0 only when the launch landed, the session was listed and
        // (without --keep) the /exit was delivered.
        internal static async Task<int> RunAsync(Seams seams, Request request, Action<string> print, Action<string> fail)
        {
            var info = await seams.Info().ConfigureAwait(false);
            if (info is null)
            {
                fail("no answer to launch-info: the far desk predates remote launch, or the link dropped.");
                return 1;
            }

            print(DescribeInfo(info));
            if (!info.Allowed)
            {
                fail("the far desk does not allow launches: switch on \"Allow other desktops to start sessions here\" there.");
                return 1;
            }

            var account = AccountFor(request, info);
            print($"launching cli={request.Cli} account={account}");

            var started = seams.Now();
            var result = await seams.Launch(new PeerLaunchSpec(request.Cli, request.Cwd, account)).ConfigureAwait(false);
            print(DescribeResult(result, seams.Now() - started));

            if (!result.Ok || result.SessionId is not { } session)
            {
                fail(result.Code == PeerLaunchCodes.TrustNeeded
                    ? "the far desk asks whether to trust that folder; answer it in New Chat, or pick a folder it already trusts."
                    : "the launch did not land.");
                return 1;
            }

            var route = RouteOf(session);
            var until = seams.Now() + seams.ListedWait;
            var listed = false;
            while (!(listed = await seams.Listed(route).ConfigureAwait(false)) && seams.Now() < until)
                await seams.Pause(seams.ListedEvery).ConfigureAwait(false);

            print($"listed={(listed ? "yes" : "no")} route={route} took_ms={(seams.Now() - started).TotalMilliseconds:0}");

            if (listed && request.Keep)
            {
                print("kept: the session is still running on the far machine.");
                return 0;
            }

            // Ended on the failure path too: the launch landed, so a session is
            // running over there whether or not the roster showed it, and a
            // probe must not leave scratch processes behind. If the end is
            // refused, the line names the session so a person can end it.
            var ended = await seams.End(route).ConfigureAwait(false);
            print($"end outcome={ended ?? "sent"}");

            if (ended is not null)
                fail($"could not end session {session} on the far machine ({ended}); end it there by hand.");

            if (!listed)
            {
                fail($"the session never appeared in the far roster within {seams.ListedWait.TotalSeconds:0}s.");
                return 1;
            }

            return ended is null ? 0 : 1;
        }
    }
}
