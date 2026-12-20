using System.Net.Http;
using System.Text;
using Xunit;

namespace Orbweaver.UnitTests.Muse
{
    public class MuseImportTests
    {
        private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        private static readonly string Value = new string('a', 60) + new string('B', 60);

        private sealed class FakeHttp : IMuseHttp
        {
            public int Calls; public string? Cookie; public string? Path; public HttpMethod? Method;
            public Func<MuseHttpResponse> Reply = () => new(200, Encoding.UTF8.GetBytes("{\"access_token\":\"t\"}"));
            public Task<MuseHttpResponse> SendAsync(HttpMethod m, string p, string c, string? b, byte[]? body, CancellationToken ct, IReadOnlyDictionary<string, string>? extra = null)
            { Calls++; Cookie = c; Path = p; Method = m; return Task.FromResult(Reply()); }
        }

        private sealed class FakeStore : IMuseCookieStore
        {
            public MuseSignIn? Value; public int Saves; public MuseSaveOutcome Outcome = MuseSaveOutcome.Saved;
            public MuseSignIn? Load() => Value;
            public MuseSaveOutcome Save(MuseSignIn c) { Saves++; if (Outcome == MuseSaveOutcome.Saved) Value = c; return Outcome; }
            public void Clear() => Value = null;
        }

        private static MuseSignIn Cand(DateTime? exp = null) => new(Value, exp, "paste", Now);
        private static MuseSourceResult Ok(DateTime? exp = null) => new(Cand(exp), null);
        private static Task<MuseImportResult> Run(MuseSourceResult s, FakeHttp h, FakeStore st) =>
            MuseImport.RunAsync(s, h, st, () => Now, default);

        [Fact]
        public async Task Accepted_ChecksOnceWithTheCookie_ThenSaves()
        {
            var h = new FakeHttp(); var st = new FakeStore();
            var r = await Run(Ok(Now.AddDays(30)), h, st);
            Assert.Equal(MuseImportOutcome.SignedIn, r.Outcome);
            Assert.Equal("Signed in.", r.Message);
            Assert.Equal((1, "/api/auth/check", "hatch_sess=" + Value, HttpMethod.Post), (h.Calls, h.Path, h.Cookie, h.Method));
            Assert.Equal(Value, st.Value!.HatchSess);
        }

        [Theory]
        [InlineData(401)]
        [InlineData(403)]
        public async Task Refused_KeepsTheWorkingSignIn(int status)
        {
            var h = new FakeHttp { Reply = () => new(status, []) };
            var old = new MuseSignIn("WORKING", null, "paste", Now);
            var st = new FakeStore { Value = old };
            var r = await Run(Ok(), h, st);
            Assert.Equal(MuseImportOutcome.NotAccepted, r.Outcome);
            Assert.Equal("That sign-in was not accepted. It may be expired or the wrong cookie.", r.Message);
            Assert.Same(old, st.Value);
            Assert.Equal(0, st.Saves);
        }

        [Theory]
        [InlineData(500)]
        [InlineData(502)]
        [InlineData(404)]
        public async Task ServerTrouble_IsUnreachable_AndSavesNothing(int status)
        {
            var st = new FakeStore();
            var r = await Run(Ok(), new FakeHttp { Reply = () => new(status, []) }, st);
            Assert.Equal(MuseImportOutcome.Unreachable, r.Outcome);
            Assert.Equal(0, st.Saves);
        }

        [Theory]
        [InlineData("<html>portal</html>")]
        [InlineData("{}")]
        [InlineData("{\"access_token\":1}")]
        [InlineData("[]")]
        public async Task A200ThatIsNotAnAuthCheck_IsUnreachable_AndSavesNothing(string body)
        {
            var st = new FakeStore();
            var r = await Run(Ok(), new FakeHttp { Reply = () => new(200, Encoding.UTF8.GetBytes(body)) }, st);
            Assert.Equal(MuseImportOutcome.Unreachable, r.Outcome);
            Assert.Equal(0, st.Saves);
        }

        [Fact]
        public async Task TransportFailure_IsUnreachable_AndKeepsTheStoredOne()
        {
            var old = new MuseSignIn("WORKING", null, "paste", Now);
            foreach (Exception ex in new Exception[] { new HttpRequestException(), new TimeoutException() })
            {
                var st = new FakeStore { Value = old };
                var r = await Run(Ok(), new FakeHttp { Reply = () => throw ex }, st);
                Assert.Equal(MuseImportOutcome.Unreachable, r.Outcome);
                Assert.Contains("existing sign-in", r.Message);
                Assert.Same(old, st.Value);
            }
        }

