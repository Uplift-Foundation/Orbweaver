using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests.Muse;

// The real MuseWebSocket and MuseGateway against MuseLoopbackGateway: a real
// TCP listener, a real RFC 6455 upgrade, the real Noise handshake.
public sealed class MuseWebSocketTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private const string Vm = "vm-0123456789";
    private const string Token = "tok-SECRET/+=value-9876543210";

    private static Uri UriFor(MuseLoopbackGateway server) =>
        new(server.BaseUri, $"/v1/noise?vm_id={Vm}&auth_token={Uri.EscapeDataString(Token)}");

    private static async Task<MuseGateway> OpenGatewayAsync(MuseLoopbackGateway server, List<string>? log = null)
    {
        var socket = await MuseWebSocket.Connector(log is null ? null : log.Add)(UriFor(server), CancellationToken.None).WaitAsync(Wait);
        return await MuseGateway.OpenAsync(socket, CancellationToken.None, log is null ? null : log.Add).WaitAsync(Wait);
    }

    // ── what works ───────────────────────────────────────────────────────────

    [Fact]
    public async Task A_full_request_crosses_the_real_upgrade_handshake_and_encryption()
    {
        await using var server = new MuseLoopbackGateway().OnJson("/api/session/list", "{\"sessions\":[]}");
        await using var gw = await OpenGatewayAsync(server);

        var reply = await gw.RequestAsync(MuseRoutes.SessionsList(), CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(200, reply.Status);
        Assert.Equal("{\"sessions\":[]}", reply.Result().GetRawText());
        Assert.Equal(1, server.Handshakes);
        Assert.Equal(["/api/session/list"], server.Requests);
    }

    [Fact]
    public async Task The_upgrade_carries_the_token_in_the_query_and_the_web_clients_origin_and_user_agent()
    {
        await using var server = new MuseLoopbackGateway();
        await using var gw = await OpenGatewayAsync(server);

        var (target, headers) = Assert.Single(server.Upgrades);
        Assert.Equal($"/v1/noise?vm_id={Vm}&auth_token={Uri.EscapeDataString(Token)}", target);
        Assert.Equal("https://muse.ai", headers["origin"]);
        Assert.Equal(MuseWebSocket.UserAgent, headers["user-agent"]);
    }

    [Fact]
    public async Task A_subscription_yields_records_as_the_server_pushes_them_and_a_unary_call_shares_the_connection()
    {
        await using var server = new MuseLoopbackGateway()
            .On("/chat/subscribe", (_, id) => [MuseLoopbackGateway.Open(id)])
            .OnJson("/api/session/list", "{\"sessions\":[]}");
        await using var gw = await OpenGatewayAsync(server);

        using var cts = new CancellationTokenSource(Wait);
        var records = new List<string>();
        var got = new TaskCompletionSource();
        var sub = Task.Run(async () =>
        {
            await foreach (var r in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), cts.Token))
            {
                records.Add(r.GetProperty("type").GetString()!);
                if (records.Count == 2) got.TrySetResult();
            }
        });

        // A request is made on the same connection while the subscription is open.
        while (server.Requests.Count == 0) await Task.Delay(5);
        var reply = await gw.RequestAsync(MuseRoutes.SessionsList(), CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(200, reply.Status);

        await server.PushAsync("/chat/subscribe", id => [
            MuseLoopbackGateway.Chunk(id, "{\"type\":\"a\"}\n{\"type\":", false),
            MuseLoopbackGateway.Chunk(id, "\"b\"}\n", false)]);
        await got.Task.WaitAsync(Wait);
        Assert.Equal(["a", "b"], records);

        cts.Cancel();
        await sub.WaitAsync(Wait);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(100)]
    public async Task A_reply_fragmented_across_WebSocket_frames_is_joined_before_it_is_decrypted(int fragmentBytes)
    {
        await using var server = new MuseLoopbackGateway { FragmentBytes = fragmentBytes }
            .OnJson("/api/session/list", "{\"sessions\":[{\"title\":\"" + new string('x', 5000) + "\"}]}");
        await using var gw = await OpenGatewayAsync(server);

        var reply = await gw.RequestAsync(MuseRoutes.SessionsList(), CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(5000, reply.Result().GetProperty("sessions")[0].GetProperty("title").GetString()!.Length);
    }

    [Fact]
    public async Task A_connection_killed_under_the_client_finishes_the_gateway_with_a_socket_closed_reason()
    {
        await using var server = new MuseLoopbackGateway();
        await using var gw = await OpenGatewayAsync(server);
        var closed = new TaskCompletionSource<Exception?>();
        gw.Closed += r => closed.TrySetResult(r);

        server.KillConnections();

        Assert.IsType<MuseSocketClosedException>(await closed.Task.WaitAsync(Wait));
    }

    // ── refusals ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(502)]
    public async Task A_refused_upgrade_is_a_refusal_with_the_status_only_where_the_platform_supplies_one(int status)
    {
        await using var server = new MuseLoopbackGateway { UpgradeStatus = status };
        var log = new List<string>();

        var e = await Assert.ThrowsAsync<MuseUpgradeRefusedException>(() =>
            MuseWebSocket.Connector(log.Add)(UriFor(server), CancellationToken.None).WaitAsync(Wait));

        // Windows' SChannel reports no status; everywhere else the status is read.
        if (OperatingSystem.IsWindows()) Assert.True(e.Status is null || e.Status == status, $"status was {e.Status}");
        else Assert.Equal(status, e.Status);
        Assert.Contains(log, l => l.Contains("refused the upgrade"));
    }

    [Fact]
    public async Task A_server_that_drops_the_connection_in_place_of_answering_the_upgrade_is_a_refusal()
    {
        await using var server = new MuseLoopbackGateway { DropBeforeUpgrade = true };

        await Assert.ThrowsAsync<MuseUpgradeRefusedException>(() =>
            MuseWebSocket.Connector(_ => { })(UriFor(server), CancellationToken.None).WaitAsync(Wait));
    }

    [Fact]
    public async Task Nobody_listening_is_a_network_failure_not_a_refusal()
    {
        Uri dead;
        await using (var gone = new MuseLoopbackGateway()) dead = UriFor(gone);
        var log = new List<string>();

        var e = await Assert.ThrowsAsync<HttpRequestException>(() => MuseWebSocket.Connector(log.Add)(dead, CancellationToken.None).WaitAsync(Wait));

        Assert.Null(e.InnerException);
        Assert.Contains(log, l => l.Contains("could not open the gateway socket"));
    }

    [Fact]
    public async Task A_stalled_upgrade_times_out_and_the_callers_own_cancellation_still_propagates()
    {
        await using var server = new MuseLoopbackGateway { HangUpgrade = true };

        await Assert.ThrowsAsync<TimeoutException>(() =>
            MuseWebSocket.Connector(_ => { }, TimeSpan.FromMilliseconds(300))(UriFor(server), CancellationToken.None).WaitAsync(Wait));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MuseWebSocket.Connector(_ => { })(UriFor(server), cts.Token).WaitAsync(Wait));
    }

    // ── the handshake ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_server_that_closes_during_the_handshake_fails_the_open_with_a_socket_closed()
    {
        await using var server = new MuseLoopbackGateway { CloseDuringHandshake = true };
        var socket = await MuseWebSocket.Connector(_ => { })(UriFor(server), CancellationToken.None).WaitAsync(Wait);
        await using var _s = socket;

        await Assert.ThrowsAsync<MuseSocketClosedException>(() => MuseGateway.OpenAsync(socket, CancellationToken.None, _ => { }).WaitAsync(Wait));
    }

    [Fact]
    public async Task A_text_message_where_the_protocol_sends_binary_ends_the_connection()
    {
        await using var server = new MuseLoopbackGateway { TextInsteadOfMessage2 = true };
        var socket = await MuseWebSocket.Connector(_ => { })(UriFor(server), CancellationToken.None).WaitAsync(Wait);
        await using var _s = socket;

        var e = await Assert.ThrowsAsync<MuseSocketClosedException>(() => MuseGateway.OpenAsync(socket, CancellationToken.None, _ => { }).WaitAsync(Wait));
        Assert.Contains("text message", e.Message);
    }

    [Fact]
    public async Task A_message_over_the_limit_aborts_the_socket_and_says_so()
    {
        await using var server = new MuseLoopbackGateway();
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(UriFor(server), CancellationToken.None);
        // Message 2 of the handshake is 132 bytes: over a 100-byte cap.
        await using var socket = new MuseClientSocket(ws, maxMessageBytes: 100);

        var e = await Assert.ThrowsAsync<MuseSocketClosedException>(() => MuseGateway.OpenAsync(socket, CancellationToken.None, _ => { }).WaitAsync(Wait));
        Assert.Contains("100-byte limit", e.Message);
    }

    // ── the token never appears in anything that can be read ─────────────────

    [Fact]
    public async Task No_failure_path_puts_the_token_the_vm_id_or_the_query_in_a_message_a_log_line_or_a_ToString()
    {
        var log = new List<string>();
        var texts = new List<string>();

        async Task Capture(Func<Task> fail)
        {
            try { await fail(); Assert.Fail("expected a failure"); }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException)
            {
                for (var x = e; x != null; x = x.InnerException!) { texts.Add(x.Message); texts.Add(x.ToString()); if (x.InnerException is null) break; }
            }
        }

        foreach (var status in new int?[] { 401, 403, 502 })
        {
            await using var refusing = new MuseLoopbackGateway { UpgradeStatus = status };
            await Capture(() => MuseWebSocket.Connector(log.Add)(UriFor(refusing), CancellationToken.None).WaitAsync(Wait));
        }

        await using (var dropping = new MuseLoopbackGateway { DropBeforeUpgrade = true })
            await Capture(() => MuseWebSocket.Connector(log.Add)(UriFor(dropping), CancellationToken.None).WaitAsync(Wait));

        Uri dead;
        await using (var gone = new MuseLoopbackGateway()) dead = UriFor(gone);
        await Capture(() => MuseWebSocket.Connector(log.Add)(dead, CancellationToken.None).WaitAsync(Wait));

        await using (var hung = new MuseLoopbackGateway { HangUpgrade = true })
            await Capture(() => MuseWebSocket.Connector(log.Add, TimeSpan.FromMilliseconds(300))(UriFor(hung), CancellationToken.None).WaitAsync(Wait));

        await using (var closing = new MuseLoopbackGateway { CloseDuringHandshake = true })
        {
            var socket = await MuseWebSocket.Connector(log.Add)(UriFor(closing), CancellationToken.None).WaitAsync(Wait);
            await using var _s = socket;
            await Capture(() => MuseGateway.OpenAsync(socket, CancellationToken.None, log.Add).WaitAsync(Wait));
        }

        Assert.NotEmpty(texts);
        Assert.NotEmpty(log);
        Assert.All(texts.Concat(log), line =>
        {
            Assert.DoesNotContain(Token, line);
            Assert.DoesNotContain(Uri.EscapeDataString(Token), line);
            Assert.DoesNotContain("auth_token", line);
            Assert.DoesNotContain(Vm, line);
        });
    }

    // ── what counts as "nothing reached" ─────────────────────────────────────

    [Theory]
    [InlineData(System.Net.Sockets.SocketError.ConnectionRefused, true)]
    [InlineData(System.Net.Sockets.SocketError.HostNotFound, true)]
    [InlineData(System.Net.Sockets.SocketError.TimedOut, true)]
    [InlineData(System.Net.Sockets.SocketError.NetworkUnreachable, true)]
    [InlineData(System.Net.Sockets.SocketError.ConnectionReset, false)]
    [InlineData(System.Net.Sockets.SocketError.ConnectionAborted, false)]
    [InlineData(System.Net.Sockets.SocketError.Shutdown, false)]
    public void Only_socket_errors_that_mean_nothing_was_reached_count_as_a_network_failure(System.Net.Sockets.SocketError code, bool nothing)
    {
        var chain = new WebSocketException("x", new HttpRequestException("y", new System.Net.Sockets.SocketException((int)code)));
        Assert.Equal(nothing, MuseWebSocket.ReachedNothing(chain));
    }

    [Fact]
    public void A_chain_with_no_socket_error_is_a_refusal()
    {
        Assert.False(MuseWebSocket.ReachedNothing(new WebSocketException("x")));
        Assert.False(MuseWebSocket.ReachedNothing(new WebSocketException("x", new InvalidOperationException("tls"))));
    }

    // ── the handshake and the lifetime ───────────────────────────────────────

    [Fact]
    public async Task A_server_that_accepts_the_upgrade_and_never_answers_the_handshake_times_out()
    {
        await using var server = new MuseLoopbackGateway { SilentAfterUpgrade = true };
        var socket = await MuseWebSocket.Connector(_ => { })(UriFor(server), CancellationToken.None).WaitAsync(Wait);
        await using var _s = socket;

        await Assert.ThrowsAsync<TimeoutException>(() =>
            MuseGateway.OpenAsync(socket, CancellationToken.None, _ => { }, handshakeTimeout: TimeSpan.FromMilliseconds(300)).WaitAsync(Wait));

        // The caller's own cancellation is not a timeout, and propagates as itself.
        var second = await MuseWebSocket.Connector(_ => { })(UriFor(server), CancellationToken.None).WaitAsync(Wait);
        await using var _s2 = second;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MuseGateway.OpenAsync(second, cts.Token, _ => { }, handshakeTimeout: TimeSpan.FromSeconds(30)).WaitAsync(Wait));
    }

    [Fact]
    public async Task Nothing_throws_ObjectDisposedException_after_the_gateway_is_disposed()
    {
        await using var server = new MuseLoopbackGateway().OnJson("/api/session/list", "{}");
        var gw = await OpenGatewayAsync(server);
        await gw.DisposeAsync();

        await Assert.ThrowsAsync<MuseSocketClosedException>(() => gw.RequestAsync(MuseRoutes.SessionsList(), CancellationToken.None).WaitAsync(Wait));
        await Assert.ThrowsAsync<MuseSocketClosedException>(async () =>
        {
            await foreach (var _ in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), CancellationToken.None)) { }
        });
        await gw.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_while_a_request_is_in_flight_ends_it_as_a_closed_connection()
    {
        await using var server = new MuseLoopbackGateway().On("/slow", (_, _) => []);
        var gw = await OpenGatewayAsync(server);
        var pending = gw.RequestAsync(new MuseRequest("GET", "/slow"), CancellationToken.None);
        while (server.Requests.Count == 0) await Task.Delay(5);

        await gw.DisposeAsync();

        await Assert.ThrowsAsync<MuseSocketClosedException>(() => pending.WaitAsync(Wait));
    }

    // ── sending chat.stream ──────────────────────────────────────────────────

    [Fact]
    public async Task A_chat_stream_sent_as_a_subscription_yields_the_reply_record_and_may_be_cancelled_or_left_to_end()
    {
        await using var server = new MuseLoopbackGateway()
            .OnJson("/chat/stream", "{\"message_id\":\"m1\"}");
        await using var gw = await OpenGatewayAsync(server);
        var send = MuseRoutes.ChatStream(null, "hello", "0123456789abcdef");

        // The server answers in one frame and ends the body: one record, then the sequence ends.
        var seen = new List<JsonElement>();
        await foreach (var r in gw.SubscribeAsync(send, CancellationToken.None).WithCancellation(new CancellationTokenSource(Wait).Token)) seen.Add(r);
        Assert.Equal("m1", Assert.Single(seen).GetProperty("result").GetProperty("message_id").GetString());

        // A server that answers and never ends the body: the caller takes the first record and cancels.
        server.On("/chat/stream", (_, id) => [MuseLoopbackGateway.Json(id, 200, "{\"ok\":true,\"result\":{\"message_id\":\"m2\"}}\n") with { }]);
        server.On("/chat/stream", (_, id) => [new MuseServiceFrame(id)
            { Response = new MuseAppResponse(200, [], Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":{\"message_id\":\"m2\"}}\n"), false) }]);
        using var cts = new CancellationTokenSource(Wait);
        string? first = null;
        await foreach (var r in gw.SubscribeAsync(send, cts.Token))
        {
            first = r.GetProperty("result").GetProperty("message_id").GetString();
            cts.Cancel();
        }
        Assert.Equal("m2", first);
        Assert.Equal(0, gw.OpenStreams);

        // A non-2xx is an exception, not a record.
        server.OnJson("/chat/stream", "null", status: 403);
        await Assert.ThrowsAsync<MuseGatewayException>(async () =>
        {
            await foreach (var _ in gw.SubscribeAsync(send, CancellationToken.None)) { }
        });
    }
}
