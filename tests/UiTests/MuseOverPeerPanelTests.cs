using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;
using static Orbweaver.Tests.ScriptedMuseGateway;

namespace Orbweaver.Tests;

// CB-521 round 2: the near chat panel on another desktop's Muse chat. The far side is the real
// RemoteMirrorServer over the real MuseRemoteThreads and a scripted Muse gateway; the near side is the real
// client and the real RemoteControlChatSession. Only the courier between them is a method call.
[Collection("Settings")]
public class MuseOverPeerPanelTests : IDisposable
{
    private const string Account = ".claude";
    private const string Far = "claude-buddy-rc--claude-mini";
    private const string Near = "claude-buddy-rc--claude-laptop";
    private const string Chat = "muse:main";

    private readonly bool _peerWas = OrbweaverSettings.PeerLinkEnabled;
    private readonly List<string> _events = new();
    private readonly List<string> _toServer = new();
    private RemoteMirrorClient _client = null!;
    private RemoteMirrorServer _server = null!;
    private ScriptedMuseGateway _gateway = null!;
    private bool _sendOn = true;
    private bool _dropInputReplies;
    private TaskCompletionSource? _fetchGate;   // when set, a FETCH is held on the near side until it opens
    private byte[]? _pictureBytes;
    private readonly string _pictureHash = new('b', 64);
    private int _streams;
    private TaskCompletionSource _pictureGate = Done();

    private static TaskCompletionSource Done()
    {
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        open.SetResult();
        return open;
    }

    public MuseOverPeerPanelTests()
    {
        OrbweaverSettings.PeerLinkEnabled = true;
    }

    private readonly List<string> _panels = new();

    public void Dispose()
    {
        foreach (var id in _panels) ChatPanel.HideFor(id);
        OrbweaverSettings.PeerLinkEnabled = _peerWas;
        RemoteControlSessions.ResetForTests();
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
    }

    private void Say(string name, string text, bool picture = false, string label = "cat")
    {
        var seq = _events.Count + 1;
        _events.Add(Ev(name, seq, "id" + seq, text, "",
            picture ? ",\"resources\":[{\"kind\":\"image\",\"label\":\"" + label + "\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/a.png\"}]" : ""));
    }

    private void Build(string route = Chat, bool task = false, string? title = null)
    {
        _gateway = new ScriptedMuseGateway(
            r =>
            {
                if (!r.Path.StartsWith("/chat/history")) return Ok("{}");
                // Muse answers the newest `limit` events below `before_seq` (all, when there is none) and says
                // whether anything older remains. An event's seq is its position in the chat, counted from 1.
                var query = System.Web.HttpUtility.ParseQueryString(r.Path[(r.Path.IndexOf('?') + 1)..]);
                var limit = int.Parse(query["limit"]!);
                var before = query["before_seq"] is { } b ? long.Parse(b) : long.MaxValue;
                var below = _events.Where((_, i) => i + 1 < before).ToList();
                return Ok(History(below.Count > limit, below.Skip(Math.Max(0, below.Count - limit)).ToArray()));
            },
            (_, _) => { Interlocked.Increment(ref _streams); return One("{\"ok\":true}"); });

        var host = new MuseRemoteThreads(() => true, () => _sendOn, _ => new MuseRemoteThread.Seams(
            () => _gateway, () => _sendOn, () => "0123456789abcdef", () => "s0",
            on => new Nothing(), () => DateTime.UtcNow, (t, ct) => Task.Delay(t, ct),
            async (_, _) => { await _pictureGate.Task; return _pictureBytes is null ? null : _pictureHash; }, TimeSpan.FromMilliseconds(300)),
            hash => hash == _pictureHash && _pictureBytes is { } b ? new MusePictureOffer.Offered(hash, "image/jpeg", b) : null);

        var status = new SessionStatus
        {
            Source = SessionSource.Muse, Title = title ?? (task ? "Digest" : "Aria"), State = "idle",
            Kind = task ? SessionKind.Cron : SessionKind.Unknown,
        };
        _server = new RemoteMirrorServer(Account, new RemoteMirrorServer.Seams(
            async (peer, line) => { await _client.OnFrameAsync(Far, MirrorProtocol.TryParseFrame(line)!); return true; },
            () => new List<(string, SessionStatus)>(), () => new List<AgentRoster.Entry>(),
            _ => true, _ => true, (_, _) => Task.FromResult(true),
            PeerAllowed: _ => true, UserConfigDirs: () => Array.Empty<string>(),
            MuseSessions: () => new List<(string, SessionStatus)> { (route, status) }, MuseHost: host));
        _client = new RemoteMirrorClient(Account, new RemoteMirrorClient.Seams(async (peer, line) =>
        {
            var frame = MirrorProtocol.TryParseFrame(line)!;
            lock (_toServer) _toServer.Add(frame.Type);
            if (_dropInputReplies && frame.Type == MirrorProtocol.Input) return true;   // sent, never answered
            if (_fetchGate is { } gate && frame.Type == MirrorProtocol.Fetch) await gate.Task;
            await _server.HandleAsync(Near, frame);
            return true;
        }));
        _client.TimeoutOverrideForTests = TimeSpan.FromSeconds(10);
        RemoteControlSessions.UseMirrorClientForTests(Account, _client);
        PeerSessions.UseClientForTests(_client);
        _client.RosterUpdated += () => RemoteControlSessions.RaiseMirrorChanged(Account);
    }

