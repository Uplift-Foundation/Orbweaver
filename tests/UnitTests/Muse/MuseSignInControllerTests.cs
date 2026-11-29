using System.Net.Http;
using System.Text;
using Xunit;

namespace Orbweaver.UnitTests.Muse
{
    public class MuseSignInControllerTests
    {
        private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        private static readonly string Pasted = new string('a', 60) + new string('B', 60);

        private sealed class FakeHttp : IMuseHttp
        {
            public readonly List<string> Paths = new();
            public readonly Dictionary<string, Func<MuseHttpResponse>> Routes = new();
            public Task<MuseHttpResponse> SendAsync(HttpMethod m, string path, string cookie, string? bearer, byte[]? body,
                CancellationToken ct, IReadOnlyDictionary<string, string>? extra = null)
            {
                Paths.Add(path);
                return Task.FromResult(Routes[path]());
            }
        }

        private sealed class FakeStore : IMuseCookieStore
        {
            public MuseSignIn? Value;
            public MuseSignIn? Load() => Value;
            public MuseSaveOutcome Save(MuseSignIn c) { Value = c; return MuseSaveOutcome.Saved; }
            public void Clear() => Value = null;
        }

        private sealed class ThrowingStore : IMuseCookieStore
        {
            public MuseSignIn? Load() => null;
            public MuseSaveOutcome Save(MuseSignIn c) => MuseSaveOutcome.RefusedUnwritable;
            public void Clear() { }
        }

        private static MuseHttpResponse R(int status, string json, params string[] cookies) =>
            new(status, Encoding.UTF8.GetBytes(json)) { SetCookies = cookies };

        private static FakeHttp Http()
        {
            var h = new FakeHttp();
            h.Routes["/api/auth/native/restart"] = () => R(201, "{\"flow_state\":\"started\",\"csrf_token\":\"tok\"}");
            h.Routes["/api/auth/native/send-otp"] = () => R(201, "{\"registration_state\":\"otp_sent\",\"has_muse_account\":true}");
            h.Routes["/api/auth/native/resend-otp"] = () => R(201, "{}");
            h.Routes["/api/auth/native/confirm-otp"] = () => R(200, "{}", "hatch_sess=" + Pasted + "; Max-Age=2592000");
            h.Routes["/api/auth/check"] = () => R(200, "{\"access_token\":\"t\"}");
            return h;
        }

        private static (MuseSignInController C, FakeHttp H, FakeStore S, List<string> Statuses, Func<int> SignedIns) Make(FakeHttp? http = null)
        {
            var h = http ?? Http();
            var s = new FakeStore();
            var signedIns = 0;
            var c = new MuseSignInController(h, s, () => T0, () => signedIns++);
            var statuses = new List<string>();
            c.Changed += () => statuses.Add(c.Status);
            return (c, h, s, statuses, () => signedIns);
        }

