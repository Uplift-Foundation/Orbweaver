using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.UnitTests.Muse
{
    public class MuseSignInFlowTests
    {
        private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        private static readonly Guid Wf = Guid.Parse("11111111-2222-3333-4444-555555555555");
        private const string Csrf = "csrf-token-0123456789abcdefghijklmnopqrstuv";
        private const string Sess = "hatch-sess-value-that-must-never-appear-in-a-message";
        private const string MetaToken = "frl-meta-access-token-never-parsed";
        private const string Code = "482913";
        private const string Email = "someone@example.org";

        private sealed record Call(string Path, string Cookie, string? Bearer, string Body, IReadOnlyDictionary<string, string>? Headers);

        // Replies come from a queue keyed by path, so a test scripts exactly the measured shapes.
        private sealed class FakeMuseHttp : IMuseHttp
        {
            public readonly List<Call> Calls = new();
            public readonly Dictionary<string, Queue<object>> Script = new();
            public FakeMuseHttp On(string path, params object[] replies)
            {
                Script[path] = new Queue<object>(replies);
                return this;
            }
            public Task<MuseHttpResponse> SendAsync(HttpMethod m, string path, string cookie, string? bearer, byte[]? body,
                CancellationToken ct, IReadOnlyDictionary<string, string>? extraHeaders = null)
            {
                Assert.Equal(HttpMethod.Post, m);
                Calls.Add(new Call(path, cookie, bearer, body is null ? "" : Encoding.UTF8.GetString(body), extraHeaders));
                var q = Script[path];
                var next = q.Count > 1 ? q.Dequeue() : q.Peek();
                if (next is Exception e) throw e;
                return Task.FromResult((MuseHttpResponse)next);
            }
        }

        private static MuseHttpResponse R(int status, string json, params string[] cookies) =>
            new(status, Encoding.UTF8.GetBytes(json)) { SetCookies = cookies };

        private static readonly string[] StartCookies =
        {
            "hatch_native_auth_state=st1; Path=/; Max-Age=600; HttpOnly",
            "hatch_native_auth_device=dv1; Path=/; HttpOnly",
            "hatch_native_auth_temp=tp1; Path=/; HttpOnly",
            "hatch_native_auth_csrf=cs1; Path=/; HttpOnly",
        };

        private static MuseHttpResponse Restart(string state = "started") =>
            R(201, "{\"flow_state\":\"" + state + "\",\"csrf_token\":\"" + Csrf + "\",\"tos\":{},\"saved_accounts\":[]}", StartCookies);

        private static MuseHttpResponse Otp(string state = "otp_sent", bool account = true) =>
            R(201, "{\"registration_state\":\"" + state + "\",\"has_muse_account\":" + (account ? "true" : "false") + "}");

        private static MuseHttpResponse Confirmed(string cookie = "hatch_sess=" + Sess + "; Max-Age=2592000; Domain=.muse.ai; HttpOnly; Secure; SameSite=Lax") =>
            R(200, "{\"redirect_to\":\"/\",\"auth_meta_session\":{\"frl_access_token\":\"" + MetaToken + "\",\"frl_account_id\":\"1\"}}", cookie);

        private static FakeMuseHttp Happy() => new FakeMuseHttp()
            .On("/api/auth/native/restart", Restart())
            .On("/api/auth/native/send-otp", Otp())
            .On("/api/auth/native/resend-otp", R(201, "{}"))
            .On("/api/auth/native/confirm-otp", Confirmed());

        private static MuseSignInFlow Flow(FakeMuseHttp http, string? region = "US", Func<DateTime>? now = null) =>
            new(http, now ?? (() => T0), () => region, () => Wf);

        private static Task<MuseSignInResult> Code_(MuseSignInFlow f) => f.RequestCodeAsync(Email, default);

        [Fact]
        public async Task HappyPath_SendsThreeRequestsWithExactBodiesHeadersAndCarriedCookies()
        {
            var http = Happy();
            var f = Flow(http);
            Assert.Equal(MuseSignInResult.CodeSent, await Code_(f));
            Assert.Equal(MuseSignInResult.SignedIn, await f.ConfirmAsync(Code, default));

            Assert.Equal(new[] { "/api/auth/native/restart", "/api/auth/native/send-otp", "/api/auth/native/confirm-otp" },
                http.Calls.Select(c => c.Path));
            Assert.All(http.Calls, c => Assert.Null(c.Bearer));
            Assert.All(http.Calls, c => Assert.Equal(Wf.ToString(), c.Headers!["X-Hatch-Waterfall-Id"]));

            Assert.Equal("{}", http.Calls[0].Body);
            Assert.Equal("", http.Calls[0].Cookie);
            Assert.False(http.Calls[0].Headers!.ContainsKey("X-Hatch-CSRF-Token"));

            Assert.Equal("{\"contact_point\":\"" + Email + "\",\"region\":\"US\"}", http.Calls[1].Body);
            Assert.Equal(Csrf, http.Calls[1].Headers!["X-Hatch-CSRF-Token"]);
            var carried = "hatch_native_auth_state=st1; hatch_native_auth_device=dv1; hatch_native_auth_temp=tp1; hatch_native_auth_csrf=cs1";
            Assert.Equal(carried, http.Calls[1].Cookie);

            using var doc = JsonDocument.Parse(http.Calls[2].Body);
            var root = doc.RootElement;
            Assert.Equal(Code, root.GetProperty("otp_code").GetString());
            Assert.True(root.GetProperty("remember_device").GetBoolean());
            Assert.Equal("/", root.GetProperty("return_to").GetString());
            Assert.False(root.GetProperty("security_key_related_origins").GetBoolean());
            Assert.Equal(Csrf, http.Calls[2].Headers!["X-Hatch-CSRF-Token"]);
            Assert.Equal(carried, http.Calls[2].Cookie);
        }

        [Fact]
        public async Task SignedIn_ProducesTheCookieWithMaxAgeAsAnInjectedClockExpiry()
        {
            var now = T0;
            var f = Flow(Happy(), now: () => now);
            await Code_(f);
            now = T0.AddSeconds(40);
            await f.ConfirmAsync(Code, default);
            Assert.Equal(new MuseSignIn(Sess, T0.AddSeconds(40).AddDays(30), "email code", T0.AddSeconds(40)), f.SignIn);
            Assert.Null(f.Detail);
        }

        [Theory]
        [InlineData("hatch_sess=" + Sess + "; Domain=.muse.ai; HttpOnly")]
        [InlineData("hatch_sess=" + Sess + "; Max-Age=soon")]
        [InlineData("hatch_sess=" + Sess + "; Max-Age=-5")]
        public async Task SignedIn_WithoutAUsableMaxAge_HasAnUnknownExpiry(string cookie)
        {
            var http = Happy().On("/api/auth/native/confirm-otp", Confirmed(cookie));
            var f = Flow(http);
            await Code_(f);
            Assert.Equal(MuseSignInResult.SignedIn, await f.ConfirmAsync(Code, default));
            Assert.Null(f.SignIn!.ExpiresUtc);
            Assert.Equal(Sess, f.SignIn.HatchSess);
        }

        [Fact]
        public async Task SetCookieWithMaxAgeZeroOrEmptyValue_RemovesItFromTheCarriedJar()
        {
            var http = Happy().On("/api/auth/native/send-otp",
                R(201, "{\"registration_state\":\"otp_sent\",\"has_muse_account\":true}",
                    "hatch_native_auth_temp=; Path=/", "hatch_native_auth_device=dv1; Max-Age=0", "=noname", "junk-without-equals"));
            var f = Flow(http);
            await Code_(f);
            await f.ConfirmAsync(Code, default);
            Assert.Equal("hatch_native_auth_state=st1; hatch_native_auth_csrf=cs1", http.Calls[2].Cookie);
        }

        [Fact]
        public async Task FlowStateNew_InsertsStart_AndAdoptsAFreshTokenIfOneComesBack()
        {
            var http = Happy()
                .On("/api/auth/native/restart", R(201, "{\"flow_state\":\"new\",\"csrf_token\":\"first\"}", StartCookies))
                .On("/api/auth/native/start", R(201, "{\"csrf_token\":\"second\"}"));
            var f = Flow(http);
            Assert.Equal(MuseSignInResult.CodeSent, await Code_(f));
            Assert.Equal(new[] { "/api/auth/native/restart", "/api/auth/native/start", "/api/auth/native/send-otp" },
                http.Calls.Select(c => c.Path));
            Assert.Equal("{}", http.Calls[1].Body);
            Assert.Equal("first", http.Calls[1].Headers!["X-Hatch-CSRF-Token"]);
            Assert.Equal("second", http.Calls[2].Headers!["X-Hatch-CSRF-Token"]);
        }

        [Fact]
        public async Task FlowStateNew_KeepsTheFirstTokenWhenStartReturnsNone()
        {
            var http = Happy()
                .On("/api/auth/native/restart", R(201, "{\"flow_state\":\"new\",\"csrf_token\":\"first\"}", StartCookies))
                .On("/api/auth/native/start", R(201, "{}"));
            var f = Flow(http);
            Assert.Equal(MuseSignInResult.CodeSent, await Code_(f));
            Assert.Equal("first", http.Calls[2].Headers!["X-Hatch-CSRF-Token"]);
        }

        [Fact]
        public async Task FlowStateNew_StartFailing_StopsThere()
        {
            var http = Happy()
                .On("/api/auth/native/restart", R(201, "{\"flow_state\":\"new\",\"csrf_token\":\"first\"}"))
                .On("/api/auth/native/start", R(503, "{}"));
            Assert.Equal(MuseSignInResult.Unreachable, await Code_(Flow(http)));
            Assert.Equal(2, http.Calls.Count);
        }

        [Theory]
        [InlineData("two_factor_required")]
        [InlineData("completion_required")]
        [InlineData("reactivation_required")]
        [InlineData("linking_disclosure_required")]
        [InlineData("registration_blocked")]
        [InlineData("ntp_upsell_restart_required")]
        [InlineData("something_new_nobody_has_seen")]
        public async Task EveryOtherFlowState_NeedsABrowser_AndSendsNoCode(string state)
        {
            var http = Happy().On("/api/auth/native/restart", Restart(state));
            Assert.Equal(MuseSignInResult.NeedsBrowser, await Code_(Flow(http)));
            Assert.Single(http.Calls);
        }

        [Fact]
        public async Task RestartWithoutAToken_NeedsABrowser()
        {
            var http = Happy().On("/api/auth/native/restart", R(201, "{\"flow_state\":\"started\"}"));
            Assert.Equal(MuseSignInResult.NeedsBrowser, await Code_(Flow(http)));
            Assert.Single(http.Calls);
        }

        [Fact]
        public async Task SendOtpOtherThanOtpSent_NeedsABrowser()
        {
            var http = Happy().On("/api/auth/native/send-otp", Otp("password_required"));
            Assert.Equal(MuseSignInResult.NeedsBrowser, await Code_(Flow(http)));
        }

        [Fact]
        public async Task NoMuseAccount_IsReportedEvenWhenACodeWasSent()
        {
            var http = Happy().On("/api/auth/native/send-otp", Otp("otp_sent", account: false));
            Assert.Equal(MuseSignInResult.NoMuseAccount, await Code_(Flow(http)));
        }

        [Fact]
        public async Task Region_IsOmittedWhenTheCultureHasNone()
        {
            var http = Happy();
            await Code_(Flow(http, region: null));
            Assert.Equal("{\"contact_point\":\"" + Email + "\"}", http.Calls[1].Body);
        }

        [Theory]
        [InlineData("en-US", "US")]
        [InlineData("de-DE", "DE")]
        [InlineData("ja-JP", "JP")]
        [InlineData("", null)]
        [InlineData("en", null)]
        [InlineData("es-419", null)]
        public void RegionOf_IsTheTwoLetterRegionOrNull(string culture, string? expected) =>
            Assert.Equal(expected, MuseSignInFlow.RegionOf(CultureInfo.GetCultureInfo(culture)));

        [Fact]
        public void RegionOf_ACultureNameRegionInfoRejects_IsNull() =>
            Assert.Null(MuseSignInFlow.RegionOf(CultureInfo.GetCultureInfo("en-US"), _ => throw new ArgumentException("unknown")));

        [Fact]
        public async Task DefaultRegionAndIdSources_AreUsedWhenNoneAreInjected()
        {
            var http = Happy();
            var f = new MuseSignInFlow(http, () => T0);
            await Code_(f);
            Assert.True(Guid.TryParse(http.Calls[0].Headers!["X-Hatch-Waterfall-Id"], out _));
        }

        [Fact]
        public async Task EachAttempt_GetsAFreshWaterfallId_AndForgetsTheLastAttempt()
        {
            var ids = new Queue<Guid>(new[] { Guid.NewGuid(), Guid.NewGuid() });
            var http = Happy();
            var f = new MuseSignInFlow(http, () => T0, () => "US", ids.Dequeue);
            await Code_(f);
            await f.ConfirmAsync(Code, default);
            Assert.NotNull(f.SignIn);
            await Code_(f);
            Assert.Null(f.SignIn);
            Assert.NotEqual(http.Calls[0].Headers!["X-Hatch-Waterfall-Id"], http.Calls[3].Headers!["X-Hatch-Waterfall-Id"]);
            Assert.Equal("", http.Calls[3].Cookie);
        }

        [Fact]
        public async Task Resend_PostsToResendOtpWithTheSameWaterfallTokenAndCookies()
        {
            var http = Happy();
            var f = Flow(http);
            await Code_(f);
            Assert.Equal(MuseSignInResult.CodeSent, await f.ResendAsync(default));
            var c = http.Calls[2];
            Assert.Equal("/api/auth/native/resend-otp", c.Path);
            Assert.Equal("{}", c.Body);
            Assert.Equal(Csrf, c.Headers!["X-Hatch-CSRF-Token"]);
            Assert.Equal(Wf.ToString(), c.Headers["X-Hatch-Waterfall-Id"]);
            Assert.Contains("hatch_native_auth_state=st1", c.Cookie);
        }

        [Fact]
        public async Task Resend_RateLimited_ReportsTooManyAttempts()
        {
            var http = Happy().On("/api/auth/native/resend-otp", R(429, "{\"type\":\"rateLimited\",\"detail\":\"Slow down\"}"));
            var f = Flow(http);
            await Code_(f);
            Assert.Equal(MuseSignInResult.TooManyAttempts, await f.ResendAsync(default));
            Assert.Equal("Slow down", f.Detail);
        }

        [Fact]
        public async Task ResendOrConfirm_BeforeRequestingACode_IsAProgrammingError()
        {
            var f = Flow(Happy());
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.ResendAsync(default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.ConfirmAsync(Code, default));
        }

        [Fact]
        public async Task WrongCode_IsWrongCode_WithTheServersOwnDetail_AndNoSignIn()
        {
            var http = Happy().On("/api/auth/native/confirm-otp",
                R(400, "{\"type\":\"invalidOtp\",\"title\":\"Bad\",\"detail\":\"That code is not right.\"}"));
            var f = Flow(http);
            await Code_(f);
            Assert.Equal(MuseSignInResult.WrongCode, await f.ConfirmAsync("000000", default));
            Assert.Equal("That code is not right.", f.Detail);
            Assert.Null(f.SignIn);
        }

        [Fact]
        public async Task WrongCode_WithAnUnparseableBody_StillWrongCode_WithNoDetail()
        {
            var http = Happy().On("/api/auth/native/confirm-otp", R(400, "<html>nope</html>"));
            var f = Flow(http);
            await Code_(f);
            Assert.Equal(MuseSignInResult.WrongCode, await f.ConfirmAsync("000000", default));
            Assert.Null(f.Detail);
        }

        [Fact]
        public async Task LongDetail_IsCutToTwoHundredCharacters()
        {
            var http = Happy().On("/api/auth/native/confirm-otp", R(400, "{\"detail\":\"" + new string('x', 500) + "\"}"));
            var f = Flow(http);
            await Code_(f);
            await f.ConfirmAsync("000000", default);
            Assert.Equal(200, f.Detail!.Length);
        }

        [Theory]
        [InlineData("checkpointRequired")]
        [InlineData("two_factor_required")]
        [InlineData("registration_blocked")]
        public async Task A403Problem_OfAKnownBrowserKind_NeedsABrowser_OnAnyStep(string type)
        {
            var body = "{\"type\":\"" + type + "\",\"checkpointUrl\":\"https://example.test/cp\",\"detail\":\"Finish in a browser\"}";
            foreach (var path in new[] { "restart", "send-otp", "confirm-otp" })
            {
                var http = Happy().On("/api/auth/native/" + path, R(403, body));
                var f = Flow(http);
                var r = path == "confirm-otp"
                    ? await Code_(f) is MuseSignInResult.CodeSent ? await f.ConfirmAsync(Code, default) : MuseSignInResult.Unreachable
                    : await Code_(f);
                Assert.Equal(MuseSignInResult.NeedsBrowser, r);
                Assert.Equal("Finish in a browser", f.Detail);
            }
        }

        [Fact]
        public async Task RegionNotSupported_OnAnyStep()
        {
            var http = Happy().On("/api/auth/native/send-otp", R(403, "{\"type\":\"regionNotSupported\"}"));
            Assert.Equal(MuseSignInResult.RegionNotSupported, await Code_(Flow(http)));
        }

        [Fact]
        public async Task TooManyRequests_OnRestart_IsTooManyAttempts()
        {
            var http = Happy().On("/api/auth/native/restart", R(429, "{}"));
            Assert.Equal(MuseSignInResult.TooManyAttempts, await Code_(Flow(http)));
        }

        [Theory]
        [InlineData(500)]
        [InlineData(502)]
        [InlineData(503)]
        public async Task ServerErrors_AreUnreachable_OnEveryStep(int status)
        {
            foreach (var path in new[] { "restart", "send-otp", "confirm-otp" })
            {
                var http = Happy().On("/api/auth/native/" + path, R(status, "{}"));
                var f = Flow(http);
                var r = path == "confirm-otp"
                    ? (await Code_(f), await f.ConfirmAsync(Code, default)).Item2
                    : await Code_(f);
                Assert.Equal(MuseSignInResult.Unreachable, r);
            }
        }

        [Fact]
        public async Task A400OnSendOtp_IsInvalidContact_WithTheServersDetail_NotAnUnreachable()
        {
            var http = Happy().On("/api/auth/native/send-otp", R(400, "{\"type\":\"invalidContactPoint\",\"detail\":\"Enter a valid email.\"}"));
            var f = Flow(http);
            Assert.Equal(MuseSignInResult.InvalidContact, await Code_(f));
            Assert.Equal("Enter a valid email.", f.Detail);
        }

        [Fact]
        public async Task AnUnknown4xxOnRestartOrResend_IsStillUnreachable_WithItsDetail()
        {
            var http = Happy().On("/api/auth/native/restart", R(400, "{\"detail\":\"Nope.\"}"));
            var f = Flow(http);
            Assert.Equal(MuseSignInResult.Unreachable, await Code_(f));
            Assert.Equal("Nope.", f.Detail);

            var h2 = Happy().On("/api/auth/native/resend-otp", R(400, "{\"detail\":\"Nope.\"}"));
            var g = Flow(h2);
            await Code_(g);
            Assert.Equal(MuseSignInResult.Unreachable, await g.ResendAsync(default));
        }

        [Theory]
        [InlineData("a;b")]
        [InlineData("a b")]
        [InlineData("a,b")]
        [InlineData("a\"b")]
        [InlineData("a\\b")]
        [InlineData("a\u0001b")]
        [InlineData("a\u00e9b")]
        public async Task AHatchSessWithAnIllegalCookieOctet_IsNeverAccepted(string value)
        {
            // The cookie header cannot carry these anyway; a value that decodes to one is refused, not stored.
            var http = Happy().On("/api/auth/native/confirm-otp", R(200, "{}", "hatch_sess=" + value));
            var f = Flow(http);
            await Code_(f);
            var r = await f.ConfirmAsync(Code, default);
            if (value.Contains(';')) Assert.Equal("a", f.SignIn?.HatchSess);   // Set-Cookie ends at ';': what precedes it is the value
            else
            {
                Assert.Equal(MuseSignInResult.NeedsBrowser, r);
                Assert.Null(f.SignIn);
            }
        }

        [Theory]
        [InlineData(typeof(HttpRequestException))]
        [InlineData(typeof(TimeoutException))]
        public async Task TransportFailure_OnEveryStep_IsUnreachable(Type exception)
        {
            foreach (var path in new[] { "restart", "send-otp", "resend-otp", "confirm-otp" })
            {
                var http = Happy().On("/api/auth/native/" + path, (Exception)Activator.CreateInstance(exception)!);
                var f = Flow(http);
                var r = path switch
                {
                    "restart" or "send-otp" => await Code_(f),
                    "resend-otp" => await Code_(f) is MuseSignInResult.CodeSent ? await f.ResendAsync(default) : MuseSignInResult.CodeSent,
                    _ => await Code_(f) is MuseSignInResult.CodeSent ? await f.ConfirmAsync(Code, default) : MuseSignInResult.CodeSent,
                };
                Assert.Equal(MuseSignInResult.Unreachable, r);
            }
        }

        [Fact]
        public async Task CallerCancellation_Propagates()
        {
            var http = Happy().On("/api/auth/native/restart", new OperationCanceledException());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Code_(Flow(http)));
        }

        [Fact]
        public async Task ASuccessReplyThatIsNotAJsonObject_IsUnreachable()
        {
            foreach (var body in new[] { "not json", "[1,2]" })
            {
                var http = Happy().On("/api/auth/native/restart", R(201, body));
                Assert.Equal(MuseSignInResult.Unreachable, await Code_(Flow(http)));
            }
        }

        [Fact]
        public async Task Confirm200WithNoHatchSessCookie_NeedsABrowser()
        {
            foreach (var cookies in new[] { Array.Empty<string>(), new[] { "other=1; Path=/" }, new[] { "hatch_sess=; Max-Age=0" } })
            {
                var http = Happy().On("/api/auth/native/confirm-otp", R(200, "{\"redirect_to\":\"/\"}", cookies));
                var f = Flow(http);
                await Code_(f);
                Assert.Equal(MuseSignInResult.NeedsBrowser, await f.ConfirmAsync(Code, default));
                Assert.Null(f.SignIn);
            }
        }

        [Fact]
        public async Task ConfirmBody_IsNeverParsed_SoABodyThatIsNotJsonStillSignsIn()
        {
            var http = Happy().On("/api/auth/native/confirm-otp",
                R(200, "this is not json " + MetaToken, "hatch_sess=" + Sess + "; Max-Age=60"));
            var f = Flow(http);
            await Code_(f);
            Assert.Equal(MuseSignInResult.SignedIn, await f.ConfirmAsync(Code, default));
        }

        [Fact]
        public async Task NoSecretAppearsInAnyMessageDetailExceptionOrResult_EvenWhenTheServerEchoesThem()
        {
            // The server's `detail` repeats the code, the CSRF token, a cookie value and the contact.
            foreach (var secret in new[] { Code, Csrf, "st1", Email })
            {
                var http = Happy().On("/api/auth/native/confirm-otp",
                    R(400, "{\"type\":\"invalidOtp\",\"detail\":\"Wrong " + secret + " here\"}"))
                    .On("/api/auth/native/send-otp", Otp());
                var f = Flow(http);
                await Code_(f);
                var r = await f.ConfirmAsync(Code, default);
                Assert.Equal(MuseSignInResult.WrongCode, r);
                if (secret != Email) Assert.Null(f.Detail);
            }

            var echoContact = Happy().On("/api/auth/native/send-otp", R(400, "{\"detail\":\"No account for " + Email + "\"}"));
            var g = Flow(echoContact);
            await Code_(g);
            Assert.Null(g.Detail);

            // After a full sign-in, nothing the flow exposes carries a secret.
            var ok = Flow(Happy());
            await Code_(ok);
            await ok.ConfirmAsync(Code, default);
            var surface = string.Join("|", ok.Detail, ok.SignIn!.Source, ok.SignIn.ToString().Replace(Sess, ""), MuseSignInResult.SignedIn);
            foreach (var secret in new[] { Code, Csrf, MetaToken, "st1", "dv1", "tp1", "cs1" })
                Assert.DoesNotContain(secret, surface);

            // And the Meta token is in no field of the sign-in at all.
            Assert.DoesNotContain(MetaToken, ok.SignIn.ToString());
            Assert.DoesNotContain(MetaToken, ok.SignIn.HatchSess);
            Assert.Equal(Sess, ok.SignIn.HatchSess);
        }

        [Fact]
        public async Task SetCookieWithAMaxAgeThatIsNotZero_IsKept_AndOneWithNoMaxAgeIsKept()
        {
            var http = Happy().On("/api/auth/native/send-otp",
                R(201, "{\"registration_state\":\"otp_sent\",\"has_muse_account\":true}",
                    "hatch_native_auth_temp=newtemp; Max-Age=5", "hatch_native_auth_extra=x; Path=/"));
            var f = Flow(http);
            await Code_(f);
            await f.ConfirmAsync(Code, default);
            Assert.Contains("hatch_native_auth_temp=newtemp", http.Calls[2].Cookie);
            Assert.Contains("hatch_native_auth_extra=x", http.Calls[2].Cookie);
        }

        [Fact]
        public async Task AFlowStateThatIsNotAString_NeedsABrowser()
        {
            var http = Happy().On("/api/auth/native/restart", R(201, "{\"flow_state\":5,\"csrf_token\":\"t\"}"));
            Assert.Equal(MuseSignInResult.NeedsBrowser, await Code_(Flow(http)));
        }

        [Fact]
        public async Task HasMuseAccountThatIsNotABoolean_IsNotTreatedAsAnAnswer()
        {
            foreach (var body in new[] { "{\"registration_state\":\"otp_sent\",\"has_muse_account\":\"no\"}",
                                         "{\"registration_state\":\"otp_sent\"}" })
            {
                var http = Happy().On("/api/auth/native/send-otp", R(201, body));
                Assert.Equal(MuseSignInResult.CodeSent, await Code_(Flow(http)));
            }
        }

        [Fact]
        public void TheJsonHelpers_AnswerNullForEveryShapeThatIsNotAMatch()
        {
            var obj = JsonDocument.Parse("{\"s\":\"v\",\"n\":1,\"t\":true,\"f\":false}").RootElement;
            Assert.Equal("v", obj.GetString("s"));
            Assert.Null(obj.GetString("n"));
            Assert.Null(obj.GetString("missing"));
            Assert.Null(default(JsonElement).GetString("s"));
            Assert.Null(JsonDocument.Parse("[1]").RootElement.GetString("s"));
            Assert.True(obj.GetBool("t"));
            Assert.False(obj.GetBool("f"));
            Assert.Null(obj.GetBool("n"));
            Assert.Null(obj.GetBool("s"));
            Assert.Null(obj.GetBool("missing"));
            Assert.Null(default(JsonElement).GetBool("t"));
        }
    }
}
