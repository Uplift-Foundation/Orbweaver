using System.Reflection;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-443: what a click on a Paperclip orb gets from the manager. No orb is clicked.
[Collection("Settings")]
public class PaperclipChatWiringTests : IDisposable
{
    private readonly bool _enabled = OrbweaverSettings.PaperclipEnabled;
    private readonly Func<string, Func<ChatTarget>, IPaperclipChatFeed> _factory = SessionManager.PaperclipFeedFactory;
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "cb443-wire-" + Guid.NewGuid());

    public PaperclipChatWiringTests() => Directory.CreateDirectory(_scratch);

    public void Dispose()
    {
        SessionManager.PaperclipFeedFactory = _factory;
        PaperclipSessions.Publish([], PaperclipLink.Off, "Paperclip is switched off.");
        PaperclipSessions.SetSnapshotForTests([]);
        PaperclipSessions.SetLinkForTests(PaperclipLink.Off, "Paperclip is switched off.");
        OrbweaverSettings.PaperclipEnabled = _enabled;
        try { Directory.Delete(_scratch, recursive: true); } catch { }
    }

    private SessionManager Manager() =>
        (SessionManager)typeof(SessionManager).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, new[] { typeof(string) })!.Invoke(new object[] { _scratch });

    private static Dictionary<string, OrbWindow> Orbs(SessionManager m) =>
        (Dictionary<string, OrbWindow>)typeof(SessionManager)
            .GetField("_windows", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m)!;

    private static PaperclipAgent A(string id) =>
        new(id, "Agent " + id, "r", "t", "idle", null, "paperclip_runner", "idle", PaperclipMark.None, null, [], null, null, null, null, null,
            DateTime.UtcNow.AddSeconds(-5), "https://p/EX/agents/" + id, true);

    [AvaloniaFact]
    public void APaperclipOrbGetsOneCachedSession_BuiltWithItsAgentIdAndTitle_AndDroppedWithTheOrb()
    {
        var feeds = new List<PaperclipChatPanelTests.FakeFeed>();
        var asked = new List<string>();
        SessionManager.PaperclipFeedFactory = (agentId, _) => { asked.Add(agentId); var f = new PaperclipChatPanelTests.FakeFeed(); feeds.Add(f); return f; };
        OrbweaverSettings.PaperclipEnabled = true;
        PaperclipSessions.SetLinkForTests(PaperclipLink.Connected, "Connected");
        PaperclipSessions.SetSnapshotForTests([A("x")]);
        var m = Manager();
        m.ScanAndUpdate();

        var chat = m.RemoteChatFor("paperclip:x");
        var session = Assert.IsType<PaperclipChatSession>(chat);
        Assert.Same(chat, m.RemoteChatFor("paperclip:x"));
        Assert.Single(feeds);
        Assert.Equal(new[] { "x" }, asked);   // CB-459: the feed is told whose company to read in
        Assert.Equal("paperclip:x", session.SessionId);
        Assert.Equal("https://p/EX/agents/x", session.ReplyUrl);
        Assert.Contains("Agent x", session.ComposerHint);

        // The panel's own words come from the live roster and actions seams.
        session.PanelOpened();
        Assert.Equal(new[] { "opened" }, feeds[0].Calls);

        PaperclipSessions.SetSnapshotForTests([]);
        m.ScanAndUpdate();
        Assert.False(Orbs(m).ContainsKey("paperclip:x"));
        Assert.Equal(new[] { "opened", "closed" }, feeds[0].Calls);
    }

    [AvaloniaFact]
    public void ACloudOrbStillGetsACloudSession_AndANonPaperclipSourceNeverGetsThisOne()
    {
        Assert.False(ClickRouting.OpensInABrowser(new SessionStatus { Source = SessionSource.Paperclip }));
        Assert.True(ClickRouting.OpensInABrowser(new SessionStatus { Source = SessionSource.ClaudeCloud }));
    }

    [AvaloniaFact]
    public void TheLiveFeedReadsInTheAgentsOwnCompany_AndIsIdleWithoutOne()
    {
        var before = PaperclipSessions.ConfigSource;
        try
        {
            PaperclipSessions.SetSnapshotForTests([A("a") with { CompanyId = "co1" }, A("b") with { CompanyId = "co2" }, A("c")]);
            PaperclipSessions.ConfigSource = () => PaperclipSessions.PaperclipConfig.Off;
            Assert.Null(PaperclipSessions.LiveChatApi("a"));
            var idle = SessionManager.PaperclipFeedFactory("a", () => new ChatTarget("a", null, null, false));
            Assert.IsType<IdleChatFeed>(idle);
            idle.Updated += _ => { }; idle.Updated -= _ => { };
            idle.Opened(); idle.Nudge(); idle.Closed();

            // The settings no longer name a company: it is the agent's, off the snapshot.
            PaperclipSessions.PaperclipConfig On(string key, string url) => new(true, url, "", key, null, "fold");
            PaperclipSessions.ConfigSource = () => On("k1", "http://127.0.0.1:1");
            var first = PaperclipSessions.LiveChatApi("a");
            Assert.NotNull(first);
            Assert.Equal("co1", first!.Value.CompanyId);
            var second = PaperclipSessions.LiveChatApi("b");
            Assert.Equal("co2", second!.Value.CompanyId);
            Assert.Same(first.Value.Api, second.Value.Api);   // one client, two companies
            Assert.IsType<LiveChatFeed>(SessionManager.PaperclipFeedFactory("b", () => new ChatTarget("b", null, null, false)));

            // An agent not in the snapshot, or one never stamped with a company, gets no feed.
            Assert.Null(PaperclipSessions.LiveChatApi("gone"));
            Assert.Null(PaperclipSessions.LiveChatApi("c"));
            Assert.IsType<IdleChatFeed>(SessionManager.PaperclipFeedFactory("gone", () => new ChatTarget("gone", null, null, false)));

            // A new key rebuilds the client; so does a new address.
            PaperclipSessions.ConfigSource = () => On("k2", "http://127.0.0.1:1");
            var rekeyed = PaperclipSessions.LiveChatApi("a")!.Value.Api;
            Assert.NotSame(first.Value.Api, rekeyed);
            PaperclipSessions.ConfigSource = () => On("k2", "http://127.0.0.1:2");
            Assert.NotSame(rekeyed, PaperclipSessions.LiveChatApi("a")!.Value.Api);
        }
        finally { PaperclipSessions.ConfigSource = before; }
    }

    [AvaloniaFact]
    public void ThePollsRunsAndBlockedTasksReachTheChatView()
    {
        PaperclipSessions.SetChatViewForTests(new([], [], []));
        var live = new PaperclipApi.RawLiveRun("r1", "a", "running", null, "i1", null, null);
        var blocked = new PaperclipApi.RawIssue("i2", "CB-2", "t", "blocked", "a");
        var live2 = new PaperclipApi.RawLiveRun("r2", "b", "running", null, "i3", null, null);
        // CB-459: every company's runs and blocked tasks, one view.
        var st = PaperclipSessions.MultiState.Initial with
        {
            PerCompany = new Dictionary<string, PaperclipSessions.PollState>
            {
                ["co1"] = PaperclipSessions.PollState.Initial with { LiveRuns = [live], Blocked = [blocked] },
                ["co2"] = PaperclipSessions.PollState.Initial with { LiveRuns = [live2] },
            },
        };
        PaperclipSessions.PublishStep(st, PaperclipSessions.PaperclipConfig.Off, [], new NullRosterStore(), DateTime.UtcNow);
        Assert.Equal(new[] { "r1", "r2" }, PaperclipSessions.CurrentChatView.Live.Select(r => r.Id).ToArray());
        Assert.Equal("i2", Assert.Single(PaperclipSessions.CurrentChatView.Blocked).Id);
        Assert.Empty(PaperclipSessions.CurrentChatView.Runs);
        PaperclipSessions.SetChatViewForTests(new([], [], []));
    }

    // QA B5/B6. A click is GoToSession's chain: needs panel, browser, Claude Desktop, then the chat
    // panel for anything that is not a local CLI. The orb is not clicked (the end of that chain for
    // anything unrecognised is TerminalFocuser); each link is asked directly instead.
    private static SessionStatus Orb(string state, OrbPresence presence, params PaperclipNeed[] needs) => new()
    {
        Source = SessionSource.Paperclip, State = state, Title = "Atlas", Cwd = "", Presence = presence,
        PaperclipAgentId = "a1", PaperclipAgentStatus = "idle", Needs = needs, Url = "http://p/CB/agents/a1",
    };

    private static readonly PaperclipNeed Hire = new("approval", "ap1", "Hire: QA engineer", "http://p/CB/approvals/ap1");
    private static readonly PaperclipNeed Tool = new("action", "ac1", "Run deploy tool", "http://p/CB/inbox/requests");
    private static readonly PaperclipNeed Stuck = new("blocked", "i1", "Blocked: CB-4 Ship it", "http://p/CB/issues/i1");

    [AvaloniaTheory]
    [InlineData("approval")]
    [InlineData("action")]
    public void AnAmberOrbWithSomethingToAnswerStillOpensTheNeedsPanelAndNotTheChat(string kind)
    {
        PaperclipSessions.SetLinkForTests(PaperclipLink.Connected, "Connected.");
        var status = Orb("waiting", OrbPresence.NeedsInput, kind == "approval" ? Hire : Tool);
        var orb = new OrbWindow("paperclip:amber-" + kind);
        orb.UpdateFrom(status);
        orb.Show();
        try
        {
            // Asked first in the chain, so the chat is never reached.
            Assert.True(orb.TryOpenNeedsPanel());
            Assert.True(PaperclipNeedsPanel.IsOpen);
        }
        finally
        {
            if (PaperclipNeedsPanel.IsOpen)
                ((PaperclipNeedsPanel)typeof(PaperclipNeedsPanel).GetField("_instance",
                    BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Close();
            orb.Close();
        }
    }

    [AvaloniaFact]
    public void ABlockedOnlyAmberOrbSkipsTheNeedsPanelAndEveryLaterArmSoItLandsOnTheChat()
    {
        PaperclipSessions.SetLinkForTests(PaperclipLink.Connected, "Connected.");
        var status = Orb("waiting", OrbPresence.NeedsInput, Stuck);
        var orb = new OrbWindow("paperclip:blocked-only");
        orb.UpdateFrom(status);

        Assert.False(orb.TryOpenNeedsPanel());
        Assert.False(ClickRouting.OpensInABrowser(status));
        Assert.False(ClickRouting.OpensClaudeDesktop(status));
        Assert.False(status.IsLocalCli);   // so GoToSession reaches TryOpenRemoteChat

        // ...which asks the manager for the session, and the manager always has one for this orb.
        PaperclipSessions.SetSnapshotForTests([A("a1")]);
        OrbweaverSettings.PaperclipEnabled = true;
        SessionManager.PaperclipFeedFactory = (_, _) => new PaperclipChatPanelTests.FakeFeed();
        var m = Manager();
        m.ScanAndUpdate();
        Assert.IsType<PaperclipChatSession>(m.RemoteChatFor("paperclip:a1"));
    }

    [AvaloniaFact]
    public void OpenInPaperclipIsOnTheOrbMenuWhetherTheAgentIsAsleepWorkingOrAmber()
    {
        PaperclipSessions.SetLinkForTests(PaperclipLink.Connected, "Connected.");
        foreach (var (state, presence, needs) in new (string, OrbPresence, PaperclipNeed[])[]
        {
            ("idle", OrbPresence.Present, []),
            ("generating", OrbPresence.Present, []),
            ("waiting", OrbPresence.NeedsInput, [Hire]),
            ("waiting", OrbPresence.NeedsInput, [Stuck]),
        })
        {
            var orb = new OrbWindow("paperclip:menu-" + state + Guid.NewGuid());
            orb.UpdateFrom(Orb(state, presence, needs));
            Assert.True(orb.OpenPaperclipVisible, state + " " + presence);
        }
    }

    // Coverage: the actions seam the manager hands a session is PaperclipSessions.Actions, read at send
    // time (not captured at build), so a send through the manager's own session reaches whatever the
    // seam holds now.
    [AvaloniaFact]
    public void AManagerBuiltSessionSendsThroughTheCurrentActionsSeam()
    {
        var fake = new PaperclipChatPanelTests.FakeActions();
        try
        {
            SessionManager.PaperclipFeedFactory = (_, _) => new PaperclipChatPanelTests.FakeFeed();
            OrbweaverSettings.PaperclipEnabled = true;
            PaperclipSessions.SetLinkForTests(PaperclipLink.Connected, "Connected");
            PaperclipSessions.SetSnapshotForTests([A("a1")]);
            var m = Manager();
            m.ScanAndUpdate();
            var session = m.RemoteChatFor("paperclip:a1")!;

            PaperclipSessions.Actions = fake;

            // Paperclip is off here, so the assigned-issues read cannot answer: not "none", so nothing is opened (CB-452).
            Assert.Equal(ChatSendOutcome.Failed, session.SendAsync("hello").Result);
            Assert.Empty(fake.Sent);

            // With the poll holding a task for the agent the send is a comment on it, through whatever the seam holds now.
            PaperclipSessions.SetChatViewForTests(new(
                [new PaperclipApi.RawLiveRun("r1", "a1", "running", DateTime.UtcNow, "i1", null, null)], [], []));
            Assert.Equal(ChatSendOutcome.Sent, session.SendAsync("hello").Result);
            Assert.Equal(new[] { "comment:i1:hello" }, fake.Sent);
        }
        finally
        {
            PaperclipSessions.Actions = null;
            PaperclipSessions.SetChatViewForTests(new([], [], []));
        }
    }
}
