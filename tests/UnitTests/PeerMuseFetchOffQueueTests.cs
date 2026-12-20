using System.Text.Json;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-521: a read of a Muse chat can wait on the far desk's gateway. The link hands messages to the host one at a
// time, so a FETCH served inline holds every frame behind it. The read here is held on a gate (a cold first read),
// a roster request is delivered behind it, and the roster has to be answered while the read is still held.
public class PeerMuseFetchOffQueueTests
{
    private const string Peer = "mini";
    private const string Chat = "muse:main";

    private sealed class GateGateway(IMuseGateway inner, Task gate) : IMuseGateway
    {
        public async Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            return await inner.RequestAsync(request, ct);
        }
        public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct) => inner.SubscribeAsync(request, ct);
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ARosterRequestIsAnsweredWhileAMuseReadIsHeldOnTheGateway()
    {
        var world = new MuseRemoteThreadTests.World(3, Chat);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Override = new GateGateway(world.Gw!, gate.Task);
        var host = new MuseRemoteThreads(() => true, () => true, _ => new MuseRemoteThread.Seams(
            () => world.Override ?? world.Gw, () => true, () => "0123456789abcdef", () => world.Signal,
            on => { world.Changed = on; return new Nothing(); }, () => world.Clock.Now, world.Clock.Delay,
            (_, _) => Task.FromResult<string?>(null), TimeSpan.FromSeconds(30)));
        var sent = new List<string>();
        var server = new RemoteMirrorServer(".claude", new RemoteMirrorServer.Seams(
            (_, line) => { lock (sent) sent.Add(MirrorProtocol.TryParseFrame(line)!.Id); return Task.FromResult(true); },
            () => new List<(string, SessionStatus)>(), () => new List<AgentRoster.Entry>(),
            _ => true, _ => true, (_, _) => Task.FromResult(true),
            PeerAllowed: _ => true, UserConfigDirs: () => Array.Empty<string>(),
            MuseSessions: () => new List<(string, SessionStatus)> { (Chat, new SessionStatus { Source = SessionSource.Muse, Title = "Aria", State = "idle" }) },
            MuseHost: host));
        var peerHost = new PeerMirrorHost();
        peerHost.Bind(new RemoteMirrorClient(".claude", new RemoteMirrorClient.Seams((_, _) => Task.FromResult(true))), server);

        Task Deliver(string type, string id, Dictionary<string, string>? fields = null) =>
            peerHost.DeliverAsync(Peer, PeerProtocol.Message(PeerProtocol.Fetch, PeerProtocol.NewId(),
                body: PeerProtocol.BodyOf(MirrorProtocol.BuildFrame(type, id, fields))));
        async Task<bool> SentAsync(string id)
        {
            for (var i = 0; i < 1000; i++) { lock (sent) if (sent.Contains(id)) return true; await Task.Delay(5); }
            return false;
        }

        // The link's queue: one message is finished with before the next is delivered.
        var queue = Task.Run(async () =>
        {
            await Deliver(MirrorProtocol.Fetch, "f1", new() { ["n"] = MirrorProtocol.Encode(Chat), ["w"] = "tail" });
            await Deliver(MirrorProtocol.Hello, "h1");
        });

        Assert.True(await SentAsync("h1"), "the roster waited for the held Muse read");
        Assert.False(gate.Task.IsCompleted);
        lock (sent) Assert.DoesNotContain("f1", sent);   // the read is still held

        gate.SetResult();
        Assert.True(await SentAsync("f1"));   // and is answered once the gateway answers
        await queue;
    }

    private sealed class Nothing : IDisposable { public void Dispose() { } }
}
