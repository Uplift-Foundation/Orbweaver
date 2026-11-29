namespace Orbweaver
{
    // CB-514: where a phone's launch goes when someone is attached to a tmux server.
    //
    // A claude inherits the security session of the tmux server it runs in. A server an ssh
    // login started cannot reach the login keychain, so a launch placed in its attached
    // client's session printed "Not logged in" however the client was attached: the
    // server's context is what counts, not the client's. So before placing a launch in an
    // attached client's server the desk asks that server, by running a probe inside it
    // (`tmux run-shell`, which the server itself executes), whether it can reach the
    // keychain, and uses the attached path only on a yes.
    //
    // Measured on the MacBook, from one ssh shell whose own `security show-keychain-info`
    // exits 36: run-shell on the ssh-started default server printed probe-rc=36, and
    // run-shell on a server started from iTerm2 printed probe-rc=0. The probe reads the
    // keychain's settings only, never an item, and shows no prompt.
    //
    // Pure: the probe's text in, the placement out. Anything that is not a clear yes is a
    // no, which falls back to the desk's own server: the safe direction.
    internal static class AttachedPlacement
    {
        internal enum Route { Attached, Detached }

        internal enum Keychain { Reachable, Unreachable }

        // The script the server runs. $HOME is the server's own.
        internal const string ProbeScript =
            "security show-keychain-info \"$HOME/Library/Keychains/login.keychain-db\" >/dev/null 2>&1; echo probe-rc=$?";

        // A hung probe counts as no; the caller kills it at this bound.
        internal const int ProbeTimeoutMs = 2500;

        internal static string[] ProbeArgs() => ["run-shell", ProbeScript];

        // The same probe aimed at the desk's own server, for a server already on that socket
        // (TerminalScripts.DesktopSocketName) that something else may have started.
        internal static string[] DeskProbeArgs() => ["-L", TerminalScripts.DesktopSocketName, .. ProbeArgs()];

        // What the phone is told when the desk's existing server cannot reach the keychain: a
        // claude started in it would say "Not logged in" and the launch would wait out its
        // check-in for nothing. kill-server is the user's call, not the app's.
        internal const string StaleDeskServerWhy =
            "This Mac's tmux server for phone launches (tmux -L orbweaver) cannot reach the login keychain, so a session started in it could not sign in. Run `tmux -L orbweaver kill-server` on that machine and launch again.";

        // Reuse the desk's existing server only on a clear yes. Off macOS the keychain is not in play.
        internal static bool CanReuse(bool onMac, Func<Keychain> probe) => !onMac || probe() == Keychain.Reachable;

        // `ran` is whether tmux exited 0 in time. A timeout, a dead server and a missing
        // marker are all Unreachable.
        internal static Keychain Read(bool ran, string? stdout)
        {
            if (!ran || stdout is null) return Keychain.Unreachable;
            foreach (var line in stdout.Split('\n'))
                if (line.Trim() == "probe-rc=0") return Keychain.Reachable;
            return Keychain.Unreachable;
        }

        // Nobody attached: the desk's own server, and the probe is never run. Not macOS: the
        // keychain is not in play, so the attached path as before. Otherwise the probe
        // decides, and is only run in this case.
        internal static Route Decide(bool onMac, bool clientAttached, Func<Keychain> probe)
        {
            if (!clientAttached) return Route.Detached;
            if (!onMac) return Route.Attached;
            return probe() == Keychain.Reachable ? Route.Attached : Route.Detached;
        }
    }
}
