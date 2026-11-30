using System.Diagnostics.CodeAnalysis;

namespace Orbweaver
{
    // What the loop needs from the world, as one bundle so Restart can be driven
    // by a test and built for real in exactly one place.
    internal sealed record MuseRuntime(
        Func<bool> Enabled,
        Func<CancellationToken, Task<(IMuseGateway? Gateway, MuseLinkState State)>> Connect,
        Func<string?> SignInStamp,
        Func<DateTime> Now,
        MuseAvatarCache? Avatars = null);

    // The loop around MuseSessions.StepAsync (CB-521): a while and a wait, plus the
    // one thing a step cannot do for itself, which is owning the subscription that
    // rides on the step's gateway.
    internal static partial class MuseSessions
    {
        private static readonly object LoopGate = new();
        private static CancellationTokenSource? _cts;
        private static volatile IMuseGateway? _currentGateway;

        // The runtime Restart builds from. Production wires the real store, HTTP
        // client, auth and socket; a test supplies fakes.
        internal static Func<MuseRuntime> RuntimeFactory { get; set; } = Production;

        // The open gateway the loop holds, or null while there is none. What
        // SessionManager.MuseGatewayProvider reads, per call, so a reconnect is
        // picked up by an open chat panel without rebuilding it.
        internal static IMuseGateway? CurrentGateway => _currentGateway;

        // Starts the loop if museEnabled is on and stops it if it is off, so off
        // means no loop, no socket and no request. Called at launch and whenever
        // the setting or the stored sign-in changes. Returns the loop's task, which
        // ends when the loop does; production ignores it.
        internal static Task Restart()
        {
            lock (LoopGate)
            {
                _cts?.Cancel();
                _cts = null;

                var runtime = RuntimeFactory();
                if (!runtime.Enabled())
                {
                    Publish(MuseSnapshot.Empty);
                    return Task.CompletedTask;
                }

                var cts = new CancellationTokenSource();
                _cts = cts;
                return Task.Run(() => RunAsync(runtime, cts.Token), CancellationToken.None);
            }
        }

        // Stops the loop and closes its gateway, for sign-out and for tests.
        internal static void Stop()
        {
            lock (LoopGate)
            {
                _cts?.Cancel();
                _cts = null;
            }
        }

        internal static async Task RunAsync(MuseRuntime runtime, CancellationToken ct)
        {
            var st = new MuseStepState();
            var live = new MuseLiveState();
            CancellationTokenSource? subscriptionCts = null;
            Task? subscription = null;
            IMuseGateway? published = null;   // the one this loop last handed to CurrentGateway

            async Task StopSubscription()
            {
                var (cts, task) = (subscriptionCts, subscription);
                (subscriptionCts, subscription) = (null, null);
                if (cts == null) return;
                cts.Cancel();
                try { await task!.ConfigureAwait(false); } catch (Exception) { /* SubscribeAsync swallows; belt and braces */ }
                cts.Dispose();
            }

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var enabled = runtime.Enabled();
                    MuseStepResult step;
                    try
                    {
                        step = await StepAsync(enabled, runtime.Connect, runtime.SignInStamp, st, live, runtime.Now(), ct, null, runtime.Avatars).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    // A new gateway needs a new subscription; so does a subscription
                    // that ended on an open gateway (end_body, or a reset).
                    if (st.GatewayChanged || (st.Gateway != null && (subscription == null || subscription.IsCompleted)))
                    {
                        await StopSubscription().ConfigureAwait(false);
                        // A Restart that cancelled this loop while its step was still running has already started the
                        // next one, so this loop's gateway must not be handed over (nor, later, cleared over theirs).
                        // It is closed with the rest of this loop's state below.
                        if (!Publish(st.Gateway, ct)) break;
                        published = st.Gateway;
                        if (st.Gateway is { } gateway)
                        {
                            subscriptionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            subscription = SubscribeAsync(gateway, live, PrimaryId, runtime.Now, PollNow, subscriptionCts.Token);
                        }
                    }

                    if (!enabled) break;
                    try
                    {
                        await WaitAsync(step.Wait, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                await StopSubscription().ConfigureAwait(false);
                // Restart does not wait for the loop it cancels, so by now a newer
                // loop may have published its own gateway: clear only our own.
                lock (LoopGate) { if (ReferenceEquals(_currentGateway, published)) _currentGateway = null; }
                await Drop(st).ConfigureAwait(false);
            }
        }

        // False, and nothing stored, when this loop has been cancelled: checked under the lock Restart and Stop
        // cancel under, so a cancelled loop can never write over the loop that replaced it.
        private static bool Publish(IMuseGateway? gateway, CancellationToken ct)
        {
            lock (LoopGate)
            {
                if (ct.IsCancellationRequested) return false;
                _currentGateway = gateway;
                return true;
            }
        }

        private static string? PrimaryId() => Snapshot().Chats.FirstOrDefault(c => c.IsPrimary)?.SessionId;

        // The real thing, built from the stored sign-in, muse.ai over HTTP and
        // hatch.metaaivm.com over a WebSocket.
        internal static MuseRuntime Build(
            IMuseHttp http, IMuseCookieStore store, MuseSocketConnector connector, Uri? gatewayBase,
            Func<DateTime> utcNow, Func<TimeSpan, CancellationToken, Task> delay,
            Func<bool> enabled, Action<string>? log = null, MuseAvatarCache? avatars = null)
        {
            var auth = new MuseAuth(http, store, utcNow);
            var link = new MuseLink(auth, connector, utcNow, delay, gatewayBase, log);
            return new MuseRuntime(enabled, link.ConnectAsync, () => SignInStamp(store), utcNow, avatars);
        }

        // Identifies the stored sign-in without ever reading its value: Peek is the
        // store's metadata (import time, expiry, source), so nothing is decrypted every
        // few seconds, on Windows least of all. When this changes the user has signed in
        // again, and a SignInExpired answer is stale.
        internal static string? SignInStamp(IMuseCookieStore store) =>
            store.Peek() is { } i ? $"{i.ImportedUtc.Ticks}:{i.ExpiresUtc?.Ticks}:{i.Source}" : null;

        [ExcludeFromCodeCoverage] // constructs the real settings, store, HTTP client and WebSocket; Build above is what is tested
        private static MuseRuntime Production() => Build(
            new MuseHttp(), MuseCookieStore.Default(), MuseWebSocket.Connector(), null,
            () => DateTime.UtcNow, (d, ct) => Task.Delay(d, ct), () => OrbweaverSettings.MuseEnabled,
            avatars: new MuseAvatarCache(Path.Combine(OrbweaverSettings.Directory, "muse-avatar")));
    }
}
