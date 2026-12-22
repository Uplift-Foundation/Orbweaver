using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-437: ending a session on another desk over the real link, with the real
// signer, the real gate and the far desk's real headless session source
// (RemoteControlSessions.LocalSessions over the assembly's scratch
// ORBWEAVER_STATUS_ROOT). Only the daemon stop and the terminate are faked, and
// the terminate kills a `sleep` this test started itself, so nothing on the
// machine running the suite is touched.
//
// And the older-far-side control: a desk with no end handler wired offers no
// End (EndOffered false, so its roster writes no `end`) and gives a forced
// request no reply at all, which the asker reports as no_answer rather than
// hanging or guessing.
//
// "Settings" because HeadlessSnapshot reads the per-CLI switches.
[Collection("Settings")]
public class PeerEndLoopbackTests : IDisposable
{
    private readonly List<PeerMirrorHost> _hosts = [];

    public void Dispose()
    {
        foreach (var host in _hosts) host.Dispose();
    }

    private async Task<(PeerLaunchClient Client, PeerMirrorHost Receiver)> Pair(
        Func<string, JsonElement, Task<PeerEndResult>>? endHandler, bool realWiring = false, TimeSpan? wait = null)
    {
        var receiver = new PeerMirrorHost();
        var sender = new PeerMirrorHost();
        _hosts.Add(receiver);
        _hosts.Add(sender);

        var client = new PeerLaunchClient(new PeerLaunchClient.Seams(
            sender.Link.SendAsync,
            () => [new PeerMachine("receiver", true)],
            PeerLaunchClient.SignerFor(m => PeerIdentity.PeerFor(m)?.Pin, message => PeerIdentity.SignAsync(message)),
            () => DateTimeOffset.UtcNow)
        {
            EndWait = wait ?? TimeSpan.FromSeconds(20),
            EndSign = PeerLaunchClient.EndSignerFor(m => PeerIdentity.PeerFor(m)?.Pin, message => PeerIdentity.SignAsync(message)),
        });

        if (realWiring) PeerSessions.ServeLaunchOn(receiver, null);
        else receiver.ServeLaunch(null, null, null, endHandler: endHandler);
        sender.ServeLaunch(null, null, client);

        PeerIdentity.Remember(new PeerIdentity.Peer(PeerIdentity.OwnPin(), "receiver"));
        PeerIdentity.Remember(new PeerIdentity.Peer(PeerIdentity.OwnPin(), MachineNames.Mine()));

        receiver.Link.Listen(0);
        Assert.True(await sender.Link.ConnectAsync("receiver", "127.0.0.1", receiver.Link.BoundPort,
            new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token));

        // ConnectAsync returns once the hello is sent, not once the receiver has
        // read it. Until it has, MayAsk refuses the sender and anything handed
        // to the receiver's side is dropped (CB-588).
        var named = Stopwatch.StartNew();
        while (!receiver.Link.IsConnected(MachineNames.Mine()))
        {
            Assert.True(named.Elapsed < TimeSpan.FromSeconds(10), "the receiver never read the sender's hello");
            await Task.Delay(10);
        }

        return (client, receiver);
    }

