using System.Net.Http;
using System.Text;
using Xunit;

namespace Orbweaver.UnitTests.Muse
{
    public class MuseAuthTests
    {
        private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

        private sealed record Call(HttpMethod Method, string Path, string Cookie, string? Bearer, string? Body);

        private sealed class FakeHttp : IMuseHttp
        {
            public readonly List<Call> Calls = new();
            public Func<Call, MuseHttpResponse> Reply = _ => new(200, "{}"u8.ToArray());
            public Task<MuseHttpResponse> SendAsync(HttpMethod m, string path, string cookie, string? bearer, byte[]? body, CancellationToken ct, IReadOnlyDictionary<string, string>? extra = null)
            {
                var c = new Call(m, path, cookie, bearer, body is null ? null : Encoding.UTF8.GetString(body));
                Calls.Add(c);
                return Task.FromResult(Reply(c));
            }
        }

        private sealed class FakeStore : IMuseCookieStore
        {
            public MuseSignIn? Value;
            public MuseSignIn? Load() => Value;
            public MuseSaveOutcome Save(MuseSignIn c) { Value = c; return MuseSaveOutcome.Saved; }
            public void Clear() => Value = null;
        }

        private static MuseHttpResponse J(string json, int status = 200) => new(status, Encoding.UTF8.GetBytes(json));

        // The happy chain, with each reply overridable by path.
        private static Func<Call, MuseHttpResponse> Chain(Func<string, MuseHttpResponse?>? over = null) => c =>
            over?.Invoke(c.Path) ?? c.Path switch
            {
                "/api/auth/check" => J("{\"access_token\":\"acc\"}"),
                "/api/session" => J("{\"vm_id\":\"vm1\",\"vm_state\":\"UNKNOWN\"}"),
                "/api/hatch/token" => J("{\"token\":\"tok\"}"),
                "/api/hatch/vm/wake" => J("{\"status\":\"ok\"}"),
                _ => J("{}", 404),
            };

        private static (MuseAuth Auth, FakeHttp Http, FakeStore Store, Func<DateTime> Clock, Action<TimeSpan> Advance) Make(
            Func<string, MuseHttpResponse?>? over = null, MuseSignIn? signIn = null)
        {
            var http = new FakeHttp { Reply = Chain(over) };
            var store = new FakeStore { Value = signIn ?? new MuseSignIn("HS", null, "paste", T0) };
            var now = T0;
            var auth = new MuseAuth(http, store, () => now);
            return (auth, http, store, () => now, d => now += d);
        }

        [Fact]
        public async Task Chain_SendsExactCallsInOrder_AndReturnsTheTicket()
        {
            var (auth, http, _, _, _) = Make();
            var (t, f) = await auth.TicketAsync(false, default);
            Assert.Equal(MuseAuthFailure.None, f);
            Assert.Equal(new MuseTicket("vm1", "tok", T0), t);

            Assert.Equal(3, http.Calls.Count);
            Assert.Equal((HttpMethod.Post, "/api/auth/check", "hatch_sess=HS", (string?)null, (string?)null),
                (http.Calls[0].Method, http.Calls[0].Path, http.Calls[0].Cookie, http.Calls[0].Bearer, http.Calls[0].Body));
            Assert.Equal((HttpMethod.Get, "/api/session", "hatch_sess=HS", (string?)null, (string?)null),
                (http.Calls[1].Method, http.Calls[1].Path, http.Calls[1].Cookie, http.Calls[1].Bearer, http.Calls[1].Body));
            var c = http.Calls[2];
            Assert.Equal(HttpMethod.Post, c.Method);
            Assert.Equal("/api/hatch/token", c.Path);
            Assert.Equal("hatch_sess=HS", c.Cookie);
            Assert.Equal("acc", c.Bearer);
            Assert.Equal("{\"vmAddress\":\"wss://vm1.metaaivm.com/\",\"vmName\":\"vm1\"}", c.Body);
        }

        [Fact]
        public async Task NothingStored_IsSignInMissing_AndMakesNoCall()
        {
            var (auth, http, store, _, _) = Make();
            store.Value = null;
            Assert.Equal((null, MuseAuthFailure.SignInMissing), await auth.TicketAsync(false, default));
            Assert.Empty(http.Calls);
        }

        [Fact]
        public async Task StoredButExpired_IsSignInExpired_AndMakesNoCall()
        {
            var (auth, http, _, _, _) = Make(signIn: new MuseSignIn("HS", T0.AddSeconds(-1), "paste", T0));
            Assert.Equal((null, MuseAuthFailure.SignInExpired), await auth.TicketAsync(false, default));
            Assert.Empty(http.Calls);
        }

        [Theory]
        [InlineData("/api/auth/check", 401)]
        [InlineData("/api/auth/check", 403)]
        [InlineData("/api/session", 401)]
        [InlineData("/api/session", 403)]
        public async Task AuthRefusal_AtAnyStep_IsSignInExpired(string path, int status)
        {
            var (auth, _, _, _, _) = Make(p => p == path ? J("{}", status) : null);
            Assert.Equal((null, MuseAuthFailure.SignInExpired), await auth.TicketAsync(false, default));
        }

