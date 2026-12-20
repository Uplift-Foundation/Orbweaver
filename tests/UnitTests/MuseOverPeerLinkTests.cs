using System.Text;
using Xunit;
using static Orbweaver.Tests.ScriptedMuseGateway;
using MuseWorld = Orbweaver.Tests.MuseRemoteThreadTests.World;

namespace Orbweaver.Tests;

// CB-521 round 2: a near client talking to a far server over frames passed straight between them, with the
// real MuseRemoteThreads behind the server and a scripted Muse gateway behind that.
public class MuseOverPeerLinkTests
{
    private const string Far = "mini";
    private const string Chat = "muse:main";

    private sealed class Link
    {
        public readonly MuseWorld Muse;
        public readonly MuseRemoteThreads Host;
        public readonly RemoteMirrorServer Server;
        public readonly RemoteMirrorClient Client;
        public readonly List<MirrorProtocol.MirrorFrame> ToServer = new();
        public readonly List<RemoteMirrorClient.MirrorRows> Windows = new();
        public readonly List<RemoteMirrorClient.MirrorRows> Deltas = new();
        public bool DropReplies;
        public Func<MirrorProtocol.MirrorFrame, MirrorProtocol.MirrorFrame>? Rewrite;   // what the far side's frames become on the way back
        public Func<MirrorProtocol.MirrorFrame, Task>? BeforeServe;   // awaited on the near side before the far server sees a request
        public Action? OnClock;   // called each time the far server reads its clock
        public DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        // The picture the far desk serves for the hash its rows name (null: the desk has none, or forgot it).
        public byte[]? PictureBytes;
        public string PictureHash = new('a', 64);

        // Held shut, the pictures resolve only when a test opens it: rows go out first, as they do for real.
        public readonly TaskCompletionSource PictureGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Link(int events = 3, string key = Chat, bool sendOn = true, bool withPicture = false, bool gatePictures = false, string? title = null,
            Func<IMuseRemoteHost, IMuseRemoteHost>? wrapHost = null)
        {
            if (!gatePictures) PictureGate.SetResult();
            Muse = new MuseWorld(events, key) { Reply = sendOn };
            if (withPicture)
            {
                // Every message the chat has carries a picture. The events made before this point had none.
                Muse.Convo.Events.Clear();
                Muse.Convo.Extra = ",\"resources\":[{\"kind\":\"image\",\"label\":\"cat\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/a.png\"}]";
                for (var i = 0; i < events; i++) Muse.Convo.Say(i % 2 == 0 ? "message.user" : "message.assistant", "m" + i);
            }
            var host = Host = new MuseRemoteThreads(() => true, () => Muse.Reply, _ => new MuseRemoteThread.Seams(
                () => Muse.Override ?? Muse.Gw, () => Muse.Reply, () => "0123456789abcdef", () => Muse.Signal,
                on => { Muse.Changed = on; return new Off(Muse); }, () => Muse.Clock.Now, Muse.Clock.Delay,
                async (_, _) => { await PictureGate.Task; return withPicture ? PictureHash : null; }, TimeSpan.FromSeconds(30)),
                hash => hash == PictureHash && PictureBytes is { } bytes ? new MusePictureOffer.Offered(hash, "image/jpeg", bytes) : null);
            var status = new SessionStatus { Source = SessionSource.Muse, Title = title ?? (key == Chat ? "Aria" : "Digest"), State = "idle",
                Kind = key.StartsWith("muse:task:") ? SessionKind.Cron : SessionKind.Unknown };
            Server = new RemoteMirrorServer("acct", new RemoteMirrorServer.Seams(
                (_, line) =>
                {
                    if (DropReplies) return Task.FromResult(true);
                    var frame = MirrorProtocol.TryParseFrame(line)!;
                    return Client!.OnFrameAsync(Far, Rewrite?.Invoke(frame) ?? frame).ContinueWith(_ => true);
                },
                () => new List<(string, SessionStatus)>(), () => new List<AgentRoster.Entry>(),
                _ => true, _ => true, (_, _) => Task.FromResult(true),
                PeerAllowed: _ => true, UserConfigDirs: () => Array.Empty<string>(),
                MuseSessions: () => new List<(string, SessionStatus)> { (key, status) }, MuseHost: wrapHost is null ? host : wrapHost(host)))
            { Now = () => { OnClock?.Invoke(); return Now; } };
            Client = new RemoteMirrorClient("acct", new RemoteMirrorClient.Seams(async (peer, line) =>
            {
                var frame = MirrorProtocol.TryParseFrame(line)!;
                lock (ToServer) ToServer.Add(frame);
                if (BeforeServe is { } before) await before(frame);
                _ = Server.HandleAsync("near", frame);
                return true;
            }));
            Client.Delivered += rows => { if (rows.Mode == RemoteMirrorClient.MirrorDelivery.Window) Windows.Add(rows); else Deltas.Add(rows); };
        }

        private sealed class Off(MuseWorld w) : IDisposable { public void Dispose() { w.Unsubscribed++; w.Changed = null; } }

        public async Task OpenAsync(string route = Chat)
        {
            await Client.AskWhatTheyHaveAsync(new[] { Far });
            Assert.True(await Client.OpenAsync(route));
        }

