using System.Net.Http;
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Xunit;

namespace Orbweaver.Tests;

// The Muse group of Settings (CB-521), minus the sign-in rows (engineer B's, behind
// MuseSignInRowsFactory): every status line, the rows each state shows, and what each
// switch writes. The store is a fake, so no test touches a real sign-in.
[Collection("Settings")]
public class MuseSettingsGroupTests : IDisposable
{
    private sealed class FakeStore : IMuseCookieStore
    {
        public MuseSignIn? Stored;
        public int Cleared;
        public MuseSignIn? Load() => Stored;
        public MuseSaveOutcome Save(MuseSignIn c) { Stored = c; return MuseSaveOutcome.Saved; }
        public void Clear() { Cleared++; Stored = null; }
    }

    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly FakeStore _store = new();
    private readonly Func<IMuseCookieStore> _was = SessionManager.MuseStoreFactory;
    private readonly Func<Action, MuseSignInController> _factory = SettingsWindow.MuseSignInFactory;

    // Nothing here presses a sign-in button, so the transport must never be reached.
    private sealed class NoHttp : IMuseHttp
    {
        public Task<MuseHttpResponse> SendAsync(HttpMethod m, string path, string cookie, string? bearer, byte[]? body,
            CancellationToken ct, IReadOnlyDictionary<string, string>? extra = null) =>
            throw new InvalidOperationException("no request expected: " + path);
    }

