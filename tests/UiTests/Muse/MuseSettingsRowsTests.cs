using System.Net.Http;
using System.Reflection;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests.Muse;

// The sign-in block of the Muse group, driven the way PaperclipSettingsRowsTests
// drives its group: call the production row builder, then click what it built. The
// transport and the sign-in store are fakes, so no request leaves the machine and
// no real sign-in file is touched; the native file dialog is replaced by its seam.
[Collection("Settings")]
public class MuseSettingsRowsTests : IDisposable
{
    // The real clock, not a pinned date: SettingsWindow reads DateTime.UtcNow itself (the
    // status line and the sign-in service's clock) and has no seam to set, so a sign-in
    // that expires "Now + 1 day" of a pinned past date is expired by the time the suite
    // runs, and the "sign in again" header it relies on is never drawn.
    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly string Value = new string('a', 60) + new string('B', 60);

    private sealed class FakeHttp : IMuseHttp
    {
        public readonly List<string> Paths = new();
        public readonly List<string> Bodies = new();
        public Func<string, MuseHttpResponse> Reply = Happy;
        public TaskCompletionSource? Gate;
        public async Task<MuseHttpResponse> SendAsync(HttpMethod m, string path, string cookie, string? bearer, byte[]? body,
            CancellationToken ct, IReadOnlyDictionary<string, string>? extra = null)
        {
            Paths.Add(path);
            Bodies.Add(body is null ? "" : Encoding.UTF8.GetString(body));
            if (Gate is not null) await Gate.Task;
            return Reply(path);
        }
    }

    private sealed class FakeStore : IMuseCookieStore
    {
        public MuseSignIn? Value;
        public MuseSignIn? Load() => Value;
        public MuseSaveOutcome Save(MuseSignIn c) { Value = c; return MuseSaveOutcome.Saved; }
        public void Clear() => Value = null;
    }

    private static MuseHttpResponse R(int status, string json, params string[] cookies) =>
        new(status, Encoding.UTF8.GetBytes(json)) { SetCookies = cookies };

    private static MuseHttpResponse Happy(string path) => path switch
    {
        "/api/auth/native/restart" => R(201, "{\"flow_state\":\"started\",\"csrf_token\":\"tok\"}"),
        "/api/auth/native/send-otp" => R(201, "{\"registration_state\":\"otp_sent\",\"has_muse_account\":true}"),
        "/api/auth/native/resend-otp" => R(201, "{}"),
        "/api/auth/native/confirm-otp" => R(200, "{}", "hatch_sess=" + Value + "; Max-Age=2592000"),
        "/api/auth/check" => R(200, "{\"access_token\":\"t\"}"),
        _ => R(404, "{}"),
    };

    private readonly FakeHttp _http = new();
    private readonly FakeStore _store = new();
    private readonly Func<Action, MuseSignInController> _factory = SettingsWindow.MuseSignInFactory;
    private readonly Func<Control, Task<string?>> _picker = SettingsWindow.MuseFilePicker;
    private readonly List<string> _tempFiles = new();

    public MuseSettingsRowsTests()
    {
        SettingsWindow.MuseSignInFactory = onSignedIn => SettingsWindow.MakeMuseSignIn(_http, _store, onSignedIn);
        MuseSessions.TakeNudge();   // drop any nudge left by another class
    }

    public void Dispose()
    {
        SettingsWindow.MuseSignInFactory = _factory;
        SettingsWindow.MuseFilePicker = _picker;
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private static SettingsWindow NewWindow() =>
        (SettingsWindow)(typeof(SettingsWindow).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, types: Type.EmptyTypes)
            ?? throw new MissingMethodException("SettingsWindow", ".ctor()")).Invoke(null);

    private static IEnumerable<T> All<T>(Control[] rows) where T : class =>
        rows.SelectMany(r => new[] { r }.Concat(r.GetLogicalDescendants().OfType<Control>())).OfType<T>();

    private static string Text(Control[] rows) =>
        string.Join("\n", All<TextBlock>(rows).Select(t => t.Text));

    private static T Named<T>(Control[] rows, string name) where T : Control =>
        All<T>(rows).Single(c => AutomationProperties.GetName(c) == name);