        public int Inputs() { lock (ToServer) return ToServer.Count(f => f.Type == MirrorProtocol.Input); }
    }

    [Fact]
    public async Task TheNearSideOpensAMuseChatAndGetsItsRows()
    {
        var link = new Link(3);
        await link.OpenAsync();

        var entry = link.Client.Known().Single().Entry;
        Assert.Equal(MirrorProtocol.CliMuse, entry.Cli);
        Assert.Equal(["m0", "m1", "m2"], link.Windows.Single().Turns.Select(t => t.Text));
        Assert.False(link.Client.HasMore(Chat));   // a short chat has nothing older
    }

    [Fact]
    public async Task LoadingOlderPagesBackAndReachingTheStartReanchorsWithoutShowingAnythingTwice()
    {
        var link = new Link(120);
        await link.OpenAsync();
        Assert.Equal(50, link.Windows.Single().Turns.Count);
        Assert.True(link.Client.HasMore(Chat));

        var page = await link.Client.LoadOlderAsync(Chat);
        Assert.Equal(50, page!.Count);
        Assert.Equal("m20", page[0].Text);
        Assert.Single(link.Windows);   // a page that did not reach the start re-anchors nothing

        // The last page reaches the start: the far side renumbers, the near side drops what it prepends
        // and refetches the tail, which now holds the whole chat once.
        Assert.Null(await link.Client.LoadOlderAsync(Chat));
        await MuseWorld.WaitAsync(() => link.Windows.Count == 2);
        Assert.Equal(120, link.Windows[1].Turns.Count);
        Assert.Equal("m0", link.Windows[1].Turns[0].Text);
        Assert.Equal(120, link.Windows[1].Turns.Select(t => t.Text).Distinct().Count());
        Assert.False(link.Client.HasMore(Chat));
    }

    // QA's near-side runs against the real desk: older paging stopped at random (six pages, then two). A load that gets nothing
    // (a read that failed, a page of events that are not messages) comes back as an empty answer, and the near side read an empty
    // answer as "there is no more", which ended the person's scrollback with the chat still going on below.
    [Fact]
    public async Task AnOlderLoadThatGetsNothingIsNotTheStartOfTheChat()
    {
        var link = new Link(400);
        await link.OpenAsync();
        Assert.True(link.Client.HasMore(Chat));

        link.Muse.Convo.Fail = true;                                  // the far thread's read of the next page fails
        var failed = await link.Client.LoadOlderAsync(Chat);
        Assert.True(failed is null || failed.Count == 0);
        Assert.True(link.Client.HasMore(Chat));                       // not "the start": the offset it asks from is unchanged
        Assert.Equal(100000, link.Client.BacklogOf(Chat));

        link.Muse.Convo.Fail = false;
        var page = await link.Client.LoadOlderAsync(Chat);            // and the next ask finds the rows
        Assert.Equal(50, page!.Count);
        Assert.Equal(99950, link.Client.BacklogOf(Chat));
        Assert.True(link.Client.HasMore(Chat));
    }

    // Rows another holder of the far thread already loaded are served as they are, a page at a time, without asking Muse
    // again; Muse is asked only when nothing is held below what the near side has.
    [Fact]
    public async Task RowsTheFarThreadAlreadyHoldsAreServedAPageAtATimeWithoutAnotherRead()
    {
        var link = new Link(400);
        await link.OpenAsync();
        var other = link.Host.Acquire(Chat)!;                          // another holder (a phone, say) pages the shared thread
        await other.LoadOlderAsync(default);
        await other.LoadOlderAsync(default);                           // its base is now 99900, the near side's is 100000
        var reads = link.Muse.Convo.Reads;

        var first = await link.Client.LoadOlderAsync(Chat);
        Assert.Equal(50, first!.Count);                                // a page ending where the near side has rows, not all 100
        Assert.Equal(99950, link.Client.BacklogOf(Chat));
        var second = await link.Client.LoadOlderAsync(Chat);
        Assert.Equal(50, second!.Count);
        Assert.Equal(99900, link.Client.BacklogOf(Chat));
        Assert.Equal(reads, link.Muse.Convo.Reads);                    // both came from rows already held

        var third = await link.Client.LoadOlderAsync(Chat);            // nothing held below now: one read, one page
        Assert.Equal(50, third!.Count);
        Assert.True(link.Muse.Convo.Reads > reads);
        Assert.Equal(99850, link.Client.BacklogOf(Chat));
        // Every row, once and in order, across the three pages and the window.
        var texts = third.Concat(second).Concat(first).Select(t => t.Text).ToList();
        Assert.Equal(texts.Count, texts.Distinct().Count());
        other.Release();
    }

    [Fact]
    public async Task LoadingOlderNeverBumpsTheGenerationSoTheNextDeltaIsAnOrdinaryOne()
    {
        var link = new Link(120);
        await link.OpenAsync();
        await link.Client.LoadOlderAsync(Chat);

        link.Muse.Convo.Say("message.assistant", "fresh");
        await link.Muse.ChangeAsync("s1", () => link.Muse.Convo.Reads > 2);
        await MuseWorld.WaitAsync(() => { link.Server.TickAsync().GetAwaiter().GetResult(); return link.Deltas.Count > 0; });

        Assert.Equal(["fresh"], link.Deltas.Last().Turns.Select(t => t.Text));
        Assert.Single(link.Windows);   // no refetch: the held older page was not undone
    }