        [Fact]
        public async Task FullFlow_SendsCode_ThenConfirms_ProvesTheCookie_Saves_AndSaysSignedIn()
        {
            var (c, h, s, statuses, signedIns) = Make();
            await c.RequestCodeAsync("  someone@example.org ", default);
            Assert.True(c.CodeRequested);
            Assert.Equal("Code sent. Check your email or texts and type it below.", c.Status);
            Assert.False(c.Busy);

            await c.ConfirmAsync(" 123456 ", default);
            Assert.Equal("Signed in.", c.Status);
            Assert.False(c.CodeRequested);
            Assert.False(c.Busy);
            Assert.Equal(Pasted, s.Value!.HatchSess);
            Assert.Equal(1, signedIns());
            Assert.Equal("/api/auth/check", h.Paths[^1]);
            Assert.Contains("Working...", statuses);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task RequestCode_WithNothingTyped_AsksForIt_AndSendsNothing(string? contact)
        {
            var (c, h, _, _, _) = Make();
            await c.RequestCodeAsync(contact, default);
            Assert.Equal("Enter your email or phone number first.", c.Status);
            Assert.Empty(h.Paths);
            Assert.False(c.CodeRequested);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(" ")]
        public async Task Confirm_WithNoCode_AsksForIt_AndSendsNothingMore(string? code)
        {
            var (c, h, _, _, _) = Make();
            await c.RequestCodeAsync("a@b.co", default);
            var before = h.Paths.Count;
            await c.ConfirmAsync(code, default);
            Assert.Equal("Type the code from your email first.", c.Status);
            Assert.Equal(before, h.Paths.Count);
            Assert.True(c.CodeRequested);
        }

        [Fact]
        public async Task ResendAndConfirm_BeforeACodeWasRequested_DoNothing()
        {
            var (c, h, _, _, _) = Make();
            await c.ResendAsync(default);
            await c.ConfirmAsync("123456", default);
            Assert.Empty(h.Paths);
            Assert.Equal("", c.Status);
        }

        [Fact]
        public async Task Resend_SaysCodeSent_Again()
        {
            var (c, h, _, _, _) = Make();
            await c.RequestCodeAsync("a@b.co", default);
            await c.ResendAsync(default);
            Assert.Equal("/api/auth/native/resend-otp", h.Paths[^1]);
            Assert.Equal("Code sent. Check your email or texts and type it below.", c.Status);
        }

        [Fact]
        public async Task WrongCode_KeepsTheCodeBoxOpen_AndShowsTheServersWords()
        {
            var h = Http();
            h.Routes["/api/auth/native/confirm-otp"] = () => R(400, "{\"type\":\"invalidOtp\",\"detail\":\"Try again.\"}");
            var (c, _, s, _, signedIns) = Make(h);
            await c.RequestCodeAsync("a@b.co", default);
            await c.ConfirmAsync("000000", default);
            Assert.Equal("That code was not accepted. Try again.", c.Status);
            Assert.True(c.CodeRequested);
            Assert.Null(s.Value);
            Assert.Equal(0, signedIns());
        }

        [Fact]
        public async Task ACodeThatSignsInButIsNotAccepted_ByAuthCheck_SavesNothing()
        {
            var h = Http();
            h.Routes["/api/auth/check"] = () => R(401, "{}");
            var (c, _, s, _, signedIns) = Make(h);
            await c.RequestCodeAsync("a@b.co", default);
            await c.ConfirmAsync("123456", default);
            Assert.Equal("That sign-in was not accepted. It may be expired or the wrong cookie.", c.Status);
            Assert.Null(s.Value);
            Assert.Equal(0, signedIns());
        }

        [Theory]
        [InlineData("CodeSent", null, "Code sent. Check your email or texts and type it below.")]
        [InlineData("SignedIn", null, "Signed in.")]
        [InlineData("WrongCode", null, "That code was not accepted.")]
        [InlineData("WrongCode", "  Nope. ", "That code was not accepted. Nope.")]
        [InlineData("NeedsBrowser", "ignored", MuseSignInController.NeedsBrowserText)]
        [InlineData("RegionNotSupported", null, "Muse is not available in your region.")]
        [InlineData("NoMuseAccount", null, "No Muse account was found for that email or phone number.")]
        [InlineData("TooManyAttempts", null, "Too many attempts. Wait a few minutes and try again.")]
        [InlineData("Unreachable", null, "Could not reach muse.ai. Check your connection and try again.")]
        [InlineData("Unreachable", "Nope.", "Muse answered: Nope.")]
        [InlineData("InvalidContact", null, "Muse did not accept that email or phone number.")]
        [InlineData("InvalidContact", "Enter a valid email.", "Muse did not accept that email or phone number. Enter a valid email.")]
        public void TextFor_EachResult(string result, string? detail, string expected) =>
            Assert.Equal(expected, MuseSignInController.TextFor(Enum.Parse<MuseSignInResult>(result), detail));

        [Fact]
        public async Task RequestCodeFailing_ClearsCodeRequested_AndShowsTheResult()
        {
            var h = Http();
            h.Routes["/api/auth/native/send-otp"] = () => R(201, "{\"registration_state\":\"otp_sent\",\"has_muse_account\":false}");
            var (c, _, _, _, _) = Make(h);
            await c.RequestCodeAsync("a@b.co", default);
            Assert.False(c.CodeRequested);
            Assert.Equal("No Muse account was found for that email or phone number.", c.Status);
        }

        [Fact]
        public async Task AFlowThatThrows_BecomesAFixedLine_AndIsNotRethrown()
        {
            var h = Http();
            h.Routes["/api/auth/native/restart"] = () => throw new InvalidOperationException("secret detail");
            var (c, _, _, _, _) = Make(h);
            await c.RequestCodeAsync("a@b.co", default);
            Assert.False(c.Busy);
            Assert.Equal(MuseSignInController.FaultText, c.Status);
            Assert.DoesNotContain("secret", c.Status);
        }

        [Fact]
        public async Task TheCallersOwnCancellation_IsTheOnlyThingRethrown()
        {
            var h = Http();
            using var cts = new CancellationTokenSource();
            h.Routes["/api/auth/native/restart"] = () => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };
            var (c, _, _, _, _) = Make(h);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.RequestCodeAsync("a@b.co", cts.Token));
            Assert.False(c.Busy);
            Assert.Equal("", c.Status);

            // A cancellation that is not the caller's (a stray timeout token) is just a fault.
            var h2 = Http();
            h2.Routes["/api/auth/native/restart"] = () => throw new OperationCanceledException();
            var (c2, _, _, _, _) = Make(h2);
            await c2.RequestCodeAsync("a@b.co", default);
            Assert.Equal(MuseSignInController.FaultText, c2.Status);
        }

