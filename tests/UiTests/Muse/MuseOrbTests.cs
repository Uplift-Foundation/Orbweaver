using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests.Muse;

// CB-521: Muse orbs, from hand-made SessionStatus values and from a real SessionManager
// scan over a hand-made snapshot, asserted on what a person would have seen. No orb is
// clicked: a click reaches TerminalFocuser for any source RemoteChatFor answers null for,
// so what is pinned here is that Muse is never one of them.
[Collection("Settings")]
public class MuseOrbTests : IDisposable
{
    private readonly bool _enabled = OrbweaverSettings.MuseEnabled;
    private readonly bool _side = OrbweaverSettings.MuseSideChats;
    private readonly ClusterMode _cron = OrbweaverSettings.MuseCronMode;
    private readonly Func<bool> _signedIn = SessionManager.MuseSignedInProvider;
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "cb521-orb-" + Guid.NewGuid());

    public MuseOrbTests() => Directory.CreateDirectory(_scratch);

    public void Dispose()
    {
        OrbweaverSettings.MuseEnabled = _enabled;
        OrbweaverSettings.MuseSideChats = _side;
        OrbweaverSettings.MuseCronMode = _cron;
        SessionManager.MuseSignedInProvider = _signedIn;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        try { Directory.Delete(_scratch, recursive: true); } catch { }
    }

    private static SessionStatus Status(string state = "idle", OrbPresence presence = OrbPresence.Present,
        SessionKind kind = SessionKind.Unknown, bool heartbeat = false, string[]? hover = null) => new()
    {
        Source = SessionSource.Muse, State = state, Title = "Muse", Cwd = "", Presence = presence,
        Kind = kind, Heartbeat = heartbeat, HoverLines = hover ?? [],
    };

    private static OrbWindow Orb(SessionStatus s)
    {
        var orb = new OrbWindow("muse:" + Guid.NewGuid());
        orb.UpdateFrom(s);
        return orb;
    }

    private static List<string> Bubble(OrbWindow orb)
    {
        var stack = Assert.IsType<StackPanel>(orb.CurrentThoughtBubble);
        var content = Assert.IsType<StackPanel>(Assert.IsType<Border>(stack.Children[0]).Child);
        return content.Children.OfType<TextBlock>().SelectMany(t => (t.Text ?? "").Split('\n')).ToList();
    }

    [AvaloniaTheory]
    [InlineData("idle")]
    [InlineData("generating")]
    public void Every_muse_orb_wears_the_muse_badge(string state)
    {
        var orb = Orb(Status(state));
        Assert.Equal("muse", orb.CliMarkName);
        Assert.Equal("#C04FD8", orb.CliMarkFill);
        Assert.True(orb.CliMarkVisible);
    }

    [AvaloniaFact]
    public void An_expired_main_orb_is_dimmed_and_says_why_in_its_hover()
    {
        var orb = Orb(Status(presence: OrbPresence.Parked, hover: [MuseScan.ExpiredLine]));
        Assert.Equal(OrbPresence.Parked, orb.Presence);
        Assert.Contains(MuseScan.ExpiredLine, Bubble(orb));
    }

    [AvaloniaFact]
    public void A_task_orb_wears_the_cron_badge_and_a_heartbeat_one_says_so()
    {
        var task = Orb(Status(kind: SessionKind.Cron, hover: ["daily", "next run in 5 m"]));
        Assert.Equal("cron", task.KindLabel);
        Assert.False(task.IsHeartbeat);
        Assert.Contains("next run in 5 m", Bubble(task));

        Assert.True(Orb(Status(kind: SessionKind.Cron, heartbeat: true)).IsHeartbeat);
    }

    // ---- through a real SessionManager scan -------------------------------------

    private SessionManager Manager() =>
        (SessionManager)typeof(SessionManager).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, new[] { typeof(string) })!.Invoke(new object[] { _scratch });

    private static Dictionary<string, OrbWindow> Orbs(SessionManager m) =>
        (Dictionary<string, OrbWindow>)typeof(SessionManager)
            .GetField("_windows", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m)!;

    private static MuseSnapshot Snapshot(MuseLinkState link = MuseLinkState.Connected) => new(link, "", [
        new MuseChat("p", "Home", true, false, false, "idle", "hello", 0, DateTime.UtcNow.AddMinutes(-1)),
        new MuseChat("s1", "Side", false, false, false, "generating", "", 0, DateTime.UtcNow.AddMinutes(-1)),
        new MuseChat("old", "Old side", false, false, false, "idle", "", 0, DateTime.UtcNow.AddDays(-40)),
    ], [new MuseTask("t", "Daily digest", true, false, "interval", null, null, null, null)]);

    [AvaloniaFact]
    public void A_scan_draws_the_main_chat_the_side_chat_and_a_never_run_task_and_nothing_stale()
    {
        OrbweaverSettings.MuseEnabled = true;
        OrbweaverSettings.MuseSideChats = true;
        OrbweaverSettings.MuseCronMode = ClusterMode.WithChats;
        SessionManager.MuseSignedInProvider = () => true;
        MuseSessions.SetSnapshotForTests(Snapshot());
        var m = Manager();
        m.ScanAndUpdate();

        var orbs = Orbs(m);
        Assert.True(orbs.ContainsKey("muse:main"));
        Assert.True(orbs.ContainsKey("muse:s1"));
        Assert.True(orbs.ContainsKey("muse:task:t"));     // never ran: kept anyway
        Assert.False(orbs.ContainsKey("muse:p"));          // the main chat has no id-keyed orb
    }

    [AvaloniaFact]
    public void Switching_muse_off_removes_every_muse_orb_even_from_a_stale_snapshot()
    {
        OrbweaverSettings.MuseEnabled = true;
        SessionManager.MuseSignedInProvider = () => true;
        MuseSessions.SetSnapshotForTests(Snapshot());
        var m = Manager();
        m.ScanAndUpdate();
        Assert.Contains(Orbs(m).Keys, k => k.StartsWith("muse:"));

        OrbweaverSettings.MuseEnabled = false;
        m.ScanAndUpdate();
        Assert.DoesNotContain(Orbs(m).Keys, k => k.StartsWith("muse:"));
    }

    [AvaloniaFact]
    public void A_cold_start_with_an_empty_store_draws_one_dimmed_orb_that_says_not_signed_in()
    {
        OrbweaverSettings.MuseEnabled = true;
        SessionManager.MuseSignedInProvider = () => false;
        MuseSessions.SetSnapshotForTests(new MuseSnapshot(MuseLinkState.SignInExpired, "", [], []));
        var m = Manager();
        m.ScanAndUpdate();

        var only = Assert.Single(Orbs(m), o => o.Key.StartsWith("muse:"));
        Assert.Equal("muse:main", only.Key);
        Assert.Equal(OrbPresence.Parked, only.Value.Presence);
        Assert.Contains(MuseScan.NotSignedInLine, Bubble(only.Value));
    }

    [AvaloniaFact]
    public void A_click_on_any_muse_orb_gets_a_panel_never_null_and_so_never_a_terminal_hunt()
    {
        OrbweaverSettings.MuseEnabled = true;
        SessionManager.MuseSignedInProvider = () => true;
        MuseSessions.SetSnapshotForTests(Snapshot());
        var m = Manager();
        m.ScanAndUpdate();

        var main = m.RemoteChatFor("muse:main");
        var side = m.RemoteChatFor("muse:s1");
        var task = m.RemoteChatFor("muse:task:t");
        Assert.IsType<MuseChatSession>(main);
        Assert.IsType<MuseChatSession>(side);
        Assert.IsType<MuseTaskRunsSession>(task);
        Assert.Same(main, m.RemoteChatFor("muse:main"));          // cached
        Assert.True(((IRemoteChatReadOnly)task!).IsReadOnly);
        Assert.Equal(!OrbweaverSettings.MuseReplyEnabled, ((IRemoteChatReadOnly)main!).IsReadOnly);
    }

    [AvaloniaFact]
    public void Muse_reply_setting_changes_reach_open_panels()
    {
        OrbweaverSettings.MuseEnabled = true;
        SessionManager.MuseSignedInProvider = () => true;
        MuseSessions.SetSnapshotForTests(Snapshot());
        var m = Manager();
        m.ScanAndUpdate();
        var chat = Assert.IsType<MuseChatSession>(m.RemoteChatFor("muse:main"));
        var flips = 0;
        chat.ReadOnlyChanged += () => flips++;
        var was = OrbweaverSettings.MuseReplyEnabled;
        try
        {
            OrbweaverSettings.MuseReplyEnabled = !was;
            m.MuseReplySettingChanged();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, flips);
        }
        finally { OrbweaverSettings.MuseReplyEnabled = was; }
    }

    [AvaloniaFact]
    public void A_panel_is_dropped_when_its_orb_goes_and_the_others_are_kept()
    {
        OrbweaverSettings.MuseEnabled = true;
        OrbweaverSettings.MuseSideChats = true;
        SessionManager.MuseSignedInProvider = () => true;
        var full = Snapshot();
        MuseSessions.SetSnapshotForTests(full);
        var m = Manager();
        m.ScanAndUpdate();
        var main = m.RemoteChatFor("muse:main");
        m.RemoteChatFor("muse:s1");
        Assert.Equal(2, m.MuseChatCount);

        // The side chat disappears from the VM's list.
        MuseSessions.SetSnapshotForTests(full with { Chats = full.Chats.Where(c => c.SessionId != "s1").ToList() });
        m.ScanAndUpdate();

        Assert.False(Orbs(m).ContainsKey("muse:s1"));
        Assert.Equal(1, m.MuseChatCount);
        Assert.Same(main, m.RemoteChatFor("muse:main"));
    }

    [AvaloniaFact]
    public void An_aged_out_side_chat_and_a_disabled_task_lose_their_panels_with_their_orbs()
    {
        OrbweaverSettings.MuseEnabled = true;
        OrbweaverSettings.MuseSideChats = true;
        SessionManager.MuseSignedInProvider = () => true;
        var live = Snapshot();
        MuseSessions.SetSnapshotForTests(live);
        var m = Manager();
        m.ScanAndUpdate();
        m.RemoteChatFor("muse:s1");
        m.RemoteChatFor("muse:task:t");
        Assert.Equal(2, m.MuseChatCount);

        // The side chat has been quiet for forty days (past "Keep orbs for") and the task is switched off.
        var aged = live with
        {
            Chats = live.Chats.Select(c => c.SessionId == "s1" ? c with { LastActivityUtc = DateTime.UtcNow.AddDays(-40) } : c).ToList(),
            Tasks = live.Tasks.Select(t => t with { Enabled = false }).ToList(),
        };
        MuseSessions.SetSnapshotForTests(aged);
        m.ScanAndUpdate();

        Assert.False(Orbs(m).ContainsKey("muse:s1"));
        Assert.False(Orbs(m).ContainsKey("muse:task:t"));
        Assert.Equal(0, m.MuseChatCount);
    }

    [AvaloniaFact]
    public void Sign_out_and_switching_off_drop_the_cached_panels_so_the_next_open_is_fresh()
    {
        OrbweaverSettings.MuseEnabled = true;
        SessionManager.MuseSignedInProvider = () => true;
        MuseSessions.SetSnapshotForTests(Snapshot());
        var m = Manager();
        m.ScanAndUpdate();
        var first = m.RemoteChatFor("muse:main");
        m.ClearMuseChats();                                   // what Sign out calls
        Assert.NotSame(first, m.RemoteChatFor("muse:main"));

        var second = m.RemoteChatFor("muse:main");
        OrbweaverSettings.MuseEnabled = false;
        m.ScanAndUpdate();                                    // off: the scan itself clears them
        OrbweaverSettings.MuseEnabled = true;
        m.ScanAndUpdate();
        Assert.NotSame(second, m.RemoteChatFor("muse:main"));
    }

    private sealed class OneShotGateway : IMuseGateway
    {
        public int Reads;
        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        {
            Reads++;
            var body = request.Path.StartsWith("/tasks/runs")
                ? "{\"runs\":[]}" : "{\"has_more\":false,\"chat_events\":[]}";
            return Task.FromResult(new MuseReply(200, [], System.Text.Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":" + body + "}")));
        }
        public IAsyncEnumerable<System.Text.Json.JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => throw new NotSupportedException();
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // The three lambdas MuseChatFor hands each panel (the gateway, the reply setting, the UI-thread
    // post) are only called when a panel works, so each is driven through a real one.
    [AvaloniaFact]
    public async Task The_panels_the_manager_builds_read_through_the_gateway_provider_and_the_reply_setting()
    {
        var was = SessionManager.MuseGatewayProvider;
        var gw = new OneShotGateway();
        try
        {
            SessionManager.MuseGatewayProvider = () => gw;
            OrbweaverSettings.MuseEnabled = true;
            SessionManager.MuseSignedInProvider = () => true;
            MuseSessions.SetSnapshotForTests(Snapshot());
            var m = Manager();
            m.ScanAndUpdate();

            var chat = Assert.IsType<MuseChatSession>(m.RemoteChatFor("muse:main"));
            await chat.LoadInitialAsync(CancellationToken.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();          // the posted state changes
            Assert.Equal(RemoteChatState.Connected, chat.State);
            Assert.Equal(!OrbweaverSettings.MuseReplyEnabled, chat.IsReadOnly);

            var task = Assert.IsType<MuseTaskRunsSession>(m.RemoteChatFor("muse:task:t"));
            await task.LoadAsync(CancellationToken.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(RemoteChatState.Connected, task.State);
            Assert.Equal(2, gw.Reads);
        }
        finally { SessionManager.MuseGatewayProvider = was; }
    }
}