    private static bool Has(Control[] rows, string name) =>
        All<Control>(rows).Any(c => AutomationProperties.GetName(c) == name);

    private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Enter(TextBox b, string text) => b.Text = text;

    // The paste box is shown when it and every panel around it are.
    private static bool Shown(Control c) => c.IsVisible && c.GetLogicalAncestors().OfType<Control>().All(a => a.IsVisible);

    private static bool PasteRowVisible(Control[] rows)
    {
        var box = Named<TextBox>(rows, SettingsWindow.MusePasteName);
        return box.IsVisible && box.GetLogicalAncestors().OfType<Control>().All(c => c.IsVisible);
    }

    private static Control[] Rows(SettingsWindow w) => w.MuseSignInRows();

    // ---- at rest ----

    [AvaloniaFact]
    public void AtRest_ShowsNotSignedIn_TheBoxAndSendCode_AndNothingElse()
    {
        var rows = Rows(NewWindow());
        Assert.Contains("Not signed in to Muse.", Text(rows));
        Assert.Contains("No password is asked for or kept", Text(rows));
        Named<TextBox>(rows, SettingsWindow.MuseContactName);
        Assert.Equal("Send code", Named<Button>(rows, SettingsWindow.MuseSendCodeName).Content);
        Assert.False(Has(rows, SettingsWindow.MuseCodeName));
        Assert.False(Has(rows, SettingsWindow.MuseSignInName));
        Assert.False(Has(rows, SettingsWindow.MuseResendName));
        Assert.Empty(_http.Paths);
    }