        [Theory]
        [InlineData("/api/auth/check", 500)]
        [InlineData("/api/auth/check", 429)]
        [InlineData("/api/session", 503)]
        [InlineData("/api/hatch/token", 500)]
        [InlineData("/api/hatch/token", 401)]
        [InlineData("/api/hatch/token", 403)]
        public async Task ServerTrouble_AtAnyStep_IsUnreachable(string path, int status)
        {
            var (auth, _, _, _, _) = Make(p => p == path ? J("{}", status) : null);
            Assert.Equal((null, MuseAuthFailure.Unreachable), await auth.TicketAsync(false, default));
        }

        [Theory]
        [InlineData("/api/auth/check", "{}")]
        [InlineData("/api/auth/check", "{\"access_token\":5}")]
        [InlineData("/api/auth/check", "[1]")]
        [InlineData("/api/auth/check", "not json")]
        [InlineData("/api/session", "not json")]
        [InlineData("/api/hatch/token", "{}")]
        public async Task UnusableBody_IsUnreachable(string path, string body)
        {
            var (auth, _, _, _, _) = Make(p => p == path ? J(body) : null);
            Assert.Equal((null, MuseAuthFailure.Unreachable), await auth.TicketAsync(false, default));
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"vm_id\":\"\"}")]
        [InlineData("{\"vm_id\":null}")]
        [InlineData("{\"status\":\"unavailable\",\"vm_resolution_issue\":{\"kind\":\"retryable\"}}")]
        public async Task SessionWithoutVm_IsVmUnassigned(string body)
        {
            var (auth, http, _, _, _) = Make(p => p == "/api/session" ? J(body) : null);
            Assert.Equal((null, MuseAuthFailure.VmUnassigned), await auth.TicketAsync(false, default));
            Assert.Equal(2, http.Calls.Count);
        }

        [Fact]
        public async Task TransportException_IsUnreachable_ButCallerCancellationPropagates()
        {
            var (auth, http, _, _, _) = Make();
            http.Reply = _ => throw new HttpRequestException("down");
            Assert.Equal((null, MuseAuthFailure.Unreachable), await auth.TicketAsync(false, default));
            http.Reply = _ => throw new TimeoutException();
            Assert.Equal((null, MuseAuthFailure.Unreachable), await auth.TicketAsync(false, default));
            http.Reply = _ => throw new OperationCanceledException();
            await Assert.ThrowsAsync<OperationCanceledException>(() => auth.TicketAsync(false, default));
        }

        [Fact]
        public async Task Cached_UntilFifteenMinutes_ThenRefetched()
        {
            var (auth, http, _, _, advance) = Make();
            await auth.TicketAsync(false, default);
            advance(TimeSpan.FromMinutes(14) + TimeSpan.FromSeconds(59));
            var (t, _) = await auth.TicketAsync(false, default);
            Assert.Equal(3, http.Calls.Count);
            Assert.Equal(T0, t!.IssuedUtc);

            advance(TimeSpan.FromSeconds(1));
            var (t2, _) = await auth.TicketAsync(false, default);
            Assert.Equal(6, http.Calls.Count);
            Assert.Equal(T0.AddMinutes(15), t2!.IssuedUtc);
        }

        [Fact]
        public async Task Fresh_BypassesTheCache()
        {
            var (auth, http, _, _, _) = Make();
            await auth.TicketAsync(false, default);
            await auth.TicketAsync(true, default);
            Assert.Equal(6, http.Calls.Count);
        }

        [Fact]
        public async Task ReplacingTheStoredSignIn_DropsTheCache()
        {
            var (auth, http, store, _, _) = Make();
            await auth.TicketAsync(false, default);
            store.Save(new MuseSignIn("OTHER", null, "paste", T0));
            await auth.TicketAsync(false, default);
            Assert.Equal(6, http.Calls.Count);
            Assert.Equal("hatch_sess=OTHER", http.Calls[3].Cookie);
        }

        [Fact]
        public async Task ClearingTheStore_DropsTheCache_AndASaveAfterwardsStartsClean()
        {
            var (auth, http, store, _, _) = Make();
            var original = store.Value!;
            await auth.TicketAsync(false, default);
            store.Clear();
            Assert.Equal(MuseAuthFailure.SignInMissing, (await auth.TicketAsync(false, default)).Failure);
            store.Save(original);
            await auth.TicketAsync(false, default);
            Assert.Equal(6, http.Calls.Count);
        }

