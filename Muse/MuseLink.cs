using System.Security.Cryptography;

namespace Orbweaver
{
    // Connection management between the three halves of CB-521: turns a stored
    // sign-in into an open, handshaken gateway, or says why it could not.
    //
    // Nothing here ever reads the status of a refused upgrade. macOS reports 401,
    // 403 or 502; Windows' SChannel reports a TLS error with no status at all
    // (docs/muse-findings.md), so a rule keyed on the status would work on one
    // runner and misclassify on the other. A refusal is classified by asking
    // muse.ai instead, which answers the same way everywhere: a ticket that was
    // served from the cache is replaced by a fresh one and tried again; a ticket
    // that was issued just now proves the sign-in is good, so the refusal can only
    // mean the VM is asleep, and the answer is to wake it and wait.
    //
    // The ticket's token rides in the upgrade URI, so no exception message, log
    // line or state text built here may include the URI. Exceptions from the
    // connector are logged by type name only.
    internal sealed class MuseLink
    {
        internal static readonly Uri DefaultGatewayBase = new("wss://hatch.metaaivm.com/");

        // One wake per connect attempt, then these waits between upgrades: 75 s at
        // most, against a measured wake of 5 to 10 s.
        internal static readonly TimeSpan[] WakeBackoff =
        [
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40),
        ];

        // A VM that will not wake is shown as unreachable after this long, so the
        // orb does not say "waking" forever.
        internal static readonly TimeSpan WakingGiveUp = TimeSpan.FromMinutes(10);

        private readonly IMuseAuth _auth;
        private readonly MuseSocketConnector _connect;
        private readonly Func<DateTime> _utcNow;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Uri _gatewayBase;
        private readonly Action<string> _log;
        private DateTime? _wakingSinceUtc;

        private enum Opened { Gateway, Refused, Failed }

        public MuseLink(IMuseAuth auth, MuseSocketConnector connect, Func<DateTime> utcNow,
                        Func<TimeSpan, CancellationToken, Task> delay,
                        Uri? gatewayBase = null, Action<string>? log = null)
        {
            _auth = auth;
            _connect = connect;
            _utcNow = utcNow;
            _delay = delay;
            _gatewayBase = gatewayBase ?? DefaultGatewayBase;
            _log = log ?? DiagnosticsLog.Write;
        }

        // Connected gateway, or why not. Never throws for an expected failure; the
        // caller's own cancellation is the one exception and propagates.
        public async Task<(IMuseGateway? Gateway, MuseLinkState State)> ConnectAsync(CancellationToken ct)
        {
            var started = _utcNow();

            var (ticket, failure) = await _auth.TicketAsync(false, ct).ConfigureAwait(false);
            if (ticket is null) return FromAuth(failure, started);

            var (gateway, outcome) = await OpenAsync(ticket, ct).ConfigureAwait(false);
            if (outcome == Opened.Gateway) return Succeed(gateway!);
            if (outcome == Opened.Failed) return Fail(MuseLinkState.Unreachable);

            // Refused. A ticket from the cache may simply be stale: ask for a new
            // one, which also re-proves the sign-in, and try once more.
            // Cached or fresh is read off the ticket's issue time against this attempt's
            // start, which assumes the clock did not step back in between; if it did, a
            // cached ticket reads as fresh and costs one 75-second Waking round.
            if (ticket.IssuedUtc < started)
            {
                (ticket, failure) = await _auth.TicketAsync(true, ct).ConfigureAwait(false);
                if (ticket is null) return FromAuth(failure, started);

                (gateway, outcome) = await OpenAsync(ticket, ct).ConfigureAwait(false);
                if (outcome == Opened.Gateway) return Succeed(gateway!);
                if (outcome == Opened.Failed) return Fail(MuseLinkState.Unreachable);
            }

            // A fresh ticket was refused: the sign-in is good, so the VM is asleep.
            // The result of the wake call is not read; the retries are the check.
            await _auth.WakeAsync(ticket.VmId, ct).ConfigureAwait(false);
            foreach (var wait in WakeBackoff)
            {
                await _delay(wait, ct).ConfigureAwait(false);
                (gateway, outcome) = await OpenAsync(ticket, ct).ConfigureAwait(false);
                if (outcome == Opened.Gateway) return Succeed(gateway!);
                if (outcome == Opened.Failed) return Fail(MuseLinkState.Unreachable);
            }

            return (null, Waking(started));
        }

        private async Task<(IMuseGateway? Gateway, Opened Outcome)> OpenAsync(MuseTicket ticket, CancellationToken ct)
        {
            var uri = new Uri(_gatewayBase,
                $"/v1/noise?vm_id={Uri.EscapeDataString(ticket.VmId)}&auth_token={Uri.EscapeDataString(ticket.HatchToken)}");

            IMuseSocket socket;
            try
            {
                socket = await _connect(uri, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (MuseUpgradeRefusedException)
            {
                // Its status is deliberately not read, here or in the log.
                _log("muse: the gateway refused the upgrade");
                return (null, Opened.Refused);
            }
            catch (Exception e)
            {
                _log($"muse: could not reach the gateway: {e.GetType().Name}");
                return (null, Opened.Failed);
            }

            try
            {
                return (await MuseGateway.OpenAsync(socket, ct, _log).ConfigureAwait(false), Opened.Gateway);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await Dispose(socket).ConfigureAwait(false);
                throw;
            }
            catch (Exception e)
            {
                // A message 2 that does not authenticate, or a close mid-handshake.
                var kind = e is CryptographicException ? "protocol error" : "handshake failed";
                _log($"muse: {kind}: {e.GetType().Name}");
                await Dispose(socket).ConfigureAwait(false);
                return (null, Opened.Failed);
            }
        }

        private static async Task Dispose(IMuseSocket socket)
        {
            try { await socket.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* already gone */ }
        }

        private (IMuseGateway?, MuseLinkState) FromAuth(MuseAuthFailure failure, DateTime now) =>
            failure == MuseAuthFailure.VmUnassigned
                ? (null, Waking(now))
                : Fail(failure is MuseAuthFailure.SignInMissing or MuseAuthFailure.SignInExpired
                    ? MuseLinkState.SignInExpired : MuseLinkState.Unreachable);

        // Waking, until it has gone on for ten minutes of attempts.
        private MuseLinkState Waking(DateTime attemptStartedUtc)
        {
            _wakingSinceUtc ??= attemptStartedUtc;
            return _utcNow() - _wakingSinceUtc >= WakingGiveUp ? MuseLinkState.Unreachable : MuseLinkState.Waking;
        }

        private (IMuseGateway?, MuseLinkState) Succeed(IMuseGateway gateway)
        {
            _wakingSinceUtc = null;
            return (gateway, MuseLinkState.Connected);
        }

        // A failure that is not about the VM sleeping starts the ten minutes over.
        private (IMuseGateway?, MuseLinkState) Fail(MuseLinkState state)
        {
            _wakingSinceUtc = null;
            return (null, state);
        }
    }
}
