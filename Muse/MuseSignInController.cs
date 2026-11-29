using System;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // What the Settings sign-in rows drive: the email-code flow, then the same
    // MuseImport proof every other source goes through, and the sentence to show for
    // each outcome. No Avalonia in here, so every outcome and its wording is a unit
    // test rather than a window to open.
    //
    // It holds no secret of its own. The flow keeps the cookies and CSRF token it
    // needs for one attempt; the code a person types is passed straight through and
    // not kept. Status text is built from fixed sentences plus the server's own
    // `detail`, which the flow has already stripped of anything secret.
    internal sealed class MuseSignInController
    {
        internal const string FaultText = "Something went wrong signing in. Try again.";

        internal const string NeedsBrowserText =
            "Muse needs you to finish signing in in a browser. Sign in at muse.ai, then paste your sign-in below.";

        private readonly IMuseHttp _http;
        private readonly IMuseCookieStore _store;
        private readonly Func<DateTime> _utcNow;
        private readonly Action? _signedIn;
        private readonly Func<MuseSignInFlow> _newFlow;
        private readonly Action<Action> _post;
        private MuseSignInFlow? _flow;

        internal IMuseCookieStore Store => _store;
        internal DateTime Now => _utcNow();

        public bool CodeRequested { get; private set; }
        public bool Busy { get; private set; }
        public string Status { get; private set; } = "";
        public event Action? Changed;

        public MuseSignInController(IMuseHttp http, IMuseCookieStore store, Func<DateTime> utcNow,
            Action? signedIn = null, Func<MuseSignInFlow>? newFlow = null, Action<Action>? post = null)
        {
            // Changed is raised through `post`, so a UI that updates controls from it is
            // handed the UI thread whatever thread the awaited network call resumed on.
            _post = post ?? (a => a());
            _http = http;
            _store = store;
            _utcNow = utcNow;
            _signedIn = signedIn;
            _newFlow = newFlow ?? (() => new MuseSignInFlow(http, utcNow));
        }

        // The sentence for a flow result. `detail` is the server's own words, shown
        // where it explains something the fixed sentence cannot (a wrong code, a
        // refused address).
        internal static string TextFor(MuseSignInResult result, string? detail)
        {
            var tail = string.IsNullOrWhiteSpace(detail) ? "" : " " + detail.Trim();
            return result switch
            {
                MuseSignInResult.CodeSent => "Code sent. Check your email or texts and type it below.",
                MuseSignInResult.SignedIn => "Signed in.",
                MuseSignInResult.WrongCode => "That code was not accepted." + tail,
                MuseSignInResult.NeedsBrowser => NeedsBrowserText,
                MuseSignInResult.RegionNotSupported => "Muse is not available in your region.",
                MuseSignInResult.NoMuseAccount => "No Muse account was found for that email or phone number.",
                MuseSignInResult.TooManyAttempts => "Too many attempts. Wait a few minutes and try again.",
                MuseSignInResult.InvalidContact => "Muse did not accept that email or phone number." + tail,
                _ when tail.Length > 0 => "Muse answered:" + tail,
                _ => "Could not reach muse.ai. Check your connection and try again.",
            };
        }

        public async Task RequestCodeAsync(string? emailOrPhone, CancellationToken ct)
        {
            if (Busy) return;
            if (string.IsNullOrWhiteSpace(emailOrPhone)) { Set("Enter your email or phone number first."); return; }
            await RunAsync(async () =>
            {
                _flow = _newFlow();
                var r = await _flow.RequestCodeAsync(emailOrPhone.Trim(), ct).ConfigureAwait(false);
                CodeRequested = r == MuseSignInResult.CodeSent;
                return r;
            }, ct).ConfigureAwait(false);
        }

        public async Task ResendAsync(CancellationToken ct)
        {
            if (Busy || _flow is null || !CodeRequested) return;
            await RunAsync(() => _flow.ResendAsync(ct), ct).ConfigureAwait(false);
        }

        public async Task ConfirmAsync(string? code, CancellationToken ct)
        {
            if (Busy || _flow is null || !CodeRequested) return;
            if (string.IsNullOrWhiteSpace(code)) { Set("Type the code from your email first."); return; }
            await RunAsync(() => _flow.ConfirmAsync(code.Trim(), ct), ct).ConfigureAwait(false);
        }

        public Task ImportPasteAsync(string? text, CancellationToken ct) =>
            ImportAsync(() => MuseCookieSources.FromPaste(text, _utcNow()), ct);

        public Task ImportFileAsync(string? path, CancellationToken ct, Func<string, string>? readAll = null) =>
            ImportAsync(() => MuseCookieSources.FromFile(path, _utcNow(), readAll), ct);

        private async Task RunAsync(Func<Task<MuseSignInResult>> step, CancellationToken ct)
        {
            Busy = true;
            Set("Working...");
            try
            {
                var result = await step().ConfigureAwait(false);
                // _flow is set before any step runs, and SignedIn is only ever returned with SignIn set.
                if (result == MuseSignInResult.SignedIn)
                {
                    // The same proof as any other source: one auth/check, then Save.
                    var import = await MuseImport.RunAsync(new MuseSourceResult(_flow!.SignIn!, null), _http, _store, _utcNow, ct).ConfigureAwait(false);
                    Finish(import);
                    return;
                }
                Busy = false;
                Set(TextFor(result, _flow!.Detail));
            }
            catch (Exception ex)
            {
                Fault(ex, ct);
            }
        }

        // Never leave the rows stuck on "Working...", and never let an exception reach an
        // async click handler. Only the caller's own cancellation is passed on; anything
        // else becomes a fixed line, and only the exception's type name is recorded.
        private void Fault(Exception ex, CancellationToken ct)
        {
            Busy = false;
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                Set("");
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
            }
            System.Diagnostics.Debug.WriteLine("Muse sign-in: " + ex.GetType().Name);
            Set(FaultText);
        }

        private async Task ImportAsync(Func<MuseSourceResult> source, CancellationToken ct)
        {
            if (Busy) return;
            Busy = true;
            Set("Working...");
            try
            {
                Finish(await MuseImport.RunAsync(source(), _http, _store, _utcNow, ct).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                Fault(ex, ct);
            }
        }

        private void Finish(MuseImportResult import)
        {
            Busy = false;
            if (import.Outcome == MuseImportOutcome.SignedIn) CodeRequested = false;
            Set(import.Message);
            if (import.Outcome == MuseImportOutcome.SignedIn) _signedIn?.Invoke();
        }

        private void Set(string status)
        {
            Status = status;
            _post(() => Changed?.Invoke());
        }
    }
}
