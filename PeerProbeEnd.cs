namespace Orbweaver
{
    // The decisions of `peer-probe ... end` (CB-437): what it asks, when an end
    // is allowed, and what a run prints. Pure and seam-driven, so each step is a
    // unit case; the tool only wires the shipped PeerLaunchClient and
    // RemoteMirrorClient into it.
    //
    // **Why it exists.** Ending a session on another desk is a signed peer
    // request whose real proof needs two machines. Warren's MacBook takes no
    // synthesized input, so MacBook → mini, and the reverse direction onto the
    // Windows box, are proved from a terminal with the exact client the orb
    // menu uses. It is also the negative control against a far desk that
    // predates CB-437: its roster carries no `end`, the probe refuses unless
    // --force, and a forced request must come back no_answer.
    //
    // **It stops a real process on another machine**, so it does nothing
    // unless PEER_PROBE_ALLOW_END=1 is set, as `launch` is guarded.
    internal static class PeerProbeEnd
    {
        internal const string AllowEndEnv = "PEER_PROBE_ALLOW_END";

        internal const string Usage =
            "end <session-name|sid:route> [--force]\n" +
            "  ends that session on the far machine through the same signed request an orb's End sends,\n" +
            "  and prints the far desk's answer. A name is looked up in that machine's roster; a sid: route\n" +
            "  is sent as given. Refuses a session whose roster entry does not carry `end` (an older far\n" +
            "  desk) unless --force, which sends it anyway and should come back no_answer. Does nothing\n" +
            "  unless " + AllowEndEnv + "=1 is set, because it stops a real process on another machine.";

        internal readonly record struct Request(string Target, bool Force);

        internal sealed record Seams(
            Func<Task<IReadOnlyList<MirrorProtocol.MirrorRosterEntry>>> Roster,
            Func<string, Task<PeerEndResult>> End);

        // Arguments after "end". A null request is a usage error, with the reason.
        internal static (Request? Request, string? Error) Parse(IReadOnlyList<string> args, Func<string, string?> env)
        {
            string? target = null;
            var force = false;

            foreach (var arg in args)
            {
                if (arg == "--force") { force = true; continue; }
                if (arg.StartsWith("--", StringComparison.Ordinal)) return (null, $"unknown option {arg}");
                if (target is not null) return (null, "end takes one session");
                target = arg;
            }

            if (string.IsNullOrWhiteSpace(target)) return (null, "end needs a session name or a sid: route");

            if (env(AllowEndEnv) != "1")
                return (null, $"end is refused: set {AllowEndEnv}=1 to stop a real session on the far machine");

            return (new Request(target, force), null);
        }

        // 0 ended, 1 anything else, 4 not sent (not found, or not offered
        // without --force).
        internal static async Task<int> RunAsync(Seams seams, Request request, Action<string> say, Action<string> warn)
        {
            var roster = await seams.Roster().ConfigureAwait(false);
            var entry = roster.FirstOrDefault(e => e.Route == request.Target)
                        ?? roster.FirstOrDefault(e => e.Name == request.Target);

            string route;
            if (entry is not null)
            {
                route = entry.Route ?? "";
                say($"target: {entry.Name}  cli={entry.Cli}  route={(route.Length > 0 ? route : "(none)")}  end={(entry.End is { } v ? v.ToString() : "absent")}");
            }
            else if (request.Target.StartsWith(RemoteMirrorServer.RoutePrefix, StringComparison.Ordinal))
            {
                route = request.Target;
                say($"target: {route}  (not in the roster)");
            }
            else
            {
                warn($"'{request.Target}' is not in that machine's roster.");
                return 4;
            }

            if (route.Length == 0)
            {
                warn("that entry has no route, so it cannot be addressed.");
                return 4;
            }

            if (entry?.End is not >= 1 && !request.Force)
            {
                warn("not offered: the far desk does not say it can end this session (older far desk, or not endable). --force sends it anyway.");
                return 4;
            }

            var started = DateTime.UtcNow;
            var result = await seams.End(route).ConfigureAwait(false);
            var took = DateTime.UtcNow - started;

            say($"result: ok={result.Ok}  code={result.Code}"
                + (result.Stopped is { } n ? $"  stopped={n}" : "")
                + (result.Why is { Length: > 0 } why ? $"  why=\"{why}\"" : "")
                + $"  in {took.TotalMilliseconds:F0} ms");

            return result.Ok ? 0 : 1;
        }
    }
}