    [AvaloniaFact]
    public void SignedOut_NoStatusRowIsBuilt_SoNoBlankGapIsLeft()
    {
        var rows = Rows(NewWindow());
        Assert.DoesNotContain(rows, r => r.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Name == SettingsWindow.MuseStatusName));
    }

    [AvaloniaFact]
    public void SignedIn_OnlyTheSummaryAndACollapsedSignInAgainShow()
    {
        _store.Value = new MuseSignIn(Value, Now.AddDays(23), "email code", Now);
        var rows = Rows(NewWindow());
        Assert.Equal(2, rows.Length);                         // the summary, and the one disclosure row
        Assert.True(rows[1].GetLogicalDescendants().OfType<ToggleButton>().Any(b => AutomationProperties.GetName(b) == SettingsWindow.MuseSignInAgainName));
        Assert.False(Shown(Named<TextBox>(rows, SettingsWindow.MuseContactName)));
        Assert.False(Shown(Named<Button>(rows, SettingsWindow.MuseSendCodeName)));
        Assert.False(Shown(Named<TextBox>(rows, SettingsWindow.MusePasteName)));
    }

    [Fact]
    public void Summary_Expired() =>
        Assert.Equal("Muse sign-in expired. Sign in again.",
            SettingsWindow.MuseSignInSummary(new MuseSignInInfo(Now.AddDays(-1), Now.AddDays(-31), "paste"), Now));

    [AvaloniaFact]
    public void AnExpiredSignIn_ShowsTheFlowOpen_NotFoldedAway()
    {
        _store.Value = new MuseSignIn(Value, Now.AddDays(-1), "email code", Now.AddDays(-31));
        var rows = Rows(NewWindow());
        Assert.False(Has(rows, SettingsWindow.MuseSignInAgainName));
        Assert.True(Shown(Named<TextBox>(rows, SettingsWindow.MuseContactName)));
        Assert.Contains("Muse sign-in expired. Sign in again.", Text(rows));
    }

    [AvaloniaFact]
    public void ASignInMuseRefused_ShowsTheFlowOpen_EvenWithDaysLeft()
    {
        _store.Value = new MuseSignIn(Value, Now.AddDays(10), "paste", Now);
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty with { Link = MuseLinkState.SignInExpired });
        try
        {
            var rows = Rows(NewWindow());
            Assert.False(Has(rows, SettingsWindow.MuseSignInAgainName));
            Assert.True(Shown(Named<TextBox>(rows, SettingsWindow.MuseContactName)));
        }
        finally { MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty); }
    }

    [AvaloniaFact]
    public void SignInAgain_OpensTheFlow_AndStaysOpenAcrossARebuild_AndComesBackOpenAfterSignOut()
    {
        _store.Value = new MuseSignIn(Value, Now.AddDays(23), "email code", Now);
        var w = NewWindow();
        var rows = Rows(w);
        var header = Named<ToggleButton>(rows, SettingsWindow.MuseSignInAgainName);
        header.IsChecked = true;
        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(Shown(Named<TextBox>(rows, SettingsWindow.MuseContactName)));
        Assert.True(Shown(Named<Button>(rows, SettingsWindow.MuseSendCodeName)));
        Assert.False(Shown(Named<TextBox>(rows, SettingsWindow.MusePasteName)));   // its own disclosure, still shut

        Assert.True(Shown(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName)));

        _store.Value = null;                                   // Sign out
        var after = Rows(w);
        Assert.True(Shown(Named<TextBox>(after, SettingsWindow.MuseContactName)));
        Assert.False(Has(after, SettingsWindow.MuseSignInAgainName));
        _store.Value = new MuseSignIn(Value, Now.AddDays(23), "email code", Now);
        Assert.False(Shown(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName)));   // "again" starts closed again
    }

    [AvaloniaFact]
    public async Task ASignInThatJustWorked_ClosesSignInAgain()
    {
        _store.Value = new MuseSignIn("old-" + Value, Now.AddDays(1), "paste", Now);
        var w = NewWindow();
        var header = Named<ToggleButton>(Rows(w), SettingsWindow.MuseSignInAgainName);
        header.IsChecked = true;
        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MusePasteName), Value);
        await w.OnMuseImportPasteAsync();
        Assert.False(Shown(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName)));
    }

    [AvaloniaFact]
    public void TheSummaryCanBeLeftOut_WithoutLosingAnyControl()
    {
        var w = NewWindow();
        var with = w.MuseSignInRows();
        var without = w.MuseSignInRows(withSummary: false);
        Assert.Contains("Not signed in to Muse.", Text(with));
        Assert.DoesNotContain("Not signed in to Muse.", Text(without));
        Assert.Equal(with.Length - 1, without.Length);
        Assert.Equal(All<Control>(with).Count(c => AutomationProperties.GetName(c) is { Length: > 0 }),
            All<Control>(without).Count(c => AutomationProperties.GetName(c) is { Length: > 0 }));
    }

    [AvaloniaFact]
    public void AlreadySignedIn_SaysSoAndWhenItExpires()
    {
        _store.Value = new MuseSignIn(Value, new DateTime(2099, 1, 15, 12, 0, 0, DateTimeKind.Utc), "email code", Now);
        Assert.Contains("Signed in to Muse until 15 Jan 2099.", Text(Rows(NewWindow())));
    }

    [Fact]
    public void Summary_EveryShape()
    {
        Assert.Equal("Not signed in to Muse.", SettingsWindow.MuseSignInSummary(null, Now));
        Assert.Equal("Signed in to Muse (expiry unknown).", SettingsWindow.MuseSignInSummary(new MuseSignInInfo(null, Now, "paste"), Now));
        Assert.Matches(@"^Signed in to Muse until \d{1,2} \w{3} 20\d\d\.$",
            SettingsWindow.MuseSignInSummary(new MuseSignInInfo(Now.AddDays(30), Now, "paste"), Now));
    }

    // ---- email code ----

    [AvaloniaFact]
    public async Task SendCode_WithNothingTyped_SaysWhatToDo_AndSendsNothing()
    {
        var w = NewWindow();
        var rows = Rows(w);
        Click(Named<Button>(rows, SettingsWindow.MuseSendCodeName));
        await w.OnMuseSendCodeAsync();
        Assert.Empty(_http.Paths);
        Assert.Contains("Enter your email or phone number first.", Text(Rows(w)));
    }

    [AvaloniaFact]
    public async Task SendCode_WithAnAddress_ShowsTheCodeBoxSignInAndResend()
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();

        Assert.Contains("\"contact_point\":\"someone@example.org\"", _http.Bodies[1]);
        var rows = Rows(w);
        Assert.Contains("Code sent. Check your email or texts and type it below.", Text(rows));
        Assert.Equal("Send a new code", Named<Button>(rows, SettingsWindow.MuseSendCodeName).Content);
        Named<TextBox>(rows, SettingsWindow.MuseCodeName);
        Assert.Equal("Sign in", Named<Button>(rows, SettingsWindow.MuseSignInName).Content);
        Assert.Equal("Resend", Named<Button>(rows, SettingsWindow.MuseResendName).Content);
    }

    [AvaloniaFact]
    public async Task ClickingSendCode_ReachesTheFlow()
    {
        var w = NewWindow();
        var rows = Rows(w);
        Enter(Named<TextBox>(rows, SettingsWindow.MuseContactName), "someone@example.org");
        Click(Named<Button>(rows, SettingsWindow.MuseSendCodeName));
        await WaitFor(() => _http.Paths.Contains("/api/auth/native/send-otp"));
    }

    [AvaloniaTheory]
    [InlineData("12 34-56", "123456")]
    [InlineData("abc", "")]
    [InlineData("4a8b2", "482")]
    [InlineData(" 482913\n", "482913")]
    [InlineData("\u0661\u0662", "")]   // Arabic-Indic digits are not what the server's code uses
    public async Task TheCodeBox_TakesDigitsOnly(string typed, string expected)
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        var box = Named<TextBox>(Rows(w), SettingsWindow.MuseCodeName);
        box.Text = typed;
        Assert.Equal(expected, box.Text);
        Assert.Equal(expected, Named<TextBox>(Rows(w), SettingsWindow.MuseCodeName).Text);
        if (expected.Length > 0)
        {
            await w.OnMuseConfirmAsync();
            Assert.Contains($"\"otp_code\":\"{expected}\"", _http.Bodies[2]);
        }
    }

    [Fact]
    public void MuseDigitsOnly_NullAndEmpty() =>
        Assert.Equal("", SettingsWindow.MuseDigitsOnly(null));

    [AvaloniaFact]
    public async Task TypedText_SurvivesARebuild()
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseCodeName), "123");
        var again = Rows(w);
        Assert.Equal("someone@example.org", Named<TextBox>(again, SettingsWindow.MuseContactName).Text);
        Assert.Equal("123", Named<TextBox>(again, SettingsWindow.MuseCodeName).Text);
    }

    [AvaloniaFact]
    public async Task SignIn_WithTheCode_ProvesAndSaves_ClearsTheCodeBox_AndNudgesThePoller()
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseCodeName), " 482913 ");

        await w.OnMuseConfirmAsync();

        Assert.Contains("\"otp_code\":\"482913\"", _http.Bodies[2]);
        Assert.Equal("/api/auth/check", _http.Paths[^1]);
        Assert.Equal(Value, _store.Value!.HatchSess);
        var rows = Rows(w);
        Assert.Contains("Signed in.", Text(rows));
        Assert.False(Has(rows, SettingsWindow.MuseCodeName));      // the code box is gone, and with it the code
        Assert.True(MuseSessions.TakeNudge());
    }

    [AvaloniaFact]
    public async Task SignIn_IsProvedByAuthCheck_BeforeAnythingIsSaved_AndARefusalSavesNothing()
    {
        _http.Reply = p => p == "/api/auth/check" ? R(401, "{}") : Happy(p);
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseCodeName), "482913");
        await w.OnMuseConfirmAsync();
        Assert.Equal("/api/auth/native/confirm-otp", _http.Paths[^2]);
        Assert.Equal("/api/auth/check", _http.Paths[^1]);
        Assert.Null(_store.Value);
        Assert.Contains("That sign-in was not accepted", Text(Rows(w)));
        Assert.False(MuseSessions.TakeNudge());
    }

    [AvaloniaFact]
    public async Task SignIn_ClickGoesThroughTheButton()
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        var rows = Rows(w);
        Enter(Named<TextBox>(rows, SettingsWindow.MuseCodeName), "482913");
        Click(Named<Button>(rows, SettingsWindow.MuseSignInName));
        await WaitFor(() => _store.Value is not null);
    }

    [AvaloniaFact]
    public async Task WrongCode_ShowsTheServersWords_AndKeepsTheCodeBox()
    {
        _http.Reply = p => p == "/api/auth/native/confirm-otp"
            ? R(400, "{\"type\":\"invalidOtp\",\"detail\":\"Try again.\"}") : Happy(p);
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseCodeName), "000000");
        await w.OnMuseConfirmAsync();
        var rows = Rows(w);
        Assert.Contains("That code was not accepted. Try again.", Text(rows));
        Named<TextBox>(rows, SettingsWindow.MuseCodeName);
        Assert.Null(_store.Value);
    }

    [AvaloniaFact]
    public async Task Resend_AsksForANewCode_AndClickWorks()
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        Click(Named<Button>(Rows(w), SettingsWindow.MuseResendName));
        await WaitFor(() => _http.Paths.Contains("/api/auth/native/resend-otp"));
        await w.OnMuseResendAsync();
        Assert.Equal(2, _http.Paths.Count(p => p == "/api/auth/native/resend-otp"));
    }

    [AvaloniaFact]
    public async Task NeedsBrowser_SaysSoAndPointsAtPaste()
    {
        _http.Reply = p => p == "/api/auth/native/restart" ? R(201, "{\"flow_state\":\"two_factor_required\",\"csrf_token\":\"t\"}") : Happy(p);
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        Assert.Contains(MuseSignInController.NeedsBrowserText, Text(Rows(w)));
    }

    [AvaloniaFact]
    public async Task WhileAStepRuns_TheControlsAreDisabled_AndTheStatusSaysWorking()
    {
        _http.Gate = new TaskCompletionSource();
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        var running = w.OnMuseSendCodeAsync();
        await WaitFor(() => _http.Paths.Count > 0);
        var rows = Rows(w);
        Assert.False(Named<Button>(rows, SettingsWindow.MuseSendCodeName).IsEnabled);
        Assert.False(Named<TextBox>(rows, SettingsWindow.MuseContactName).IsEnabled);
        Assert.False(Named<Button>(rows, SettingsWindow.MuseImportPasteName).IsEnabled);
        Assert.False(Named<Button>(rows, SettingsWindow.MuseChooseFileName).IsEnabled);
        Assert.False(Named<TextBox>(rows, SettingsWindow.MusePasteName).IsEnabled);
        Assert.Contains("Working...", Text(rows));
        _http.Gate.SetResult();
        await running;
        Assert.True(Named<Button>(Rows(w), SettingsWindow.MuseSendCodeName).IsEnabled);
    }

    [AvaloniaFact]
    public async Task WhileACodeIsOutstanding_EveryCodeControlIsDisabledToo()
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        _http.Gate = new TaskCompletionSource();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MuseCodeName), "123456");
        var running = w.OnMuseConfirmAsync();
        await WaitFor(() => _http.Paths.Contains("/api/auth/native/confirm-otp"));
        var rows = Rows(w);
        Assert.False(Named<TextBox>(rows, SettingsWindow.MuseCodeName).IsEnabled);
        Assert.False(Named<Button>(rows, SettingsWindow.MuseSignInName).IsEnabled);
        Assert.False(Named<Button>(rows, SettingsWindow.MuseResendName).IsEnabled);
        _http.Gate.SetResult();
        await running;
    }

    // ---- other ways ----

    [AvaloniaFact]
    public void OtherWays_IsCollapsedUntilOpened_AndStaysOpenAcrossARebuild()
    {
        var w = NewWindow();
        var rows = Rows(w);
        var header = Named<ToggleButton>(rows, SettingsWindow.MuseOtherWaysName);
        Assert.False(header.IsChecked);
        Assert.False(PasteRowVisible(rows));

        header.IsChecked = true;
        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(PasteRowVisible(rows));
        Assert.Contains(MuseCookieSources.PasteHint, Text(rows));

        var again = Rows(w);
        Assert.True(Named<ToggleButton>(again, SettingsWindow.MuseOtherWaysName).IsChecked);
        Assert.True(PasteRowVisible(again));

        header.IsChecked = false;
        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(PasteRowVisible(rows));
    }

    [AvaloniaFact]
    public async Task Paste_Import_ProvesAndSaves_AndClearsTheBox()
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MusePasteName), Value);
        await w.OnMuseImportPasteAsync();
        Assert.Equal(Value, _store.Value!.HatchSess);
        var rows = Rows(w);
        Assert.Contains("Signed in.", Text(rows));
        Assert.Equal("", Named<TextBox>(rows, SettingsWindow.MusePasteName).Text);
        Assert.True(MuseSessions.TakeNudge());
    }

    [AvaloniaFact]
    public async Task Paste_ImportClick_ReachesTheImport()
    {
        var w = NewWindow();
        var rows = Rows(w);
        Enter(Named<TextBox>(rows, SettingsWindow.MusePasteName), Value);
        Click(Named<Button>(rows, SettingsWindow.MuseImportPasteName));
        await WaitFor(() => _store.Value is not null);
    }

    [AvaloniaFact]
    public async Task Paste_OfGarbage_SaysWhatWasWrong()
    {
        var w = NewWindow();
        Enter(Named<TextBox>(Rows(w), SettingsWindow.MusePasteName), "hello");
        await w.OnMuseImportPasteAsync();
        Assert.Contains("No Muse sign-in found in that text.", Text(Rows(w)));
        Assert.Null(_store.Value);
    }

    [AvaloniaFact]
    public async Task File_Import_ReadsTheChosenFile()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        File.WriteAllText(path, Value);
        SettingsWindow.MuseFilePicker = _ => Task.FromResult<string?>(path);
        var w = NewWindow();
        await w.OnMuseImportFileAsync(new Button());
        Assert.Equal(Value, _store.Value!.HatchSess);
        Assert.Contains("Signed in.", Text(Rows(w)));
    }

    [AvaloniaFact]
    public async Task File_Cancelled_ChangesNothing()
    {
        SettingsWindow.MuseFilePicker = _ => Task.FromResult<string?>(null);
        var w = NewWindow();
        await w.OnMuseImportFileAsync(new Button());
        Assert.Null(_store.Value);
        Assert.Empty(_http.Paths);
        Assert.DoesNotContain("Signed in.", Text(Rows(w)));
    }

    [AvaloniaFact]
    public async Task File_ChooseButton_UsesThePicker()
    {
        var asked = false;
        SettingsWindow.MuseFilePicker = _ => { asked = true; return Task.FromResult<string?>(null); };
        var w = NewWindow();
        Click(Named<Button>(Rows(w), SettingsWindow.MuseChooseFileName));
        await WaitFor(() => asked);
    }

    [AvaloniaFact]
    public async Task TheRealPicker_WithNoStorageProvider_ReturnsNull()
    {
        SettingsWindow.MuseFilePicker = _picker;
        // A control outside any window has no TopLevel, so the real dialog cannot open and says "nothing chosen".
        Assert.Null(await SettingsWindow.MuseFilePicker(new Button()));
    }

    // ---- wiring ----

    [AvaloniaFact]
    public void TheDefaultFactory_BuildsAControllerOverTheRealTransportAndStore_WithoutSendingAnything()
    {
        SettingsWindow.MuseSignInFactory = _factory;
        var c = SettingsWindow.MuseSignInFactory(() => { });
        Assert.NotNull(c);
        Assert.NotNull(c.Store);
        Assert.Equal("", c.Status);
    }

    [AvaloniaFact]
    public async Task ControllerChanges_UpdateTheStatusLine_OnTheUiThread()
    {
        var w = NewWindow();
        await w.OnMuseSendCodeAsync();                       // nothing typed: a status line now exists
        var rows = Rows(w);
        Assert.Equal("Enter your email or phone number first.", w.MuseSignInStatusText);
        Enter(Named<TextBox>(rows, SettingsWindow.MuseContactName), "someone@example.org");
        await w.OnMuseSendCodeAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Code sent. Check your email or texts and type it below.", w.MuseSignInStatusText);
    }

    [AvaloniaFact]
    public void TheStatusLine_IsNull_UntilTheRowsAreBuilt()
    {
        Assert.Null(NewWindow().MuseSignInStatusText);
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(done(), "timed out waiting for the click to reach the flow");
    }
}