    public MuseSettingsGroupTests()
    {
        SessionManager.MuseStoreFactory = () => _store;
        SettingsWindow.MuseSignInFactory = onSignedIn => new MuseSignInController(new NoHttp(), _store, () => Now, onSignedIn);
        OrbweaverSettings.MuseEnabled = false;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    public void Dispose()
    {
        SessionManager.MuseStoreFactory = _was;
        SettingsWindow.MuseSignInFactory = _factory;
        OrbweaverSettings.MuseEnabled = false;
        OrbweaverSettings.MuseReplyEnabled = false;
        OrbweaverSettings.MuseSideChats = true;
        OrbweaverSettings.MuseCronMode = ClusterMode.WithChats;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    private static SettingsWindow NewWindow() =>
        (SettingsWindow)(typeof(SettingsWindow).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, types: Type.EmptyTypes)
            ?? throw new MissingMethodException("SettingsWindow", ".ctor()")).Invoke(null);

    private static MuseSignInInfo Info(DateTime? ends) => new(ends, Now, "test");
    private static MuseSignIn SignIn(DateTime? ends) => new("v", ends, "test", Now);
    private static MuseSnapshot Snap(MuseLinkState link, string text) => new(link, text, [], []);

    private static IEnumerable<string> Texts(Control[] rows) =>
        rows.SelectMany(r => r.GetLogicalDescendants().OfType<TextBlock>()).Select(t => t.Text ?? "");

    private static Button? SignOutButton(Control[] rows) =>
        rows.SelectMany(r => r.GetLogicalDescendants().OfType<Button>())
            .FirstOrDefault(b => AutomationProperties.GetName(b) == SettingsWindow.MuseSignOutName);

    // ---- pure status line ----------------------------------------------------------

    [Fact]
    public void The_status_line_covers_every_state()
    {
        var connected = Snap(MuseLinkState.Connected, "Connected");
        Assert.Equal(("Not signed in", false), SettingsWindow.MuseStatusLine(connected, null, Now));
        Assert.Equal(("Signed in. Sign-in expiry unknown", false), SettingsWindow.MuseStatusLine(connected, Info(null), Now));
        Assert.Equal(("Signed in. Sign-in expires in 23 days", false), SettingsWindow.MuseStatusLine(connected, Info(Now.AddDays(22.5)), Now));
        Assert.Equal(("Signed in. Sign-in expires in 3 days", true), SettingsWindow.MuseStatusLine(connected, Info(Now.AddDays(3)), Now));
        Assert.Equal(("Signed in. Sign-in expires in 1 day", true), SettingsWindow.MuseStatusLine(connected, Info(Now.AddHours(5)), Now));
        Assert.Equal(("Muse sign-in expired. Sign in again below", true), SettingsWindow.MuseStatusLine(connected, Info(Now.AddMinutes(-1)), Now));
        Assert.Equal(("Muse sign-in expired. Sign in again below", true),
            SettingsWindow.MuseStatusLine(Snap(MuseLinkState.SignInExpired, "Muse sign-in expired. Sign in again below"), Info(Now.AddDays(9)), Now));
        Assert.Equal(("Waking your Muse…", false),
            SettingsWindow.MuseStatusLine(Snap(MuseLinkState.Waking, "Waking your Muse…"), Info(Now.AddDays(9)), Now));
        Assert.Equal(("Could not reach muse.ai", false),
            SettingsWindow.MuseStatusLine(Snap(MuseLinkState.Unreachable, "Could not reach muse.ai"), Info(Now.AddDays(9)), Now));
        Assert.Equal(("Connecting…", false),
            SettingsWindow.MuseStatusLine(Snap(MuseLinkState.Connecting, "Connecting…"), Info(Now.AddDays(9)), Now));
    }

    [Fact]
    public void An_empty_store_is_not_signed_in_whatever_the_link_last_said()
    {
        var expired = Snap(MuseLinkState.SignInExpired, "Muse sign-in expired. Sign in again below");
        Assert.Equal("Not signed in", SettingsWindow.MuseStatusLine(expired, null, Now).Text);
    }

    // ---- rows ------------------------------------------------------------------------

    [AvaloniaFact]
    public void Off_is_the_switch_and_the_disclosure_only()
    {
        var rows = NewWindow().MuseRows();
        Assert.Equal(2, rows.Length);
        Assert.Contains(Texts(rows), t => t.Contains("may stop working"));
        Assert.Contains(Texts(rows), t => t.Contains("stored on this machine only"));
        Assert.Null(SignOutButton(rows));
    }

    [AvaloniaFact]
    public void On_with_no_sign_in_says_not_signed_in_and_has_no_sign_out()
    {
        OrbweaverSettings.MuseEnabled = true;
        MuseSessions.SetSnapshotForTests(Snap(MuseLinkState.SignInExpired, "Muse sign-in expired. Sign in again below"));
        var w = NewWindow();
        var rows = w.MuseRows();
        Assert.Equal("Not signed in", w.MuseStatusText);
        Assert.Contains(rows, r => r.GetLogicalDescendants().OfType<TextBox>().Any(t => AutomationProperties.GetName(t) == SettingsWindow.MuseContactName));
        Assert.Null(SignOutButton(rows));
    }

    [AvaloniaFact]
    public void On_and_signed_in_shows_the_days_left_and_a_sign_out_that_clears_the_store()
    {
        OrbweaverSettings.MuseEnabled = true;
        _store.Stored = SignIn(DateTime.UtcNow.AddDays(10));
        MuseSessions.SetSnapshotForTests(Snap(MuseLinkState.Connected, "Connected"));
        var w = NewWindow();
        var rows = w.MuseRows();
        Assert.StartsWith("Signed in. Sign-in expires in 1", w.MuseStatusText);

        var button = SignOutButton(rows);
        Assert.NotNull(button);
        w.OnMuseSignOut();
        Assert.Equal(1, _store.Cleared);
        Assert.Null(_store.Stored);
    }

    [AvaloniaFact]
    public void A_lapsed_sign_in_is_amber()
    {
        OrbweaverSettings.MuseEnabled = true;
        _store.Stored = SignIn(DateTime.UtcNow.AddDays(2));
        MuseSessions.SetSnapshotForTests(Snap(MuseLinkState.Connected, "Connected"));
        var w = NewWindow();
        w.MuseRows();
        Assert.StartsWith("Signed in. Sign-in expires in 2", w.MuseStatusText);
    }

    [AvaloniaFact]
    public void Sign_out_survives_a_store_whose_clear_throws()
    {
        var throwing = new ThrowingClearStore();
        SessionManager.MuseStoreFactory = () => throwing;
        NewWindow().OnMuseSignOut();
        Assert.True(throwing.Tried);
    }

    private sealed class ThrowingClearStore : IMuseCookieStore
    {
        public bool Tried;
        public MuseSignIn? Load() => null;
        public MuseSaveOutcome Save(MuseSignIn c) => MuseSaveOutcome.Saved;
        public void Clear() { Tried = true; throw new IOException("locked"); }
    }

    [AvaloniaFact]
    public void Engineers_B_sign_in_rows_are_in_the_group_without_their_duplicate_summary_line()
    {
        OrbweaverSettings.MuseEnabled = true;
        var rows = NewWindow().MuseRows();
        Assert.DoesNotContain(Texts(rows), t => t.StartsWith("Not signed in to Muse."));
        Assert.Contains(Texts(rows), t => t.Contains("one-time code"));
        Assert.Contains(Texts(rows), t => t == "Not signed in");
    }

    // ---- switches ---------------------------------------------------------------------

    [AvaloniaFact]
    public void Each_switch_writes_its_own_setting()
    {
        var w = NewWindow();
        w.OnMuseToggled(true);
        Assert.True(OrbweaverSettings.MuseEnabled);
        w.OnMuseReplyToggled(true);
        Assert.True(OrbweaverSettings.MuseReplyEnabled);
        w.OnMuseSideChatsToggled(false);
        Assert.False(OrbweaverSettings.MuseSideChats);
        w.OnMuseCronModeChanged(ClusterMode.Hidden);
        Assert.Equal(ClusterMode.Hidden, OrbweaverSettings.MuseCronMode);
        w.OnMuseToggled(false);
        Assert.False(OrbweaverSettings.MuseEnabled);
    }

    [AvaloniaFact]
    public void The_tick_rebuilds_only_when_what_the_group_shows_changes()
    {
        OrbweaverSettings.MuseEnabled = true;
        var w = NewWindow();
        w.MuseRows();
        var tick = typeof(SettingsWindow).GetMethod("TickMuse", BindingFlags.NonPublic | BindingFlags.Instance)!;
        tick.Invoke(w, null);                                   // unchanged: nothing to do
        _store.Stored = SignIn(DateTime.UtcNow.AddDays(9));     // changed: rebuild
        tick.Invoke(w, null);
    }

    // ---- the other arm of each `SessionManager.Instance?.` and of the key and status text ----

    private static void SetInstance(SessionManager? m) =>
        typeof(SessionManager).GetProperty("Instance")!.GetSetMethod(nonPublic: true)!.Invoke(null, [m]);

    private static SessionManager NewManager(string scratch) =>
        (SessionManager)typeof(SessionManager).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, new[] { typeof(string) })!.Invoke(new object[] { scratch });

