using System.Text;

namespace Orbweaver
{
    // CB-437: ending a session on another desktop over the peer link.
    //
    // Types, codes and the signed message only, pushed first so the orb menu
    // (which asks), the client (which carries) and the far desk's server
    // (which answers) are built against one shape in parallel. The codec is
    // PeerEndWire; the signature check is PeerEndGate; the far desk's handler
    // is PeerEndServer; the ending itself is SessionEnder.
    //
    // Two new message types, `end` and `end-result` (PeerProtocol.End and
    // EndResult). PeerProtocol.Version stays 1, on the CB-357 precedent: an
    // older peer ignores a type it does not know, so the asker's clock ends
    // the request as no_answer. The asker never gets that far in practice,
    // because the item is shown only for a roster entry carrying `end` (see
    // MirrorRosterEntry.End), which an older far desk never writes.
    internal static class PeerEndContract
    {
        // The body's own version, `v`. A far desk answers `unsupported` to a
        // version it does not know rather than guessing at the shape, so a
        // future incompatible change is refused out loud, never misread.
        internal const int Version = 1;

        // The value a roster entry's `end` carries when this desk can end
        // that session for a peer. An int rather than a bool so the same
        // field can say "version 2" later without a second capability field.
        internal const int RosterCapability = 1;

        // Its own domain, so a launch or trust-answer signature from the same
        // key can never verify as an end, and the reverse.
        internal const string Domain = "orbweaver-peer-end-v1";

        // How long a signed request is good for. The far desk also refuses an
        // expiry further out than LaunchGate.TtlSlackSeconds, as launch does.
        internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(120);

        // The four signed fields, in the canonical order both sides build.
        // `cert` and `sig` are not signed: the cert is believed only because it
        // hashes to the paired pin, and the sig is the signature itself.
        internal sealed record Fields(int V, string Route, string Nonce, long ExpiresAt);

        internal static string Body(Fields f) =>
            new CanonicalJson().Num("v", f.V).Str("route", f.Route).Str("nonce", f.Nonce)
                .Num("expires_at", f.ExpiresAt).ToString();

        // Domain, then the receiving desk's own pin, then the body: a
        // signature verifies only at the desk it was made for.
        internal static byte[] Message(string receiverPin, Fields f) =>
            [.. Encoding.UTF8.GetBytes(Domain), .. Encoding.UTF8.GetBytes(receiverPin), .. Encoding.UTF8.GetBytes(Body(f))];
    }

    // What came back. `Code` is PeerEndCodes.Ended on success. `Why` is the
    // far desk's own sentence for not_endable, hosting_daemon and end_failed,
    // shown verbatim; `Stopped` is how many of the session's teammates it also
    // stopped, set only with ended.
    internal sealed record PeerEndResult(bool Ok, string Code, string? Why = null, int? Stopped = null)
    {
        internal static PeerEndResult Fail(string code, string? why = null) => new(false, code, why);
    }

    internal static class PeerEndCodes
    {
        public const string Ended = "ended";

        // The far desk refused, in the order PeerEndServer checks.
        public const string BadFrame = "bad_frame";
        public const string Unsupported = "unsupported";
        public const string BadSignature = "bad_signature";
        public const string Expired = "expired";
        public const string Replayed = "replayed";
        public const string UnknownSession = "unknown_session";
        public const string NotEndable = "not_endable";
        public const string HostingDaemon = "hosting_daemon";
        public const string EndFailed = "end_failed";

        // This desk only; a peer never sends these. Same words as
        // PeerLaunchCodes so a reader of the mirror log sees one vocabulary.
        public const string NoAnswer = PeerLaunchCodes.NoAnswer;
        public const string LinkLost = PeerLaunchCodes.LinkLost;
        public const string CannotSign = PeerLaunchCodes.CannotSign;

        // What a far desk may say. A reply carrying anything else is not
        // believed (PeerEndWire.ParseResult), so a confused peer cannot put an
        // invented code in front of a person.
        internal static readonly IReadOnlySet<string> FarCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            Ended, BadFrame, Unsupported, BadSignature, Expired, Replayed,
            UnknownSession, NotEndable, HostingDaemon, EndFailed,
        };
    }

    // The seam the orb menu uses. The real one is PeerLaunchClient. Never
    // throws: every failure is a PeerEndResult with a code.
    internal interface IPeerEnder
    {
        // `route` is the far desk's route for the session, exactly as its
        // roster gave it (RemoteMirrorServer.RouteFor).
        Task<PeerEndResult> EndAsync(string machine, string route, CancellationToken ct);
    }
}
