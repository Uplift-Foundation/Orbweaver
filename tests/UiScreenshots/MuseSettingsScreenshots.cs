using System.Net.Http;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Xunit;

namespace Orbweaver.Tests;

// The signed-in and expired states of CB-521's "Muse agent" Settings group, drawn through
// real Skia. The not-signed-in, code-sent and "finish in a browser" states are engineer
// B's, in MuseSignInScreenshots. The store and snapshot are fakes, so no real sign-in is read.
[Collection("Settings")]
public class MuseSettingsScreenshots : IDisposable
{
    private sealed class FakeStore(MuseSignIn? signIn) : IMuseCookieStore
    {
        public MuseSignIn? Load() => signIn;
        public MuseSaveOutcome Save(MuseSignIn c) => MuseSaveOutcome.Saved;
        public void Clear() { }
    }

    private sealed class NoHttp : IMuseHttp
    {
        public Task<MuseHttpResponse> SendAsync(HttpMethod m, string path, string cookie, string? bearer, byte[]? body,
            CancellationToken ct, IReadOnlyDictionary<string, string>? extra = null) =>
            throw new InvalidOperationException("no request expected: " + path);
    }

    private readonly bool _enabled = OrbweaverSettings.MuseEnabled;
    private readonly Func<IMuseCookieStore> _store = SessionManager.MuseStoreFactory;
    private readonly Func<Action, MuseSignInController> _factory = SettingsWindow.MuseSignInFactory;

    public void Dispose()
    {
        OrbweaverSettings.MuseEnabled = _enabled;
        SessionManager.MuseStoreFactory = _store;
        SettingsWindow.MuseSignInFactory = _factory;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    private static void Arrange(MuseSignIn? signIn, MuseSnapshot snapshot)
    {
        OrbweaverSettings.MuseEnabled = true;
        var store = new FakeStore(signIn);
        SessionManager.MuseStoreFactory = () => store;
        SettingsWindow.MuseSignInFactory = onSignedIn => new MuseSignInController(new NoHttp(), store, () => DateTime.UtcNow, onSignedIn);
        MuseSessions.SetSnapshotForTests(snapshot);
    }

    private static void Capture(string name)
    {
        var window = (SettingsWindow)(typeof(SettingsWindow).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, types: Type.EmptyTypes)
            ?? throw new MissingMethodException("SettingsWindow", ".ctor()")).Invoke(null);
        window.Show();
        ScreenshotHelper.Flush();
        var title = window.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(b => b.Text == "Muse agent");
        Assert.NotNull(title);
        ScreenshotHelper.CaptureControl(title!.GetLogicalAncestors().OfType<SettingsWindow.SettingsSection>().First(), name);
        window.Close();
    }

    private static MuseSnapshot Snap(MuseLinkState link, string text) => new(link, text, [], []);

    [AvaloniaFact]
    public void SignedIn_ShowsTheDaysLeftAndSignOut()
    {
        Arrange(new MuseSignIn("v", DateTime.UtcNow.AddDays(23), "test", DateTime.UtcNow), Snap(MuseLinkState.Connected, "Connected"));
        Capture("settings-muse-signed-in.png");
    }

    [AvaloniaFact]
    public void SignedIn_ThreeDaysLeftIsAmber()
    {
        Arrange(new MuseSignIn("v", DateTime.UtcNow.AddDays(2.5), "test", DateTime.UtcNow), Snap(MuseLinkState.Connected, "Connected"));
        Capture("settings-muse-signed-in-expiring.png");
    }

    [AvaloniaFact]
    public void Expired_SaysSoAndOffersTheSignInRows()
    {
        Arrange(new MuseSignIn("v", DateTime.UtcNow.AddDays(-1), "test", DateTime.UtcNow.AddDays(-30)),
            Snap(MuseLinkState.SignInExpired, "Muse sign-in expired. Sign in again below"));
        Capture("settings-muse-expired.png");
    }
}
