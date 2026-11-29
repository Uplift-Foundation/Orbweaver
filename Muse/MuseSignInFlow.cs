using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    internal enum MuseSignInResult
    {
        CodeSent, SignedIn, WrongCode, NeedsBrowser, RegionNotSupported, NoMuseAccount, TooManyAttempts, Unreachable,
        // muse.ai answered the email or phone number with a 4xx it did not name: shown with its own detail.
        InvalidContact
    }

    // muse.ai's own email-code sign-in, over plain HTTP (docs/muse-findings.md,
    // "Signing in without a browser"): restart (and start, when the server says the
    // flow is new), send-otp, confirm-otp. Pure over IMuseHttp.
    //
    // The flow's cookies and CSRF token live in this object for one attempt and are
    // never written anywhere. The reply to confirm-otp carries a Meta access token in
    // its body; that body is not read at all, only its Set-Cookie headers are. Nothing
    // here logs, and no message or Detail it produces repeats the code, the CSRF token
    // or a cookie, even when the server echoes one back in its own `detail`.
    //
    // Orbweaver never opens a checkpoint URL and never asks for a password: every
    // state that needs either is NeedsBrowser, and paste takes over from there.
    internal sealed class MuseSignInFlow
    {
        private const string Auth = "/api/auth/native/";

        // States the web client handles with a further screen, read in the bundle and
        // never run. Each needs more than a code, so each is NeedsBrowser.
        private static readonly HashSet<string> BrowserTypes = new(StringComparer.Ordinal)
        {
            "checkpointRequired", "two_factor_required", "completion_required", "reactivation_required",
            "linking_disclosure_required", "registration_blocked", "ntp_upsell_restart_required",
        };

        private readonly IMuseHttp _http;
        private readonly Func<DateTime> _utcNow;
        private readonly Func<string?> _region;
        private readonly Func<Guid> _newId;

        private readonly Dictionary<string, string> _jar = new(StringComparer.Ordinal);
        private string? _csrf;
        private string _waterfall = "";
        private string? _lastCode;

        public MuseSignIn? SignIn { get; private set; }
        public string? Detail { get; private set; }

        public MuseSignInFlow(IMuseHttp http, Func<DateTime> utcNow, Func<string?>? region = null, Func<Guid>? newId = null)
        {
            _http = http;
            _utcNow = utcNow;
            _region = region ?? (() => RegionOf(CultureInfo.CurrentCulture));
            _newId = newId ?? Guid.NewGuid;
        }

        // The two-letter region of a culture, or null: the invariant culture, a bare
        // language, and numeric regions such as es-419 have none worth sending.
        // `twoLetter` is the seam for the lookup that throws on a name RegionInfo does not know.
        internal static string? RegionOf(CultureInfo culture, Func<string, string>? twoLetter = null)
        {
            if (!culture.Name.Contains('-')) return null;
            try
            {
                var code = (twoLetter ?? (n => new RegionInfo(n).TwoLetterISORegionName))(culture.Name);
                return code.Length == 2 && char.IsLetter(code[0]) && char.IsLetter(code[1]) ? code.ToUpperInvariant() : null;
            }
            catch (ArgumentException) { return null; }
        }

        public async Task<MuseSignInResult> RequestCodeAsync(string emailOrPhone, CancellationToken ct)
        {
            _jar.Clear();
            _csrf = null;
            _lastCode = null;
            SignIn = null;
            Detail = null;
            _waterfall = _newId().ToString();

            var restart = await PostAsync("restart", "{}", ct).ConfigureAwait(false);
            if (restart.Failure is { } f1) return f1;
            var state = restart.Json.GetString("flow_state");
            if (state == "new")
            {
                // The server wants the flow opened first; its reply may hand over a fresh token.
                var start = await PostAsync("start", "{}", ct).ConfigureAwait(false);
                if (start.Failure is { } f2) return f2;
                if (start.Json.GetString("csrf_token") is { Length: > 0 } fresh) _csrf = fresh;
            }
            else if (state != "started") return NeedsBrowser();
            if (_csrf is null) return NeedsBrowser();

            var body = new Dictionary<string, string> { ["contact_point"] = emailOrPhone };
            if (_region() is { } region) body["region"] = region;
            var send = await PostAsync("send-otp", JsonSerializer.Serialize(body), ct, redact: emailOrPhone).ConfigureAwait(false);
            if (send.Failure is { } f3) return f3;

            if (send.Json.GetBool("has_muse_account") == false) return MuseSignInResult.NoMuseAccount;
            return send.Json.GetString("registration_state") == "otp_sent" ? MuseSignInResult.CodeSent : NeedsBrowser();
        }

        public async Task<MuseSignInResult> ResendAsync(CancellationToken ct)
        {
            RequireStarted();
            var r = await PostAsync("resend-otp", "{}", ct).ConfigureAwait(false);
            return r.Failure ?? MuseSignInResult.CodeSent;
        }

        public async Task<MuseSignInResult> ConfirmAsync(string code, CancellationToken ct)
        {
            RequireStarted();
            _lastCode = code;
            var body = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["otp_code"] = code,
                ["remember_device"] = true,
                ["return_to"] = "/",
                ["security_key_related_origins"] = false,
            });
            var r = await PostAsync("confirm-otp", body, ct, confirm: true).ConfigureAwait(false);
            if (r.Failure is { } f) return f;

            // Only the cookie matters. The 200 body holds a Meta token and is never read.
            foreach (var line in r.Cookies)
            {
                var (name, value, attrs) = SplitCookie(line);
                if (name != MuseCookies.CookieName || !MuseCookies.IsCookieValue(value)) continue;
                DateTime? expires = null;
                if (attrs.TryGetValue("max-age", out var age)
                    && long.TryParse(age, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                    expires = _utcNow().AddSeconds(seconds);
                SignIn = new MuseSignIn(value, expires, "email code", _utcNow());
                return MuseSignInResult.SignedIn;
            }
            // 200 with no sign-in cookie: the server wants a further step this flow does not run.
            return NeedsBrowser();
        }

        private void RequireStarted()
        {
            if (_csrf is null) throw new InvalidOperationException("Request a code before resending or confirming one.");
        }

        private static MuseSignInResult NeedsBrowser() => MuseSignInResult.NeedsBrowser;

        private sealed record Step(MuseSignInResult? Failure, JsonElement Json, IReadOnlyList<string> Cookies);

        private async Task<Step> PostAsync(string name, string body, CancellationToken ct, bool confirm = false, string? redact = null)
        {
            var headers = new Dictionary<string, string> { ["X-Hatch-Waterfall-Id"] = _waterfall };
            if (_csrf is not null) headers["X-Hatch-CSRF-Token"] = _csrf;

            MuseHttpResponse resp;
            try
            {
                resp = await _http.SendAsync(HttpMethod.Post, Auth + name, CookieHeader(), null,
                    Encoding.UTF8.GetBytes(body), ct, headers).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
            {
                return Failed(MuseSignInResult.Unreachable);
            }

            // Cookies from every reply are kept, whatever its status: a 429 can still reset one.
            foreach (var line in resp.SetCookies)
            {
                var (cname, value, attrs) = SplitCookie(line);
                if (cname.Length == 0 || cname == MuseCookies.CookieName) continue;
                if (value.Length == 0 || attrs.TryGetValue("max-age", out var age) && age == "0") _jar.Remove(cname);
                else _jar[cname] = value;
            }

            if (resp.Status is >= 200 and < 300)
            {
                // confirm-otp's body is a Meta token and is deliberately left unparsed.
                var json = confirm ? default : Parse(resp.Body);
                if (!confirm && json.ValueKind != JsonValueKind.Object) return Failed(MuseSignInResult.Unreachable);
                if (name == "restart" && json.GetString("csrf_token") is { Length: > 0 } token) _csrf = token;
                return new Step(null, json, resp.SetCookies);
            }

            var problem = Parse(resp.Body);
            var type = problem.GetString("type");
            SetDetail(problem.GetString("detail"), redact);
            if (resp.Status == 429) return Failed(MuseSignInResult.TooManyAttempts);
            if (resp.Status >= 500) return Failed(MuseSignInResult.Unreachable);
            if (type == "regionNotSupported") return Failed(MuseSignInResult.RegionNotSupported);
            if (type is not null && BrowserTypes.Contains(type)) return Failed(MuseSignInResult.NeedsBrowser);
            return Failed(confirm ? MuseSignInResult.WrongCode
                : name == "send-otp" ? MuseSignInResult.InvalidContact : MuseSignInResult.Unreachable);
        }

        private static Step Failed(MuseSignInResult r) => new(r, default, Array.Empty<string>());

        // The server's own words for the status line, unless they repeat anything this
        // attempt holds secret (the code, the CSRF token, a cookie value, the contact).
        private void SetDetail(string? detail, string? contact)
        {
            Detail = null;
            if (string.IsNullOrWhiteSpace(detail)) return;
            foreach (var secret in Secrets(contact))
                if (detail.Contains(secret, StringComparison.Ordinal)) return;
            Detail = detail.Length > 200 ? detail[..200] : detail;
        }

        private IEnumerable<string> Secrets(string? contact)
        {
            if (!string.IsNullOrEmpty(_lastCode)) yield return _lastCode;
            if (!string.IsNullOrEmpty(_csrf)) yield return _csrf;
            if (!string.IsNullOrEmpty(contact)) yield return contact;
            foreach (var v in _jar.Values) yield return v;
        }

        private string CookieHeader()
        {
            var sb = new StringBuilder();
            foreach (var (k, v) in _jar)
            {
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(k).Append('=').Append(v);
            }
            return sb.ToString();
        }

        private static JsonElement Parse(byte[] body)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.Clone();
            }
            catch (JsonException) { return default; }
        }

        private static (string Name, string Value, Dictionary<string, string> Attrs) SplitCookie(string line)
        {
            var parts = line.Split(';');
            var first = parts[0];
            var eq = first.IndexOf('=');
            var name = eq < 0 ? "" : first[..eq].Trim();
            var value = eq < 0 ? "" : first[(eq + 1)..].Trim();
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < parts.Length; i++)
            {
                var a = parts[i];
                var e = a.IndexOf('=');
                if (e > 0) attrs[a[..e].Trim()] = a[(e + 1)..].Trim();
            }
            return (name, value, attrs);
        }
    }

    internal static class MuseSignInJson
    {
        internal static string? GetString(this JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;

        internal static bool? GetBool(this JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
    }
}
