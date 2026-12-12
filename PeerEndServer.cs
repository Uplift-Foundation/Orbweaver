using System.Text.Json;

namespace Orbweaver
{
    // CB-437: the far desk's answer to another desktop's `end`.
    //
    // A process is stopped on this machine on another machine's say-so, so
    // the order of the checks is the design, and the first that fails decides
    // the answer:
    //
    //   1. the asker is a paired, connected peer: PeerMirrorHost.MayAsk,
    //      before this is ever called, and a stranger is dropped silently
    //   2. the body is a whole request                           bad_frame
    //   3. its `v` is one this desk knows                        unsupported
    //   4. the signature, against the pin paired for the
    //      machine the link names, over this desk's own pin     bad_signature
    //   5. not expired, and not further out than the slack      expired
    //   6. a nonce this machine has not used                    replayed
    //   7. the route is one of this desk's session routes,
    //      by RouteFor's exact prefix                           unknown_session
    //      (a Muse route is a real orb that has no process)     not_endable
    //   8. SessionEnder, which owns every rule after that       (its codes)
    //
    // There is no receiving-side switch, by decision: a paired peer is
    // trusted to end sessions. Steps 4 to 6 authenticate that peer; they are
    // not a setting. Pure apart from its seams, so each step is a unit case.
    internal sealed class PeerEndServer
    {
        internal sealed record Seams(
            Func<string, PeerIdentity.Peer?> KnownPeer,
            Func<string> OwnPin,
            Func<DateTimeOffset> Now,
            Func<string, Task<SessionEnder.EndOutcome>> End,
            Action<string> Log);

        private readonly Seams _seams;

        // Peers' own window, under the same "peer:<pin>" keys launch uses but
        // in a window of its own, so an end nonce and a launch nonce never meet.
        private readonly NonceWindow _nonces = new();

        internal PeerEndServer(Seams seams) => _seams = seams;

        internal int NoncesSeen => _nonces.Count;

        // The shape PeerMirrorHost.ServeEnd takes. Never throws: a core that
        // throws is answered end_failed, because the asker is waiting on this id.
        internal async Task<PeerEndResult> HandleAsync(string machine, JsonElement body)
        {
            if (PeerEndWire.ParseRequest(body) is not { } request || CertificateOf(request.Cert) is not { } certDer)
                return Refuse(machine, PeerEndCodes.BadFrame);

            if (request.V != PeerEndContract.Version) return Refuse(machine, PeerEndCodes.Unsupported);

            var pin = _seams.KnownPeer(machine)?.Pin ?? "";
            if (!PeerEndGate.Verify(pin, _seams.OwnPin(), certDer, request.Fields, request.Sig))
                return Refuse(machine, PeerEndCodes.BadSignature);

            var now = _seams.Now();
            var secs = now.ToUnixTimeSeconds();
            if (secs >= request.ExpiresAt || request.ExpiresAt > secs + LaunchGate.TtlSlackSeconds)
                return Refuse(machine, PeerEndCodes.Expired);

            if (!_nonces.TryAdd(LaunchGate.PeerNoncePrefix + pin, request.Nonce, now))
                return Refuse(machine, PeerEndCodes.Replayed);

            if (RemoteMirrorServer.IsMuseRoute(request.Route))
                return Refuse(machine, PeerEndCodes.NotEndable, SessionEnder.NotEndableWhy);
            if (SessionIdOf(request.Route) is not { } sessionId)
                return Refuse(machine, PeerEndCodes.UnknownSession);

            SessionEnder.EndOutcome outcome;
            try
            {
                outcome = await _seams.End(sessionId).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _seams.Log($"{machine} {PeerEndCodes.EndFailed} threw={e.GetType().Name}");
                return PeerEndResult.Fail(PeerEndCodes.EndFailed, EndFailedWhy);
            }

            if (outcome.Ended)
            {
                _seams.Log($"{machine} {PeerEndCodes.Ended} stopped={outcome.TeammatesStopped}");
                return new PeerEndResult(true, PeerEndCodes.Ended, null, outcome.TeammatesStopped);
            }

            return Refuse(machine, outcome.Code, outcome.Why);
        }

        internal const string EndFailedWhy = "Something went wrong while ending it.";

        // The session id behind one of this desk's routes, or null for any
        // route this desk did not hand out: exactly RouteFor's prefix and a
        // non-empty rest. A near-miss ("sid" without the colon, a different
        // case) is no session, never a guess at one.
        internal static string? SessionIdOf(string route) =>
            route.StartsWith(RemoteMirrorServer.RoutePrefix, StringComparison.Ordinal)
            && route.Length > RemoteMirrorServer.RoutePrefix.Length
                ? route[RemoteMirrorServer.RoutePrefix.Length..]
                : null;

        private static byte[]? CertificateOf(string cert)
        {
            try { return Convert.FromBase64String(cert); }
            catch (FormatException) { return null; }
        }

        // The real sink. MirrorLog.Say writes its tag ahead of the detail, so
        // the lines this server builds carry the machine and the code only:
        // proof 1 on real machines read "peer-end peer-end <machine> ended"
        // when both added the tag.
        internal static void Log(string line) => MirrorLog.Say(Tag, line);

        internal const string Tag = "peer-end";

        // The machine name and the code only: the mirror log is something
        // people paste into bug reports, so never a route, title or folder,
        // and never the far desk's sentence either (it can carry a job count).
        private PeerEndResult Refuse(string machine, string code, string? why = null)
        {
            _seams.Log($"{machine} {code}");
            return PeerEndResult.Fail(code, why);
        }

        // The real desk: the pinned peers and this desk's pin from
        // PeerIdentity, and SessionEnder.Shared over the headless snapshot,
        // so it ends sessions on a locked mini whose UI thread never started.
        // One per process for the reason PeerLaunchServer.Shared gives: a
        // server per link restart would hand a replayed nonce a fresh window.
        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
        internal static PeerEndServer Shared => SharedServer.Value;

        private static readonly Lazy<PeerEndServer> SharedServer = new(() => new PeerEndServer(new Seams(
            PeerIdentity.PeerFor,
            PeerIdentity.OwnPin,
            () => DateTimeOffset.UtcNow,
            sessionId => SessionEnder.Shared.EndAsync(sessionId),
            Log)));
    }
}