    [Fact]
    public async Task A_signed_end_ends_a_live_session_in_the_far_desks_real_snapshot()
    {
        OrbweaverSettings.ClaudeCodeEnabled = true;
        RemoteControlSessions.ForgetLocalSessionsForTests();

        var sessionId = "cb437-" + Guid.NewGuid().ToString("N");
        using var alive = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 120 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false }
            : new ProcessStartInfo("sleep", "120") { UseShellExecute = false })!;
        var statusFile = Path.Combine(StatusDirectory.Path(), sessionId + ".txt");
        Directory.CreateDirectory(StatusDirectory.Path());
        File.WriteAllText(statusFile, JsonSerializer.Serialize(new SessionStatus
        {
            State = "idle",
            Cwd = Path.GetTempPath(),
            SessionPid = alive.Id,
        }));

        var killed = new List<int>();
        var stops = 0;
        var ender = new SessionEnder(new SessionEnder.Seams(
            RemoteControlSessions.LocalSessions,
            SessionDependents.Of,
            () => new Dictionary<string, string>(),
            (_, _) => { Interlocked.Increment(ref stops); return false; },
            (pid, _) =>
            {
                lock (killed) killed.Add(pid);
                if (pid == alive.Id) alive.Kill();
            },
            ProcessLiveness.IsRunning,
            Task.Delay));
        var log = new List<string>();
        var server = new PeerEndServer(new PeerEndServer.Seams(
            PeerIdentity.PeerFor, PeerIdentity.OwnPin, () => DateTimeOffset.UtcNow,
            id => ender.EndAsync(id), line => { lock (log) log.Add(line); }));

        try
        {
            var (client, receiver) = await Pair(server.HandleAsync);
            Assert.True(receiver.EndOffered);

            var r = await client.EndAsync("receiver", RemoteMirrorServer.RouteFor(sessionId), CancellationToken.None);

            Assert.Equal(new PeerEndResult(true, PeerEndCodes.Ended, null, 0), r);
            Assert.Equal([alive.Id], killed);
            Assert.Equal(0, stops);
            Assert.True(alive.WaitForExit(5000));
            Assert.Contains(log, l => l.EndsWith(" ended stopped=0", StringComparison.Ordinal));

            // A route no session has is refused on the far desk, carried back
            // over the link, and signals nothing more.
            var replay = await client.EndAsync("receiver", RemoteMirrorServer.RouteFor("someone-else"), CancellationToken.None);
            Assert.Equal(PeerEndCodes.UnknownSession, replay.Code);
            Assert.Equal([alive.Id], killed);
        }
        finally
        {
            if (!alive.HasExited) alive.Kill();
            File.Delete(statusFile);
            RemoteControlSessions.ForgetLocalSessionsForTests();
        }
    }

    // QA batch 2 B, through the real headless snapshot rather than a fake
    // list: a Codex and a Grok status file (the scan reads which CLI from the
    // file's own "cli") are in RemoteControlSessions.LocalSessions as Codex
    // and Grok, WithEndField stamps both `end`, and a signed end over the link
    // ends each by id, terminated and with Claude Code's daemon never asked.
    [Theory]
    [InlineData("codex", SessionSource.Codex)]
    [InlineData("grok", SessionSource.Grok)]
    public async Task A_far_codex_or_grok_session_is_stamped_and_ended_from_the_real_snapshot(string cli, SessionSource source)
    {
        var (codexWas, grokWas) = (OrbweaverSettings.CodexEnabled, OrbweaverSettings.GrokEnabled);
        OrbweaverSettings.CodexEnabled = true;
        OrbweaverSettings.GrokEnabled = true;
        RemoteControlSessions.ForgetLocalSessionsForTests();

        var sessionId = $"cb437-{cli}-" + Guid.NewGuid().ToString("N");
        using var alive = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 120 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false }
            : new ProcessStartInfo("sleep", "120") { UseShellExecute = false })!;
        var statusFile = Path.Combine(StatusDirectory.Path(), sessionId + ".txt");
        Directory.CreateDirectory(StatusDirectory.Path());
        File.WriteAllText(statusFile, JsonSerializer.Serialize(new SessionStatus
        {
            State = "idle",
            Cwd = Path.GetTempPath(),
            SessionPid = alive.Id,
            Cli = cli,
        }));

        var killed = new List<int>();
        var stops = 0;
        var ender = new SessionEnder(new SessionEnder.Seams(
            RemoteControlSessions.LocalSessions,
            SessionDependents.Of,
            () => null,
            (_, _) => { Interlocked.Increment(ref stops); return true; },
            (pid, _) =>
            {
                lock (killed) killed.Add(pid);
                if (pid == alive.Id) alive.Kill();
            },
            ProcessLiveness.IsRunning,
            Task.Delay));
        var server = new PeerEndServer(new PeerEndServer.Seams(
            PeerIdentity.PeerFor, PeerIdentity.OwnPin, () => DateTimeOffset.UtcNow,
            id => ender.EndAsync(id), _ => { }));

        try
        {
            var snapshot = RemoteControlSessions.LocalSessions();
            var (_, status) = Assert.Single(snapshot, s => s.SessionId == sessionId);
            Assert.Equal(source, status.Source);

            var route = RemoteMirrorServer.RouteFor(sessionId);
            var stamped = RemoteMirrorServer.WithEndField(
                [new MirrorProtocol.MirrorRosterEntry("x", cli, false, false, Route: route)], snapshot);
            Assert.Equal(PeerEndContract.RosterCapability, Assert.Single(stamped).End);

            var (client, _) = await Pair(server.HandleAsync);
            var r = await client.EndAsync("receiver", route, CancellationToken.None);

            Assert.Equal(new PeerEndResult(true, PeerEndCodes.Ended, null, 0), r);
            Assert.Equal([alive.Id], killed);
            Assert.Equal(0, stops);
        }
        finally
        {
            if (!alive.HasExited) alive.Kill();
            File.Delete(statusFile);
            (OrbweaverSettings.CodexEnabled, OrbweaverSettings.GrokEnabled) = (codexWas, grokWas);
            RemoteControlSessions.ForgetLocalSessionsForTests();
        }
    }

    // The shipped wiring: PeerSessions.ServeLaunchOn hands `end` to
    // PeerEndServer.Shared and SessionEnder.Shared. Asked for a route no
    // session has, it answers unknown_session over the link and signals
    // nothing, which proves the path is wired end to end without ending
    // anything real.
    [Fact]
    public async Task The_shipped_wiring_answers_end_and_ends_nothing_for_a_route_no_session_has()
    {
        var (client, receiver) = await Pair(null, realWiring: true);
        Assert.True(receiver.EndOffered);

        var r = await client.EndAsync("receiver", RemoteMirrorServer.RouteFor("cb437-" + Guid.NewGuid().ToString("N")),
            CancellationToken.None);

        Assert.Equal(PeerEndResult.Fail(PeerEndCodes.UnknownSession), r);
    }

    [Fact]
    public async Task An_older_far_desk_offers_no_end_and_a_forced_request_gets_no_answer()
    {
        var (client, receiver) = await Pair(null, wait: TimeSpan.FromSeconds(2));
        Assert.False(receiver.EndOffered);

        var r = await client.EndAsync("receiver", RemoteMirrorServer.RouteFor("anything"), CancellationToken.None);

        Assert.Equal(PeerEndResult.Fail(PeerEndCodes.NoAnswer), r);
    }

    // QA batch 2 C: the host hands `end` to its handler only for a machine
    // MayAsk admits. A stranger's is dropped before the handler is reached
    // (so no end-result can go back), and the same message from the paired,
    // connected sender reaches it: the control that the drop is MayAsk's and
    // not a broken dispatch. That an answer goes back as `end-result` on the
    // asker's id is what every EndAsync above proves: the client accepts a
    // reply only of that type, matched by that id.
    [Fact]
    public async Task A_stranger_never_reaches_the_end_handler_and_the_paired_sender_does()
    {
        var calls = new List<string>();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (_, receiver) = await Pair((machine, _) =>
        {
            lock (calls) calls.Add(machine);
            reached.TrySetResult();
            return Task.FromResult(PeerEndResult.Fail(PeerEndCodes.UnknownSession));
        });
        var body = PeerEndWire.EncodeRequest(new PeerEndWire.EndRequest(1, "sid:x", "n", 5, "s", "c"));

        await receiver.DeliverAsync("stranger", PeerProtocol.Message(PeerProtocol.End, PeerProtocol.NewId(), body: body));
        await Task.Delay(200);
        lock (calls) Assert.Empty(calls);

        await receiver.DeliverAsync(MachineNames.Mine(), PeerProtocol.Message(PeerProtocol.End, PeerProtocol.NewId(), body: body));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lock (calls) Assert.Equal([MachineNames.Mine()], calls);
    }

    [Fact]
    public async Task A_handler_that_throws_still_answers_end_failed_over_the_link()
    {
        var (client, _) = await Pair((_, _) => throw new InvalidOperationException("boom"));

        var r = await client.EndAsync("receiver", RemoteMirrorServer.RouteFor("x"), CancellationToken.None);

        Assert.Equal(PeerEndResult.Fail(PeerEndCodes.EndFailed, PeerEndServer.EndFailedWhy), r);
    }
}