        [Fact]
        public async Task CallerCancellation_Propagates()
        {
            var st = new FakeStore();
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                Run(Ok(), new FakeHttp { Reply = () => throw new OperationCanceledException() }, st));
        }

        [Fact]
        public async Task AlreadyExpiredCandidate_IsRefusedWithoutAnyRequest()
        {
            var h = new FakeHttp(); var st = new FakeStore();
            var r = await Run(Ok(Now), h, st);
            Assert.Equal(MuseImportOutcome.Expired, r.Outcome);
            Assert.Equal(0, h.Calls);
            Assert.Equal(0, st.Saves);
        }

        [Fact]
        public async Task StoreThatRefuses_IsReportedHonestly()
        {
            var r = await Run(Ok(), new FakeHttp(), new FakeStore { Outcome = MuseSaveOutcome.RefusedExpired });
            Assert.Equal(MuseImportOutcome.Expired, r.Outcome);
            r = await Run(Ok(), new FakeHttp(), new FakeStore { Outcome = MuseSaveOutcome.RefusedEmpty });
            Assert.Equal(MuseImportOutcome.NotAccepted, r.Outcome);
            Assert.Contains("could not be saved", r.Message);
        }

        [Fact]
        public async Task NoCandidate_ReportsTheSourcesProblem_AndTouchesNothing()
        {
            var h = new FakeHttp(); var st = new FakeStore();
            var r = await Run(new MuseSourceResult(null, "why"), h, st);
            Assert.Equal((MuseImportOutcome.NothingFound, "why"), (r.Outcome, r.Message));
            r = await Run(new MuseSourceResult(null, null), h, st);
            Assert.Equal("No Muse sign-in found.", r.Message);
            Assert.Equal(0, h.Calls);
        }

        // ── sources ────────────────────────────────────────────────────────

        [Fact]
        public void Paste_FindsTheCookie_OrPointsAtTheDevToolsRecipe()
        {
            var ok = MuseCookieSources.FromPaste(Value, Now);
            Assert.Equal("paste", ok.SignIn!.Source);
            Assert.Null(ok.Problem);
            var bad = MuseCookieSources.FromPaste("nonsense", Now);
            Assert.Null(bad.SignIn);
            Assert.Contains("developer tools", bad.Problem);
            Assert.Null(MuseCookieSources.FromPaste(null, Now).SignIn);
        }

        [Fact]
        public void File_ReadsThroughTheSeam()
        {
            var r = MuseCookieSources.FromFile("/x/cookies.txt", Now, _ => "muse.ai\tF\t/\tT\t0\thatch_sess\t" + Value);
            Assert.Equal("cookies file", r.SignIn!.Source);
            Assert.Equal(Value, r.SignIn.HatchSess);
        }

        [Fact]
        public void File_WithoutTheCookie_SaysSo()
        {
            var r = MuseCookieSources.FromFile("/x/cookies.txt", Now, _ => "# empty\n");
            Assert.Null(r.SignIn);
            Assert.Contains("No hatch_sess cookie", r.Problem);
        }

        [Theory]
        [InlineData(typeof(IOException))]
        [InlineData(typeof(UnauthorizedAccessException))]
        public void File_ThatCannotBeRead_SaysSo(Type ex)
        {
            var r = MuseCookieSources.FromFile("/x", Now, _ => throw (Exception)Activator.CreateInstance(ex)!);
            Assert.Equal("That file could not be read.", r.Problem);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public void File_NoPath_AsksForOne(string? path) =>
            Assert.Equal("Choose a cookies file first.", MuseCookieSources.FromFile(path, Now).Problem);

        [Theory]
        [InlineData(true, "Cmd+Option+I")]
        [InlineData(false, "F12")]
        public void PasteHint_NamesThePlatformsShortcut(bool mac, string shortcut)
        {
            Assert.Contains(shortcut, MuseCookieSources.PasteHintFor(mac));
            Assert.Contains("hatch_sess", MuseCookieSources.PasteHintFor(mac));
            Assert.Contains(OperatingSystem.IsMacOS() ? "Cmd+Option+I" : "F12", MuseCookieSources.PasteHint);
        }

        [Fact]
        public async Task AStoreThatCannotWrite_IsReportedInPlainWords_NotThrown()
        {
            var st = new FakeStore { Outcome = MuseSaveOutcome.RefusedUnwritable };
            var r = await Run(Ok(Now.AddDays(30)), new FakeHttp(), st);
            Assert.Equal(MuseImportOutcome.NotAccepted, r.Outcome);
            Assert.Equal("That sign-in could not be saved on this machine.", r.Message);
        }
    }
}
