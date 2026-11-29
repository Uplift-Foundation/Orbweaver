using System.Text;
using Xunit;
using static Orbweaver.Tests.ScriptedMuseGateway;
using MuseWorld = Orbweaver.Tests.MuseRemoteThreadTests.World;

namespace Orbweaver.Tests;

// CB-521 round 2: the far desktop serving a Muse chat to a paired peer, over the real MuseRemoteThreads and a
// fake Muse gateway. Frames are read back the way the near side reads them.
public class MuseOverPeerChatTests
{
    private const string Peer = "mini";
    private const string Chat = "muse:main";

    private sealed class Rig
    {
        public readonly MuseWorld Muse;
        public readonly List<MirrorProtocol.MirrorFrame> Sent = new();
        public readonly MuseRemoteThreads Host;
        public readonly RemoteMirrorServer Server;
        public bool Available = true;
        public DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        public Rig(int events = 3, string key = Chat, bool sendOn = true)
        {
            Muse = new MuseWorld(events, key) { Reply = sendOn };
            Host = new MuseRemoteThreads(() => Available, () => Muse.Reply, _ => new MuseRemoteThread.Seams(
                () => Muse.Gw, () => Muse.Reply, () => "0123456789abcdef", () => Muse.Signal,
                on => { Muse.Changed = on; return new Off(Muse); }, () => Muse.Clock.Now, Muse.Clock.Delay,
                (_, _) => Task.FromResult<string?>(null), TimeSpan.FromSeconds(30)));
            Server = new RemoteMirrorServer("acct", new RemoteMirrorServer.Seams(
                (_, frame) => { lock (Sent) Sent.Add(MirrorProtocol.TryParseFrame(frame)!); return Task.FromResult(true); },
                () => new List<(string, SessionStatus)>(), () => new List<AgentRoster.Entry>(),
                _ => true, _ => true, (_, _) => Task.FromResult(true),
                PeerAllowed: _ => true, UserConfigDirs: () => Array.Empty<string>(),
                MuseHost: Host))
            { Now = () => Now };
        }

        private sealed class Off(MuseWorld w) : IDisposable { public void Dispose() { w.Unsubscribed++; w.Changed = null; } }

        public Task Send(string type, string id, Dictionary<string, string>? fields = null, byte[]? payload = null) =>
            Server.HandleAsync(Peer, MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(type, id, fields ?? new(), payload))!);

        // The thread this server holds for the chat, read without keeping it.
        public List<TranscriptWatch.WireLine> Lines(string route = Chat)
        {
            var thread = Host.Acquire(route)!;
            try { return thread.Current().Lines.ToList(); } finally { thread.Release(); }
        }

        public static Dictionary<string, string> Named(string route, params (string K, string V)[] more)
        {
            var d = new Dictionary<string, string> { ["n"] = MirrorProtocol.Encode(route) };
            foreach (var (k, v) in more) d[k] = v;
            return d;
        }

        public MirrorProtocol.MirrorFrame Reply(string id)
        {
            lock (Sent) return Sent.First(f => f.Id == id);
        }

        public List<MirrorProtocol.MirrorFrame> All() { lock (Sent) return Sent.ToList(); }

