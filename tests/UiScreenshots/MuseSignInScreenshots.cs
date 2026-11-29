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

namespace Orbweaver.Tests;

// Captures of the sign-in states of CB-521's "Muse agent" Settings group that
// engineer B's rows own: not signed in, a code sent and waiting for it, and the
// "finish in a browser" outcome with the paste rows opened. The signed-in and
// expired states are drawn by the status line and live in the group's own captures.
//
// Its own file rather than a case in the group's capture class, so the two
// authors never edit the same file. The transport and the store are fakes, so
// nothing is sent and no real sign-in file is read. Hand-written one per scenario,
// because a UiTests case does not generate its capture; this suite renders through
// real Skia.
[Collection("Settings")]
public class MuseSignInScreenshots : IDisposable
{
    private sealed class FakeHttp : IMuseHttp
    {
        public string RestartState = "started";
        public bool RefuseContact;
        public Task<MuseHttpResponse> SendAsync(HttpMethod m, string path, string cookie, string? bearer, byte[]? body,
            CancellationToken ct, IReadOnlyDictionary<string, string>? extra = null)
        {
            if (RefuseContact && path == "/api/auth/native/send-otp")
                return Task.FromResult(new MuseHttpResponse(400,
                    Encoding.UTF8.GetBytes("{\"type\":\"invalidContactPoint\",\"detail\":\"Enter a valid email address.\"}")));
            var json = path switch
            {
                "/api/auth/native/restart" => "{\"flow_state\":\"" + RestartState + "\",\"csrf_token\":\"tok\"}",
                "/api/auth/native/send-otp" => "{\"registration_state\":\"otp_sent\",\"has_muse_account\":true}",
                _ => "{}",
            };
            return Task.FromResult(new MuseHttpResponse(201, Encoding.UTF8.GetBytes(json)));
        }
    }

    private sealed class EmptyStore : IMuseCookieStore
    {
        public MuseSignIn? Value;
        public MuseSignIn? Load() => Value;
        public MuseSaveOutcome Save(MuseSignIn c) { Value = c; return MuseSaveOutcome.Saved; }
        public void Clear() => Value = null;
    }

    private readonly bool _enabled = OrbweaverSettings.MuseEnabled;
    private readonly Func<IMuseCookieStore> _store = SessionManager.MuseStoreFactory;
    private readonly Func<Action, MuseSignInController> _factory = SettingsWindow.MuseSignInFactory;
    private readonly FakeHttp _http = new();
    private readonly EmptyStore _fake = new();

    public MuseSignInScreenshots()
    {
        OrbweaverSettings.MuseEnabled = true;
        SessionManager.MuseStoreFactory = () => _fake;
        SettingsWindow.MuseSignInFactory = onSignedIn => new MuseSignInController(_http, _fake, () => DateTime.UtcNow,
            onSignedIn, post: a => Dispatcher.UIThread.Post(a));
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    public void Dispose()
    {
        OrbweaverSettings.MuseEnabled = _enabled;
        SessionManager.MuseStoreFactory = _store;
        SettingsWindow.MuseSignInFactory = _factory;
    }

    private static SettingsWindow Open()
    {
        var ctor = typeof(SettingsWindow).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, types: Type.EmptyTypes)
            ?? throw new MissingMethodException("SettingsWindow", ".ctor()");
        var window = (SettingsWindow)ctor.Invoke(null);
        window.Show();
        ScreenshotHelper.Flush();
        return window;
    }

    private static T Named<T>(Window w, string name) where T : Control =>
        w.GetLogicalDescendants().OfType<T>().Single(c => AutomationProperties.GetName(c) == name);

    // Shown means the box and every panel around it are, which is what the window's own
    // filter pass could once have overridden for rows of a card.
    private static bool Shown(Control c) => c.IsVisible && c.GetLogicalAncestors().OfType<Control>().All(a => a.IsVisible);

    private static void Capture(Window window, string name)
    {
        ScreenshotHelper.Flush();
        var title = window.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(b => b.Text == "Muse agent");
        Assert.NotNull(title);
        var group = title!.GetLogicalAncestors().OfType<SettingsWindow.SettingsSection>().First();
        ScreenshotHelper.CaptureControl(group, name);
    }

    [AvaloniaFact]
    public void NotSignedIn_ShowsTheEmailBoxAndSendCode()
    {
        var w = Open();
        Named<TextBox>(w, SettingsWindow.MuseContactName);
        Assert.False(Shown(Named<TextBox>(w, SettingsWindow.MusePasteName)));
        Capture(w, "settings-muse-signin-not-signed-in.png");
    }

    [AvaloniaFact]
    public async Task CodeSent_ShowsTheCodeBoxSignInAndResend()
    {
        var w = Open();
        Named<TextBox>(w, SettingsWindow.MuseContactName).Text = "you@example.com";
        await w.OnMuseSendCodeAsync();
        Named<TextBox>(w, SettingsWindow.MuseCodeName);
        // Collapsed in a real window too, after its filter pass: only the header shows.
        Assert.False(Shown(Named<TextBox>(w, SettingsWindow.MusePasteName)));
        Capture(w, "settings-muse-signin-code-sent.png");
    }

    [AvaloniaFact]
    public async Task NeedsABrowser_SaysSo_WithThePasteRowsOpen()
    {
        _http.RestartState = "two_factor_required";
        var w = Open();
        Named<TextBox>(w, SettingsWindow.MuseContactName).Text = "you@example.com";
        await w.OnMuseSendCodeAsync();
        var header = Named<ToggleButton>(w, SettingsWindow.MuseOtherWaysName);
        header.IsChecked = true;
        header.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.True(Shown(Named<TextBox>(w, SettingsWindow.MusePasteName)));
        Capture(w, "settings-muse-signin-needs-browser.png");
    }

    [AvaloniaFact]
    public async Task InvalidContact_SaysMuseDidNotAcceptIt_WithTheServersWords()
    {
        _http.RefuseContact = true;
        var w = Open();
        Named<TextBox>(w, SettingsWindow.MuseContactName).Text = "not-an-email";
        await w.OnMuseSendCodeAsync();
        Capture(w, "settings-muse-signin-invalid-contact.png");
    }

    [AvaloniaFact]
    public void SignedIn_FoldsTheFlowAway_UntilSignInAgainIsOpened()
    {
        _fake.Value = new MuseSignIn("synthetic-value-not-real", DateTime.UtcNow.AddDays(23), "email code", DateTime.UtcNow);
        var w = Open();
        // In a real window, after its own filter pass: the status line and a folded disclosure, no email box.
        Assert.False(Shown(Named<TextBox>(w, SettingsWindow.MuseContactName)));
        Assert.False(Shown(Named<Button>(w, SettingsWindow.MuseSendCodeName)));
        Capture(w, "settings-muse-signin-signed-in-folded.png");

        var header = Named<ToggleButton>(w, SettingsWindow.MuseSignInAgainName);
        header.IsChecked = true;
        header.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.True(Shown(Named<TextBox>(w, SettingsWindow.MuseContactName)));
        Capture(w, "settings-muse-signin-again-open.png");
    }

    [AvaloniaFact]
    public void SignedOutAfterSignOut_ShowsTheFlowOpenAgain()
    {
        _fake.Value = new MuseSignIn("synthetic-value-not-real", DateTime.UtcNow.AddDays(23), "email code", DateTime.UtcNow);
        var w = Open();
        Assert.False(Shown(Named<TextBox>(w, SettingsWindow.MuseContactName)));
        w.OnMuseSignOut();
        Assert.True(Shown(Named<TextBox>(w, SettingsWindow.MuseContactName)));
    }
}