    private ChatPanel Panel(RemoteControlChatSession session)
    {
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        _panels.Add(session.SessionId);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return ChatPanelTestAccess.Instance!;
    }

    private sealed class Nothing : IDisposable { public void Dispose() { } }

    private static async Task PumpUntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
    }

    private async Task<RemoteControlChatSession> OpenAsync(string route = Chat, Action<string, string>? log = null)
    {
        var session = new RemoteControlChatSession($"rc:{Account}:{route}", Account, route);
        if (log is not null) session.Log = log;
        session.PanelOpened();
        await _client.AskWhatTheyHaveAsync(new[] { Far });
        await PumpUntilAsync(() => session.History.Count > 1);
        return session;
    }

    private static List<ChatTurn> Said(RemoteControlChatSession session) =>
        session.History.Where(t => t.Role != ChatRole.System).ToList();

    [AvaloniaFact]
    public async Task ThePanelShowsAnotherDesktopsMuseChatAndSaysSendingIsOnThere()
    {
        Say("message.user", "hello"); Say("message.assistant", "hi back");
        Build();

        var session = await OpenAsync();

        Assert.Equal(["hello", "hi back"], Said(session).Select(t => t.Text));
        Assert.True(session.IsMirroring);
        Assert.Equal("Message Aria…", session.ComposerHint);
        Assert.Contains("go to it through that machine", session.History[0].Text);
    }

    [AvaloniaFact]
    public async Task WithTheFarSwitchOffThePanelIsReadOnlyAndSaysWhoseSwitchItIs()
    {
        Say("message.user", "hello");
        _sendOn = false;
        Build();

        var session = await OpenAsync();
        var outcome = await session.SendAsync("anything");

        Assert.Equal("Replying is off on Aria's machine. Reply in the Muse app, or turn it on there.", session.ComposerHint);
        Assert.Contains("read-only", session.History[0].Text);
        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(session.History, t => t.Text == RemoteControlChatSession.MuseSendOffNote("Aria"));
        Assert.DoesNotContain(MirrorProtocol.Input, _toServer);   // nothing was sent
        Assert.Equal(0, _streams);
    }

    [AvaloniaFact]
    public async Task ASendGoesThroughTheFarDesktopOnceAndIsReportedSent()
    {
        Say("message.user", "hello");
        Build();
        var session = await OpenAsync();

        var outcome = await session.SendAsync("how are you");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Equal(1, _streams);
        Assert.Equal(1, _toServer.Count(t => t == MirrorProtocol.Input));
    }

    [AvaloniaFact]
    public async Task ASendWhoseReplyNeverComesBackSaysItMayNotHaveGoneAndIsNotRepeated()
    {
        Say("message.user", "hello");
        Build();
        var session = await OpenAsync();
        _client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(300);
        _dropInputReplies = true;

        var outcome = await session.SendAsync("how are you");

        Assert.Equal(ChatSendOutcome.Sent, outcome);
        Assert.Contains(session.History, t => t.Text == MuseSend.UnconfirmedNote);
        Assert.Equal(1, _toServer.Count(t => t == MirrorProtocol.Input));
    }

    [AvaloniaFact]
    public async Task AFarRefusalCarriesTheDesksOwnSentence()
    {
        Say("message.user", "hello");
        Build();
        var session = await OpenAsync();
        _gateway = null!;   // the far desk loses its Muse connection

        var outcome = await session.SendAsync("how are you");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(session.History, t => t.Text == MuseSend.NotConnectedNote);
    }

    // Rows that arrive numbered past what the panel holds mean it missed some. It does not guess: it adds none of
    // them and asks the far side for the tail again. The delivery is handed to the client's own Deliver, as its
    // receive path does, because no courier here drops a frame on request.
    [AvaloniaFact]
    public async Task ADeltaThatSkipsRowsThePanelNeverSawIsNotAddedAndTheTailIsFetchedAgain()
    {
        Say("message.user", "hello"); Say("message.assistant", "hi back");
        Build();
        var session = await OpenAsync();
        int Fetches() { lock (_toServer) return _toServer.Count(t => t == MirrorProtocol.Fetch); }
        var before = Fetches();

        var turns = new List<MirrorProtocol.MirrorTurn> { new("assistant", "from after a gap") };
        _client.Deliver(new RemoteMirrorClient.MirrorRows(Chat, RemoteMirrorClient.MirrorDelivery.Delta, turns, MirrorProtocol.CliMuse, 0, 99));

        await PumpUntilAsync(() => Fetches() > before);

        Assert.Equal(before + 1, Fetches());
        Assert.DoesNotContain(Said(session), t => t.Text == "from after a gap");
        Assert.Equal(["hello", "hi back"], Said(session).Select(t => t.Text));
    }

    // A picture resolves on a row of an older page a moment after the page was loaded: the client has already moved
    // its offset, and the panel has not yet put the page's rows in. The Replace for that row arrives in between. The
    // panel remembers it and applies it once the page is in, so the picture is asked for; it used to be dropped as
    // "older than anything held". The order is forced: the Replace is delivered from the client's own log line for
    // the finished older load, which is written before the load's result reaches the panel.
    [AvaloniaFact]
    public async Task APictureForARowOfAnOlderPageThatArrivesBeforeThePageIsInIsNotDropped()
    {
        for (var i = 0; i < 120; i++) Say(i % 2 == 0 ? "message.user" : "message.assistant", "m" + i);
        Build();
        var session = await OpenAsync();
        var held = _client.BacklogOf(Chat);   // the first row the panel holds
        int Medias() { lock (_toServer) return _toServer.Count(t => t == MirrorProtocol.Media); }
        var before = Medias();
        var fired = false;
        _client.Log = (what, _) =>
        {
            if (what != "older" || fired) return;
            fired = true;
            var turn = new MirrorProtocol.MirrorTurn("assistant", "m", Picture: new string('c', 64) + ":9");
            _client.Deliver(new RemoteMirrorClient.MirrorRows(Chat, RemoteMirrorClient.MirrorDelivery.Replace, [turn], MirrorProtocol.CliMuse, 0, held - 10));
        };

        Assert.True(await session.LoadOlderAsync(CancellationToken.None));
        await PumpUntilAsync(() => Medias() > before);

        Assert.True(fired);
        Assert.Equal(before + 1, Medias());   // the picture was asked for, once the row it belongs to was in the panel
    }

    // A dropped frame leaves every later delta gapped until the refetched window lands. Each gapped delta asks for
    // the tail again, and the client answers a second ask while one is loading with the one already running, so a
    // busy chat does not re-ask on every delta. Forced by holding the refetch until both deltas have arrived.
    [AvaloniaFact]
    public async Task SeveralGappedDeltasBeforeTheWindowLandsAskForTheTailOnceAndTheWindowIsWhatIsShown()
    {
        Say("message.user", "hello"); Say("message.assistant", "hi back");
        Build();
        var session = await OpenAsync();
        int Fetches() { lock (_toServer) return _toServer.Count(t => t == MirrorProtocol.Fetch); }
        var before = Fetches();
        _fetchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (var i = 0; i < 3; i++)
            _client.Deliver(new RemoteMirrorClient.MirrorRows(Chat, RemoteMirrorClient.MirrorDelivery.Delta,
                [new MirrorProtocol.MirrorTurn("assistant", "gapped " + i)], MirrorProtocol.CliMuse, 0, 99 + i));
        await PumpUntilAsync(() => Fetches() > before);
        Assert.Equal(before + 1, Fetches());   // three gapped deltas, one request, and it is still held

        _fetchGate.SetResult();
        await PumpUntilAsync(() => Fetches() > before);

        Assert.Equal(before + 1, Fetches());
        Assert.Equal(["hello", "hi back"], Said(session).Select(t => t.Text));
    }

    // The mirror client can go away between the panel opening and a send (the peer link switched off).
    [AvaloniaFact]
    public async Task ASendWithNoMirrorClientLeftIsRefusedWithTheNotConnectedNote()
    {
        Say("message.user", "hello");
        Build();
        var session = await OpenAsync();
        RemoteControlSessions.UseMirrorClientForTests(Account, null);

        var outcome = await session.SendAsync("anyone there");

        Assert.Equal(ChatSendOutcome.Failed, outcome);
        Assert.Contains(session.History, t => t.Text == RemoteControlChatSession.NotConnectedNote);
        Assert.Equal(0, _streams);
    }

    // Nothing the chat says reaches the panel's own log. A title, message text, a picture label and a sent text go
    // through open, an older page, a picture arriving after its row (a Replace), a confirmed send and a refused
    // one, and the session's Log seam (what MirrorLog.Say carries in the app) must hold none of them. The control:
    // the markers do reach the panel's history, and the seam did receive lines.
    [AvaloniaFact]
    public async Task NoChatTextTitleOrPictureLabelReachesThePanelsLog()
    {
        const string title = "ZQTITLE7f31", msg = "ZQMSG7f31", label = "ZQPIC7f31", sent = "ZQSENT7f31";
        for (var i = 0; i < 80; i++) Say(i % 2 == 0 ? "message.user" : "message.assistant", msg + i, picture: true, label: label);
        _pictureBytes = Encoding.UTF8.GetBytes("pretend jpeg");
        _pictureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);   // rows first, pictures later
        Build(title: title);
        var lines = new List<string>();
        void Keep(string what, string detail) { lock (lines) lines.Add(what + " " + detail); }
        MirrorLog.Heard += Keep;
        try
        {
            var session = await OpenAsync(log: Keep);
            Assert.Contains(session.History, t => t.Text.StartsWith(msg, StringComparison.Ordinal));   // control: the text did arrive

            await session.LoadOlderAsync(CancellationToken.None);   // an older page

            _pictureGate.SetResult();   // the pictures resolve a moment after the rows
            await PumpUntilAsync(() => { _server.TickAsync().GetAwaiter().GetResult(); return Said(session).Any(t => t.ImageBytes is not null); });

            await session.SendAsync(sent);   // confirmed
            _gateway = null!;
            await session.SendAsync(sent);   // refused by the far desk
        }
        finally { MirrorLog.Heard -= Keep; }

        string[] all;
        lock (lines) all = lines.ToArray();
        Assert.NotEmpty(all);   // control: the seams were live
        foreach (var mark in new[] { title, msg, label, sent })
            Assert.DoesNotContain(all, l => l.Contains(mark, StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task APanelOnATaskTakesNoMessagesAndSaysSo()
    {
        Build("muse:task:J1", task: true);
        var session = await OpenAsync("muse:task:J1");

        Assert.Equal(RemoteMirrorServer.MuseTaskNote, session.ComposerHint);
        Assert.Contains("scheduled task", session.History[0].Text);
        Assert.Equal(ChatSendOutcome.Failed, await session.SendAsync("hi"));
        Assert.Contains(session.History, t => t.Text == RemoteMirrorServer.MuseTaskNote);
        Assert.DoesNotContain(MirrorProtocol.Input, _toServer);
    }

    [AvaloniaFact]
    public async Task ATurnWithAPictureGetsItsBytesOnceTheyHaveBeenFetched()
    {
        Say("message.assistant", "a cat", picture: true);
        _pictureBytes = Encoding.UTF8.GetBytes("pretend jpeg");
        Build();

        var session = await OpenAsync();
        var turn = Said(session).Single();
        await PumpUntilAsync(() => turn.ImageBytes is not null);

        Assert.Equal(_pictureBytes, turn.ImageBytes);
    }

    [AvaloniaFact]
    public async Task ATurnWhosePictureTheDeskForgotKeepsItsTextAndNoPicture()
    {
        Say("message.assistant", "a cat", picture: true);
        _pictureBytes = null;
        Build();

        var session = await OpenAsync();
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(Said(session).Single().ImageBytes);
    }

    // The box itself, not only the send: with the far switch off, or on a task, the message box is replaced by
    // the hint, as the desktop's own Muse panel is with sending off.
    [AvaloniaFact]
    public async Task WithTheFarSwitchOffTheMessageBoxIsReplacedByTheHint()
    {
        Say("message.user", "hello");
        _sendOn = false;
        Build();
        var session = await OpenAsync();

        var panel = Panel(session);

        Assert.True(session.IsReadOnly);
        Assert.False(panel.FindControl<Control>("ComposerRow")!.IsVisible);
        Assert.True(panel.FindControl<Control>("ReadOnlyBox")!.IsVisible);
        Assert.Equal("Replying is off on Aria's machine. Reply in the Muse app, or turn it on there.",
            panel.FindControl<TextBlock>("ReadOnlyNote")!.Text);
    }

    [AvaloniaFact]
    public async Task OnATaskTheMessageBoxIsReplacedByTheHintWhateverTheSwitchSays()
    {
        _sendOn = true;
        Build("muse:task:J1", task: true);
        var session = await OpenAsync("muse:task:J1");

        var panel = Panel(session);

        Assert.True(session.IsReadOnly);
        Assert.False(panel.FindControl<Control>("ComposerRow")!.IsVisible);
        Assert.Equal(RemoteMirrorServer.MuseTaskNote, panel.FindControl<TextBlock>("ReadOnlyNote")!.Text);
    }

    [AvaloniaFact]
    public async Task WithTheFarSwitchOnTheBoxIsThereAndFlippingTheSwitchThereTakesItAwayAndBack()
    {
        Say("message.user", "hello");
        Build();
        var session = await OpenAsync();
        var panel = Panel(session);

        Assert.False(session.IsReadOnly);
        Assert.True(panel.FindControl<Control>("ComposerRow")!.IsVisible);
        Assert.False(panel.FindControl<Control>("ReadOnlyBox")!.IsVisible);

        _sendOn = false;   // somebody turns it off on the far desktop; the next roster says so
        await _client.AskWhatTheyHaveAsync(new[] { Far });
        await PumpUntilAsync(() => session.IsReadOnly);
        Assert.False(panel.FindControl<Control>("ComposerRow")!.IsVisible);
        Assert.True(panel.FindControl<Control>("ReadOnlyBox")!.IsVisible);

        _sendOn = true;
        await _client.AskWhatTheyHaveAsync(new[] { Far });
        await PumpUntilAsync(() => !session.IsReadOnly);
        Assert.True(panel.FindControl<Control>("ComposerRow")!.IsVisible);
        Assert.Null(session.ReplyUrl);
    }

    [AvaloniaFact]
    public void AnOrdinaryRemoteSessionIsNeverReadOnlyBecauseOfThis()
    {
        var session = new RemoteControlChatSession($"rc:{Account}:job", Account, "job");
        Assert.False(session.IsReadOnly);
    }

    // The architect's case: an older page is loaded, then its pictures resolve. The page must stay, and the
    // turns on it must gain their pictures where they stand.
    [AvaloniaFact]
    public async Task AnOlderPagesPicturesResolvingLaterGoOnItsTurnsAndTheLoadedPageStays()
    {
        _pictureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pictureBytes = Encoding.UTF8.GetBytes("pretend jpeg");
        for (var i = 0; i < 120; i++) Say(i % 2 == 0 ? "message.user" : "message.assistant", "m" + i, picture: true);
        Build();
        var session = await OpenAsync();
        await PumpUntilAsync(() => Said(session).Count == 50);
        Assert.True(session.HasMore);
        Assert.True(await session.LoadOlderAsync(default));
        var before = Said(session).ToList();
        Assert.Equal(100, before.Count);
        Assert.All(before, t => Assert.Null(t.ImageBytes));

        _pictureGate.SetResult();   // the pictures resolve a moment after the rows
        await PumpUntilAsync(() => { _server.TickAsync().GetAwaiter().GetResult(); return before.All(t => t.ImageBytes is not null); });

        Assert.All(before, t => Assert.Equal(_pictureBytes, t.ImageBytes));
        Assert.Equal(before, Said(session));                  // the same 100 turns, none thrown away or repeated
        Assert.Equal("m20", Said(session)[0].Text);           // the older page is still at the top
    }
}