        [Fact]
        public async Task AStoreThatCannotSave_IsAPlainSentence_NotACrash()
        {
            var h = Http();
            var store = new ThrowingStore();
            var c = new MuseSignInController(h, store, () => T0);
            await c.RequestCodeAsync("a@b.co", default);
            await c.ConfirmAsync("123456", default);
            Assert.Equal("That sign-in could not be saved on this machine.", c.Status);
            Assert.False(c.Busy);
        }

        [Fact]
        public async Task Changed_IsRaisedThroughThePostSeam_NotOnTheCallingThread()
        {
            var posted = 0;
            var raised = 0;
            var c = new MuseSignInController(Http(), new FakeStore(), () => T0, post: a => { posted++; a(); });
            c.Changed += () => raised++;
            await c.RequestCodeAsync("a@b.co", default);
            Assert.True(posted >= 2);
            Assert.Equal(posted, raised);

            // A seam that holds the action back means nothing is raised until it is run.
            var held = new List<Action>();
            var d = new MuseSignInController(Http(), new FakeStore(), () => T0, post: held.Add);
            var seen = 0;
            d.Changed += () => seen++;
            await d.RequestCodeAsync("a@b.co", default);
            Assert.Equal(0, seen);
            held.ForEach(a => a());
            Assert.Equal(held.Count, seen);
        }

        [Fact]
        public async Task WhileBusy_AnotherCallIsIgnored()
        {
            var gate = new TaskCompletionSource<MuseHttpResponse>();
            var h = Http();
            h.Routes["/api/auth/native/restart"] = () => gate.Task.GetAwaiter().GetResult();
            var (c, _, _, _, _) = Make(h);
            var first = Task.Run(() => c.RequestCodeAsync("a@b.co", default));
            while (!c.Busy) await Task.Delay(5);
            await c.RequestCodeAsync("other@b.co", default);
            await c.ResendAsync(default);
            await c.ConfirmAsync("1", default);
            await c.ImportPasteAsync(Pasted, default);
            Assert.Single(h.Paths);
            gate.SetResult(R(201, "{\"flow_state\":\"started\",\"csrf_token\":\"tok\"}"));
            await first;
            Assert.False(c.Busy);
        }

        [Fact]
        public async Task Paste_ProvesAndSaves_AndCallsSignedIn()
        {
            var (c, h, s, _, signedIns) = Make();
            await c.ImportPasteAsync(Pasted, default);
            Assert.Equal("Signed in.", c.Status);
            Assert.Equal(Pasted, s.Value!.HatchSess);
            Assert.Equal(1, signedIns());
            Assert.Equal(new[] { "/api/auth/check" }, h.Paths);
        }

        [Fact]
        public async Task Paste_OfGarbage_SaysWhatWasWrong_AndKeepsTheStoredSignIn()
        {
            var (c, h, s, _, signedIns) = Make();
            var kept = new MuseSignIn("kept", null, "paste", T0);
            s.Value = kept;
            await c.ImportPasteAsync("hello there", default);
            Assert.StartsWith("No Muse sign-in found in that text.", c.Status);
            Assert.Same(kept, s.Value);
            Assert.Empty(h.Paths);
            Assert.Equal(0, signedIns());
        }

        [Fact]
        public async Task File_ReadsThroughTheSeam_ProvesAndSaves()
        {
            var (c, _, s, _, _) = Make();
            await c.ImportFileAsync("/some/cookies.txt", default, _ => Pasted);
            Assert.Equal("Signed in.", c.Status);
            Assert.Equal(Pasted, s.Value!.HatchSess);
        }

        [Fact]
        public async Task File_NoneChosen_AsksForOne()
        {
            var (c, _, _, _, _) = Make();
            await c.ImportFileAsync(null, default);
            Assert.Equal("Choose a cookies file first.", c.Status);
        }

        [Fact]
        public async Task AnImportThatThrows_LeavesTheRowsUsable_WithAFixedLine()
        {
            var h = Http();
            h.Routes["/api/auth/check"] = () => throw new InvalidOperationException();
            var (c, _, _, _, _) = Make(h);
            await c.ImportPasteAsync(Pasted, default);
            Assert.False(c.Busy);
            Assert.Equal(MuseSignInController.FaultText, c.Status);
        }

        [Fact]
        public async Task DefaultFlow_IsBuiltOverTheSameTransport_AndWorksWithoutASignedInCallback()
        {
            var h = Http();
            var s = new FakeStore();
            var c = new MuseSignInController(h, s, () => T0);
            await c.RequestCodeAsync("a@b.co", default);
            await c.ConfirmAsync("123456", default);
            Assert.Equal("Signed in.", c.Status);
        }
    }
}