    [Fact]
    public async Task ARowWhoseTimeIsStampedAtReadTimeDoesNotLookChanged()
    {
        var link = new Link(3);
        // Muse gave these rows no time, so each read stamps them with the clock.
        for (var i = 0; i < link.Muse.Convo.Events.Count; i++)
            link.Muse.Convo.Events[i] = link.Muse.Convo.Events[i].Replace(",\"occurred_at_ms\":1795930213903", "");
        await link.OpenAsync();

        link.Muse.Clock.Tick(TimeSpan.FromMinutes(5));   // every read now stamps rows five minutes later
        link.Muse.Convo.Say("message.assistant", "fresh");
        link.Muse.Convo.Events[^1] = link.Muse.Convo.Events[^1].Replace(",\"occurred_at_ms\":1795930213903", "");
        await link.Muse.ChangeAsync("s1", () => link.Muse.Convo.Reads > 1);
        await MuseWorld.WaitAsync(() => { link.Server.TickAsync().GetAwaiter().GetResult(); return link.Deltas.Count > 0; });

        Assert.Equal(["fresh"], link.Deltas.Last().Turns.Select(t => t.Text));
        Assert.Single(link.Windows);
    }

    [Fact]
    public async Task ASendIsMadeOnceEvenWhenTheReplyNeverComesBack()
    {
        var link = new Link(2);
        await link.OpenAsync();
        var streams = 0;
        link.Muse.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? link.Muse.Convo.History(r) : Ok("{}"),
            (_, _) => { Interlocked.Increment(ref streams); return One("{\"ok\":true}"); });
        link.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(300);
        link.DropReplies = true;

        var outcome = await link.Client.SendInputDetailedAsync(Chat, "hello");

