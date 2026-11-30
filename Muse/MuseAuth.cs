using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // The three-call chain from a stored hatch_sess to a ticket the gateway accepts:
    //   POST /api/auth/check          -> access_token
    //   GET  /api/session             -> vm_id
    //   POST /api/hatch/token         -> token   (for that VM)
    // plus the wake call for a sleeping VM. Nothing here throws for an expected
    // failure; each one maps to a MuseAuthFailure the caller can show. A caller's own
    // cancellation is the one exception and propagates.
    //
    // Tickets and access tokens live in memory only, never on disk, and are keyed to
    // the stored sign-in: replace or clear it and the cache is gone with it.
    internal sealed class MuseAuth : IMuseAuth
    {
        internal static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(15);
        private const string VmDomain = ".metaaivm.com";

        private sealed record Cached(string HatchSess, string AccessToken, MuseTicket? Ticket, DateTime AtUtc);

        private readonly IMuseHttp _http;
        private readonly IMuseCookieStore _store;
        private readonly Func<DateTime> _utcNow;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private Cached? _cache;

        internal MuseAuth(IMuseHttp http, IMuseCookieStore store, Func<DateTime> utcNow)
        {
            _http = http;
            _store = store;
            _utcNow = utcNow;
        }

        public async Task<(MuseTicket? Ticket, MuseAuthFailure Failure)> TicketAsync(bool fresh, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (signIn, failure) = Current();
                if (signIn is null) return (null, failure);

                if (!fresh && _cache is { Ticket: { } t } c && c.HatchSess == signIn.HatchSess && Live(c))
                    return (t, MuseAuthFailure.None);

                try
                {
                    var (access, f1) = await AccessTokenAsync(signIn, ct).ConfigureAwait(false);
                    if (access is null) return (null, f1);

                    var (vm, f2) = await VmIdAsync(signIn, ct).ConfigureAwait(false);
                    if (vm is null) return (null, f2);

                    var (token, f3) = await HatchTokenAsync(signIn, access, vm, ct).ConfigureAwait(false);
                    if (token is null) return (null, f3);

                    var now = _utcNow();
                    var ticket = new MuseTicket(vm, token, now);
                    _cache = new Cached(signIn.HatchSess, access, ticket, now);
                    return (ticket, MuseAuthFailure.None);
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or InvalidOperationException)
                {
                    return (null, MuseAuthFailure.Unreachable);
                }
            }
            finally { _gate.Release(); }
        }

        public async Task<bool> WakeAsync(string vmId, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (signIn, _) = Current();
                if (signIn is null) return false;
                try
                {
                    // The wake call wants the bearer. Reuse the one from the last ticket if it is
                    // still young; otherwise ask again.
                    string? access = _cache is { } c && c.HatchSess == signIn.HatchSess && Live(c) ? c.AccessToken : null;
                    access ??= (await AccessTokenAsync(signIn, ct).ConfigureAwait(false)).Token;
                    if (access is null) return false;
                    var body = JsonSerializer.SerializeToUtf8Bytes(new { vm_id = vmId, retry_count = 0 });
                    var r = await _http.SendAsync(HttpMethod.Post, "/api/hatch/vm/wake", Cookie(signIn), access, body, ct).ConfigureAwait(false);
                    return r.Status is >= 200 and < 300;
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or InvalidOperationException)
                {
                    return false;
                }
            }
            finally { _gate.Release(); }
        }

        private (MuseSignIn? SignIn, MuseAuthFailure Failure) Current()
        {
            var s = _store.Load();
            if (s is null) { _cache = null; return (null, MuseAuthFailure.SignInMissing); }
            if (s.ExpiresUtc is { } e && e <= _utcNow()) { _cache = null; return (null, MuseAuthFailure.SignInExpired); }
            if (_cache is { } c && c.HatchSess != s.HatchSess) _cache = null;
            return (s, MuseAuthFailure.None);
        }

        private bool Live(Cached c) => _utcNow() - c.AtUtc < TicketLifetime;

        private static string Cookie(MuseSignIn s) => MuseCookies.CookieName + "=" + s.HatchSess;

        private async Task<(string? Token, MuseAuthFailure Failure)> AccessTokenAsync(MuseSignIn s, CancellationToken ct)
        {
            var r = await _http.SendAsync(HttpMethod.Post, "/api/auth/check", Cookie(s), null, null, ct).ConfigureAwait(false);
            if (r.Status is 401 or 403) return (null, MuseAuthFailure.SignInExpired);
            if (r.Status != 200) return (null, MuseAuthFailure.Unreachable);
            var token = Field(r.Body, "access_token");
            return token is null ? (null, MuseAuthFailure.Unreachable) : (token, MuseAuthFailure.None);
        }

        private async Task<(string? Vm, MuseAuthFailure Failure)> VmIdAsync(MuseSignIn s, CancellationToken ct)
        {
            var r = await _http.SendAsync(HttpMethod.Get, "/api/session", Cookie(s), null, null, ct).ConfigureAwait(false);
            if (r.Status is 401 or 403) return (null, MuseAuthFailure.SignInExpired);
            if (r.Status != 200) return (null, MuseAuthFailure.Unreachable);
            var vm = Field(r.Body, "vm_id");
            // 200 without a vm_id is how muse reports "no VM assigned yet" (a retryable
            // "unavailable" status). Documented by muse-cli, not yet seen on a real account.
            return string.IsNullOrEmpty(vm) ? (null, MuseAuthFailure.VmUnassigned) : (vm, MuseAuthFailure.None);
        }

        private async Task<(string? Token, MuseAuthFailure Failure)> HatchTokenAsync(MuseSignIn s, string access, string vm, CancellationToken ct)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { vmAddress = "wss://" + vm + VmDomain + "/", vmName = vm });
            var r = await _http.SendAsync(HttpMethod.Post, "/api/hatch/token", Cookie(s), access, body, ct).ConfigureAwait(false);
            // Not SignInExpired even on 401/403: that word means exactly "auth/check or session
            // refused the cookie", because MuseLink classifies a refused upgrade through it.
            if (r.Status != 200) return (null, MuseAuthFailure.Unreachable);
            var token = Field(r.Body, "token");
            return token is null ? (null, MuseAuthFailure.Unreachable) : (token, MuseAuthFailure.None);
        }

        // A string property of a JSON object body, or null when the body is not that.
        // JsonException on malformed JSON propagates to TicketAsync, which maps it.
        private static string? Field(byte[] body, string name)
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(body));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        }
    }
}
