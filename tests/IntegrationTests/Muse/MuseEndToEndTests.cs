using System.Net;
using System.Text;
using Xunit;

namespace Orbweaver.Tests.Muse;

[CollectionDefinition("MuseSessions", DisableParallelization = true)]
public sealed class MuseSessionsCollection { }

// The real MuseSessions loop, MuseLink, MuseAuth, MuseHttp, MuseWebSocket and
// MuseGateway against two loopback stand-ins: muse.ai over HttpListener and
// hatch.metaaivm.com over MuseLoopbackGateway. Only the two servers and the
// sign-in store are fakes (CB-521).
[Collection("MuseSessions")]
public sealed class MuseEndToEndTests : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private sealed class FakeStore : IMuseCookieStore
    {
        public volatile MuseSignIn? Stored = new("a-hatch-sess-value", null, "test", DateTime.UtcNow);
        public MuseSignIn? Load() => Stored;
        public MuseSaveOutcome Save(MuseSignIn c) { Stored = c; return MuseSaveOutcome.Saved; }
        public void Clear() => Stored = null;
    }

    private readonly MuseLoopbackGateway _gateway = new();
    private readonly HttpListener _http;
    private readonly string _root;
    private readonly Task _httpLoop;
    private readonly FakeStore _store = new();
    private readonly List<string> _httpPaths = [];
    private int _wakes;
    private volatile int _authStatus = 200;
    private volatile bool _enabled = true;
    private Task _loop = Task.CompletedTask;

    public MuseEndToEndTests()
    {
        (_http, _root) = LoopbackHttp.Start();
        _httpLoop = Task.Run(ServeHttp);

        _gateway
            .OnJson("/api/session/list",
                "{\"sessions\":[{\"session_id\":\"s1\",\"title\":\"Main\",\"is_primary\":true,\"updated_at_ms\":1764331200000}," +
                "{\"session_id\":\"s2\",\"title\":\"Side\",\"updated_at_ms\":1764331200000}]}")
            .OnJson("/tasks", "{\"schedules\":[{\"id\":\"t1\",\"title\":\"Digest\",\"enabled\":true,\"cadence\":{\"kind\":\"daily\"}}]}")
            .OnJson("/tasks/runs", "{\"runs\":[]}")
            .On("/chat/subscribe", (_, id) => [MuseLoopbackGateway.Open(id)]);

        MuseSessions.Stop();
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        MuseSessions.TakeNudge();
        MuseSessions.RuntimeFactory = () => MuseSessions.Build(
            new MuseHttp(MuseHttp.Build(), _root), _store, MuseWebSocket.Connector(_ => { }), _gateway.BaseUri,
            () => DateTime.UtcNow, (_, _) => Task.CompletedTask, () => _enabled, _ => { });
    }

    private async Task ServeHttp()
    {
        while (_http.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _http.GetContextAsync(); } catch { return; }
            var path = ctx.Request.Url!.AbsolutePath;
            lock (_httpPaths) _httpPaths.Add(path);
            (int Status, string Body) answer = path switch
            {
                "/api/auth/check" => _authStatus == 200 ? (200, "{\"access_token\":\"acc\"}") : (_authStatus, "{}"),
                "/api/session" => (200, "{\"vm_id\":\"vm-1\"}"),
                "/api/hatch/token" => (200, "{\"token\":\"tok-1\"}"),
                "/api/hatch/vm/wake" => Woken(),
                _ => (404, "{}"),
            };
            ctx.Response.StatusCode = answer.Status;
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer.Body));
            ctx.Response.Close();
        }
    }

    // What a wake does to the VM: from now on it answers the upgrade.
    private (int, string) Woken()
    {
        Interlocked.Increment(ref _wakes);
        _gateway.UpgradeStatus = null;
        return (200, "{\"status\":\"ok\"}");
    }

    private int HttpCount { get { lock (_httpPaths) return _httpPaths.Count; } }

    private void Start() => _loop = MuseSessions.Restart();

    private static async Task Until(Func<bool> condition, Action? whileWaiting = null)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition never held");
            whileWaiting?.Invoke();
            await Task.Delay(20);
        }
    }

    private static bool Is(MuseLinkState s) => MuseSessions.Snapshot().Link == s;

    public async ValueTask DisposeAsync()
    {
        MuseSessions.Stop();
        try { await _loop.WaitAsync(Wait); } catch (Exception) { }
        MuseSessions.RuntimeFactory = null!;
        MuseSessions.SetSnapshotForTests(MuseSnapshot.Empty);
        _http.Close();
        try { await _httpLoop.WaitAsync(Wait); } catch (Exception) { }
        await _gateway.DisposeAsync();
    }

    [Fact]
    public async Task It_connects_lists_the_chats_and_tasks_and_a_subscription_record_changes_an_orbs_state()
    {
        Start();
        await Until(() => Is(MuseLinkState.Connected));

        var snap = MuseSessions.Snapshot();
        Assert.Equal(["s1", "s2"], snap.Chats.Select(c => c.SessionId));
        Assert.Equal("Digest", Assert.Single(snap.Tasks).Title);
        Assert.Equal(["/api/auth/check", "/api/session", "/api/hatch/token"], _httpPaths.Take(3));
        Assert.Equal(1, _gateway.Handshakes);
        var (target, _) = Assert.Single(_gateway.Upgrades);
        Assert.Equal("/v1/noise?vm_id=vm-1&auth_token=tok-1", target);

        await Until(() => _gateway.Requests.Contains("/chat/subscribe"));
        await _gateway.PushAsync("/chat/subscribe", id => [MuseLoopbackGateway.Chunk(id,
            "{\"event\":\"agent.status\",\"payload\":{\"session_id\":\"s2\",\"activity_code\":\"working\"}}\n", false)]);
        await Until(() => MuseSessions.Snapshot().Chats.First(c => c.SessionId == "s2").State == "generating");
        Assert.Equal("idle", MuseSessions.Snapshot().Chats.First(c => c.SessionId == "s1").State);

        await _gateway.PushAsync("/chat/subscribe", id => [MuseLoopbackGateway.Chunk(id,
            "{\"event\":\"agent.status\",\"payload\":{\"session_id\":\"s2\",\"activity_code\":\"online\"}}\n", false)]);
        await Until(() => MuseSessions.Snapshot().Chats.First(c => c.SessionId == "s2").State == "idle");
    }

    [Fact]
    public async Task A_502_on_the_upgrade_wakes_the_vm_once_and_the_retry_connects()
    {
        _gateway.UpgradeStatus = 502;

        Start();
        await Until(() => Is(MuseLinkState.Connected));

        Assert.Equal(1, _wakes);
        Assert.Contains("/api/hatch/vm/wake", _httpPaths);
        Assert.Equal(2, _gateway.Upgrades.Count);
        Assert.Equal(1, _gateway.Handshakes);
    }

    [Fact]
    public async Task With_museEnabled_off_nothing_connects_and_the_same_setup_enabled_does()
    {
        _enabled = false;
        Start();
        await Task.Delay(500);

        Assert.Equal(0, HttpCount);
        Assert.Empty(_gateway.Upgrades);
        Assert.Same(MuseSnapshot.Empty, MuseSessions.Snapshot());

        // The control: the instrument can see a connection when there is one.
        _enabled = true;
        Start();
        await Until(() => Is(MuseLinkState.Connected));
        Assert.True(HttpCount > 0);
        Assert.NotEmpty(_gateway.Upgrades);
    }

    [Fact]
    public async Task A_refused_sign_in_stops_the_polling_until_the_stored_sign_in_changes()
    {
        _authStatus = 401;
        Start();
        await Until(() => Is(MuseLinkState.SignInExpired));
        var requests = HttpCount;

        for (var i = 0; i < 4; i++) { MuseSessions.PollNow(); await Task.Delay(100); }
        Assert.Equal(requests, HttpCount);
        Assert.Empty(_gateway.Upgrades);

        _authStatus = 200;
        _store.Stored = new MuseSignIn("a-new-hatch-sess", null, "test", DateTime.UtcNow.AddSeconds(5));
        await Until(() => Is(MuseLinkState.Connected), MuseSessions.PollNow);
    }

    [Fact]
    public async Task Signing_out_while_connected_closes_the_gateway_and_makes_no_further_request()
    {
        Start();
        await Until(() => Is(MuseLinkState.Connected));

        _store.Clear();
        await Until(() => Is(MuseLinkState.SignInExpired), MuseSessions.PollNow);

        Assert.Null(MuseSessions.CurrentGateway);
        var http = HttpCount;
        var gatewayRequests = _gateway.Requests.Count;
        for (var i = 0; i < 4; i++) { MuseSessions.PollNow(); await Task.Delay(100); }
        Assert.Equal(http, HttpCount);
        Assert.Equal(gatewayRequests, _gateway.Requests.Count);
    }

    [Fact]
    public async Task A_connection_dropped_under_the_loop_is_replaced_with_a_new_handshake()
    {
        Start();
        await Until(() => Is(MuseLinkState.Connected));
        Assert.Equal(1, _gateway.Handshakes);

        _gateway.KillConnections();
        await Until(() => _gateway.Handshakes == 2 && Is(MuseLinkState.Connected), MuseSessions.PollNow);

        Assert.Equal(2, _gateway.Upgrades.Count);
        Assert.Equal(["s1", "s2"], MuseSessions.Snapshot().Chats.Select(c => c.SessionId));
    }
}