        [Fact]
        public async Task Expiry_DropsTheCache_ThenSignInExpiredIsReported()
        {
            var (auth, http, store, _, advance) = Make(signIn: new MuseSignIn("HS", T0.AddMinutes(5), "paste", T0));
            await auth.TicketAsync(false, default);
            advance(TimeSpan.FromMinutes(6));
            Assert.Equal(MuseAuthFailure.SignInExpired, (await auth.TicketAsync(false, default)).Failure);
            Assert.Equal(3, http.Calls.Count);
        }

        [Fact]
        public async Task FailureDoesNotPoisonTheCache()
        {
            var (auth, http, _, _, _) = Make();
            await auth.TicketAsync(false, default);
            http.Reply = Chain(p => p == "/api/session" ? J("{}", 503) : null);
            Assert.Equal(MuseAuthFailure.Unreachable, (await auth.TicketAsync(true, default)).Failure);
            http.Reply = Chain();
            var (t, f) = await auth.TicketAsync(false, default);
            Assert.Equal(MuseAuthFailure.None, f);
            Assert.NotNull(t);
        }

        [Fact]
        public async Task Wake_ReusesTheCachedBearer_AndSendsTheRightBody()
        {
            var (auth, http, _, _, _) = Make();
            await auth.TicketAsync(false, default);
            Assert.True(await auth.WakeAsync("vm1", default));
            Assert.Equal(4, http.Calls.Count);
            var c = http.Calls[3];
            Assert.Equal(HttpMethod.Post, c.Method);
            Assert.Equal("/api/hatch/vm/wake", c.Path);
            Assert.Equal("hatch_sess=HS", c.Cookie);
            Assert.Equal("acc", c.Bearer);
            Assert.Equal("{\"vm_id\":\"vm1\",\"retry_count\":0}", c.Body);
        }

        [Fact]
        public async Task Wake_WithoutACachedBearer_AsksForOne_AndWithAnOldOne_AsksAgain()
        {
            var (auth, http, _, _, advance) = Make();
            Assert.True(await auth.WakeAsync("vm1", default));
            Assert.Equal(new[] { "/api/auth/check", "/api/hatch/vm/wake" }, http.Calls.Select(c => c.Path));

            await auth.TicketAsync(false, default);
            advance(TimeSpan.FromMinutes(16));
            http.Calls.Clear();
            Assert.True(await auth.WakeAsync("vm1", default));
            Assert.Equal(new[] { "/api/auth/check", "/api/hatch/vm/wake" }, http.Calls.Select(c => c.Path));
        }

        [Fact]
        public async Task Wake_FalseWhenNotAcceptedOrNoSignInOrNoBearerOrTransportFails()
        {
            var (auth, http, store, _, _) = Make(p => p == "/api/hatch/vm/wake" ? J("{}", 500) : null);
            Assert.False(await auth.WakeAsync("vm1", default));

            var (auth2, _, _, _, _) = Make(p => p == "/api/auth/check" ? J("{}", 401) : null);
            Assert.False(await auth2.WakeAsync("vm1", default));

            var (auth3, _, store3, _, _) = Make();
            store3.Value = null;
            Assert.False(await auth3.WakeAsync("vm1", default));

            http.Reply = _ => throw new HttpRequestException();
            Assert.False(await auth.WakeAsync("vm1", default));
            http.Reply = _ => throw new TimeoutException();
            Assert.False(await auth.WakeAsync("vm1", default));
            http.Reply = _ => J("not json");
            Assert.False(await auth.WakeAsync("vm1", default));
            http.Reply = _ => throw new InvalidOperationException();
            Assert.False(await auth.WakeAsync("vm1", default));

        }

        [Fact]
        public async Task ConcurrentCallers_ShareOneChain()
        {
            var (auth, http, _, _, _) = Make();
            var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => auth.TicketAsync(false, default)));
            Assert.All(results, r => Assert.Equal(MuseAuthFailure.None, r.Item2));
            Assert.Equal(3, http.Calls.Count);
        }

        [Fact]
        public void TheDefaultPeekAndHasSignIn_FallBackToLoad_AndNeverCarryTheValue()
        {
            IMuseCookieStore store = new FakeStore();
            Assert.Null(store.Peek());
            Assert.False(store.HasSignIn());
            ((FakeStore)store).Value = new MuseSignIn("SECRET", T0.AddDays(1), "paste", T0);
            Assert.Equal(new MuseSignInInfo(T0.AddDays(1), T0, "paste"), store.Peek());
            Assert.DoesNotContain("SECRET", store.Peek()!.ToString());
            Assert.True(store.HasSignIn());
        }

        [Theory]
        [InlineData(199, false)]
        [InlineData(200, true)]
        [InlineData(204, true)]
        [InlineData(299, true)]
        [InlineData(300, false)]
        [InlineData(404, false)]
        public async Task Wake_SucceedsOnlyOnA2xx(int status, bool expected)
        {
            var (auth, _, _, _, _) = Make(p => p == "/api/hatch/vm/wake" ? J("{}", status) : null);
            Assert.Equal(expected, await auth.WakeAsync("vm1", default));
        }
    }
}
