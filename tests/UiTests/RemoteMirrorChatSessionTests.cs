using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests;

// RemoteControlChatSession in **live view** — the mode where the panel shows the
// far session's own transcript rather than a reply a model wrote about it.
//
// Separate from RemoteControlChatSessionTests, which covers the messaging
// fallback, because the two modes are genuinely different behaviours sharing a
// class and mixing them would make each file's setup lie about the other's.
//
// The far Buddy here is the real RemoteMirrorServer reading real files in a temp
// directory, reached through the real RemoteMirrorClient and the real protocol.
// Only the relay is faked, and only because the real one is a live Claude Code
// session on somebody's account. Same seam as MirrorRoundTripTests, and for the
// same reason.
//
// [Collection("Settings")] for the same reason every other ChatPanel-touching
// suite carries it (see SettingsCollection.cs and ChatPanelStaticApiTests'
// header): this class opens real ChatPanels bound to a remote-mirror session,
// and ChatPanel.Panels is a process-wide static that OpenFor reuses rather
// than replacing. Missing this attribute let the class run in a separate
// parallel group from the rest of the ChatPanel* suites, which was one of two
// files responsible for a flaky
// ChatPanelPinTests.IsOpenForFindsAPinnedPanelToo failure that only showed up
// in the full suite, in Release, never standalone (CB-168).
[Collection("Settings")]
public partial class RemoteMirrorChatSessionTests : IDisposable
{
    private const string Account = ".claude-board";
    private const string Name = "job-hunter";

    private readonly string _dir;
    private readonly List<(string Name, string Text)> _typed = new();

    // Swallow FETCH frames, so a panel upgrades to a live view and then waits
    // for a window that never comes. That is not a contrived state: on the wire
    // this runs over, a window costs a model turn per chunk, so the interval
    // between "mirroring" and "painted" is real and was measured in minutes.
    private bool _stallFetch;

    // CB-306: answer from a pool thread, as the real transport does. Every
    // other test here answers inline on the UI thread, which is the one
    // arrangement in which an off-thread UI touch cannot be seen.
    private bool _relayOffThread;

    // CB-306: an INPUT that is never answered, never reaches the relay, or a
    // FETCH answered with a bare OK carrying no window.
    private bool _stallInput;
    private bool _unreachableInput;
    private bool _bareOkForFetch;
    private readonly List<string> _toServer = new();

    private RemoteMirrorServer _server = null!;
    private RemoteMirrorClient _client = null!;
    private readonly List<(string SessionId, SessionStatus Status)> _sessions = new();
    private readonly List<AgentRoster.Entry> _agents = new();

    private bool _replyEnabled = true;
    private bool _canType = true;

    // CB-307 addendum: the far pane's screen for the typing gate. Null leaves
    // the gate unwired, which is every test written before it.
    private string? _farScreen;

    // CB-554: the far pane's size and zoom, for a prompt box too short to draw. Null leaves it unwired.
    private PaneProbe? _farProbe;

    // CB-307 item 3: the keys the far side pressed to answer a form, and the
    // state its session reports (the roster's `waiting` is what makes a panel
    // ask for a form at all). Null state leaves the status as it always was.
    private readonly List<string> _pressed = new();
    private string? _farState;
    private bool _typeResult = true;
    private bool _mangle;
    private bool _mangleInput;

    // CB-105's messaging fallback. Defaults keep every test written before it
    // seeing exactly what it saw before: _canDeliver false means
    // `_seams.CanDeliver?.Invoke(status) == true` is false, which falls
    // straight to ErrNoPane the same as it always has.
    private bool _canDeliver;
    private DeliveryResult _deliverResult = DeliveryResult.Accepted;
    private string? _deliverAgentStatus;
    private bool _deliverThrows;
    private readonly List<(string Name, string Text)> _delivered = new();

    // CB-306. Wired only when a test sets _wireSlash before Wire(), so every
    // other test keeps the null seams a server built before the runner has.
    private bool _wireSlash;
    private IReadOnlyList<SlashCommand> _slashCatalogue = Array.Empty<SlashCommand>();
    private RemoteMirrorServer.SlashOutcome _slashOutcome = new(MirrorProtocol.ViaControl, null);
    private readonly List<string> _slashRan = new();

    // A far Buddy from before route kinds: its roster arrives without them.
    private bool _oldFarRoster;

    private readonly bool _remoteWasEnabled;

    public RemoteMirrorChatSessionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cb-mirror-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);

        // A send checks this before doing anything, so with it off every test
        // below would assert against "remote sessions are switched off" instead
        // of the thing it is about. Put back in Dispose rather than left on: a
        // real setter that writes settings.json and leaks into every test after
        // it is exactly what bugfix/rc-tests-leak-remote-setting had to fix once
        // already.
        _remoteWasEnabled = OrbweaverSettings.RemoteControlEnabled;
        OrbweaverSettings.PeerLinkEnabled = true;
    }

    public void Dispose()
    {
        // CB-414: a slash line starts a short read of the far screen that outlives
        // the test, and would reach the next test's client. Closing the panel ends it.
        foreach (var session in _opened) session.PanelClosed();

        OrbweaverSettings.RemoteControlEnabled = _remoteWasEnabled;
        RemoteControlSessions.ResetForTests();

        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // --- the point of the whole thing -----------------------------------------

    // What the panel ends up holding is the far session's own conversation,
    // parsed by the same ChatTranscript a local panel uses — not a reply
    // composed about it.
    [AvaloniaFact]
    public async Task ALiveViewShowsTheFarSessionsOwnTranscript()
    {
        Wire("what did the build say?", "it passed on both runners");

        var session = await OpenAsync();

        Assert.True(session.IsMirroring);

        var said = Turns(session);

        Assert.Equal(2, said.Count);
        Assert.Equal(ChatRole.User, said[0].Role);
        Assert.Equal("what did the build say?", said[0].Text);
        Assert.Equal(ChatRole.Assistant, said[1].Role);
        Assert.Equal("it passed on both runners", said[1].Text);
    }

    // The banner replaces the "checking…" line rather than joining it, and says
    // plainly what the panel now is — including that typing goes into somebody
    // else's terminal, which is worth saying out loud.
    [AvaloniaFact]
    public async Task UpgradingReplacesTheOpeningLineWithOneThatSaysItIsLive()
    {
        Wire("hello", "hi");

        var replaced = 0;
        var session = await OpenAsync(s => ((IRemoteChatBacklog)s).HistoryReplaced += () => replaced++);

        Assert.Equal(1, replaced);

        var banner = session.History[0];

        Assert.Equal(ChatRole.System, banner.Role);
        Assert.Contains("Live view", banner.Text);
        Assert.Contains(Name, banner.Text);
        Assert.DoesNotContain(session.History, t => t.Text.Contains("Checking whether"));
    }

    // The box has to stop saying "message this session" once messages are being
    // typed into a terminal instead.
    [AvaloniaFact]
    public async Task TheComposerSaysTypingRatherThanMessaging()
    {
        Wire("a", "b");

        var session = await OpenAsync();

        Assert.Contains("terminal", session.ComposerHint);
        Assert.Contains(Name, session.ComposerHint);
    }

    // And it has to stop saying "terminal" when there is no terminal.
    //
    // **A live view is not a typable one, and keying the hint on mirroring alone
    // conflated them.** The roster has always carried HasPane — its own comment
    // says "a panel that offered a send it cannot deliver would be lying in the
    // one place it matters" — and the hint ignored it.
    //
    // Seen on a real pair: the composer read "Type into job-hunter-mac-mini's
    // terminal" with the line directly above it reading "Sent as a message
    // rather than typed … there is no input line to type into." Both on screen
    // at once, one of them false. On a headless machine, where sessions run in a
    // plain tty rather than under tmux, this is the ordinary case.
    [AvaloniaFact]
    public async Task TheComposerSaysMessagingWhenThereIsNoPaneToTypeInto()
    {
        _canType = false;

        Wire("a", "b");

        var session = await OpenAsync();

        // CB-372: no pane and no socket is not "Message…" any more. It says so,
        // matching the banner above it that says the send cannot be delivered.
        Assert.StartsWith("Can't message", session.ComposerHint);
        Assert.Contains(Name, session.ComposerHint);
        Assert.DoesNotContain("Type into", session.ComposerHint);
    }

    // CB-105's third arm: no pane, but this machine can hand the text to the
    // far session's own messaging socket instead — a live view that is real
    // and a composer that says something more useful than the plain
    // "Message…" a headless session got before this feature existed.
    [AvaloniaFact]
    public async Task TheComposerOffersDeliveryWhenThereIsNoPaneButThereIsASocket()
    {
        _canType = false;
        _canDeliver = true;

        Wire("a", "b");

        var session = await OpenAsync();

        Assert.Contains(Name, session.ComposerHint);
        Assert.Contains("background job", session.ComposerHint);
        Assert.DoesNotContain("terminal", session.ComposerHint);
    }

    // CB-372: the banner at the top of the live view said "typed into its
    // terminal" for every live view, including the background job whose composer
    // directly below it said it would message the job. It follows the same two
    // facts the composer does.
    [AvaloniaFact]
    public async Task TheBannerSaysTypedIntoItsTerminalWhenThereIsAPane()
    {
        Wire("a", "b");

        var session = await OpenAsync();

        Assert.Contains("typed into its terminal", session.History[0].Text);
    }

    [AvaloniaFact]
    public async Task TheBannerSaysDeliveredToTheBackgroundJobWhenThereIsNoPaneButASocket()
    {
        _canType = false;
        _canDeliver = true;

        Wire("a", "b");

        var session = await OpenAsync();

        Assert.Contains("background job", session.History[0].Text);
        Assert.DoesNotContain("typed into its terminal", session.History[0].Text);
    }

    [AvaloniaFact]
    public async Task TheBannerSaysThereIsNothingToSendWhenThereIsNeitherPaneNorSocket()
    {
        _canType = false;

        Wire("a", "b");

        var session = await OpenAsync();

        Assert.Contains("can't be delivered", session.History[0].Text);
        Assert.DoesNotContain("typed into its terminal", session.History[0].Text);
    }

    // CB-379: what the far session can do changes after the panel has upgraded - a
    // pane appears, a messaging socket comes or goes - and the roster says so on
    // its next landing. The banner and composer were decided once, at the upgrade,
    // so they kept saying what had been true. Driven the way production does it:
    // the far side's answer changes and the client asks again (PeerSessions polls
    // AskWhatTheyHaveAsync).
    [AvaloniaTheory]
    [InlineData(false, false, true, false)]  // none   -> pane
    [InlineData(false, false, false, true)]  // none   -> socket
    [InlineData(true, false, false, false)]  // pane   -> none
    [InlineData(false, true, false, false)]  // socket -> none
    [InlineData(false, true, true, false)]   // socket -> pane
    [InlineData(true, false, false, true)]   // pane   -> socket
    public async Task TheBannerAndComposerFollowTheFarSessionWhenItsReachChanges(
        bool typeBefore, bool deliverBefore, bool typeAfter, bool deliverAfter)
    {
        _canType = typeBefore;
        _canDeliver = deliverBefore;

        Wire("a", "b");

        var session = await OpenAsync();

        Assert.Equal(
            RemoteControlChatSession.ComposerHintFor(true, typeBefore, deliverBefore, session.FarTitleForTests),
            session.ComposerHint);
        Assert.Equal(
            RemoteControlChatSession.LiveViewBannerFor(typeBefore, deliverBefore, session.FarTitleForTests),
            session.History[0].Text);

        _canType = typeAfter;
        _canDeliver = deliverAfter;
        await _client.AskWhatTheyHaveAsync(Peers);

        Assert.Equal(
            RemoteControlChatSession.ComposerHintFor(true, typeAfter, deliverAfter, session.FarTitleForTests),
            session.ComposerHint);
        Assert.Equal(
            RemoteControlChatSession.LiveViewBannerFor(typeAfter, deliverAfter, session.FarTitleForTests),
            session.History[0].Text);

        // One banner, still at the top, not a second one stacked under the first.
        Assert.Single(session.History, t => t.Text.StartsWith("Live view:", StringComparison.Ordinal));
    }

    // The same change, seen where a person sees it: the open panel's placeholder
    // and its banner bubble, not just the session's properties (CB-379).
    [AvaloniaFact]
    public async Task AnOpenPanelRedrawsItsPlaceholderWhenTheFarSessionGainsAPane()
    {
        _canType = false;
        _canDeliver = false;

        Wire("a", "b");

        var session = await OpenAsync();

        ChatPanel.OpenFor(new OrbWindow(session.SessionId), session);
        var panel = ChatPanelTestAccess.Instance!;
        var input = panel.FindControl<TextBox>("Input")!;

        Assert.StartsWith("Can't message", input.Watermark);

        _canType = true;
        await _client.AskWhatTheyHaveAsync(Peers);

        Assert.StartsWith("Type into", input.Watermark);

        ChatPanel.HideFor(session.SessionId);
    }

    // --- CB-379: the refresh's own rules -------------------------------------

    // Silence is not a no. A landing that does not mention this session (the far
    // machine busy, a partial roster, the session briefly absent) keeps what the
    // panel has: a healthy panel must not flip to "Can't message" on one bad poll.
    [AvaloniaFact]
    public async Task ARosterLandingWithoutTheSessionChangesNothingAndRaisesNothing()
    {
        _canType = true;

        Wire("a", "b");

        var session = await OpenAsync();
        var raised = 0;
        session.ComposerHintChanged += () => raised++;
        var hint = session.ComposerHint;
        var banner = session.History[0].Text;

        _agents.Clear();
        _sessions.Clear();
        await _client.AskWhatTheyHaveAsync(Peers);

        Assert.Equal(0, raised);
        Assert.Equal(hint, session.ComposerHint);
        Assert.Equal(banner, session.History[0].Text);
    }

    // Rosters land every poll. The same two values must not rewrite the banner or
    // raise the event; a real change does, once.
    [AvaloniaFact]
    public async Task OnlyARealChangeRewritesTheBannerAndRaisesTheEvent()
    {
        _canType = false;
        _canDeliver = false;

        Wire("a", "b");

        var session = await OpenAsync();
        var raised = 0;
        var rewrites = 0;
        session.ComposerHintChanged += () => raised++;
        session.History[0].PropertyChanged += (_, _) => rewrites++;

        await _client.AskWhatTheyHaveAsync(Peers);
        await _client.AskWhatTheyHaveAsync(Peers);
        Assert.Equal((0, 0), (raised, rewrites));

        _canType = true;
        await _client.AskWhatTheyHaveAsync(Peers);
        Assert.Equal((1, 1), (raised, rewrites));

        await _client.AskWhatTheyHaveAsync(Peers);
        Assert.Equal((1, 1), (raised, rewrites));
    }

    // The banner is painted again whenever the far transcript's window is replaced
    // (a reopen, a /clear). The reference kept for rewriting has to be the turn that
    // is in History now, not the first one ever inserted.
    [AvaloniaFact]
    public async Task TheBannerStillFollowsTheFarSessionAfterTheLiveViewIsRepainted()
    {
        _canType = false;
        _canDeliver = false;

        Wire("a", "b");

        var session = await OpenAsync();
        var first = session.History[0];

        _canType = true;
        await _client.AskWhatTheyHaveAsync(Peers);
        Assert.Equal(RemoteControlChatSession.LiveViewBannerFor(true, false, Name), first.Text);

        // Repaint: closing and reopening re-reads the window and replaces History.
        session.PanelClosed();
        session.PanelOpened();
        await PumpUntilAsync(() => !ReferenceEquals(session.History.FirstOrDefault(), first));
        var second = session.History[0];
        Assert.NotSame(first, second);

        _canType = false;
        _canDeliver = true;
        await _client.AskWhatTheyHaveAsync(Peers);

        Assert.Equal(RemoteControlChatSession.LiveViewBannerFor(false, true, Name), second.Text);
        Assert.Single(session.History, t => t.Text.StartsWith("Live view:", StringComparison.Ordinal));
    }

    // The panel is reused across sessions and sessions are never removed. A session
    // the panel has moved away from must not redraw the composer of the one shown.
    [AvaloniaFact]
    public async Task ASessionThePanelHasMovedAwayFromDoesNotRedrawTheComposerNowShown()
    {
        _canType = false;
        _canDeliver = false;

        Wire("a", "b");

        var session = await OpenAsync();
        ChatPanel.OpenFor(new OrbWindow(session.SessionId), session);

        var otherId = "other-" + Guid.NewGuid();
        var other = new FakeChatSession { SessionId = otherId, ComposerHint = "the other session's hint" };
        ChatPanel.OpenFor(new OrbWindow(otherId), other);

        var input = ChatPanelTestAccess.Instance!.FindControl<TextBox>("Input")!;
        Assert.Equal("the other session's hint", input.Watermark);

        // Nothing observable changes if it leaks - the handler redraws whichever
        // session is bound, with its own hint - so the subscription itself is what
        // is checked: the panel has taken its handler off the session it left.
        Assert.Equal(0, SubscribersOfComposerHintChanged(session));

        _canType = true;
        await _client.AskWhatTheyHaveAsync(Peers);

        Assert.StartsWith("Type into", session.ComposerHint);
        Assert.Equal("the other session's hint", input.Watermark);

        ChatPanel.HideFor(otherId);
        ChatPanel.HideFor(session.SessionId);
    }

    private static int SubscribersOfComposerHintChanged(RemoteControlChatSession session) =>
        ((Delegate?)typeof(RemoteControlChatSession)
            .GetField("ComposerHintChanged", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(session))?.GetInvocationList().Length ?? 0;

    // The slash path reads the same live flags: an older far Buddy refuses a known
    // command while there is no pane and types it once a pane appears.
    [AvaloniaFact]
    public async Task AnOlderFarBuddysSlashLineFollowsAPaneAppearing()
    {
        _oldFarRoster = true;
        _canType = false;
        Wire("a", "b");
        var session = await OpenAsync();

        Assert.Equal(ChatSendOutcome.Failed, await session.RunSlashAsync("/color green"));
        Assert.Empty(_typed);

        _canType = true;
        await _client.AskWhatTheyHaveAsync(Peers);

        Assert.Equal(ChatSendOutcome.Sent, await session.RunSlashAsync("/color green"));
        Assert.Equal("/color green", Assert.Single(_typed).Text);
    }

    // A live view is a real transcript, so it can be paged back into — which is
    // exactly what the messaging channel could not do.
    [AvaloniaFact]
    public async Task ALiveViewCanBePagedBackInto()
    {
        // Comfortably more than one opening window — and since CB-46 that is no
        // longer the same as more than InitialBytes. The server grows the
        // opening window while the turns still fit one chunk, so a fixture sized
        // against the byte constant now arrives whole with nothing behind it.
        // Sized against the constraint that actually binds instead.
        var rows = new List<string>();
        var bytes = 0;

        for (var i = 0; bytes < MirrorProtocol.InitialBytes * 8; i++)
        {
            var row = UserRow($"r{i}", $"message {i} " + new string('y', 300));
            rows.Add(row);
            bytes += row.Length + 1;
        }

        WireRows(rows);

        var session = await OpenAsync();
        var backlog = (IRemoteChatBacklog)session;

        Assert.True(backlog.HasMore);

        var prepended = 0;
        backlog.HistoryPrepended += n => prepended += n;

        Assert.True(await backlog.LoadOlderAsync(CancellationToken.None));
        Assert.True(prepended > 0);

        // The banner stays at the top: it describes the panel, not a moment in
        // the conversation, so older turns go in under it.
        Assert.Contains("Live view", session.History[0].Text);
    }

    // CB-356: a page seam that falls between a compaction's boundary and its
    // summary. The opening window starts with the summary, shown as an orphan;
    // paging back delivers the boundary as the older page's last turn. The shown
    // row takes the boundary's numbers and the page's copy is not inserted, so
    // there is one row for the pair, and it is the same row the panel drew.
    //
    // Built on the uniform fixture of ALiveViewCanBePagedBackInto: one open
    // finds the first row the window shows, and a second transcript puts the
    // boundary just before it and the summary on it, each padded to the byte
    // length of the row it replaces, so the far side windows it the same way.
    // The precondition is asserted rather than assumed.
    [AvaloniaFact]
    public async Task APageSeamBetweenACompactionsHalvesStillShowsOneRow()
    {
        string PadTo(string row, int length)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(row)!.AsObject();
            node["pad"] = "";
            var bare = node.ToJsonString().Length;
            Assert.True(bare <= length, $"a row of {bare} bytes cannot be padded to {length}");
            node["pad"] = new string('p', length - bare);
            return node.ToJsonString();
        }

        // Every row the same length, longer than either captured row, so the
        // two can stand in for any pair of rows without moving the window.
        const int RowBytes = 8000;
        var rows = new List<string>();
        for (var i = 0; rows.Count * (RowBytes + 1) < MirrorProtocol.InitialBytes * 8; i++)
            rows.Add(PadTo(UserRow($"r{i}", $"message {i} " + new string('y', 300)), RowBytes));

        WireRows(rows);
        var probe = await OpenAsync();
        var first = probe.History.Skip(1).First().Text;
        var k = rows.FindIndex(r => r.Contains($"\"message {first.Split(' ')[1]} ", StringComparison.Ordinal));
        Assert.True(k > 1, $"the opening window should not start at the top: {first}");

        var capture = File.ReadAllLines(Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(Here())!, "..", "TranscriptTests", "Captures", "cb356", "auto-adjacent.jsonl")));
        var seamed = new List<string>(rows)
        {
            [k - 1] = PadTo(capture[1], RowBytes),
            [k] = PadTo(capture[2], RowBytes),
        };

        _agents.Clear();
        _sessions.Clear();
        WireRows(seamed);
        var session = await OpenAsync();
        var backlog = (IRemoteChatBacklog)session;

        var shown = session.History[1];
        Assert.True(shown.Compaction is { HasBoundary: false, HasSummary: true },
            $"the opening window should start on the summary (row {k}), not on: {shown.Text[..Math.Min(20, shown.Text.Length)]}");

        var updated = new List<ChatTurn>();
        session.TurnUpdated += updated.Add;

        Assert.True(await backlog.LoadOlderAsync(CancellationToken.None));

        Assert.Same(shown, Assert.Single(session.History, t => t.Compaction is not null));
        Assert.True(shown.Compaction is { HasBoundary: true, HasSummary: true, Trigger: "auto" });
        Assert.Equal("Conversation compacted automatically · 246k → 21k tokens", shown.Text);
        Assert.Same(shown, Assert.Single(updated));
        Assert.Contains("Live view", session.History[0].Text);
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    // --- typing -----------------------------------------------------------------

    // The half of this bug that was about slash commands. The message reaches
    // the far session's own input line, which is the only place /color can
    // possibly work.
    [AvaloniaFact]
    public async Task AMessageIsTypedIntoTheFarTerminalRatherThanDescribedToAModel()
    {
        Wire("a", "b");

        var session = await OpenAsync();

        var outcome = await session.SendAsync("/color green");

        var typed = Assert.Single(_typed);
        Assert.Equal(Name, typed.Name);
        Assert.Equal("/color green", typed.Text);

        // On screen once, after the transcript's own opening turn.
        Assert.Equal(
            new[] { "a", "/color green" },
            Turns(session).Where(t => t.Role == ChatRole.User).Select(t => t.Text));

        // CB-35: a typed send with no error back from the far machine is the
        // one path that reports Sent — everything else in this file is a
        // reason the text never reached anywhere.
        Assert.Equal(ChatSendOutcome.Sent, outcome);
    }


    // --- CB-306: slash lines -------------------------------------------------------

    private static string NotesOf(RemoteControlChatSession session) =>
        string.Join("\n", session.History.Where(t => t.Role == ChatRole.System).Select(t => t.Text));

    [AvaloniaFact]
    public async Task ASlashLineInALiveViewIsTypedAndWaitsForItsEcho()
    {
        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.RunSlashAsync("/color green");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Equal("/color green", Assert.Single(_typed).Text);
        Assert.Equal(1, Turns(session).Count(t => t.Text == "/color green"));
    }

    // CB-306's product-readiness round: the far CLI's verdict crosses the
    // real link and the near panel says what it said. "done" is Done; no
    // answer in time, or no verdict at all (an older far Buddy), is
    // "no confirmation yet" — never a plain success.
    [AvaloniaTheory]
    [InlineData(MirrorProtocol.VerdictDone, true)]
    [InlineData(MirrorProtocol.VerdictUnconfirmed, false)]
    [InlineData(null, false)]
    public async Task AControlCommandRunsOnTheFarSideAndItsVerdictIsReported(string? verdict, bool done)
    {
        _wireSlash = true;
        _slashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) };
        _slashOutcome = new(MirrorProtocol.ViaControl, null, verdict);
        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.RunSlashAsync("/color green");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Equal("/color green", Assert.Single(_slashRan));
        Assert.Empty(_typed);
        Assert.Contains(done
            ? "Done: /color green on " + Name + "."
            : "Sent /color green to " + Name + " over Remote Control — no confirmation yet.", NotesOf(session));
        Assert.DoesNotContain(done
            ? RemoteControlChatSession.SlashUnconfirmedNote("/color green", Name)
            : RemoteControlChatSession.SlashRanNote("/color green", Name), NotesOf(session));
    }

    [AvaloniaFact]
    public async Task ARefusedCommandSaysWhyAndKeepsTheBoxText()
    {
        _wireSlash = true;
        _slashCatalogue = new[] { new SlashCommand("/compact", "", SlashRouteKind.Unavailable) };
        _slashOutcome = new(MirrorProtocol.ViaRefused, "it needs the terminal");
        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.RunSlashAsync("/compact now");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(SlashRouting.RefusalNote("/compact", "it needs the terminal"), NotesOf(session));
        Assert.Empty(_typed);
    }

    [AvaloniaFact]
    public async Task ARefusalThatGaveNoReasonStillNamesTheCommand()
    {
        _wireSlash = true;
        _slashCatalogue = new[] { new SlashCommand("/compact", "", SlashRouteKind.Unavailable) };
        _slashOutcome = new(MirrorProtocol.ViaRefused, null);
        Wire("a", "b");
        var session = await OpenAsync();

        Assert.Equal(ChatSendOutcome.Failed, await session.RunSlashAsync("/compact"));
        Assert.Contains("Not sent: /compact", NotesOf(session));
    }

    // The known-name rule: a line is a command only if its first token is a
    // name the far session's CLI knows. Everything else is an ordinary message,
    // sent as it would be without a runner and never refused.
    [AvaloniaTheory]
    [InlineData("/tmp/build.log")]
    [InlineData("/")]
    [InlineData("/nonesuch run it")]
    public async Task ALineThatIsNotAKnownCommandGoesAsAnOrdinaryMessage(string line)
    {
        _wireSlash = true;
        _slashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) };
        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.RunSlashAsync(line);

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Empty(_slashRan);
        Assert.Equal(line, Assert.Single(_typed).Text);
    }

    [AvaloniaFact]
    public async Task AnUnknownSlashWordIsAMessageForAnOlderFarBuddyToo()
    {
        _oldFarRoster = true;
        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.RunSlashAsync("/tmp/build.log");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Equal("/tmp/build.log", Assert.Single(_typed).Text);
    }

    [AvaloniaFact]
    public async Task ACommandIsKnownWhateverItsCase()
    {
        _wireSlash = true;
        _slashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) };
        Wire("a", "b");
        var session = await OpenAsync();

        await session.RunSlashAsync("/COLOR pink");

        Assert.Equal("/COLOR pink", Assert.Single(_slashRan));
    }

    [AvaloniaFact]
    public async Task ASlashLineNeedsNoPaneWhenTheFarBuddySpeaksSlash()
    {
        // A headless job reached over its bridge: a transcript to read but no
        // pane to type into.
        _wireSlash = true;
        _canType = false;
        _slashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) };
        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.RunSlashAsync("/color pink");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Equal("/color pink", Assert.Single(_slashRan));
    }

    // CB-403: the whole refusal over the wire, with the real session on the
    // near side. The far pane is on a dialog, so the typed line is refused
    // (nothing typed there), the reply comes back as not-at-prompt, the panel
    // says so in the words TypingRefusal gives it, and the send is Failed —
    // which is what makes ChatPanel keep the draft (ChatPanelTests pins that).
    [AvaloniaFact]
    public async Task ATypedSendIntoADialogComesBackAsNotAtPromptAndFails()
    {
        _farScreen = PaneFixtures.PermissionsAllow;
        Wire("a", "b");
        Capture();
        var session = await OpenAsync();

        var outcome = await session.SendAsync("please carry on");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Empty(_typed);
        Assert.Contains("isn't at its prompt", NotesOf(session));
        Assert.Contains("Nothing was typed", NotesOf(session));
        Assert.Contains(_serverLog, l => l.StartsWith($"input n={Name} -> err code={MirrorProtocol.ErrNotAtPrompt} why=", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task AFarMachineThatRefusesTheRequestOutrightIsReportedAsATypingRefusal()
    {
        _replyEnabled = false;
        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.RunSlashAsync("/color green");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(RemoteControlChatSession.TypingRefusal(MirrorProtocol.ErrReplyOff, Name), NotesOf(session));
    }

    [AvaloniaFact]
    public async Task AnOlderFarBuddyInALiveViewKeepsTodaysTypedBehaviour()
    {
        _oldFarRoster = true;
        Wire("a", "b");
        var session = await OpenAsync();
        Assert.False(RemoteControlSessions.SpeaksSlash(RemoteControlSessions.MirrorFor(Account, Name)));

        var outcome = await session.RunSlashAsync("/color green");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Equal("/color green", Assert.Single(_typed).Text);
    }

    [AvaloniaFact]
    public async Task AnOlderFarBuddyWithNoPaneRefusesTheLineWithANote()
    {
        _oldFarRoster = true;
        _canType = false;
        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.RunSlashAsync("/color green");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(RemoteControlChatSession.OldFarBuddyNote(Name), NotesOf(session));
        Assert.Empty(_typed);
        Assert.Empty(ChatPanel.OfferedCommands(RemoteControlSessions.CommandsFor(Account, Name)));
    }

    // Nadia's case: a mirrored panel with no pane, where a known command that
    // cannot run must be refused with nothing sent, and a path must go as a
    // message.
    [AvaloniaFact]
    public async Task ARefusalNamesTheLineWhenItIsNotEvenSplittable()
    {
        Wire("a", "b");
        var session = await OpenAsync();
        var turn = new ChatTurn { Role = ChatRole.User, Text = "plain", IsComplete = true };

        var outcome = session.ApplySlashOutcome(turn, "plain",
            new RemoteMirrorClient.InputOutcome(null, MirrorProtocol.ViaRefused, null));

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains("Not sent: plain", NotesOf(session));
        Assert.Contains("can't run on that machine", NotesOf(session));
    }

    [AvaloniaFact]
    public async Task ASlashLineBeforeTheRosterHasArrivedIsLeftToTheOrdinarySend()
    {
        _wireSlash = true;
        Wire("a", "b");
        var session = NewSession();
        session.PanelOpened();
        // No discovery yet: a client exists and knows nothing about the session.

        var outcome = await session.RunSlashAsync("/color pink");

        Assert.Empty(_slashRan);
        Assert.Equal(ChatSendOutcome.Failed, outcome);
    }

    [AvaloniaFact]
    public async Task AKnownButUnrunnableCommandIsRefusedAndAPathIsAMessage()
    {
        _wireSlash = true;
        _canType = false;
        _slashCatalogue = new[]
        {
            new SlashCommand("/color", "", SlashRouteKind.Control),
            new SlashCommand("/compact", "", SlashRouteKind.Unavailable),
        };
        _slashOutcome = new(MirrorProtocol.ViaRefused, SlashRouting.PeerMessageReason);
        Wire("a", "b");
        var session = await OpenAsync();

        Assert.Equal(ChatSendOutcome.Failed, await session.RunSlashAsync("/compact"));
        Assert.Equal("/compact", Assert.Single(_slashRan));
        Assert.Empty(_typed);
        Assert.Empty(_delivered);

        _slashRan.Clear();
        await session.RunSlashAsync("/tmp/x.log boom");
        Assert.Empty(_slashRan);
    }

    [AvaloniaFact]
    public async Task AnOlderFarBuddysKnownCommandIsRefusedWithoutAPaneAndNothingIsSent()
    {
        _oldFarRoster = true;
        _canType = false;
        Wire("a", "b");
        var session = await OpenAsync();

        // /compact is in its catalogue: known, so refused rather than sent on.
        var outcome = await session.RunSlashAsync("/compact");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(RemoteControlChatSession.OldFarBuddyNote(Name), NotesOf(session));
        Assert.Empty(_typed);
        Assert.Empty(_delivered);
    }

    [AvaloniaFact]
    public async Task ASlashLineWithRemoteSessionsSwitchedOffIsRefusedButKept()
    {
        _wireSlash = true;
        // Known, so it reaches the runner rather than the ordinary send.
        _slashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) };
        Wire("a", "b");
        var session = await OpenAsync();
        OrbweaverSettings.PeerLinkEnabled = false;

        var outcome = await session.RunSlashAsync("/color green");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(RemoteControlChatSession.RemoteControlOffNote, NotesOf(session));
        Assert.Empty(_slashRan);
    }

    [AvaloniaFact]
    public async Task ASlashLineWithNoLinkClientIsLeftToTheOrdinarySend()
    {
        _wireSlash = true;
        Wire("a", "b");
        var session = await OpenAsync();
        RemoteControlSessions.UseMirrorClientForTests(Account, null);

        var outcome = await session.RunSlashAsync("/color green");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(RemoteControlChatSession.NotConnectedNote, NotesOf(session));
        Assert.Empty(_slashRan);
    }

    [AvaloniaFact]
    public async Task ThePanelOffersOnlyWhatTheFarSideCanRun()
    {
        _wireSlash = true;
        _slashCatalogue = new[]
        {
            new SlashCommand("/color", "", SlashRouteKind.Control),
            new SlashCommand("/compact", "", SlashRouteKind.Unavailable),
        };
        Wire("a", "b");
        var session = await OpenAsync();

        // The session knows both; the panel offers the one that runs.
        Assert.Equal(new[] { "/color", "/compact" }, session.SlashCommands.Select(c => c.Name));
        Assert.Equal(new[] { "/color" }, ChatPanel.OfferedCommands(session.SlashCommands).Select(c => c.Name));
    }

    // The far transcript will produce the message back, because it went in
    // through the terminal — that is the whole design. So the row that returns
    // adopts the bubble already on screen instead of adding a second.
    [AvaloniaFact]
    public async Task TheEchoOfATypedMessageSettlesTheTurnRatherThanDuplicatingIt()
    {
        Wire("a", "b");

        var session = await OpenAsync();

        var updated = 0;
        session.TurnUpdated += _ => updated++;

        await session.SendAsync("run the tests");

        // The far CLI reads it and writes it into its own transcript.
        Append(UserRow("echo", "run the tests"));
        await _server.TickAsync();

        // Once, not twice: the echo adopted the bubble that was already there.
        Assert.Equal(
            new[] { "a", "run the tests" },
            Turns(session).Where(t => t.Role == ChatRole.User).Select(t => t.Text));

        Assert.Equal(1, updated);
    }

    // An unrelated message that happens to arrive after a send must not be
    // swallowed by the pending turn.
    [AvaloniaFact]
    public async Task ADifferentMessageArrivingAfterASendIsNotMistakenForTheEcho()
    {
        Wire("a", "b");

        var session = await OpenAsync();
        await session.SendAsync("run the tests");

        Append(UserRow("other", "something else entirely"));
        await _server.TickAsync();

        Assert.Equal(
            new[] { "a", "run the tests", "something else entirely" },
            Turns(session).Where(t => t.Role == ChatRole.User).Select(t => t.Text));
    }

    [AvaloniaFact]
    public async Task TheFarMachinesOwnReplySettingIsWhatDecidesWhetherAnythingIsTyped()
    {
        Wire("a", "b");
        _replyEnabled = false;

        var session = await OpenAsync();
        var outcome = await session.SendAsync("hello");

        Assert.Empty(_typed);

        var last = session.History[^1];
        Assert.Equal(ChatRole.System, last.Role);
        Assert.Contains("switched off", last.Text);
        Assert.Contains("over there", last.Text);

        Assert.Equal(ChatSendOutcome.Failed, outcome);
    }

    // CB-307 addendum: the far pane is on a numbered dialog. Nothing is typed, the
    // send fails, and the note under it names the far screen and says what to
    // do — the sentence a person actually reads. (This used /permissions, which is
    // an Esc-to-cancel pane the reader now labels as an overlay (CB-400), so it is
    // no longer a screen that is not a prompt and has no title to name; the overlay
    // has its own test below.)
    [AvaloniaFact]
    public async Task ASendToAFarPaneOnADialogIsRefusedWithANoteThatSaysWhy()
    {
        _farScreen = PaneFixtures.MiniExitDialog;
        Wire("a", "b");

        var session = await OpenAsync();
        var outcome = await session.SendAsync("please carry on");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Empty(_typed);

        var last = session.History[^1];
        Assert.Equal(ChatRole.System, last.Role);
        Assert.StartsWith($"{Name}'s terminal isn't at its prompt — ", last.Text);
        Assert.EndsWith("answer that screen in the terminal and send again.", last.Text);
    }

    // CB-554 reopened: the far pane is 3 rows tall and someone is attached. Nothing is zoomed,
    // nobody is asked to resize anything, and the message goes through: the case Warren hit.
    [AvaloniaFact]
    public async Task ASendToAnAttachedShortFarPaneGoesThroughWithoutTouchingThePane()
    {
        _farScreen = ShortPaneFixtures.Rows3;
        _farProbe = new PaneProbe(
            _ => Task.FromResult<PaneGeometry?>(new PaneGeometry(55, 3, 1, false, 1)),
            _ => throw new InvalidOperationException("a short pane is never zoomed outside JudgeBlind's one corner"));
        Wire("a", "b");

        var session = await OpenAsync();
        var outcome = await session.SendAsync("please carry on");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Equal("please carry on", Assert.Single(_typed).Text);
    }

    // CB-554 reopened: the far pane was typed into blind and the message never reached its
    // transcript (history search, the transcript view). The panel says so, in words that ask
    // nobody to resize anything, and the far side logs the reason.
    [AvaloniaFact]
    public async Task AFarBlindSendThatNeverArrivesIsReportedAsNotTaken()
    {
        _farScreen = ShortPaneFixtures.Rows3;
        _farProbe = new PaneProbe(
            _ => Task.FromResult<PaneGeometry?>(new PaneGeometry(55, 3, 1, false, 1)),
            _ => Task.FromResult(false))
        {
            Receipt = new BlindSendReceipt.Seams(_ => 0, (_, _) => [], _ => Task.CompletedTask, () => DateTimeOffset.UnixEpoch),
        };
        Wire("a", "b");
        Capture();

        var session = await OpenAsync();
        var outcome = await session.SendAsync("please carry on");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Single(_typed);
        Assert.Equal(
            $"Sent, but {Name}'s terminal did not take it as a message. It may be showing something other than its prompt, "
            + "such as history search or the transcript view. Nothing more is typed there until it changes.",
            session.History[^1].Text);
        Assert.Contains(_serverLog, l => l.Contains("why=" + TypingGate.UnconfirmedWhy, StringComparison.Ordinal));
    }

    // CB-554: the one corner the zoom still owns (no record, 2 rows, other panes in the window)
    // is zoomed, read as the prompt it is, typed into and put back, attached or not. The panel
    // just sees a send that worked.
    [AvaloniaFact]
    public async Task ASendToATwoRowFarPaneInATiledWindowIsReadZoomedAndThePaneIsPutBack()
    {
        _farScreen = ShortPaneFixtures.Rows3;
        var toggles = 0;
        _farProbe = new PaneProbe(
            _ => Task.FromResult<PaneGeometry?>(new PaneGeometry(55, toggles % 2 == 1 ? 12 : 2, 1, toggles % 2 == 1, 8)),
            _ =>
            {
                toggles++;
                _farScreen = toggles % 2 == 1 ? PaneFixtures.MacPromptAfterEsc : ShortPaneFixtures.Rows3;
                return Task.FromResult(true);
            });
        Wire("a", "b");

        var session = await OpenAsync();
        var outcome = await session.SendAsync("please carry on");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Equal("please carry on", Assert.Single(_typed).Text);
        Assert.Equal(2, toggles);
    }

    // The far pane is simply a session at its input box after an Esc, which the overlay reader
    // reads as null: nothing for the overlay path to name, and typing goes ahead.
    [AvaloniaFact]
    public async Task ASendToAFarPaneThatIsNeitherAPromptNorAnOverlayIsTypedNormally()
    {
        Assert.Null(OverlayScreen.Read(PaneFixtures.McpAfterEsc2));
        _farScreen = PaneFixtures.McpAfterEsc2;
        Wire("a", "b");

        var session = await OpenAsync();
        var outcome = await session.SendAsync("please carry on");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Single(_typed);
    }

    // CB-400: the far pane is on a screen only Esc leaves. The refusal names it, in the far
    // side's own words, so the person at this panel is told which screen to deal with.
    [AvaloniaFact]
    public async Task ASendToAFarPaneOnAnOverlayIsRefusedAndTheNoteNamesIt()
    {
        _farScreen = PaneFixtures.MobileOverlay80x50;
        Wire("a", "b");

        var session = await OpenAsync();
        var outcome = await session.SendAsync("please carry on");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Empty(_typed);
        var last = session.History[^1];
        Assert.Equal(ChatRole.System, last.Role);
        Assert.Contains("Get the Claude app on your phone", last.Text);
        Assert.StartsWith($"{Name}'s terminal isn't at its prompt — ", last.Text);
    }

    // ...and the control: the same wiring on a real prompt types.
    [AvaloniaFact]
    public async Task ASendToAFarPaneAtItsPromptIsTyped()
    {
        _farScreen = PaneFixtures.MacPromptAfterEsc;
        Wire("a", "b");

        var session = await OpenAsync();

        Assert.Equal(ChatSendOutcome.Sent, await session.SendAsync("please carry on"));
        Assert.Single(_typed);
    }

    // --- CB-307 item 3: a question form on the far screen ---------------------

    // The whole round trip over the harness's real server and client: the far
    // roster says waiting, the panel asks for the form, shows it, and a click
    // presses exactly that key on the far side — nothing was typed.
    [AvaloniaFact]
    public async Task AFormOnTheFarScreenIsShownAndAnAnswerPressesItsKey()
    {
        _farScreen = PaneFixtures.MiniAskForm;
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();
        await PumpUntilAsync(() => session.Prompt is not null);

        // The screen cannot say which tab is showing, so no number is claimed.
        Assert.Null(session.Prompt!.Progress);
        Assert.StartsWith("xxxxx xx xxx xxxxx", session.Prompt.Title);

        // The link carries text now, so "Type something." is offered as the box.
        Assert.Equal("5", Assert.Single(session.Prompt.Options, o => o.FreeText).Key);

        await session.AnswerAsync(session.Prompt.Options[1]);

        Assert.Equal(new[] { "2" }, _pressed);
        Assert.Empty(_typed);
    }

    // CB-400: the far terminal is on the /mobile overlay. Over the real link the near
    // panel gets its rows and one Close button, and a click presses Escape on the far
    // side exactly once, having re-read that screen and found the same overlay there.
    [AvaloniaFact]
    public async Task AnOverlayOnTheFarScreenIsShownWithItsBodyAndCloseSendsEscapeOnce()
    {
        _farScreen = PaneFixtures.MobileOverlay80x50;
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();
        await PumpUntilAsync(() => session.Prompt is not null);

        Assert.Equal("Get the Claude app on your phone", session.Prompt!.Title);
        Assert.NotNull(session.Prompt.Body);
        Assert.Contains(session.Prompt.Body!, r => r.Contains("Scan the QR code"));
        var close = Assert.Single(session.Prompt.Options);
        Assert.Equal(("Escape", "Close"), (close.Key, close.Label));

        await session.AnswerAsync(close);

        Assert.Equal(new[] { "Escape" }, _pressed);
        Assert.Empty(_typed);
    }

    // The far screen moved on before the click (Esc by hand, or the session's own
    // next screen): the answer carries the fingerprint of what was shown, the far
    // side re-reads, and nothing is pressed. Esc at a working session would
    // interrupt the turn.
    [AvaloniaFact]
    public async Task CloseAfterTheFarOverlayWentAwayPressesNothing()
    {
        _farScreen = PaneFixtures.MobileOverlay80x50;
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();
        await PumpUntilAsync(() => session.Prompt is not null);

        _farScreen = PaneFixtures.MacPromptAfterEsc;
        await session.AnswerAsync(session.Prompt!.Options[0]);

        Assert.Empty(_pressed);
    }

    // The control: an ordinary far dialog carries no body, so the panel draws none.
    [AvaloniaFact]
    public async Task AnOrdinaryFarDialogCarriesNoBody()
    {
        _farScreen = PaneFixtures.MiniAskForm;
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();
        await PumpUntilAsync(() => session.Prompt is not null);

        Assert.Null(session.Prompt!.Body);
    }

    // A multiSelect over the real link: ticking is a digit, and the explicit
    // Submit button is Right on the far side — never a digit, never typed.
    [AvaloniaFact]
    public async Task AMultiSelectTicksWithADigitAndCommitsWithRight()
    {
        _farScreen = AskFormFixtures.MultiSelectQ2;
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();
        await PumpUntilAsync(() => session.Prompt is not null);

        Assert.Equal(new[] { "\u2610 Cheese", "\u2610 Ham", "\u2610 Olives" },
            session.Prompt!.Options.Take(3).Select(o => o.Label));
        Assert.Equal(AskFormView.CommitKey, session.Prompt.Options[^1].Key);

        await session.AnswerAsync(session.Prompt.Options[1]);
        Assert.Equal(new[] { "2" }, _pressed);

        // The terminal ticks the box, as a real one does: the form as the next
        // poll reads it is a different one (a box is ticked), so it is shown at
        // once. An unchanged form would be held back while the screen catches up.
        _farScreen = AskFormFixtures.MultiSelectTwoChecked;
        await PumpUntilAsync(() => session.Prompt is not null);
        await session.AnswerAsync(session.Prompt!.Options[^1]);

        Assert.Equal(new[] { "2", "Right" }, _pressed);
        Assert.Empty(_typed);
    }

    // The Submit tab over the real link: "Submit answers" presses its own key.
    [AvaloniaFact]
    public async Task TheReviewScreenOffersSubmitAnswersAndCancelAndPressesOnlyTheChosenOne()
    {
        _farScreen = AskFormFixtures.SubmitTab;
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();
        await PumpUntilAsync(() => session.Prompt is not null);

        Assert.True(session.Prompt!.ArmedActivation);
        Assert.Equal(new[] { "Submit answers", "Cancel" }, session.Prompt.Options.Select(o => o.Label));

        await session.AnswerAsync(session.Prompt.Options[0]);

        Assert.Equal(new[] { "1" }, _pressed);
    }

    // Production wiring, which the harness's own client hides: the link raises
    // MirrorChanged with the DEFAULT account only (a socket is not account-scoped),
    // while a session under ~/.claude-board belongs to ".claude-board". A panel
    // opened before the roster lands used to ignore that event, so it never
    // upgraded to a live view and never noticed its session was waiting — it
    // needed a second open. It must upgrade and ask on the roster landing alone.
    [AvaloniaFact]
    public async Task APanelForANonDefaultAccountUpgradesAndAsksWhenTheLinkRaisesTheDefaultAccount()
    {
        _farScreen = PaneFixtures.MiniAskForm;
        _farState = "waiting";
        Wire("a", "b");

        // A client wired as PeerSessions wires the app's: no per-account
        // subscription, and the roster event raised for the default account.
        RemoteControlSessions.ResetForTests();
        _client = new RemoteMirrorClient(Account, new RemoteMirrorClient.Seams(SendToServerAsync));
        PeerSessions.UseClientForTests(_client);
        _client.RosterUpdated += () => RemoteControlSessions.RaiseMirrorChanged(".claude");
        Assert.NotEqual(".claude", Account);

        var session = NewSession();
        session.PanelOpened();
        await _client.DiscoverAsync(Peers, new[] { Name });
        await PumpUntilAsync(() => session.Prompt is not null);

        Assert.True(session.IsMirroring, "the roster landing alone should upgrade the panel");
        Assert.NotNull(session.Prompt);
    }

    // Every account and config dir on the far machine: a form must be asked for
    // and answerable from a panel whichever config dir its session lives under
    // (~/.claude, ~/.claude-loginid, ~/.claude-board), because the link is not
    // account-scoped. The client is wired as the app wires it, raising the roster
    // event for the DEFAULT account only; the first panel is opened before the
    // roster lands, the others after, so both orders are covered per account.
    [AvaloniaFact]
    public async Task AFormIsAskedForAndAnsweredFromAPanelUnderEveryAccount()
    {
        _farScreen = PaneFixtures.MiniAskForm;
        _farState = "waiting";
        Wire("a", "b");

        RemoteControlSessions.ResetForTests();
        _client = new RemoteMirrorClient(Account, new RemoteMirrorClient.Seams(SendToServerAsync));
        PeerSessions.UseClientForTests(_client);
        _client.RosterUpdated += () => RemoteControlSessions.RaiseMirrorChanged(".claude");

        var accounts = new[] { ".claude-board", ".claude", ".claude-loginid" };
        var sessions = new List<RemoteControlChatSession>();

        for (var i = 0; i < accounts.Length; i++)
        {
            var session = new RemoteControlChatSession($"rc:{accounts[i]}:{Name}", accounts[i], Name);
            sessions.Add(session);
            session.PanelOpened();

            // Only the first is opened ahead of the roster.
            if (i == 0) await _client.DiscoverAsync(Peers, new[] { Name });
        }

        foreach (var (session, account) in sessions.Zip(accounts))
        {
            await PumpUntilAsync(() => session.Prompt is not null);
            Assert.True(session.Prompt is not null, $"no form for a panel under {account}");
        }

        // And each one answers: the key reaches the far pane.
        for (var i = 0; i < sessions.Count; i++)
        {
            await sessions[i].AnswerAsync(sessions[i].Prompt!.Options[0]);
            Assert.Equal(i + 1, _pressed.Count);
            Assert.Equal("1", _pressed[i]);
        }

        Assert.Empty(_typed);
    }

    // The screen moves on between the form being shown and the click: the far
    // side presses nothing, and the panel is shown what is there now with a note
    // saying so, which the user can answer.
    [AvaloniaFact]
    public async Task AnAnswerToAFormThatMovedOnPressesNothingAndShowsTheNewOne()
    {
        _farScreen = PaneFixtures.MiniAskForm;
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();
        await PumpUntilAsync(() => session.Prompt is not null);
        var shown = session.Prompt!;

        _farScreen = PaneFixtures.MacModelSwitchDialog;
        await session.AnswerAsync(shown.Options[1]);

        Assert.Empty(_pressed);
        Assert.NotEqual(shown.Title, session.Prompt?.Title);
        Assert.StartsWith("Opus 5.5's safeguards flagged this session.", session.Prompt!.Title);
        Assert.Contains(session.History, t => t.Text.Contains("had changed, so nothing was answered", StringComparison.Ordinal));
    }

    // The control: a far session that is not waiting is never asked, so no form
    // is fetched and nothing can be pressed.
    [AvaloniaFact]
    public async Task AFarSessionThatIsNotWaitingIsNeverAskedForAForm()
    {
        _farScreen = PaneFixtures.MiniAskForm;
        Wire("a", "b");

        var session = await OpenAsync();
        await PumpUntilAsync(() => false, attempts: 30);

        Assert.Null(session.Prompt);
        Assert.Empty(_pressed);
        Assert.DoesNotContain(MirrorProtocol.Prompt, _toServer);
    }

    private static async Task PumpUntilAsync(Func<bool> done, int attempts = 200)
    {
        for (var i = 0; i < attempts && !done(); i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    // --- CB-52: the integrity wording ------------------------------------------

    // A failed transfer says what it always said, byte for byte around the
    // reason. There used to be a second wording, for a relay stuck on a prompt;
    // the table it read was never filled once the relay went (937de9ec), so
    // this was already the only thing production could show, and CB-238 only
    // deleted the arm nobody could reach. Pinned whole so that stays true.
    [AvaloniaFact]
    public async Task AMirrorThatFailedForSomeOtherReasonStillSaysWhatItAlwaysDid()
    {
        Wire("a", "b");
        _mangle = true;

        var session = await OpenAsync(expectMirror: false);

        var last = session.History[^1];

        Assert.StartsWith($"Couldn't verify {Name}'s transcript — ", last.Text);
        Assert.EndsWith(
            ". Showing nothing rather than something altered; close and reopen the panel to try again.",
            last.Text);
        Assert.DoesNotContain("press Escape", last.Text);
    }

    // --- CB-46: upgraded, but nothing painted yet ------------------------------

    // The state the user was actually left in, and the reason his panel showed
    // nothing at all. The mirror had been agreed — the composer had already
    // switched to "type into its terminal" — but the first window had not
    // arrived, so the deltas had not started either, and OnInbound was throwing
    // his messages away on the strength of _mirroring alone. Three sources,
    // all silent, and a panel strictly worse than the messaging channel it
    // replaced.
    //
    // He sent "test"; the far session replied "Received — connectivity
    // confirmed."; it reached this machine and was discarded here.
    private async Task<RemoteControlChatSession> StalledMirrorAsync()
    {
        Wire("a", "b");
        _stallFetch = true;
        _client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(50);

        var session = NewSession();
        session.PanelOpened();

        await _client.DiscoverAsync(Peers, new[] { Name });

        Assert.True(session.IsMirroring, "the roster arrived, so the panel should have upgraded");
        Assert.DoesNotContain(Turns(session), t => t.Text == "a");

        return session;
    }

    // What the panel says while the transfer is running. It used to sit on the
    // opening "Checking whether a live view … is available" line for the whole
    // wait, which is the exact sentence that meant failure an hour earlier — the
    // user reported a working transfer as "no live view" twice on the strength
    // of it.
    [AvaloniaFact]
    public async Task ThePanelSaysItIsFetchingRatherThanStillChecking()
    {
        var session = await StalledMirrorAsync();

        Assert.Contains(session.History, t => t.Text.Contains("fetching its conversation"));
    }

    // And it does not outlive the wait: the window that ends it clears the
    // history outright, so the line goes with it rather than sitting above a
    // conversation it no longer describes.
    [AvaloniaFact]
    public async Task TheFetchingLineIsGoneOnceTheConversationArrives()
    {
        Wire("a", "b");

        var session = await OpenAsync();

        Assert.DoesNotContain(session.History, t => t.Text.Contains("fetching its conversation"));
        Assert.DoesNotContain(session.History, t => t.Text.Contains("Checking whether"));
    }

    // --- CB-43, and what became of it -------------------------------------------

    // **The capability these tested is gone, and it went deliberately with the
    // relay.** CB-43 fixed a real bug: a session running in a plain tty rather
    // than under tmux has a transcript to mirror but no input line to type
    // into, and the panel used to refuse — which made upgrading to a live view
    // strictly worse than staying on the messaging channel it had been using
    // happily. The fix was to fall back to that channel, which handed the text
    // to the far session's model as a cross-session message.
    //
    // That channel was the relay, and the relay is deleted. A direct link types
    // into the session's own input line and has nothing else to offer, so a
    // session with no pane can now be read and not written to.
    //
    // Rewritten rather than removed, because a capability that disappears
    // quietly is how a regression gets shipped. What follows asserts the new
    // behaviour *and* that the user is told plainly, which is the part that
    // keeps this from being the bug CB-43 was about.
    [AvaloniaFact]
    public async Task ASessionWithNoPaneIsRefusedAndToldWhy()
    {
        _canType = false;

        Wire("a", "b");
        var session = await OpenAsync();
        var before = session.History.Count;

        var outcome = await session.SendAsync("are you there?");

        var added = session.History.Skip(before).ToList();

        // The typed message stays on screen with the explanation under it. A
        // message that vanishes silently is the failure this panel has spent
        // six tickets learning not to produce.
        Assert.Contains(added, t => t.Role == ChatRole.User && t.Text == "are you there?");
        // Says "a terminal Buddy can type into" rather than naming tmux: since
        // CB-79 that is five different mechanisms, and the far machine's own
        // reason never crosses the wire — a code is all that does.
        Assert.Contains(added, t => t.Role == ChatRole.System
            && t.Text.Contains(TerminalTyping.CantTypePhrase, StringComparison.Ordinal));

        Assert.Equal(ChatSendOutcome.Failed, outcome);
    }

    [AvaloniaFact]
    public async Task TheRefusalNamesTheSessionRatherThanBlamingTheNetwork()
    {
        // The fix is on the other machine, and this is the only place that will
        // ever say so.
        _canType = false;

        Wire("a", "b");
        var session = await OpenAsync();
        await session.SendAsync("hello?");

        Assert.Contains(
            session.History,
            t => t.Role == ChatRole.System && t.Text.Contains(Name));
    }

    // --- CB-105: delivering to a session with no pane at all -------------------

    // The mirrored transcript is what actually settles the pending turn — same
    // as a typed send — so this only asserts the note that appears while it is
    // still waiting for that echo, plus the fact that a delivery was actually
    // attempted rather than typed.
    [AvaloniaFact]
    public async Task SendingWithNoPaneButASocketHandsItOverAndSaysSo()
    {
        _canType = false;
        _canDeliver = true;
        _deliverAgentStatus = "working";

        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.SendAsync("still there?");

        Assert.Equal("still there?", Assert.Single(_delivered).Text);
        Assert.Empty(_typed);

        Assert.Contains(session.History,
            t => t.Role == ChatRole.System && t.Text.Contains("Handed to") && t.Text.Contains("mid-turn"));

        // The typed message stays on screen, still pending — nothing here
        // settles it early. Once the far transcript's own next turn produces
        // the row, Echoes settles it exactly as it already does for a typed
        // send.
        Assert.Contains(session.History, t => t.Role == ChatRole.User && t.Text == "still there?");

        // CB-35: a hand-off with no wire error is Sent, the same as a typed
        // send — the socket took the bytes, which is as much as either path
        // ever knows at send time.
        Assert.Equal(ChatSendOutcome.Sent, outcome);
    }

    // The mirrored transcript settling the pending turn once the far session's
    // own next turn writes the row — the same mechanism a typed send already
    // relies on, exercised here for the messaging path.
    //
    // **This has to use the real wrapped row, not the bare text, or it proves
    // nothing.** A message delivered over CB-105's socket lands in the far
    // session's own transcript exactly the way one delivered over the old
    // relay fallback did — as a "user" row whose content is the whole
    // `<cross-session-message …>` tag SessionMessageFrame.Wrap builds, not
    // the plain text — so Echoes has to go through
    // BridgeProtocol.ParseInboundMessages to find it, not match on equality.
    // The first version of this test appended a bare UserRow("still there?")
    // and passed on the trivial exact-match branch of Echoes without ever
    // reaching the tag-parsing arm — precisely the mistake commit 904aa87
    // fixed for the relay-fallback case this one mirrors, and precisely why
    // both UserRowEncoded (properly JSON-escaped; the tag contains quotes)
    // and the assertion that the settled text still carries the tag are
    // here rather than a plain string match.
    [AvaloniaFact]
    public async Task ADeliveredMessageIsSettledByTheEchoOfItsOwnWrappedRow()
    {
        _canType = false;
        _canDeliver = true;

        Wire("a", "b");
        var session = await OpenAsync();

        var updated = 0;
        session.TurnUpdated += _ => updated++;

        await session.SendAsync("still there?");

        Append(UserRowEncoded("echo", SessionMessageFrame.Wrap(
            SessionMessenger.FromName("the-other-machine"), "still there?")));

        await _server.TickAsync();

        Assert.Equal(1, updated);

        // Once, not twice: the wrapped echo adopted the bubble already on
        // screen rather than the typed turn being left pending forever, or a
        // second bubble appearing beside it.
        var settled = Assert.Single(Turns(session), t => t.Role == ChatRole.User && t.Text.Contains("still there?"));

        // And it genuinely arrived rather than being skipped — the settled
        // bubble carries the transcript's own wording, the wrapped tag and
        // all, which cannot be true unless the row was actually parsed
        // rather than matched by coincidence.
        Assert.Contains("cross-session-message", settled.Text);
    }

    [AvaloniaFact]
    public async Task ASessionTheRegistryNoLongerKnowsAboutSaysTheJobMayHaveStopped()
    {
        _canType = false;
        _canDeliver = true;
        _deliverResult = DeliveryResult.NoRegistryEntry;

        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.SendAsync("hello?");

        Assert.Contains(session.History,
            t => t.Role == ChatRole.System && t.Text.Contains("the job may have stopped"));

        Assert.Equal(ChatSendOutcome.Failed, outcome);
    }

    [AvaloniaFact]
    public async Task ASocketThatRefusesTheDeliverySaysNothingWasSent()
    {
        _canType = false;
        _canDeliver = true;
        _deliverResult = DeliveryResult.SocketRefused;

        Wire("a", "b");
        var session = await OpenAsync();

        var outcome = await session.SendAsync("hello?");

        Assert.Contains(session.History,
            t => t.Role == ChatRole.System && t.Text.Contains("nothing was sent"));

        Assert.Equal(ChatSendOutcome.Failed, outcome);
    }

    // --- keeping up ---------------------------------------------------------------

    [AvaloniaFact]
    public async Task WhatTheFarSessionDoesNextArrivesWithoutBeingAskedFor()
    {
        Wire("a", "b");

        var session = await OpenAsync();
        var before = Turns(session).Count;

        Append(AssistantRow("new", "and then it deployed"));
        await _server.TickAsync();

        var said = Turns(session);

        Assert.Equal(before + 1, said.Count);
        Assert.Equal("and then it deployed", said[^1].Text);
    }

    // --- refusing what did not survive ------------------------------------------

    // The guarantee, at the panel. A mangled transfer produces an error and an
    // empty conversation — never a partial window, and never a quiet fallback to
    // the model-written version, which would substitute a summary at the exact
    // moment integrity failed.
    [AvaloniaFact]
    public async Task AMirrorThatFailsItsIntegrityCheckShowsNothingRatherThanSomethingElse()
    {
        Wire("what did the build say?", "it passed on both runners");
        _mangle = true;

        var session = await OpenAsync(expectMirror: false);

        var last = session.History[^1];

        Assert.Equal(ChatRole.System, last.Role);
        Assert.Contains("Couldn't verify", last.Text);
        Assert.Contains("rather than something altered", last.Text);

        // Nothing from the far transcript reached the screen.
        Assert.DoesNotContain(session.History, t => t.Text.Contains("it passed on both runners"));
        Assert.DoesNotContain(session.History, t => t.Text.Contains("what did the build say?"));
    }

    // --- a pane with no transcript yet (CB-357) ----------------------------------

    [AvaloniaFact]
    public async Task AnEmptyPeerPanelOpensWithTheNoMessagesNoteAndATypeableComposer()
    {
        WireNoTranscript();

        var session = await OpenAsync();

        Assert.True(session.IsMirroring);
        Assert.Null(session.WaitingSince);
        Assert.Contains("terminal", session.ComposerHint);
        Assert.Contains(Name, session.ComposerHint);

        var only = Assert.Single(session.History);
        Assert.Equal(ChatRole.System, only.Role);
        Assert.Equal(RemoteControlChatSession.LiveViewBannerFor(true, false, Name, empty: true), only.Text);
        Assert.DoesNotContain(session.History, t => t.Text.Contains("Couldn't verify"));

        // The state the empty-panel screenshot waits for before it captures.
        Assert.DoesNotContain(session.History, t => t.Text.Contains("Checking whether"));
    }

    [AvaloniaFact]
    public async Task TheTurnsAppearUnderTheNoteOnceTheTranscriptIsWritten()
    {
        WireNoTranscript();
        var session = await OpenAsync();

        File.WriteAllText(_path, UserRow("u1", "first words") + "\n" + AssistantRow("a1", "first reply") + "\n");
        await _server.TickAsync();
        await PumpUntilAsync(() => Turns(session).Count == 2);

        var said = Turns(session);
        Assert.Equal(2, said.Count);
        Assert.Equal("first words", said[0].Text);
        Assert.Equal("first reply", said[1].Text);
        Assert.DoesNotContain(session.History, t => t.Text.Contains("Couldn't verify"));
    }

    [AvaloniaFact]
    public async Task ANoPaneNoTranscriptEntryStillShowsTheNoLiveViewLine()
    {
        _canType = false;
        WireNoTranscript();

        var session = await OpenAsync(expectMirror: false);

        Assert.False(session.IsMirroring);
        Assert.Equal(RemoteControlChatSession.NoLiveViewNote(Name), session.History[^1].Text);
    }

    // --- no live view --------------------------------------------------------------

    // A peer the far Buddy cannot show says so once, in so many words. It used
    // to promise a messaging channel whose replies "may summarise"; that
    // channel was the relay, gone since 937de9ec (CB-238).
    [AvaloniaFact]
    public async Task WithoutABuddyOverThereThePanelSaysWhyItIsNotALiveView()
    {
        WireClientOnly();

        var session = NewSession();
        session.PanelOpened();

        await _client.DiscoverAsync(
            Array.Empty<string>(), new[] { Name });

        Assert.False(session.IsMirroring);

        var last = session.History[^1];

        Assert.Equal(RemoteControlChatSession.NoLiveViewNote(Name), last.Text);
        Assert.StartsWith("Can't message", session.ComposerHint);
    }

    // CB-380: the far Buddy has answered that it cannot show this session and the
    // panel has said so. The placeholder used to go on inviting a message that the
    // send then refused; it says so too once the answer is in, and the panel is
    // told to redraw it because the answer usually lands after the panel is open.
    [AvaloniaFact]
    public async Task ASettledNoLiveViewNoLongerInvitesASendThatFails()
    {
        WireClientOnly();

        var session = NewSession();
        session.PanelOpened();

        // Still being asked: the answer may be yes, so the neutral wording stands.
        Assert.StartsWith("Message", session.ComposerHint);

        var raised = 0;
        session.ComposerHintChanged += () => raised++;

        await _client.DiscoverAsync(Array.Empty<string>(), new[] { Name });
        Assert.Equal(RemoteControlChatSession.NoLiveViewNote(Name), session.History[^1].Text);

        Assert.Equal(1, raised);
        Assert.StartsWith("Can't message", session.ComposerHint);
        Assert.Equal($"Can't message {Name} from this machine", session.ComposerHint);

        // ...and what it says is true: the send is refused.
        OrbweaverSettings.PeerLinkEnabled = true;
        Assert.Equal(ChatSendOutcome.Failed, await session.SendAsync("are you there?"));
        Assert.Contains(session.History, t => t.Text == RemoteControlChatSession.NoWayToSendNote(Name));
    }

    // Seen where a person sees it: a panel opened before the answer lands redraws
    // its placeholder when the answer is no.
    [AvaloniaFact]
    public async Task AnOpenPanelRedrawsItsPlaceholderWhenTheFarBuddyAnswersNoLiveView()
    {
        WireClientOnly();

        var session = NewSession();
        session.PanelOpened();
        ChatPanel.OpenFor(new OrbWindow(session.SessionId), session);
        var input = ChatPanelTestAccess.Instance!.FindControl<TextBox>("Input")!;
        Assert.StartsWith("Message", input.Watermark);

        await _client.DiscoverAsync(Array.Empty<string>(), new[] { Name });

        Assert.StartsWith("Can't message", input.Watermark);

        ChatPanel.HideFor(session.SessionId);
    }

    // The answer can change: a roster arriving after the panel gave up upgrades it,
    // and the placeholder follows to the live-view wording.
    [AvaloniaFact]
    public async Task ARosterArrivingAfterNoLiveViewReplacesTheCantMessagePlaceholder()
    {
        _canType = true;
        WireClientOnly();

        var session = NewSession();
        session.PanelOpened();
        await _client.DiscoverAsync(Array.Empty<string>(), new[] { Name });
        Assert.StartsWith("Can't message", session.ComposerHint);

        // The far Buddy now has the session.
        Wire("a", "b");
        await _client.DiscoverAsync(Peers, new[] { Name });

        Assert.True(session.IsMirroring);
        Assert.StartsWith("Type into", session.ComposerHint);
    }

    // The sequence a user actually hit, and the one that must be asserted rather
    // than reasoned about: the panel is OPEN and already showing "no live view",
    // and the roster arrives afterwards.
    //
    // The claim being pinned is that the stale line does not survive. It is a
    // statement about the *other machine* — "isn't running Remote Control" —
    // so a reader has no way to tell it has gone out of date, and leaving it
    // above a working live view would be its own bug. What removes it is the
    // Window delivery that follows the upgrade, which rebuilds the history from
    // the far transcript; this test exists so that stays true rather than being
    // an inference about code that could change.
    [AvaloniaFact]
    public async Task ARosterArrivingAfterThePanelGaveUpReplacesTheNoLiveViewLine()
    {
        WireClientOnly();

        var session = NewSession();
        session.PanelOpened();

        // No Buddy over there yet: the name settles as unavailable and says so.
        await _client.DiscoverAsync(
            Array.Empty<string>(), new[] { Name });

        Assert.False(session.IsMirroring);
        Assert.Contains(session.History, t => t.Text.Contains("No live view"));

        // Now the far Buddy shows up and can answer for the session. Wired by
        // hand rather than through WireRows, which would build a second client
        // and throw away the state this test is about.
        _path = Path.Combine(_dir, "session.jsonl");
        File.WriteAllText(_path, UserRow("u1", "what did the build say?") + "\n"
                               + AssistantRow("a1", "it passed on both runners") + "\n");

        var sessionId = Guid.NewGuid().ToString();
        _agents.Add(new AgentRoster.Entry(Name, sessionId, 4242));
        _sessions.Add((sessionId, new SessionStatus
        {
            Title = Name,
            Cwd = _dir,
            Source = SessionSource.ClaudeCode,
            TranscriptPath = _path,
            TmuxPane = "%1",
            SessionPid = 4242
        }));

        await _client.DiscoverAsync(Peers, new[] { Name });

        Assert.True(session.IsMirroring, "the panel should upgrade when the roster finally arrives");

        // The stale line is gone, not merely outvoted by a newer one.
        Assert.DoesNotContain(session.History, t => t.Text.Contains("No live view"));
        Assert.Contains(session.History, t => t.Text.Contains("Live view"));

        // And the far session's real conversation is what is on screen.
        Assert.Equal(
            new[] { "what did the build say?", "it passed on both runners" },
            Turns(session).Select(t => t.Text));
    }

    [AvaloniaFact]
    public async Task ThePanelOnlySaysItOnce()
    {
        WireClientOnly();

        var session = NewSession();
        session.PanelOpened();

        // Nobody to ask, twice. Over the relay this was a peer list with the
        // session but no Buddy on it; a link says the same thing by being
        // connected to no machines.
        var peers = Array.Empty<string>();

        await _client.DiscoverAsync(peers, new[] { Name });
        await _client.DiscoverAsync(peers, new[] { Name });

        Assert.Single(session.History.Where(t => t.Text.Contains("No live view")));
    }

    // --- the rest of what a panel can be told --------------------------------------

    // Every arm of the error switch, because each is a different thing to do
    // about it and a generic "couldn't send" would tell nobody which.
    [AvaloniaFact]
    public async Task ASessionTheFarBuddyHasForgottenSaysSo()
    {
        Wire("a", "b");
        var session = await OpenAsync();

        _agents.Clear();
        _sessions.Clear();

        var outcome = await session.SendAsync("hello");

        Assert.Contains("no longer has a session", session.History[^1].Text);
        Assert.Equal(ChatSendOutcome.Failed, outcome);
    }

    [AvaloniaFact]
    public async Task AMessageThatDidNotSurviveTheTripIsNotTypedAndSaysSo()
    {
        Wire("a", "b");
        var session = await OpenAsync();

        // A courier that alters the message on its way to the terminal. Refused
        // rather than typed in a form the person did not write.
        _mangleInput = true;

        var outcome = await session.SendAsync("hello");

        Assert.Empty(_typed);
        Assert.Contains("didn't survive the trip", session.History[^1].Text);
        Assert.Equal(ChatSendOutcome.Failed, outcome);
    }

    // Cancel is a no-op in both modes and must stay a quiet one: a Cancel that
    // looked like it worked and did nothing would be worse than none.
    [AvaloniaFact]
    public async Task CancellingDoesNothingAndSaysNothing()
    {
        Wire("a", "b");
        var session = await OpenAsync();
        var before = session.History.Count;

        session.Cancel();

        Assert.Equal(before, session.History.Count);
    }

    // Closing keeps the conversation and drops only the subscription, so a panel
    // reopened later still has what it had.
    [AvaloniaFact]
    public async Task ClosingThePanelKeepsTheConversationAndDropsTheSubscription()
    {
        Wire("a", "b");
        var session = await OpenAsync();

        var before = session.History.Count;
        session.PanelClosed();

        Assert.Equal(before, session.History.Count);
        Assert.False(_server.Busy);

        session.PanelOpened();
        Assert.True(_server.Busy);
    }

    [AvaloniaFact]
    public void ClosingAPanelThatNeverBecameALiveViewIsHarmless()
    {
        var session = NewSession();
        var before = session.History.Count;

        session.PanelClosed();

        Assert.Equal(before, session.History.Count);
    }

    // Disposing is not part of the app's normal path — these sessions outlive
    // every panel that shows them — but it exists, and it must not throw or take
    // the conversation with it.
    [AvaloniaFact]
    public async Task DisposingUnsubscribesWithoutLosingTheConversation()
    {
        Wire("a", "b");
        var session = await OpenAsync();
        var before = session.History.Count;

        session.Dispose();
        session.Dispose();

        Assert.Equal(before, session.History.Count);
    }

    // Raised once per change, not per set, so a poll that re-asserts the same
    // state does not redraw anything.
    [AvaloniaFact]
    public void StateOnlyChangesWhenItChanges()
    {
        var session = NewSession();
        var changes = 0;
        session.StateChanged += _ => changes++;

        session.SetState(RemoteChatState.Connected);
        Assert.Equal(0, changes);

        session.SetState(RemoteChatState.Error);
        session.SetState(RemoteChatState.Error);

        Assert.Equal(1, changes);
        Assert.Equal(RemoteChatState.Error, session.State);
    }

    // A page that parsed to nothing but moved the offset is not the end — the
    // window can be entirely tool results — so paging must not stop at the first
    // quiet stretch.
    [AvaloniaFact]
    public async Task PagingPastAQuietStretchKeepsGoing()
    {
        var rows = new List<string>();
        var bytes = 0;

        for (var i = 0; bytes < MirrorProtocol.InitialBytes + 200_000; i++)
        {
            var row = i % 8 == 0 ? UserRow($"u{i}", $"said {i}") : Snapshot(i);

            rows.Add(row);
            bytes += row.Length + 1;
        }

        WireRows(rows);

        var session = await OpenAsync();
        var backlog = (IRemoteChatBacklog)session;

        var pages = 0;
        while (backlog.HasMore && pages < 20)
        {
            await backlog.LoadOlderAsync(CancellationToken.None);
            pages++;
        }

        Assert.False(backlog.HasMore);
    }

    private static string Snapshot(int i) =>
        "{\"type\":\"file-history-snapshot\",\"uuid\":\"h" + i + "\",\"blob\":\""
        + new string('x', 400) + "\"}";

    // --- CB-306: the fetch wait must not touch the UI off its thread ------------------

    private static async Task<bool> PumpUntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        return done();
    }

    private bool WatchSent()
    {
        lock (_toServer) return _toServer.Contains(MirrorProtocol.Watch);
    }

    // The crash.log 2026-11-02 stack: Delivered arrives on a pool thread, the
    // session ended the wait inline, WaitChanged reached ChatPanel.HideWait and
    // FetchWaitBox.IsVisible threw. The throw escaped OpenOnceAsync, so the
    // window was never painted and the watch never renewed: "fetching" forever.
    [AvaloniaFact]
    public async Task ADeliveryFromAPoolThreadPaintsAndHidesTheWaitAndWatches()
    {
        _relayOffThread = true;
        Wire("what did the build say?", "it passed");

        var session = NewSession();
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        var box = ChatPanelTestAccess.Instance!.FindControl<Border>("FetchWaitBox")!;

        await _client.DiscoverAsync(Peers, new[] { Name });

        var painted = await PumpUntilAsync(() => session.History.Any(t => t.Text.Contains("Live view")));

        Assert.True(painted, "the window should have been painted");
        Assert.Contains(Turns(session), t => t.Text == "it passed");
        Assert.False(box.IsVisible, "the fetching indicator should be gone");
        Assert.Null(session.WaitingSince);
        Assert.True(await PumpUntilAsync(WatchSent), "the watch should have been sent after the window");
    }

    // Same shape, ending the other way: a transfer that fails its integrity
    // check, reported from a pool thread.
    [AvaloniaFact]
    public async Task AFailureFromAPoolThreadSaysSoAndHidesTheWait()
    {
        _relayOffThread = true;
        _mangle = true;
        Wire("a", "b");

        var session = NewSession();
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        var box = ChatPanelTestAccess.Instance!.FindControl<Border>("FetchWaitBox")!;

        await _client.DiscoverAsync(Peers, new[] { Name });

        var said = await PumpUntilAsync(() => session.History.Any(t => t.Text.Contains("Couldn't verify")));

        Assert.True(said, "the failure should have been put in the panel");
        Assert.False(box.IsVisible);
        Assert.Null(session.WaitingSince);
    }

    // An open that throws used to vanish: the task was dropped on the floor.
    [AvaloniaFact]
    public async Task AnOpenThatThrowsIsLogged()
    {
        Wire("a", "b");
        _client.Delivered += _ => throw new InvalidOperationException("boom");

        var logged = new List<(string What, string Detail)>();
        var session = NewSession();
        session.Log = (what, detail) => { lock (logged) logged.Add((what, detail)); };

        session.PanelOpened();
        await _client.DiscoverAsync(Peers, new[] { Name });

        Assert.True(await PumpUntilAsync(() => { lock (logged) return logged.Count > 0; }));

        lock (logged)
        {
            var line = Assert.Single(logged);
            Assert.Equal("open-threw", line.What);
            Assert.Contains($"n={Name}", line.Detail);
            Assert.Contains("InvalidOperationException", line.Detail);
            Assert.Contains("boom", line.Detail);
        }
    }

    // The send failures this logging exists for: no answer came back at all, so
    // there is no error code from the far side, and the line says unsupported
    // rather than nothing.
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASendThatGetsNoAnswerIsLoggedWithAFallbackCode(bool stall)
    {
        Wire("a", "b");
        Capture();
        await OpenAsync();
        _stallInput = stall;
        _unreachableInput = !stall;
        _client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(50);

        var outcome = await _client.SendInputDetailedAsync(Name, Secret);

        // CB-406: a stalled far side may have typed it, so no-reply; a frame
        // that never left cannot have been, so still a failure.
        var code = stall ? MirrorProtocol.ErrNoReply : MirrorProtocol.ErrUnsupported;
        Assert.Equal(code, outcome.Error);
        Assert.Contains($"input n={Name} -> err code={code}", _clientLog);
        AssertNoSecretLogged();
    }

    // CB-406, measured in CB-403's proof C: an INPUT the far side typed came
    // back as a failure after the timeout. Now the panel says it may have been
    // delivered, keeps the send (the box clears, the bubble stays), and does
    // not call it a refusal.
    [AvaloniaFact]
    public async Task ASendThatTimesOutSaysItMayHaveBeenDeliveredRatherThanFailed()
    {
        Wire("a", "b");
        var session = await OpenAsync();
        _stallInput = true;
        _client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(50);

        var outcome = await session.SendAsync("hello there");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Contains(RemoteControlChatSession.NoReplyNote(Name), NotesOf(session));
        Assert.DoesNotContain("Couldn't type", NotesOf(session));
    }

    // And a slash line that got no answer: the same note, not a refusal.
    [AvaloniaFact]
    public async Task ASlashLineThatTimesOutSaysItMayHaveBeenDelivered()
    {
        Wire("a", "b");
        var session = await OpenAsync();
        var turn = new ChatTurn { Role = ChatRole.User, Text = "/color green", IsComplete = true };

        var outcome = session.ApplySlashOutcome(turn, "/color green",
            new RemoteMirrorClient.InputOutcome(MirrorProtocol.ErrNoReply, null, null));

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Contains(RemoteControlChatSession.NoReplyNote(Name), NotesOf(session));
    }

    // An OK where a window should be: no payload and no reason either.
    [AvaloniaFact]
    public async Task AnOkWithNoWindowFailsTheOpenWithTheGenericReason()
    {
        _bareOkForFetch = true;
        Wire("a", "b");
        Capture();
        var failures = new List<string>();
        _client.Failed += (_, why) => failures.Add(why);

        await _client.DiscoverAsync(Peers, new[] { Name });
        Assert.False(await _client.OpenAsync(Name));

        Assert.Equal("the other machine didn't answer", Assert.Single(failures));
        Assert.Contains($"open n={Name} failed why=the other machine didn't answer", _clientLog);
    }

    // Nobody listening is an ordinary state (a client outlives its panels), and
    // must neither throw nor stop the line being written.
    [AvaloniaFact]
    public async Task AFailureWithNobodyListeningIsLoggedAndDoesNotThrow()
    {
        _bareOkForFetch = true;
        Wire("a", "b");
        Capture();

        await _client.DiscoverAsync(Peers, new[] { Name });
        Assert.False(await _client.OpenAsync(Name));

        Assert.Contains($"open n={Name} failed why=the other machine didn't answer", _clientLog);
    }

    [AvaloniaFact]
    public async Task ADeliveryWithNobodyListeningIsLoggedAndDoesNotThrow()
    {
        Wire("a", "b");
        Capture();

        await _client.DiscoverAsync(Peers, new[] { Name });
        Assert.True(await _client.OpenAsync(Name));

        Assert.Contains($"delivered n={Name} mode=window turns=2", _clientLog);
        Assert.Contains($"open n={Name} ok", _clientLog);
    }

    // The reopen path is fire-and-forget too: a panel closed and shown again
    // re-fetches, and a fault there used to vanish exactly as the first did.
    [AvaloniaFact]
    public async Task AReopenThatThrowsIsLoggedToo()
    {
        Wire("a", "b");
        _client.Delivered += _ => throw new InvalidOperationException("boom again");

        var logged = new List<string>();
        var session = NewSession();
        session.Log = (what, detail) => { lock (logged) logged.Add(what); };

        session.PanelOpened();
        await _client.DiscoverAsync(Peers, new[] { Name });
        Assert.True(await PumpUntilAsync(() => { lock (logged) return logged.Count == 1; }));

        // Close, then show again: the feed is gone, so this is a fresh open.
        session.PanelClosed();
        await Task.Delay(50);
        session.PanelOpened();

        Assert.True(await PumpUntilAsync(() => { lock (logged) return logged.Count == 2; }));
        lock (logged) Assert.All(logged, w => Assert.Equal("open-threw", w));
    }

    // The default sink is the real log, which is a no-op without a path.
    [AvaloniaFact]
    public void TheDefaultLogSinkIsCallable() => NewSession().Log("open-threw", "n=x");

    // --- CB-306: chat outcomes are logged on both sides, by name and never by text ----

    private const string Secret = "my password is hunter2";

    private readonly List<string> _serverLog = new();
    private readonly List<string> _clientLog = new();

    private void Capture()
    {
        _server.InputLog = (what, detail) => { lock (_serverLog) _serverLog.Add($"{what} {detail}"); };
        _client.Log = (what, detail) => { lock (_clientLog) _clientLog.Add($"{what} {detail}"); };
    }

    private void AssertNoSecretLogged()
    {
        lock (_serverLog) Assert.DoesNotContain(_serverLog, l => l.Contains("hunter2"));
        lock (_clientLog) Assert.DoesNotContain(_clientLog, l => l.Contains("hunter2"));
    }

    [AvaloniaFact]
    public async Task AnOpenAndATypedSendAreLoggedOnBothSides()
    {
        Wire("a", "b");
        Capture();
        var session = await OpenAsync();

        Assert.Null((await _client.SendInputDetailedAsync(Name, Secret)).Error);

        Assert.Contains($"open n={Name} ok", _clientLog);
        Assert.Contains($"delivered n={Name} mode=window turns=2", _clientLog);
        Assert.Contains($"input n={Name} -> ok via=typed", _clientLog);
        Assert.Contains($"input n={Name} -> ok via=typed", _serverLog);
        AssertNoSecretLogged();
        Assert.NotNull(session);
    }

    [AvaloniaFact]
    public async Task ADeltaIsLoggedWithItsMode()
    {
        Wire("a", "b");
        Capture();
        await OpenAsync();

        Append(AssistantRow("a2", "and then"));
        await _server.TickAsync();

        Assert.Contains($"delivered n={Name} mode=delta turns=1", _clientLog);
    }

    [AvaloniaFact]
    public async Task ARefusedTerminalIsLoggedAsATypeFailure()
    {
        _typeResult = false;
        Wire("a", "b");
        Capture();
        await OpenAsync();

        var outcome = await _client.SendInputDetailedAsync(Name, Secret);

        Assert.Equal(MirrorProtocol.ErrTypeFailed, outcome.Error);
        Assert.Contains($"input n={Name} -> err code={MirrorProtocol.ErrTypeFailed}", _serverLog);
        Assert.Contains($"input n={Name} -> err code={MirrorProtocol.ErrTypeFailed}", _clientLog);
        AssertNoSecretLogged();
    }

    [AvaloniaTheory]
    [InlineData("Accepted", false, "ok via=msg")]
    [InlineData("NoRegistryEntry", false, "err code=not-registered")]
    [InlineData("SocketRefused", false, "err code=deliver-failed")]
    [InlineData("Accepted", true, "err code=deliver-failed")]
    public async Task AMessagingDeliveryIsLoggedByHowItEnded(string result, bool throws, string expected)
    {
        _canType = false;
        _canDeliver = true;
        _deliverResult = Enum.Parse<DeliveryResult>(result);
        _deliverThrows = throws;
        Wire("a", "b");
        Capture();
        await OpenAsync();

        await _client.SendInputDetailedAsync(Name, Secret);

        Assert.Contains($"input n={Name} -> {expected}", _serverLog);
        Assert.Contains($"input n={Name} -> {expected}", _clientLog);
        AssertNoSecretLogged();
    }

    [AvaloniaFact]
    public async Task ASendWithNowhereToGoIsLoggedAsNoPane()
    {
        _canType = false;
        Wire("a", "b");
        Capture();
        await OpenAsync();

        await _client.SendInputDetailedAsync(Name, Secret);

        Assert.Contains($"input n={Name} -> err code={MirrorProtocol.ErrNoPane}", _serverLog);
    }

    [AvaloniaFact]
    public async Task ASendWithRepliesSwitchedOffIsLogged()
    {
        Wire("a", "b");
        Capture();
        await OpenAsync();
        _replyEnabled = false;

        await _client.SendInputDetailedAsync(Name, Secret);

        Assert.Contains($"input n={Name} -> err code={MirrorProtocol.ErrReplyOff}", _serverLog);
    }

    [AvaloniaFact]
    public async Task ASendForASessionTheFarSideNoLongerHasIsLogged()
    {
        Wire("a", "b");
        Capture();
        await OpenAsync();
        _sessions.Clear();
        _agents.Clear();

        await _client.SendInputDetailedAsync(Name, Secret);

        Assert.Contains($"input n={Name} -> err code={MirrorProtocol.ErrNoSession}", _serverLog);
    }

    [AvaloniaFact]
    public async Task ASendTheNearSideCannotRouteIsLoggedThereOnly()
    {
        Wire("a", "b");
        Capture();
        await OpenAsync();

        var outcome = await _client.SendInputDetailedAsync("nobody-home", Secret);

        Assert.Equal(MirrorProtocol.ErrNoSession, outcome.Error);
        Assert.Contains($"input n=nobody-home -> err code={MirrorProtocol.ErrNoSession}", _clientLog);
        Assert.Empty(_serverLog);
    }

    [AvaloniaFact]
    public async Task AnInputThatFailedItsHashIsLoggedWithoutAName()
    {
        _mangleInput = true;
        Wire("a", "b");
        Capture();
        await OpenAsync();

        await _client.SendInputDetailedAsync(Name, Secret);

        Assert.Contains($"input n=? -> err code={MirrorProtocol.ErrBadHash}", _serverLog);
        AssertNoSecretLogged();
    }

    [AvaloniaFact]
    public async Task AnInputWithNoNameIsLoggedWithoutOne()
    {
        Wire("a", "b");
        Capture();

        var frame = MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(
            MirrorProtocol.Input, "id1", new Dictionary<string, string>(), Encoding.UTF8.GetBytes(Secret)))!;
        await _server.HandleAsync(NearRelay, frame);

        Assert.Contains($"input n=? -> err code={MirrorProtocol.ErrNoSession}", _serverLog);
        AssertNoSecretLogged();
    }

    [AvaloniaTheory]
    [InlineData(true, "ok via=typed")]
    [InlineData(false, "ok via=refused")]
    public async Task ASlashLineIsLoggedByHowItRan(bool canType, string expected)
    {
        _canType = canType;
        Wire("a", "b");
        Capture();
        await OpenAsync();

        await _client.SendInputDetailedAsync(Name, "/color " + Secret, slash: true);
        await _server.SlashInFlight;

        Assert.Contains($"input n={Name} -> {expected}", _serverLog);
        Assert.Contains($"input n={Name} -> {expected}", _clientLog);
        AssertNoSecretLogged();
    }

    [AvaloniaFact]
    public async Task AControlSlashIsLoggedAsControl()
    {
        _wireSlash = true;
        _slashCatalogue = new[] { new SlashCommand("/color", "", SlashRouteKind.Control) };
        Wire("a", "b");
        Capture();
        await OpenAsync();

        await _client.SendInputDetailedAsync(Name, "/color green", slash: true);
        await _server.SlashInFlight;

        Assert.Contains($"input n={Name} -> ok via={MirrorProtocol.ViaControl}", _serverLog);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOpenThatFailsIsLoggedWithWhy(bool mangle)
    {
        _stallFetch = !mangle;
        _mangle = mangle;
        Wire("a", "b");
        Capture();
        _client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(50);

        var session = NewSession();
        session.PanelOpened();
        await _client.DiscoverAsync(Peers, new[] { Name });

        Assert.True(await PumpUntilAsync(() => { lock (_clientLog) return _clientLog.Any(l => l.StartsWith($"open n={Name} failed why=")); }));
        Assert.DoesNotContain(_clientLog, l => l == $"open n={Name} ok");
    }

    // --- through the panel itself ----------------------------------------------------

    // The panel is a singleton that outlives every session it shows, so what it
    // says about *where a message goes* has to follow the session it is bound
    // to — and follow it when that session changes underneath.
    [AvaloniaFact]
    public async Task ThePanelsInputBoxFollowsThePanelItHasBecome()
    {
        Wire("a", "b");

        var session = NewSession();
        var orb = new OrbWindow(Guid.NewGuid().ToString());

        // Bound while it is still a messaging channel.
        ChatPanel.OpenFor(orb, session);

        var input = ChatPanelTestAccess.Instance!.FindControl<TextBox>("Input")!;
        Assert.Contains("Message", input.Watermark!);

        // ...and upgraded underneath it. Read once at bind, the box would go on
        // describing the panel it used to be.
        await _client.DiscoverAsync(Peers, new[] { Name });
        Dispatcher.UIThread.RunJobs();

        Assert.Contains("terminal", input.Watermark!);

        ChatPanel.HideFor(session.SessionId);
    }

    // Binding away from a live view has to stop the far side serving it: a relay
    // kept awake by a panel nobody is looking at is somebody's quota. Rebinding
    // to it starts again.
    [AvaloniaFact]
    public async Task BindingAwayFromALiveViewStopsItAndComingBackResumesIt()
    {
        Wire("a", "b");

        var session = await OpenAsync();
        var orb = new OrbWindow(Guid.NewGuid().ToString());

        ChatPanel.OpenFor(orb, session);
        Assert.True(_server.Busy);

        // A different session takes the panel, which unbinds the first.
        var other = new FakeChatSession { SessionId = "other-" + Guid.NewGuid(), DisplayName = "Other" };
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), other);

        Assert.False(_server.Busy);

        ChatPanel.OpenFor(orb, session);
        Assert.True(_server.Busy);

        ChatPanel.HideFor(session.SessionId);
        ChatPanel.HideFor(other.SessionId);
    }

    // --- the frame door ------------------------------------------------------------

    // --- wiring ----------------------------------------------------------------------

    // --- a live view whose relay has gone -----------------------------------

    // Typing into a live view goes through the link's mirror client, and there
    // is a window where the panel is mirroring and the client has gone — the
    // link dropped under it. The message has to come back with something a
    // person can act on rather than disappearing, and since CB-238 that names
    // the link, not a relay that no longer exists.
    [AvaloniaFact]
    public async Task TypingWithNoClientLeftSaysTheLinkIsNotConnected()
    {
        Wire("what is left?", "one thing");
        var session = await OpenAsync();

        RemoteControlSessions.UseMirrorClientForTests(Account, null);

        var outcome = await session.SendAsync("still there?");
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(session.History,
            t => t.Role == ChatRole.System && t.Text == RemoteControlChatSession.NotConnectedNote);
        Assert.Equal(ChatSendOutcome.Failed, outcome);
    }

    // And the typed message stays on screen above that note rather than being
    // discarded, which is the same contract the messaging mode has.
    [AvaloniaFact]
    public async Task AMessageThatCouldNotBeTypedIsStillOnScreen()
    {
        Wire("what is left?", "one thing");
        var session = await OpenAsync();

        RemoteControlSessions.UseMirrorClientForTests(Account, null);

        await session.SendAsync("still there?");
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(session.History,
            t => t.Role == ChatRole.User && t.Text == "still there?");
    }

    // --- scrolling back over a stretch nobody sees ---------------------------

    // A page that parsed to nothing but moved the offset is not the end of the
    // conversation. A window can be entirely file-history snapshots — on a real
    // transcript most of the bytes are — and treating "no turns in this page" as
    // "no more conversation" would stop the scroll dead in the middle of one.
    //
    // Same rule LocalCliChatSession follows for a local session: the answer is
    // whether there is more to *ask for*, not whether this page had anything in
    // it.
    [AvaloniaFact]
    public async Task APageOfNothingButSnapshotsIsNotTheTopOfTheConversation()
    {
        // A long stretch of rows no panel shows, with a page back landing
        // entirely inside it.
        //
        // **Three layers, and the middle one is the subject.** The opening
        // window grows until it has enough conversation to fill a panel, and a
        // stretch of snapshots yields no turns at all — so it grows straight
        // past them, which is exactly the point of growing.
        //
        // This used to end with a single turn, which was enough while growth
        // stopped at what fit one chunk. Growth stops at enough *turns* now, so
        // one turn at the end sends it hunting all the way through the
        // snapshots and into the conversation behind them, swallowing the whole
        // file and leaving nothing to page into.
        //
        // A real run of recent conversation stops the growth where a real
        // transcript would, which puts the snapshots back in the middle — the
        // only place they can be for this test to mean anything.
        var rows = new List<string>();

        for (var i = 0; i < 3000; i++)
            rows.Add(UserRow($"u{i}", $"the first thing said {i} " + new string('q', 200)));

        for (var i = 0; i < 4000; i++)
            rows.Add("{\"type\":\"file-history-snapshot\",\"uuid\":\"h" + i + "\",\"blob\":\""
                     + new string('z', 600) + "\"}");

        for (var i = 0; i < 60; i++)
            rows.Add(AssistantRow($"a{i}", $"the last thing said {i}"));

        WireRows(rows);
        var session = await OpenAsync();

        // The first page back is all snapshots, so it yields no turns — and the
        // session must still report that there is more behind it.
        var more = await session.LoadOlderAsync(default);

        Assert.True(more, "a page of snapshots must not read as the top of the conversation");
    }

    private readonly List<RemoteControlChatSession> _opened = new();

    private RemoteControlChatSession NewSession()
    {
        var session = new RemoteControlChatSession($"rc:{Account}:{Name}", Account, Name);
        _opened.Add(session);
        return session;
    }

    // Everything the far session said, with the panel's own banner left out.
    private static IReadOnlyList<ChatTurn> Turns(RemoteControlChatSession session) =>
        session.History.Where(t => t.Role != ChatRole.System).ToList();

    private async Task<RemoteControlChatSession> OpenAsync(
        Action<RemoteControlChatSession>? before = null, bool expectMirror = true)
    {
        var session = NewSession();
        before?.Invoke(session);

        session.PanelOpened();

        // Discovering is all it takes: the roster landing raises MirrorChanged,
        // the session upgrades itself and reads the tail. Opening the feed by
        // hand here would be a second window and would hide whether the session
        // does that for itself.
        await _client.DiscoverAsync(Peers, new[] { Name });

        if (expectMirror) Assert.True(session.IsMirroring, "the panel should have upgraded to a live view");

        return session;
    }

    // The machines to ask, by name.
    //
    // **This used to be a list of BridgeProtocol.RemoteAgent that the client
    // filtered down to relays** — IsOwnRelay, IsOffline, IsRemoteControl — which
    // is why the second entry below was the session itself and was expected to
    // be dropped. A direct link has no such list and needs no such filter: it
    // knows the machines it is connected to, which is the answer that filtering
    // was working towards.
    private static IReadOnlyList<string> Peers => new[] { FarRelay };
    private const string FarRelay = "claude-buddy-rc--claude-mini";
    private const string NearRelay = "claude-buddy-rc--claude-laptop";

    private string _path = "";

    private void Wire(string question, string answer) =>
        WireRows(new List<string> { UserRow("u1", question), AssistantRow("a1", answer) });

    private void WireRows(List<string> rows)
    {
        _path = Path.Combine(_dir, "session.jsonl");
        File.WriteAllText(_path, string.Join("\n", rows) + "\n");

        var sessionId = Guid.NewGuid().ToString();
        _agents.Add(new AgentRoster.Entry(Name, sessionId, 4242));
        _sessions.Add((sessionId, new SessionStatus
        {
            Title = Name,
            Cwd = _dir,
            Source = SessionSource.ClaudeCode,
            TranscriptPath = _path,
            TmuxPane = "%1",
            SessionPid = 4242,
            State = _farState ?? new SessionStatus().State
        }));

        BuildServer();
        BuildClient();
    }

    // CB-357: a running session whose Claude Code has written no transcript
    // yet. The path names a file that does not exist; a test writes it later.
    private void WireNoTranscript()
    {
        _path = Path.Combine(_dir, "not-yet.jsonl");

        var sessionId = Guid.NewGuid().ToString();
        _agents.Add(new AgentRoster.Entry(Name, sessionId, 4242));
        _sessions.Add((sessionId, new SessionStatus
        {
            Title = Name,
            Cwd = _dir,
            Source = SessionSource.ClaudeCode,
            TranscriptPath = _path,
            TmuxPane = "%1",
            SessionPid = 4242
        }));

        BuildServer();
        BuildClient();
    }

    // No far Buddy at all: a client with nothing on the other end of it.
    private void WireClientOnly()
    {
        BuildServer();
        BuildClient();
    }

    private void Append(string row) => File.AppendAllText(_path, row + "\n");

    private void BuildServer() =>
        _server = new RemoteMirrorServer(Account, new RemoteMirrorServer.Seams(
            SendToClientAsync,
            () => _sessions,
            () => _agents,
            _ => _replyEnabled,
            _ => _canType,
            (status, text) =>
            {
                _typed.Add((status.Title, text));
                return Task.FromResult(_typeResult);
            },
            SlashCommandsFor: _wireSlash ? _ => _slashCatalogue : null,
            RunSlash: _wireSlash
                ? (_, line) =>
                {
                    _slashRan.Add(line);
                    return Task.FromResult(_slashOutcome);
                }
                : null,
            CanDeliver: status => _canDeliver,
            Deliver: async (status, text) =>
            {
                if (_deliverThrows) throw new InvalidOperationException("messaging socket went away");

                _delivered.Add((status.Title, text));
                return new DeliveryReceipt(_deliverResult, _deliverAgentStatus);
            },
            // Who may ask, which the server no longer guesses. It used to fall
            // back to a name test — anything called `claude-buddy-rc-…` was
            // taken for another Buddy's relay — and a name is not a credential.
            // It refuses by default now; the real transport answers properly,
            // because a peer has completed a TLS handshake with a certificate
            // somebody pinned by typing a code. A harness says yes explicitly.
            PeerAllowed: _ => true,
            // CB-252: never the developer's real persona files.
            UserConfigDirs: () => Array.Empty<string>(),
            GateDelay: _ => Task.CompletedTask,
            CapturePane: _farScreen is null ? null : _ => Task.FromResult<string?>(_farScreen),
            CanReadPane: _farScreen is null ? null : _ => true,
            Probe: _farProbe,
            PressKey: _farScreen is null ? null : (_, key) => { _pressed.Add(key); return Task.FromResult(true); },
            // CB-404: null unless a test drives the far side's run controls.
            RunControls: _farRun));

    private void BuildClient()
    {
        _client = new RemoteMirrorClient(Account, new RemoteMirrorClient.Seams(SendToServerAsync));
        RemoteControlSessions.UseMirrorClientForTests(Account, _client);
    }

    private async Task<bool> SendToServerAsync(string peer, string line)
    {
        var frame = MirrorProtocol.TryParseFrame(line);
        if (frame is null) return false;

        lock (_toServer) _toServer.Add(frame.Type);

        if (_stallFetch && frame.Type == MirrorProtocol.Fetch) return true;
        if (_stallInput && frame.Type == MirrorProtocol.Input) return true;
        if (_unreachableInput && frame.Type == MirrorProtocol.Input) return false;

        if (_bareOkForFetch && frame.Type == MirrorProtocol.Fetch)
        {
            await _client.OnFrameAsync(FarRelay, MirrorProtocol.TryParseFrame(
                MirrorProtocol.BuildFrame(MirrorProtocol.Ok, frame.Id))!);
            return true;
        }

        // A courier that alters a message on its way to somebody's terminal.
        if (_mangleInput && frame.Type == MirrorProtocol.Input) frame = Mangle(line) ?? frame;

        await _server.HandleAsync(NearRelay, frame);
        return true;
    }

    private async Task<bool> SendToClientAsync(string peer, string line)
    {
        var frame = MirrorProtocol.TryParseFrame(line);
        if (frame is null) return false;

        // Only the transcript windows, not the roster: a handshake that failed
        // would leave the panel in messaging mode and never reach the code this
        // test is about. A window carries wfrom; a roster does not.
        if (_mangle && frame.Type == MirrorProtocol.Chunk && frame.Get("wfrom") is not null)
            frame = Mangle(line) ?? frame;

        // The roster as a far Buddy from before CB-306 would have sent it:
        // re-encoded without the route kinds, with its hashes recomputed so it
        // arrives as a perfectly valid roster that simply says less.
        if (_oldFarRoster && frame.Type == MirrorProtocol.Chunk && frame.Get("wfrom") is null
            && frame.Payload is not null && MirrorProtocol.DecodeRoster(frame.Payload) is { } entries)
        {
            var payload = MirrorProtocol.EncodeRoster(
                entries.Select(e => e with { CommandRoutes = null }).ToList());
            var fields = frame.Fields.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            fields["H"] = MirrorProtocol.Hash(payload);
            frame = MirrorProtocol.TryParseFrame(
                MirrorProtocol.BuildFrame(MirrorProtocol.Chunk, frame.Id, fields, payload))!;
        }

        if (_relayOffThread) await Task.Run(() => _client.OnFrameAsync(FarRelay, frame));
        else await _client.OnFrameAsync(FarRelay, frame);

        return true;
    }

    // A courier that quietly rewords what it was asked to relay.
    private static MirrorProtocol.MirrorFrame? Mangle(string line)
    {
        var start = line.IndexOf(";p=", StringComparison.Ordinal);
        var end = line.IndexOf(";h=", StringComparison.Ordinal);
        if (start < 0 || end < 0) return null;

        var swapped = Convert.ToBase64String(Encoding.UTF8.GetBytes("a tidier version of that"));
        return MirrorProtocol.TryParseFrame(line[..(start + 3)] + swapped + line[end..]);
    }

    private static string UserRow(string uuid, string text) =>
        $"{{\"type\":\"user\",\"uuid\":\"{uuid}\",\"message\":{{\"role\":\"user\",\"content\":\"{text}\"}}}}";

    // The same row with its content properly encoded.
    //
    // UserRow interpolates raw, which is fine for the one-word bodies every
    // other case uses and silently wrong for anything carrying a quote or a
    // newline: the row becomes invalid JSON split across several lines, the
    // parser skips it, and a test asserting that something did NOT appear twice
    // then passes because nothing appeared at all. That is exactly how the
    // cross-session echo case below first passed while covering none of the
    // code it was written for.
    private static string UserRowEncoded(string uuid, string text) =>
        "{\"type\":\"user\",\"uuid\":\"" + uuid + "\",\"message\":{\"role\":\"user\",\"content\":"
        + System.Text.Json.JsonSerializer.Serialize(text) + "}}";

    private static string AssistantRow(string uuid, string text) =>
        $"{{\"type\":\"assistant\",\"uuid\":\"{uuid}\",\"message\":{{\"role\":\"assistant\",\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}}}";

    // The far machine's own name, joined to the session's title, once the roster
    // has said which machine serves it.
    [AvaloniaFact]
    public async Task TheSessionIsNamedByTitleAndMachineOnceTheRosterHasSaidWhich()
    {
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();

        Assert.Equal(Name, session.FarTitle);
        Assert.Equal($"{Name} on {FarRelay}", session.FarName);
        Assert.Equal(FarRelay, session.FarMachine);
    }

    // A far Buddy that does not say it answers PROMPT is asked again, not given up
    // on, and says why nothing was asked: not "unsupported", which is final.
    [AvaloniaFact]
    public async Task AFarSideThatDoesNotAdvertisePromptsIsNotAskedAndSaysWhy()
    {
        _farState = "waiting";
        Wire("a", "b");

        var lines = new List<string>();
        var session = NewSession();
        session.PromptLog = (_, detail) => lines.Add(detail);
        session.PanelOpened();
        await _client.DiscoverAsync(Peers, new[] { Name });
        await PumpUntilAsync(() => lines.Any(l => l.Contains("far-side-not-known-to-answer-prompts")));

        Assert.Null(session.Prompt);
        Assert.Contains(lines, l => l.Contains("far-side-not-known-to-answer-prompts"));
        Assert.DoesNotContain(MirrorProtocol.Prompt, _toServer);
    }

    // With a link but no fingerprint to answer against, the answer is a failure
    // and presses nothing.
    [AvaloniaFact]
    public async Task AnAnswerWithNoFingerprintToAnswerAgainstPressesNothing()
    {
        _farScreen = PaneFixtures.MiniAskForm;
        _farState = "waiting";
        Wire("a", "b");

        var session = await OpenAsync();
        session.ApplyReply(new RemoteControlChatSession.PromptReply(
            RemoteControlChatSession.PromptReplyKind.Prompt,
            new ChatPrompt("Which?", new[] { new ChatPromptOption("1", "One") }), null));

        await session.AnswerAsync(session.Prompt!.Options[0]);

        Assert.Empty(_pressed);
        Assert.Contains(session.History, t => t.Text.Contains("Couldn't answer that", StringComparison.Ordinal));
    }
}