        Assert.Equal(MirrorProtocol.ErrNoReply, outcome.Error);   // the near panel says "may have been delivered"
        await Task.Delay(100);
        Assert.Equal(1, link.Inputs());   // no resend path re-issued it
        Assert.Equal(1, streams);
    }

    [Fact]
    public async Task ASendWithTheFarSwitchOffComesBackAsTheMuseCodeNotATerminalOne()
    {
        var link = new Link(2, sendOn: false);
        await link.OpenAsync();

        var outcome = await link.Client.SendInputDetailedAsync(Chat, "hello");

        Assert.Equal(MirrorProtocol.ErrMuseSendOff, outcome.Error);
        Assert.Contains("off on Aria's machine", RemoteControlChatSession.TypingRefusal(outcome.Error, "Aria", outcome.Why));
    }

    [Fact]
    public async Task ASendToATaskIsRefusedWithTheTaskSentence()
    {
        var link = new Link(0, "muse:task:J1");
        await link.Client.AskWhatTheyHaveAsync(new[] { Far });

        var outcome = await link.Client.SendInputDetailedAsync("muse:task:J1", "hello");

        Assert.Equal(MirrorProtocol.ErrMuseRefused, outcome.Error);
        Assert.Equal(RemoteMirrorServer.MuseTaskNote, outcome.Why);
    }

    [Theory]
    [InlineData(true, false, "Message Aria…")]
    [InlineData(false, false, "Replying is off on Aria's machine. Reply in the Muse app, or turn it on there.")]
    [InlineData(true, true, "A scheduled task takes no messages.")]
    public void TheComposerHintFollowsTheFarSwitchAndTheKind(bool send, bool task, string expected) =>
        Assert.Equal(expected, RemoteControlChatSession.MuseComposerHintFor(send, "Aria", task));

    [Fact]
    public void TheBannerSaysWhatYouCanDo()
    {
        Assert.Contains("go to it through that machine", RemoteControlChatSession.MuseBannerFor(true, "Aria"));
        Assert.Contains("read-only", RemoteControlChatSession.MuseBannerFor(false, "Aria"));
        Assert.StartsWith("No messages yet in Aria.", RemoteControlChatSession.MuseBannerFor(true, "Aria", empty: true));
        Assert.Contains("scheduled task", RemoteControlChatSession.MuseBannerFor(false, "Digest", task: true));
    }

    [Theory]
    [InlineData(MirrorProtocol.ErrMuseUnconfirmed, null, MuseSend.UnconfirmedNote)]
    [InlineData(MirrorProtocol.ErrMuseRefused, "Muse did not accept it.", "Muse did not accept it.")]
    [InlineData(MirrorProtocol.ErrMuseRefused, " ", MuseSend.RefusedNote)]
    public void TheMuseCodesAreWordedFromTheDesksOwnSentences(string code, string? detail, string expected) =>
        Assert.Equal(expected, RemoteControlChatSession.TypingRefusal(code, "Aria", detail));

    [Fact]
    public async Task ATurnWithAPictureNamesItsIdAndTheNearSideFetchesTheBytesByMedia()
    {
        var link = new Link(2, withPicture: true) { PictureBytes = Encoding.UTF8.GetBytes("pretend jpeg bytes") };
        await link.OpenAsync();

        var turn = link.Windows.Last().Turns[0];
        Assert.Equal(MirrorProtocol.AvatarIdOf(link.PictureBytes!), turn.Picture);

        var bytes = await link.Client.FetchMuseMediaAsync(Chat, turn.Picture!);

        Assert.Equal(link.PictureBytes, bytes);
        Assert.Equal(link.PictureBytes, await link.Client.FetchMuseMediaAsync(Chat, turn.Picture!));   // from the cache
        Assert.Equal(1, link.ToServer.Count(f => f.Type == MirrorProtocol.Media));                       // asked for once
    }

    [Fact]
    public async Task APictureTheDeskNoLongerHoldsLeavesTheTurnWithItsTextAndNoId()
    {
        var link = new Link(2, withPicture: true) { PictureBytes = null };
        await link.OpenAsync();
        await Task.Delay(200);
        await link.Server.TickAsync();

        Assert.All(link.Windows.Last().Turns, t => Assert.Null(t.Picture));
        Assert.Equal(2, link.Windows.Last().Turns.Count);
    }

    [Fact]
    public async Task OnlyAnIdThatWasOfferedOnATurnIsAnswered()
    {
        var link = new Link(2, withPicture: true) { PictureBytes = Encoding.UTF8.GetBytes("pretend jpeg bytes") };
        await link.OpenAsync();

        Assert.Null(await link.Client.FetchMuseMediaAsync(Chat, MirrorProtocol.AvatarIdOf(Encoding.UTF8.GetBytes("something else"))));
        Assert.Null(await link.Client.FetchMuseMediaAsync("muse:nobody", "x:1"));   // no machine serves that chat
    }

    [Fact]
    public async Task APictureResolvingOnAnAlreadySentRowReplacesItInPlaceAndTheLoadedPageSurvives()
    {
        var link = new Link(120, withPicture: true, gatePictures: true) { PictureBytes = Encoding.UTF8.GetBytes("pretend jpeg bytes") };
        await link.OpenAsync();
        Assert.All(link.Windows.Single().Turns, t => Assert.Null(t.Picture));   // rows first, no picture yet

        var older = await link.Client.LoadOlderAsync(Chat);
        Assert.Equal(50, older!.Count);

        link.PictureGate.SetResult();   // the pictures resolve a moment after
        await MuseWorld.WaitAsync(() =>
        {
            link.Server.TickAsync().GetAwaiter().GetResult();
            return link.Deltas.Any(d => d.Mode == RemoteMirrorClient.MirrorDelivery.Replace);
        });

        var replace = link.Deltas.First(d => d.Mode == RemoteMirrorClient.MirrorDelivery.Replace);
        Assert.Equal(99950, replace.From);                        // starts at the first row of the older page
        Assert.Equal(100, replace.Turns.Count);                   // the older page and the tail, in one piece
        Assert.All(replace.Turns, t => Assert.Equal(MirrorProtocol.AvatarIdOf(link.PictureBytes!), t.Picture));
        Assert.Single(link.Windows);                              // never refetched: nothing the near side holds was thrown away
        Assert.Equal(replace.Gen, link.Windows.Single().Gen);     // under the same generation
    }

    [Fact]
    public async Task ARowThatChangesInItsWordsAsWellAsItsPictureStillRestates()
    {
        var link = new Link(3, withPicture: true, gatePictures: true) { PictureBytes = Encoding.UTF8.GetBytes("pretend jpeg bytes") };
        await link.OpenAsync();
        link.Muse.Convo.Events[2] = link.Muse.Convo.Events[2].Replace("m2", "m2 edited");
        link.PictureGate.SetResult();
        await link.Muse.ChangeAsync("s1", () => link.Muse.Convo.Reads > 1);

        await MuseWorld.WaitAsync(() => { link.Server.TickAsync().GetAwaiter().GetResult(); return link.Windows.Count >= 2; });

        // The words changed, so the far side bumped the generation and the near side refetched the window: the
        // second window is a new generation and holds the edited row. The picture may resolve in the same
        // version or a moment later (which one depends on the scheduler, and Windows shows both), and when it
        // is a moment later it patches in place under the NEW generation. What must never happen is an
        // in-place patch under the generation the edited row was first sent in.
        var first = link.Windows[0];
        var second = link.Windows[1];
        Assert.True(second.Gen > first.Gen);
        Assert.Contains("m2 edited", second.Turns.Select(t => t.Text));
        Assert.DoesNotContain(link.Deltas, d => d.Mode == RemoteMirrorClient.MirrorDelivery.Replace && d.Gen == first.Gen);

        // And the end state is the one that matters: once things settle the edited row carries its picture, whether it
        // arrived in the second window or as a Replace under the second generation.
        IEnumerable<MirrorProtocol.MirrorTurn> Latest() => link.Windows.Skip(1).Concat(link.Deltas.Where(d => d.Gen == second.Gen)).SelectMany(x => x.Turns);
        await MuseWorld.WaitAsync(() => { link.Server.TickAsync().GetAwaiter().GetResult(); return Latest().Any(t => t.Text == "m2 edited" && t.Picture is not null); });
        // The latest copy of the row, not every copy: when the picture comes late the second window's own copy of
        // the row is still pictureless, and the Replace that follows supersedes it.
        Assert.Equal(MirrorProtocol.AvatarIdOf(link.PictureBytes!), Latest().Last(t => t.Text == "m2 edited").Picture);
    }

    // Nothing the chat says reaches a log. A title, a message, a picture label and a sent text go through the
    // whole peer path (open, an older page, a row that changes in its words, a picture, two sends, a media miss),
    // and every sink that path writes to must be free of them: the near client's Log, the far server's three
    // log seams, and MirrorLog itself, which is what lands in mirror-log.txt. The control first: the markers
    // do reach the near side, so a clean log means clean and not that nothing travelled.
    [Fact]
    public async Task No_chat_text_title_or_picture_label_reaches_any_peer_log()
    {
        const string title = "ZQTITLE7f31", msg = "ZQMSG7f31", pic = "ZQPIC7f31", sent = "ZQSENT7f31", edit = "ZQEDIT7f31";
        var link = new Link(120, withPicture: true, gatePictures: true, title: title) { PictureBytes = Encoding.UTF8.GetBytes("pretend jpeg bytes") };
        link.Muse.Convo.Events.Clear();
        link.Muse.Convo.Extra = ",\"resources\":[{\"kind\":\"image\",\"label\":\"" + pic + "\",\"mime_type\":\"image/png\",\"uri\":\"sandbox://workspace/a.png\"}]";
        for (var i = 0; i < 120; i++) link.Muse.Convo.Say(i % 2 == 0 ? "message.user" : "message.assistant", msg + i);

        var logs = new List<string>();
        void Keep(string what, string detail) { lock (logs) logs.Add(what + " " + detail); }
        link.Client.Log = Keep;
        link.Server.GapLog = Keep;
        link.Server.QuietLog = Keep;
        link.Server.FileLog = Keep;
        Action<string, string> heard = Keep;
        MirrorLog.Heard += heard;
        try
        {
            await link.OpenAsync();
            await link.Client.LoadOlderAsync(Chat);

            link.Muse.Convo.Events[119] = link.Muse.Convo.Events[119].Replace(msg + "0", edit);   // a row changes in its words
            link.PictureGate.SetResult();
            await link.Muse.ChangeAsync("s1", () => link.Muse.Convo.Reads > 1);
            IEnumerable<MirrorProtocol.MirrorTurn> Held() => link.Windows.Concat(link.Deltas).SelectMany(x => x.Turns);
            await MuseWorld.WaitAsync(() => { link.Server.TickAsync().GetAwaiter().GetResult(); return Held().Any(t => t.Picture is not null); });

            var turn = Held().First(t => t.Picture is not null);
            Assert.NotNull(await link.Client.FetchMuseMediaAsync(Chat, turn.Picture!));
            Assert.Null(await link.Client.FetchMuseMediaAsync(Chat, MirrorProtocol.AvatarIdOf(Encoding.UTF8.GetBytes("never offered"))));

            await link.Client.SendInputDetailedAsync(Chat, sent);   // confirmed
            link.Muse.Reply = false;
            await link.Client.SendInputDetailedAsync(Chat, sent);   // refused
        }
        finally { MirrorLog.Heard -= heard; }

        Assert.Contains(link.Windows.SelectMany(x => x.Turns), t => t.Text.Contains(msg, StringComparison.Ordinal));   // control: the text did travel

        string[] all;
        lock (logs) all = logs.ToArray();
        Assert.NotEmpty(all);   // control: the sinks were live
        foreach (var mark in new[] { title, msg, pic, sent, edit })
            Assert.DoesNotContain(all, line => line.Contains(mark, StringComparison.Ordinal));
    }

    // The QA probe's own loop, against a real far server: counts only, and no word of the chat.
    [Fact]
    public async Task TheProbeWalksAChatBackToRowZeroAndPrintsOnlyNumbers()
    {
        var link = new Link(120, withPicture: true) { PictureBytes = Encoding.UTF8.GetBytes("pretend jpeg bytes") };
        await link.Client.AskWhatTheyHaveAsync(new[] { Far });
        var printed = new List<string>();
        var failed = new List<string>();

        var code = await PeerProbeMuse.RunAsync(link.Client, new PeerProbeMuse.Request(Chat, null), printed.Add, failed.Add);

        Assert.Equal(0, code);
        Assert.Empty(failed);
        Assert.Contains("entry kind=chat send=on parked=no", printed);
        Assert.Contains("window turns=50 first_index=100000 last_index=100049", printed);
        Assert.Contains("window pictures=50", printed);
        Assert.Contains(printed, l => l.StartsWith("picture fetched=yes bytes=18 sha256="));
        Assert.Contains("older pages=1 rows=120 renumbers=1 reached_start=yes oldest_index=0", printed);
        Assert.DoesNotContain(printed, l => l.Contains("m1") && !l.StartsWith("older") && !l.StartsWith("window"));   // no chat text
    }

    [Fact]
    public async Task TheProbeSendsOnlyWhenAskedAndPrintsOnlyTheOutcome()
    {
        var link = new Link(2);
        await link.Client.AskWhatTheyHaveAsync(new[] { Far });
        var printed = new List<string>();

        var code = await PeerProbeMuse.RunAsync(link.Client, new PeerProbeMuse.Request(Chat, "hi"), printed.Add, _ => { });

        Assert.Equal(0, code);
        Assert.Contains("send outcome=sent", printed);
        Assert.Equal(1, link.Inputs());

        var quiet = await PeerProbeMuse.RunAsync(link.Client, new PeerProbeMuse.Request(Chat, null), _ => { }, _ => { });
        Assert.Equal(0, quiet);
        Assert.Equal(1, link.Inputs());   // no send without the text
    }

    [Fact]
    public async Task TheProbeSaysSoWhenTheFarDesktopNeverAnswersTheOpen()
    {
        var link = new Link(2);
        await link.Client.AskWhatTheyHaveAsync(new[] { Far });
        link.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);
        link.DropReplies = true;
        var failed = new List<string>();

        Assert.Equal(1, await PeerProbeMuse.RunAsync(link.Client, new PeerProbeMuse.Request(Chat, null), _ => { }, failed.Add));
        Assert.StartsWith($"no live view of {Chat} after ", failed.Single());
    }

    // Two requests for the same chat from one peer, both past the "nothing held yet" check before either has
    // stored its hold: the second to store finds the first's and gives its own share of the thread back.
    private sealed class BarrierHost(IMuseRemoteHost inner) : IMuseRemoteHost
    {
        public Barrier? Armed;
        public bool Available => inner.Available;
        public bool SendEnabled => inner.SendEnabled;
        public byte[]? Picture(string hash) => inner.Picture(hash);
        public MuseRemoteThread? Acquire(string key)
        {
            Armed?.SignalAndWait(TimeSpan.FromSeconds(10));
            return inner.Acquire(key);
        }
    }

    [Fact]
    public async Task TwoRequestsRacingForTheSameHoldLeaveOneHoldAndNoLeakedShare()
    {
        BarrierHost? barrier = null;
        var link = new Link(2, wrapHost: h => barrier = new BarrierHost(h));
        await link.OpenAsync();
        MirrorProtocol.MirrorFrame fetch;
        lock (link.ToServer) fetch = link.ToServer.First(f => f.Type == MirrorProtocol.Fetch);
        barrier!.Armed = new Barrier(2);

        await Task.WhenAll(
            Task.Run(() => link.Server.HandleAsync("peerB", fetch)),
            Task.Run(() => link.Server.HandleAsync("peerB", fetch)));

        var thread = link.Host.Acquire(Chat)!;
        Assert.Equal(3, thread.Holders);   // near's hold, peerB's one hold, and this probe: the raced share was given back
        thread.Release();
    }

    // The far server waits for a chat's first read rather than answering an empty one. The read is held open
    // until the server has looked at its clock for the third time since the read began, which it can only have
    // done by going round the wait loop, so the order is forced and no sleep is involved.
    private sealed class HeldGateway(IMuseGateway inner, Task gate, Action entered) : IMuseGateway
    {
        public async Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        {
            entered();
            await gate.WaitAsync(ct);
            return await inner.RequestAsync(request, ct);
        }
        public IAsyncEnumerable<System.Text.Json.JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => inner.SubscribeAsync(request, ct);
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task TheFarServerWaitsForTheFirstReadAndThenAnswersWithTheRows()
    {
        var link = new Link(3);
        await link.Client.AskWhatTheyHaveAsync(new[] { Far });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = 0;
        var clocks = 0;
        link.Muse.Override = new HeldGateway(link.Muse.Gw!, gate.Task, () => Interlocked.Increment(ref read));
        link.OnClock = () => { if (Volatile.Read(ref read) > 0 && Interlocked.Increment(ref clocks) == 3) gate.TrySetResult(); };

        Assert.True(await link.Client.OpenAsync(Chat));

        Assert.Equal(["m0", "m1", "m2"], link.Windows.Single().Turns.Select(t => t.Text));
    }

    [Fact]
    public async Task AnOlderPageThatDoesNotDecodeIsLoggedAsSuchAndAddsNothing()
    {
        var link = new Link(120);
        await link.OpenAsync();
        var log = new List<string>();
        link.Client.Log = (what, detail) => log.Add(what + " " + detail);
        // The bytes are replaced and the transfer's own digest recomputed, so the page arrives intact and verified and is
        // only the wrong shape: the failure under test is the decode, not the transfer.
        byte[] garbage = [1, 2, 3];
        link.Rewrite = f => f.Payload is { Length: > 0 }
            ? f with { Payload = garbage, PayloadVerified = true, Fields = new Dictionary<string, string>(f.Fields) { ["H"] = MirrorProtocol.Hash(garbage) } }
            : f;

        Assert.Null(await link.Client.LoadOlderAsync(Chat));

        Assert.Contains(log, l => l.StartsWith("older-failed ") && l.Contains("undecodable payload bytes=3"));
        Assert.True(link.Client.HasMore(Chat));   // nothing was consumed: a later try can still page
    }

    // A cold far desk can take longer to answer an older page than the near side waits. The load then ends with
    // nothing, and that must not end scrollback: the backlog offset is untouched, so there is still more and the
    // next scroll asks again and is served. The silence is forced (the far side's replies are dropped) rather than
    // waited for.
    [Fact]
    public async Task AnOlderLoadThatTimesOutLeavesMoreToLoadAndTheNextAskIsServed()
    {
        var link = new Link(120);
        await link.OpenAsync();
        Assert.True(link.Client.HasMore(Chat));
        var log = new List<string>();
        link.Client.Log = (what, detail) => log.Add(what + " " + detail);
        link.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);
        link.DropReplies = true;

        Assert.Null(await link.Client.LoadOlderAsync(Chat));   // the far side never answered in time

        Assert.Contains(log, l => l.StartsWith("older-failed ") && l.Contains("ok=False"));
        Assert.True(link.Client.HasMore(Chat));                // still more: nothing was consumed
        Assert.Equal(100000, link.Client.BacklogOf(Chat));     // and the offset is where it was

        link.DropReplies = false;
        link.Client.TimeoutOverrideForTests = null;
        var page = await link.Client.LoadOlderAsync(Chat);

        Assert.Equal(50, page!.Count);                         // the retry is served
        Assert.True(link.Client.BacklogOf(Chat) < 100000);
    }

    // Walking back to row 0 renumbers the chat, and the client answers by refetching the tail, which lands after the
    // null page. The probe waits for that window (polling every 50 ms), and the order is forced here: the refetch is
    // held, and the probe's wait is what lets it go, so the window can only arrive after the probe has started waiting.
    [Fact]
    public async Task TheProbeWaitsForTheRenumberedWindowWhenItLandsAfterTheNullPage()
    {
        var link = new Link(60);
        await link.Client.AskWhatTheyHaveAsync(new[] { Far });
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tails = 0;
        link.BeforeServe = async f =>
        {
            // The first tail is the probe's open; the one after the walk reaches the start is the refetch.
            if (f.Type == MirrorProtocol.Fetch && f.Get("w") == "tail" && Interlocked.Increment(ref tails) == 2) await held.Task;
        };
        var waits = 0;
        var printed = new List<string>();

        var code = await PeerProbeMuse.RunAsync(link.Client, new PeerProbeMuse.Request(Chat, null), printed.Add, _ => { },
            pause: _ => { Interlocked.Increment(ref waits); held.TrySetResult(); return Task.Delay(5); });

        Assert.Equal(0, code);
        Assert.True(waits >= 1);   // the window was not there when the null page came back
        Assert.Contains(printed, l => l.StartsWith("older ") && l.Contains("renumbers=1") && l.Contains("reached_start=yes") && l.Contains("oldest_index=0"));
    }

    // One picture asked for twice while the first ask is out (a Replace and the page that carries the same row) is
    // one request. The first is held on the near side until both asks are in, so the order is forced.
    [Fact]
    public async Task OnePictureAskedForTwiceWhileTheFirstAskIsOutIsOneMediaRequest()
    {
        var link = new Link(2, withPicture: true) { PictureBytes = Encoding.UTF8.GetBytes("pretend jpeg bytes") };
        await link.OpenAsync();
        var id = link.Windows.Single().Turns.First(t => t.Picture is not null).Picture!;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.BeforeServe = f => f.Type == MirrorProtocol.Media ? held.Task : Task.CompletedTask;
        int Medias() { lock (link.ToServer) return link.ToServer.Count(f => f.Type == MirrorProtocol.Media); }

        var first = link.Client.FetchMuseMediaAsync(Chat, id);
        await MuseWorld.WaitAsync(() => Medias() == 1);   // the first ask is out and held
        var second = link.Client.FetchMuseMediaAsync(Chat, id);
        held.SetResult();

        Assert.Equal(link.PictureBytes, await first);
        Assert.Equal(link.PictureBytes, await second);
        Assert.Equal(1, Medias());
        Assert.Equal(link.PictureBytes, await link.Client.FetchMuseMediaAsync(Chat, id));   // and later asks come from the cache
        Assert.Equal(1, Medias());
    }

    // A shared ask that fails stays retryable: both waiters get the failure, the in-flight entry is gone, and a later
    // ask sends a fresh request that succeeds. The first request is made to time out (the far side's replies dropped).
    [Fact]
    public async Task AFailedSharedPictureAskFailsEveryWaiterAndALaterAskSendsAFreshRequest()
    {
        var link = new Link(2, withPicture: true) { PictureBytes = Encoding.UTF8.GetBytes("pretend jpeg bytes") };
        await link.OpenAsync();
        var id = link.Windows.Single().Turns.First(t => t.Picture is not null).Picture!;
        int Medias() { lock (link.ToServer) return link.ToServer.Count(f => f.Type == MirrorProtocol.Media); }
        link.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);
        link.DropReplies = true;
        // The first request is held on the near side until the second ask has joined it. Its deadline is set before
        // the send, so once the hold opens the wait ends at once and fails: no clock decides whether the second ask
        // arrives before the first one's failure.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.BeforeServe = f => f.Type == MirrorProtocol.Media ? held.Task : Task.CompletedTask;

        var first = link.Client.FetchMuseMediaAsync(Chat, id);
        await MuseWorld.WaitAsync(() => Medias() == 1);
        var second = link.Client.FetchMuseMediaAsync(Chat, id);   // shares the first
        held.SetResult();
        Assert.Null(await first);
        Assert.Null(await second);
        Assert.Equal(1, Medias());

        link.DropReplies = false;
        link.Client.TimeoutOverrideForTests = null;
        Assert.Equal(link.PictureBytes, await link.Client.FetchMuseMediaAsync(Chat, id));   // not stuck on the failure
        Assert.Equal(2, Medias());                                                         // a second request, sent fresh
    }

    // A FETCH for an older page waits on the far gateway while the same peer's UNWATCH is served. The hold the watch
    // and the fetch share goes with the UNWATCH, and the FETCH finishing afterwards takes nothing back: the thread
    // ends with no holder and makes no further read, however long the clock runs on. This passed on the code as it
    // was before the test existed: it pins the behaviour, it is not the test of a fix.
    [Fact]
    public async Task AnUnwatchServedWhileAnOlderFetchIsHeldEndsTheThreadAndTheFetchTakesNothingBack()
    {
        var link = new Link(120);
        await link.OpenAsync();
        Assert.Equal(1, link.Host.Count);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        link.Muse.Override = new HeldGateway(link.Muse.Gw!, gate.Task, () => Interlocked.Increment(ref entered));

        var older = link.Client.LoadOlderAsync(Chat);          // the FETCH is at the far gateway, held
        await MuseWorld.WaitAsync(() => Volatile.Read(ref entered) > 0);
        await link.Client.CloseAsync(Chat);                    // the UNWATCH is served meanwhile
        Assert.Equal(0, link.Host.Count);                      // the thread went with the last hold

        gate.SetResult();
        await older;
        var reads = link.Muse.Convo.Reads;
        link.Muse.Clock.Tick(TimeSpan.FromSeconds(120));       // far longer than any safety interval
        link.Muse.Clock.Tick(TimeSpan.FromSeconds(120));
        await Task.Yield();

        Assert.Equal(0, link.Host.Count);                      // finishing the fetch did not take a hold back
        Assert.Equal(reads, link.Muse.Convo.Reads);            // and nothing reads on behalf of nobody
    }

    [Fact]
    public async Task TheProbeSaysWhenARouteIsNotAMuseEntry()
    {
        var link = new Link(2);
        await link.Client.AskWhatTheyHaveAsync(new[] { Far });
        var failed = new List<string>();

        Assert.Equal(1, await PeerProbeMuse.RunAsync(link.Client, new PeerProbeMuse.Request("muse:nobody", null), _ => { }, failed.Add));
        Assert.Contains("not a Muse entry", failed[0]);
    }

    [Fact]
    public async Task TheProbeReportsARefusedSend()
    {
        var link = new Link(2, sendOn: false);
        await link.Client.AskWhatTheyHaveAsync(new[] { Far });
        var printed = new List<string>();

        var code = await PeerProbeMuse.RunAsync(link.Client, new PeerProbeMuse.Request(Chat, "hi"), printed.Add, _ => { });

        Assert.Equal(1, code);
        Assert.Contains("send outcome=muse-send-off", printed);
        Assert.Contains("entry kind=chat send=off parked=no", printed);
    }

    // QA saw paging stop at random on a real chat: a page of Muse's history can be made of events that are not
    // messages, and an empty answer for it read to the near side as the start of the chat. The thread looks past
    // such pages now (and the far side says `more` when an answer is empty with more behind it); this walks the
    // shape end to end with the real client. Oldest 10 messages, then 120 other events, then the newest 60.
    [Fact]
    public async Task APageOfHistoryWithNoMessageInItIsLookedPastNotAnsweredAsTheStart()
    {
        var link = new Link(0);
        for (var i = 0; i < 10; i++) link.Muse.Convo.Say(i % 2 == 0 ? "message.user" : "message.assistant", "old" + i);
        for (var i = 0; i < 120; i++) link.Muse.Convo.Say("tool.progress", "t" + i);
        for (var i = 0; i < 60; i++) link.Muse.Convo.Say(i % 2 == 0 ? "message.user" : "message.assistant", "new" + i);
        var log = new List<string>();
        link.Client.Log = (what, detail) => log.Add(what);
        await link.OpenAsync();
        Assert.Equal(50, link.Windows.Single().Turns.Count);

        var pages = new List<int>();
        for (var guard = 0; guard < 10 && link.Client.HasMore(Chat); guard++)
        {
            var page = await link.Client.LoadOlderAsync(Chat);
            if (page is null) break;
            Assert.NotEmpty(page);   // never an empty page while there is more behind it
            pages.Add(page.Count);
        }

        await MuseWorld.WaitAsync(() => link.Windows.Count == 2);   // the last page reached the start: renumbered
        Assert.Equal(70, link.Windows[1].Turns.Count);               // every message of the chat, none lost behind the gap
        Assert.Equal("old0", link.Windows[1].Turns[0].Text);
        Assert.Contains("older-renumbered", log);
    }

    [Fact]
    public async Task AnOlderLoadThatTheFarDesktopNeverAnswersSaysWhyInTheLog()
    {
        var link = new Link(120);
        var log = new List<(string What, string Detail)>();
        link.Client.Log = (what, detail) => log.Add((what, detail));
        await link.OpenAsync();
        link.Client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(200);
        link.DropReplies = true;

        Assert.Null(await link.Client.LoadOlderAsync(Chat));

        var failure = Assert.Single(log, l => l.What == "older-failed");
        Assert.Contains("ok=False", failure.Detail);
    }
}