        public static List<MirrorProtocol.MirrorTurn> Turns(MirrorProtocol.MirrorFrame chunk) =>
            MirrorProtocol.DecodeTurns(chunk.Payload!)!.ToList();
    }

    [Fact]
    public async Task ATailIsTheNewestRowsNumberedFromTheThreadsBase()
    {
        var rig = new Rig(3);
        await rig.Send(MirrorProtocol.Fetch, "f1", Rig.Named(Chat, ("w", "tail")));

        var reply = rig.Reply("f1");
        Assert.Equal(["m0", "m1", "m2"], Rig.Turns(reply).Select(t => t.Text));
        Assert.Equal(["user", "assistant", "user"], Rig.Turns(reply).Select(t => t.Role));
        Assert.Equal("0", reply.Get("wfrom"));
        Assert.Equal("3", reply.Get("wto"));
        Assert.Equal("3", reply.Get("flen"));
        Assert.Equal("0", reply.Get("gen"));
    }

    [Fact]
    public async Task ALongChatIsNumberedFromOneHundredThousandAndLoadsOlderBelowIt()
    {
        var rig = new Rig(120);
        await rig.Send(MirrorProtocol.Fetch, "t", Rig.Named(Chat, ("w", "tail")));
        Assert.Equal("100000", rig.Reply("t").Get("wfrom"));
        Assert.Equal("100050", rig.Reply("t").Get("wto"));

        await rig.Send(MirrorProtocol.Fetch, "o", Rig.Named(Chat, ("from", "99900"), ("to", "100000")));

        var older = rig.Reply("o");
        Assert.Equal("99950", older.Get("wfrom"));
        Assert.Equal("100000", older.Get("wto"));
        Assert.Equal(50, Rig.Turns(older).Count);
        Assert.Equal("m20", Rig.Turns(older)[0].Text);
    }

    [Fact]
    public async Task LoadingOlderToTheStartRestatesTheWholeChatInTheNewNumberingUnderANewGeneration()
    {
        var rig = new Rig(60);
        await rig.Send(MirrorProtocol.Fetch, "t", Rig.Named(Chat, ("w", "tail")));
        await rig.Send(MirrorProtocol.Watch, "w1", Rig.Named(Chat));

        await rig.Send(MirrorProtocol.Fetch, "o", Rig.Named(Chat, ("from", "99000"), ("to", "100000")));

        var reply = rig.Reply("o");
        Assert.Equal("0", reply.Get("wfrom"));
        Assert.Equal("60", reply.Get("wto"));
        Assert.Equal("1", reply.Get("gen"));
        Assert.Equal(60, Rig.Turns(reply).Count);

        var sent = rig.All().Count;
        await rig.Server.TickAsync();
        Assert.Equal(sent, rig.All().Count);   // nothing left to restate
    }

    [Fact]
    public async Task ARangePastTheHeldRowsIsEmptyAndAnInnerRangeIsExactAndTheGenerationIsKept()
    {
        var rig = new Rig(3);
        await rig.Send(MirrorProtocol.Fetch, "t", Rig.Named(Chat, ("w", "tail")));

        await rig.Send(MirrorProtocol.Fetch, "o", Rig.Named(Chat, ("from", "7"), ("to", "9")));
        await rig.Send(MirrorProtocol.Fetch, "p", Rig.Named(Chat, ("from", "1"), ("to", "2")));

        Assert.Empty(Rig.Turns(rig.Reply("o")));
        Assert.Equal(["m1"], Rig.Turns(rig.Reply("p")).Select(t => t.Text));
        Assert.Equal("0", rig.Reply("o").Get("gen"));
    }

    [Fact]
    public async Task ANewRowIsPushedAsADeltaAfterTheWatchAndNothingIsPushedWhenNothingMoved()
    {
        var rig = new Rig(3);
        await rig.Send(MirrorProtocol.Fetch, "t", Rig.Named(Chat, ("w", "tail")));
        await rig.Send(MirrorProtocol.Watch, "w1", Rig.Named(Chat));
        var before = rig.All().Count;

        await rig.Server.TickAsync();
        Assert.Equal(before, rig.All().Count);   // quiet

        rig.Muse.Convo.Say("message.assistant", "fresh");
        await rig.Muse.ChangeAsync("s1", () => rig.Lines().Count == 4);
        await rig.Server.TickAsync();

        var delta = rig.All().Last(f => f.Get("sub") == "w1");
        Assert.Equal(["fresh"], Rig.Turns(delta).Select(t => t.Text));
        Assert.Equal("3", delta.Get("wfrom"));
        Assert.Equal("4", delta.Get("wto"));
        Assert.Equal("0", delta.Get("gen"));
    }

    [Fact]
    public async Task ARowChangedAfterItWasSentBumpsTheGenerationSoTheNearSideRefetches()
    {
        var rig = new Rig(3);
        await rig.Send(MirrorProtocol.Fetch, "t", Rig.Named(Chat, ("w", "tail")));
        await rig.Send(MirrorProtocol.Watch, "w1", Rig.Named(Chat));

        rig.Muse.Convo.Events[2] = rig.Muse.Convo.Events[2].Replace("m2", "m2 edited");
        await rig.Muse.ChangeAsync("s1", () => rig.Lines()[2].Text == "m2 edited");
        await rig.Server.TickAsync();

        Assert.Equal("1", rig.All().Last(f => f.Get("sub") == "w1").Get("gen"));
    }

    [Fact]
    public async Task AnUnwatchReleasesTheThreadAndALapsedWatchIsExpired()
    {
        var rig = new Rig(3);
        await rig.Send(MirrorProtocol.Fetch, "t", Rig.Named(Chat, ("w", "tail")));
        await rig.Send(MirrorProtocol.Watch, "w1", Rig.Named(Chat));
        Assert.True(rig.Server.Busy);
        await rig.Send(MirrorProtocol.Unwatch, "w1");
        Assert.False(rig.Server.Busy);
        Assert.Equal(1, rig.Muse.Unsubscribed);
    }

    [Fact]
    public async Task AFetchAloneIsHeldBrieflyThenLetGo()
    {
        var rig = new Rig(3);
        await rig.Send(MirrorProtocol.Fetch, "t", Rig.Named(Chat, ("w", "tail")));
        Assert.True(rig.Server.Busy);

        rig.Now += TimeSpan.FromSeconds(MirrorProtocol.WatchTtlSeconds + 1);
        await rig.Server.TickAsync();

        Assert.False(rig.Server.Busy);
    }

    [Fact]
    public async Task AChatThePeerCannotBeServedIsRefusedAsNoSession()
    {
        var rig = new Rig(3) { Available = false };
        await rig.Send(MirrorProtocol.Fetch, "f", Rig.Named(Chat, ("w", "tail")));
        await rig.Send(MirrorProtocol.Watch, "w", Rig.Named(Chat));
        Assert.Equal(MirrorProtocol.ErrNoSession, rig.Reply("f").Get("code"));
        Assert.Equal(MirrorProtocol.ErrNoSession, rig.Reply("w").Get("code"));
    }

    [Fact]
    public async Task ASendIsMadeOnceAndARepeatOfTheSameFrameIsAnsweredWithoutSendingAgain()
    {
        var rig = new Rig(2);
        await rig.Send(MirrorProtocol.Fetch, "t", Rig.Named(Chat, ("w", "tail")));
        var streams = 0;
        rig.Muse.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? rig.Muse.Convo.History(r) : Ok("{}"),
            (_, _) => { Interlocked.Increment(ref streams); return ScriptedMuseGateway.One("{\"ok\":true}"); });
        var text = Encoding.UTF8.GetBytes("hello");

        await rig.Send(MirrorProtocol.Input, "i1", Rig.Named(Chat), text);
        await rig.Send(MirrorProtocol.Input, "i1", Rig.Named(Chat), text);

        Assert.Equal(1, streams);
        Assert.Equal(2, rig.All().Count(f => f.Id == "i1" && f.Type == MirrorProtocol.Ok));
    }

    [Fact]
    public async Task ARepeatAfterTenMinutesIsATrulyNewSend()
    {
        var rig = new Rig(2);
        var streams = 0;
        rig.Muse.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? rig.Muse.Convo.History(r) : Ok("{}"),
            (_, _) => { Interlocked.Increment(ref streams); return ScriptedMuseGateway.One("{\"ok\":true}"); });
        var text = Encoding.UTF8.GetBytes("hello");

        await rig.Send(MirrorProtocol.Input, "i1", Rig.Named(Chat), text);
        rig.Now += RemoteMirrorServer.MuseInputMemory + TimeSpan.FromSeconds(1);
        await rig.Send(MirrorProtocol.Input, "i1", Rig.Named(Chat), text);

        Assert.Equal(2, streams);
    }

    [Fact]
    public async Task ASendWithTheSwitchOffIsRefusedBeforeAnyGatewayCall()
    {
        var rig = new Rig(2, sendOn: false);
        await rig.Send(MirrorProtocol.Input, "i1", Rig.Named(Chat), Encoding.UTF8.GetBytes("hello"));

        var err = rig.Reply("i1");
        Assert.Equal(MirrorProtocol.ErrMuseSendOff, err.Get("code"));
        Assert.Equal(MuseSend.OffNote, err.Text("msg"));
        Assert.Empty(rig.Muse.Gw!.Requests.Where(r => !r.Path.StartsWith("/chat/history")));
    }

    [Fact]
    public async Task AnUnconfirmedSendIsReportedAsSuchAndNeverRetried()
    {
        var rig = new Rig(2);
        var streams = 0;
        rig.Muse.Gw = new ScriptedMuseGateway(r => r.Path.StartsWith("/chat/history") ? rig.Muse.Convo.History(r) : Ok("{}"),
            (_, _) => { Interlocked.Increment(ref streams); return ScriptedMuseGateway.NoRecords(); });

        await rig.Send(MirrorProtocol.Input, "i1", Rig.Named(Chat), Encoding.UTF8.GetBytes("hello"));
        await rig.Send(MirrorProtocol.Input, "i1", Rig.Named(Chat), Encoding.UTF8.GetBytes("hello"));

        Assert.Equal(1, streams);
        var errs = rig.All().Where(f => f.Id == "i1").ToList();
        Assert.All(errs, e => Assert.Equal(MirrorProtocol.ErrMuseUnconfirmed, e.Get("code")));
        Assert.Equal(MuseSend.UnconfirmedNote, errs[0].Text("msg"));
    }

    [Fact]
    public async Task ARefusedSendCarriesTheDesksOwnSentence()
    {
        var rig = new Rig(2);
        rig.Muse.Gw = null;
        await rig.Send(MirrorProtocol.Input, "i1", Rig.Named(Chat), Encoding.UTF8.GetBytes("hello"));
        var err = rig.Reply("i1");
        Assert.Equal(MirrorProtocol.ErrMuseRefused, err.Get("code"));
        Assert.Equal(MuseSend.NotConnectedNote, err.Text("msg"));
    }

    [Fact]
    public async Task ASendWithNoHostOrACorruptPayloadIsAnError()
    {
        var rig = new Rig(2) { Available = false };
        await rig.Send(MirrorProtocol.Input, "a", Rig.Named(Chat), Encoding.UTF8.GetBytes("hi"));
        Assert.Equal(MirrorProtocol.ErrNoSession, rig.Reply("a").Get("code"));

        var bad = MirrorProtocol.TryParseFrame(MirrorProtocol.BuildFrame(MirrorProtocol.Input, "b", Rig.Named(Chat), Encoding.UTF8.GetBytes("hi")))!
            with { PayloadVerified = false };
        await rig.Server.HandleAsync(Peer, bad);
        Assert.Equal(MirrorProtocol.ErrBadHash, rig.Reply("b").Get("code"));
    }

    [Fact]
    public void OnlyAMusePrefixIsAMuseRoute()
    {
        Assert.True(RemoteMirrorServer.IsMuseRoute("muse:task:J1"));
        Assert.False(RemoteMirrorServer.IsMuseRoute("sid:abc"));
        Assert.False(RemoteMirrorServer.IsMuseRoute(null));
    }

    [Fact]
    public void ARowIsTheSameRowWhateverItsTimeButNotWhateverItsPicture()
    {
        var a = TranscriptWatch.Line("assistant", "a cat", 100);
        Assert.True(RemoteMirrorServer.SameRow(a, a with { At = 999 }));
        Assert.False(RemoteMirrorServer.SameRow(a, a with { Img = new string('c', 64) }));   // a picture landing changes the row
        Assert.False(RemoteMirrorServer.SameRow(a, a with { Text = "a dog" }));
        Assert.False(RemoteMirrorServer.SameRow(a, a with { Role = "user" }));
        Assert.False(RemoteMirrorServer.SameRow(a, a with { Error = true }));
        Assert.False(RemoteMirrorServer.SameRow(a, a with { Cut = true }));
    }
}