    [AvaloniaFact]
    public void Every_handler_works_with_no_session_manager_and_with_one()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "cb521-grp-" + Guid.NewGuid());
        Directory.CreateDirectory(scratch);
        var before = SessionManager.Instance;
        try
        {
            SetInstance(null);
            var w = NewWindow();
            w.OnMuseToggled(true); w.OnMuseToggled(false);
            w.OnMuseReplyToggled(true);
            w.OnMuseSideChatsToggled(true);
            w.OnMuseCronModeChanged(ClusterMode.WithChats);
            w.OnMuseSignOut();

            SetInstance(NewManager(scratch));
            w.OnMuseToggled(true); w.OnMuseToggled(false);      // off also clears cached panels
            w.OnMuseReplyToggled(false);
            w.OnMuseSideChatsToggled(false);
            w.OnMuseCronModeChanged(ClusterMode.Hidden);
            w.OnMuseSignOut();
        }
        finally
        {
            SetInstance(before);
            try { Directory.Delete(scratch, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void The_status_text_is_empty_until_the_rows_are_built_and_the_tick_waits_for_them()
    {
        var w = NewWindow();                    // disabled: no status row was built
        Assert.Null(w.MuseStatusText);
        var tick = typeof(SettingsWindow).GetMethod("TickMuse", BindingFlags.NonPublic | BindingFlags.Instance)!;

        OrbweaverSettings.MuseEnabled = true;
        w.MuseRows();
        Assert.NotNull(w.MuseStatusText);
        tick.Invoke(w, null);                   // key unchanged: no rebuild
        OrbweaverSettings.MuseReplyEnabled = true;
        tick.Invoke(w, null);                   // the reply setting is in the key: rebuild
    }

    [AvaloniaFact]
    public void The_key_covers_a_sign_in_with_and_without_an_expiry_and_none_at_all()
    {
        OrbweaverSettings.MuseEnabled = true;
        var w = NewWindow();
        var tick = typeof(SettingsWindow).GetMethod("TickMuse", BindingFlags.NonPublic | BindingFlags.Instance)!;

        _store.Stored = null;
        w.MuseRows();
        _store.Stored = SignIn(null);           // signed in, expiry unknown: key changes
        tick.Invoke(w, null);
        w.MuseRows();
        _store.Stored = SignIn(DateTime.UtcNow.AddDays(5));   // an expiry appears: key changes
        tick.Invoke(w, null);
    }
}
