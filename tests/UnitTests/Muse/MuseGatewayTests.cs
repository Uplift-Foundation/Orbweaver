using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// MuseGateway over an in-memory socket pair whose far end runs the real Noise
// responder, so every case crosses a real handshake and real encryption.
public class MuseGatewayTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    // One direction-pair of in-memory WebSocket messages.
    private sealed class PipeSocket : IMuseSocket
    {
        public readonly Channel<byte[]> In = Channel.CreateUnbounded<byte[]>();
        public readonly Channel<byte[]> Out = Channel.CreateUnbounded<byte[]>();
        public Exception? FailSends;
        public int Disposals;
        // Reads ignore the token and end with a closed-socket error when the socket is
        // disposed, as a real socket whose read does not honour cancellation would.
        public bool ReceiveIgnoresCancel;

        public Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
        {
            if (FailSends is { } e) throw e;
            Out.Writer.TryWrite(message.ToArray());
            return Task.CompletedTask;
        }

        public async Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            try
            {
                return await In.Reader.ReadAsync(ReceiveIgnoresCancel ? CancellationToken.None : ct);
            }
            catch (ChannelClosedException e)
            {
                throw new MuseSocketClosedException("closed", e);
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            Out.Writer.TryComplete();
            if (ReceiveIgnoresCancel) In.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    // The VM's end: Noise responder plus helpers to read requests and write
    // frames, chunked when asked or when a frame does not fit one message.
    private sealed class FarEnd
    {
        public readonly PipeSocket Socket = new();
        private MuseNoiseCipher? _send, _receive;
        private long _chunkIds = 100;

        public async Task HandshakeAsync(byte[]? payload = null, bool tamper = false)
        {
            var noise = new MuseNoiseHandshake(false, RandomNumberGenerator.GetBytes(32));
            noise.ReadMessage(await Socket.Out.Reader.ReadAsync());
            var second = noise.WriteMessage(payload ?? new byte[36]);
            if (tamper) second[^1] ^= 1;
            Socket.In.Writer.TryWrite(second);
            if (tamper) return;
            noise.ReadMessage(await Socket.Out.Reader.ReadAsync());
            (_send, _receive) = noise.Split();
        }

        public async Task<(MuseServiceFrame Frame, MuseService Service)> ReadRequestAsync()
        {
            using var cts = new CancellationTokenSource(Wait);
            var transport = MuseTransportFrame.Decode(_receive!.Decrypt(await Socket.Out.Reader.ReadAsync(cts.Token)));
            var (service, frame) = MuseEnvelope.DecodeRequest(transport.Payload);
            return (MuseServiceFrame.Decode(frame), service);
        }

        public void Send(MuseServiceFrame frame, int parts = 1)
        {
            var payload = MuseEnvelope.EncodeResponse(frame.Encode());
            parts = Math.Max(parts, payload.Length / 60_000 + 1);
            foreach (var chunk in Chunks(payload, parts)) SendTransport(chunk);
        }

        public List<MuseTransportFrame> Chunks(byte[] payload, int parts)
        {
            var id = ++_chunkIds;
            var size = (payload.Length + parts - 1) / parts;
            return Enumerable.Range(0, parts)
                .Select(i => new MuseTransportFrame(id, (uint)i, (uint)parts,
                    payload.AsSpan(Math.Min(i * size, payload.Length), Math.Min(size, Math.Max(0, payload.Length - i * size))).ToArray()))
                .ToList();
        }

        public void SendTransport(MuseTransportFrame t) => Socket.In.Writer.TryWrite(_send!.Encrypt(t.Encode()));

        public void SendRaw(byte[] message) => Socket.In.Writer.TryWrite(message);

        public void Close() => Socket.In.Writer.TryComplete();

        public static MuseServiceFrame Response(long id, int status, string body, bool end) =>
            new(id) { Response = new MuseAppResponse(status, [new MuseHeader("content-type", "application/json")], Encoding.UTF8.GetBytes(body), end) };

        public static MuseServiceFrame Chunk(long id, string data, bool end) =>
            new(id) { BodyChunk = new MuseBodyChunk(Encoding.UTF8.GetBytes(data), end) };

        public static MuseServiceFrame Chunk(long id, byte[] data, bool end) =>
            new(id) { BodyChunk = new MuseBodyChunk(data, end) };
    }

    private static async Task<(MuseGateway Gateway, FarEnd Far, List<string> Log)> Open(int maxBody = MuseGateway.DefaultMaxBodyBytes)
    {
        var far = new FarEnd();
        var log = new List<string>();
        var opening = MuseGateway.OpenAsync(far.Socket, CancellationToken.None, s => { lock (log) log.Add(s); }, maxBodyBytes: maxBody);
        await far.HandshakeAsync();
        return (await opening.WaitAsync(Wait), far, log);
    }

    private static string Text(MuseReply r) => Encoding.UTF8.GetString(r.Body);

    private static MuseRequest Get(string path, TimeSpan? timeout = null) => new("GET", path, Timeout: timeout);

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition never held");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task A_unary_reply_in_one_frame()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(Get("/tasks"), CancellationToken.None);
        var (req, service) = await far.ReadRequestAsync();

        Assert.Equal(1, req.StreamId);
        Assert.Equal(MuseService.Daemon, service);
        Assert.Equal(("GET", "/tasks", true), (req.Request!.Verb, req.Request.Path, req.Request.EndBody));
        Assert.Contains(req.Request.Headers, h => h.Key == "x-request-id" && Guid.TryParse(h.Value, out _));
        Assert.DoesNotContain(req.Request.Headers, h => h.Key == "content-type");
        Assert.Empty(req.Request.Body);

        far.Send(FarEnd.Response(1, 200, "{\"ok\":true,\"result\":{\"n\":1}}", end: true));
        var reply = await call.WaitAsync(Wait);

        Assert.Equal(200, reply.Status);
        Assert.Equal(1, reply.Result().GetProperty("n").GetInt32());
        Assert.Contains(reply.Headers, h => h.Key == "content-type");
        Assert.Equal(0, gw.OpenStreams);
    }

    [Fact]
    public async Task A_post_carries_its_body_content_type_and_service()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(new MuseRequest("POST", "/x", "{}"u8.ToArray(), MuseService.Vault), CancellationToken.None);
        var (req, service) = await far.ReadRequestAsync();

        Assert.Equal(MuseService.Vault, service);
        Assert.Equal("{}", Encoding.UTF8.GetString(req.Request!.Body));
        Assert.Contains(req.Request.Headers, h => h is { Key: "content-type", Value: "application/json" });

        far.Send(FarEnd.Response(req.StreamId, 204, "", end: true));
        Assert.Equal(204, (await call.WaitAsync(Wait)).Status);
    }

    [Fact]
    public async Task A_unary_reply_as_a_response_and_two_body_chunks()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(Get("/chat/history"), CancellationToken.None);
        await far.ReadRequestAsync();
        far.Send(FarEnd.Response(1, 200, "", end: false));
        far.Send(new MuseServiceFrame(1)); // a kind this client does not know: ignored
        far.Send(FarEnd.Chunk(1, "{\"ok\":true,", end: false));
        far.Send(FarEnd.Chunk(1, "\"result\":7}", end: true));

        Assert.Equal(7, (await call.WaitAsync(Wait)).Result().GetInt32());
    }

    [Fact]
    public async Task A_404_is_a_reply_not_an_exception()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(Get("/chat/unread_count"), CancellationToken.None);
        await far.ReadRequestAsync();
        far.Send(FarEnd.Response(1, 404, "{\"ok\":false,\"error\":{\"code\":\"not_found\"}}", end: true));

        var reply = await call.WaitAsync(Wait);
        Assert.False(reply.Ok);
        Assert.Equal("not_found", Assert.Throws<MuseGatewayException>(() => reply.Result()).ErrorCode);
    }

    [Fact]
    public async Task A_reset_throws_with_its_code()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(Get("/tasks"), CancellationToken.None);
        await far.ReadRequestAsync();
        far.Send(new MuseServiceFrame(1) { Reset = new MuseReset(6, "service unavailable") });

        var e = await Assert.ThrowsAsync<MuseGatewayException>(() => call.WaitAsync(Wait));
        Assert.Equal(6, e.ResetCode);
        Assert.Equal(0, gw.OpenStreams);
    }

    [Fact]
    public async Task A_timeout_removes_the_stream_and_a_late_reply_is_dropped()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(Get("/tasks", TimeSpan.FromMilliseconds(100)), CancellationToken.None);
        await far.ReadRequestAsync();

        var e = await Assert.ThrowsAsync<TimeoutException>(() => call.WaitAsync(Wait));
        Assert.Contains("0.1 s", e.Message);
        Assert.Equal(0, gw.OpenStreams);

        far.Send(FarEnd.Response(1, 200, "{}", end: true));
        await Until(() => gw.DroppedFrames == 1);
    }

    [Fact]
    public async Task The_callers_own_cancellation_is_not_reported_as_a_timeout()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        using var cts = new CancellationTokenSource();
        var call = gw.RequestAsync(Get("/tasks"), cts.Token);
        await far.ReadRequestAsync();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Wait));
        Assert.Equal(0, gw.OpenStreams);
    }

    [Fact]
    public async Task Two_streams_interleave_and_each_gets_its_own_reply()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var a = gw.RequestAsync(Get("/a"), CancellationToken.None);
        var (ra, _) = await far.ReadRequestAsync();
        var b = gw.RequestAsync(Get("/b"), CancellationToken.None);
        var (rb, _) = await far.ReadRequestAsync();
        Assert.Equal((1L, 2L), (ra.StreamId, rb.StreamId));

        far.Send(FarEnd.Response(2, 200, "B", end: false));
        far.Send(FarEnd.Response(1, 200, "A", end: false));
        far.Send(FarEnd.Chunk(2, "2", end: true));
        far.Send(FarEnd.Chunk(1, "1", end: true));

        Assert.Equal("A1", Text(await a.WaitAsync(Wait)));
        Assert.Equal("B2", Text(await b.WaitAsync(Wait)));
    }

    [Fact]
    public async Task A_reply_in_three_transport_chunks_reassembles_around_another_reply()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var big = gw.RequestAsync(Get("/big"), CancellationToken.None);
        await far.ReadRequestAsync();
        var small = gw.RequestAsync(Get("/small"), CancellationToken.None);
        await far.ReadRequestAsync();

        var body = new string('x', 3000);
        var parts = far.Chunks(MuseEnvelope.EncodeResponse(FarEnd.Response(1, 200, body, end: true).Encode()), 3);
        far.SendTransport(parts[2]);
        far.SendTransport(parts[0]);
        far.Send(FarEnd.Response(2, 200, "s", end: true));
        far.SendTransport(parts[1]);

        Assert.Equal("s", Text(await small.WaitAsync(Wait)));
        Assert.Equal(body, Text(await big.WaitAsync(Wait)));
    }

    [Fact]
    public async Task A_frame_for_an_unknown_stream_is_dropped_and_counted()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(Get("/a"), CancellationToken.None);
        await far.ReadRequestAsync();
        far.Send(FarEnd.Response(99, 200, "stray", end: true));
        far.Send(FarEnd.Response(1, 200, "mine", end: true));

        Assert.Equal("mine", Text(await call.WaitAsync(Wait)));
        Assert.Equal(1, gw.DroppedFrames);
    }

    [Fact]
    public async Task A_body_over_the_cap_is_refused()
    {
        var (gw, far, _) = await Open(maxBody: 10);
        await using var _gw = gw;

        var call = gw.RequestAsync(Get("/a"), CancellationToken.None);
        await far.ReadRequestAsync();
        far.Send(FarEnd.Response(1, 200, "0123456789", end: false));
        far.Send(FarEnd.Chunk(1, "!", end: true));

        await Assert.ThrowsAsync<InvalidDataException>(() => call.WaitAsync(Wait));
    }

    [Fact]
    public async Task A_subscription_yields_one_record_per_line_across_chunks()
    {
        var (gw, far, log) = await Open();
        await using var _gw = gw;

        var bigValue = new string('a', 56 * 1024);
        var records = new List<JsonElement>();
        var reading = Task.Run(async () =>
        {
            await foreach (var r in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), CancellationToken.None))
                records.Add(r);
        });

        var (req, _) = await far.ReadRequestAsync();
        Assert.Equal("/chat/subscribe", req.Request!.Path);

        far.Send(FarEnd.Response(1, 200, "{\"event\":\"agent.st", end: false));
        far.Send(new MuseServiceFrame(1)); // unknown kind: ignored
        far.Send(FarEnd.Chunk(1, "atus\"}\n\n   \r\nnot json, secret words\n{\"big\":\"", end: false));
        far.Send(FarEnd.Chunk(1, Encoding.UTF8.GetBytes(bigValue + "\"}\n"), end: false));
        far.Send(FarEnd.Chunk(1, "{\"event\":\"last\"}", end: true));

        await reading.WaitAsync(Wait);

        Assert.Equal(3, records.Count);
        Assert.Equal("agent.status", records[0].GetProperty("event").GetString());
        Assert.Equal(bigValue, records[1].GetProperty("big").GetString());
        Assert.Equal("last", records[2].GetProperty("event").GetString());
        Assert.Equal(1, gw.UnparseableRecords);
        var line = Assert.Single(log);
        Assert.DoesNotContain("secret", line);
        Assert.Equal(0, gw.OpenStreams);
    }

    [Fact]
    public async Task A_subscription_ends_quietly_on_cancellation_and_on_reset()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        using var cts = new CancellationTokenSource();
        var got = 0;
        var first = Task.Run(async () =>
        {
            await foreach (var _ in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), cts.Token)) got++;
        });
        await far.ReadRequestAsync();
        far.Send(FarEnd.Response(1, 200, "{}\n", end: false));
        await Until(() => got == 1);
        cts.Cancel();
        await first.WaitAsync(Wait);
        Assert.Equal(0, gw.OpenStreams);

        var second = Task.Run(async () =>
        {
            await foreach (var _ in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), CancellationToken.None)) { }
        });
        await far.ReadRequestAsync();
        far.Send(new MuseServiceFrame(2) { Reset = new MuseReset(1, "cancelled") });
        await second.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_subscription_with_a_cancelled_token_sends_nothing()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        await foreach (var _ in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), new CancellationToken(true)))
            Assert.Fail("no records");

        Assert.False(far.Socket.Out.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_refused_subscription_throws_with_the_servers_code()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var reading = Task.Run(async () =>
        {
            await foreach (var _ in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), CancellationToken.None)) { }
        });
        await far.ReadRequestAsync();
        far.Send(FarEnd.Response(1, 403, "{\"ok\":false,", end: false));
        far.Send(FarEnd.Chunk(1, "\"error\":{\"code\":\"forbidden\"}}\n", end: true));

        var e = await Assert.ThrowsAsync<MuseGatewayException>(() => reading.WaitAsync(Wait));
        Assert.Equal((403, "forbidden"), (e.Status, e.ErrorCode));
    }

    [Fact]
    public async Task A_closed_socket_completes_every_waiter_and_Closed_fires_once()
    {
        var (gw, far, log) = await Open();
        await using var _gw = gw;

        var reasons = new List<Exception?>();
        var closedFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gw.Closed += r => { lock (reasons) reasons.Add(r); closedFired.TrySetResult(); };

        var a = gw.RequestAsync(Get("/a"), CancellationToken.None);
        await far.ReadRequestAsync();
        var sub = Task.Run(async () =>
        {
            await foreach (var _ in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), CancellationToken.None)) { }
        });
        await far.ReadRequestAsync();

        far.Close();

        await Assert.ThrowsAsync<MuseSocketClosedException>(() => a.WaitAsync(Wait));
        var subError = await Assert.ThrowsAsync<MuseSocketClosedException>(() => sub.WaitAsync(Wait));
        Assert.IsType<MuseSocketClosedException>(subError.InnerException);

        // The gateway completes every waiter first and raises Closed after it (Finish), so a waiter's
        // exception proves nothing about the handler: wait for the handler itself before counting it.
        await closedFired.Task.WaitAsync(Wait);
        var single = Assert.Single(reasons);
        Assert.IsType<MuseSocketClosedException>(single);
        Assert.Contains(log, l => l.Contains("connection ended"));

        // Anything after the close is refused at once, not left waiting.
        await Assert.ThrowsAsync<MuseSocketClosedException>(() => gw.RequestAsync(Get("/b"), CancellationToken.None).WaitAsync(Wait));

        await gw.DisposeAsync();
        Assert.Single(reasons);
    }

    [Fact]
    public async Task A_dispose_that_ends_the_read_with_a_closed_socket_is_the_reason_and_not_an_error()
    {
        var far = new FarEnd();
        far.Socket.ReceiveIgnoresCancel = true;
        var opening = MuseGateway.OpenAsync(far.Socket, CancellationToken.None, _ => { });
        await far.HandshakeAsync();
        var gw = await opening.WaitAsync(Wait);
        var closed = new TaskCompletionSource<Exception?>();
        gw.Closed += r => closed.TrySetResult(r);

        await gw.DisposeAsync();

        // The read did not honour the cancellation and failed as a closed socket instead.
        Assert.IsType<MuseSocketClosedException>(await closed.Task.WaitAsync(Wait));
    }

    [Fact]
    public async Task A_send_that_reaches_a_disposed_lock_ends_as_a_closed_connection()
    {
        var (gw, _, _) = await Open();
        await gw.DisposeAsync();

        // The race: the request passed the disposed check just before the dispose ran, so it
        // finds the send lock already gone. Simulated by clearing the flag the dispose set.
        typeof(MuseGateway).GetField("_disposed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(gw, 0);

        await Assert.ThrowsAsync<MuseSocketClosedException>(() => gw.RequestAsync(Get("/a"), CancellationToken.None).WaitAsync(Wait));
    }

    [Fact]
    public async Task A_caller_that_cancels_a_pending_request_gets_its_own_cancellation_and_not_a_timeout()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;
        using var cts = new CancellationTokenSource();

        var call = gw.RequestAsync(Get("/slow"), cts.Token);
        await far.ReadRequestAsync();
        cts.Cancel();

        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Wait));
        Assert.IsNotType<TimeoutException>(e);
        Assert.Equal(0, gw.OpenStreams);
    }

    [Fact]
    public async Task A_frame_of_a_kind_this_client_does_not_know_is_skipped_in_a_request_and_a_subscription()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(Get("/a"), CancellationToken.None);
        var (frame, _) = await far.ReadRequestAsync();
        far.Send(new MuseServiceFrame(frame.StreamId));                 // none of the four kinds
        far.Send(FarEnd.Response(frame.StreamId, 200, "{\"ok\":true,\"result\":1}", end: true));
        Assert.Equal(200, (await call.WaitAsync(Wait)).Status);

        using var cts = new CancellationTokenSource(Wait);
        var records = new List<JsonElement>();
        var sub = Task.Run(async () =>
        {
            await foreach (var r in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), cts.Token)) records.Add(r);
        });
        var (subFrame, _) = await far.ReadRequestAsync();
        far.Send(new MuseServiceFrame(subFrame.StreamId));
        far.Send(FarEnd.Response(subFrame.StreamId, 200, "{\"n\":1}\n", end: true));
        await sub.WaitAsync(Wait);
        Assert.Single(records);
    }

    [Fact]
    public async Task A_request_with_its_own_body_cap_fails_as_soon_as_the_bytes_pass_it()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(new MuseRequest("GET", "/media", MaxBodyBytes: 100), CancellationToken.None);
        var (frame, _) = await far.ReadRequestAsync();
        far.Send(FarEnd.Response(frame.StreamId, 200, new string('x', 60), end: false));
        far.Send(FarEnd.Chunk(frame.StreamId, new string('y', 60), end: false));   // 120 bytes: over, before any end_body

        await Assert.ThrowsAsync<InvalidDataException>(() => call.WaitAsync(Wait));
        await Until(() => gw.OpenStreams == 0);

        // Within the cap it is an ordinary reply, and a gateway-wide limit still applies without one.
        var ok = gw.RequestAsync(new MuseRequest("GET", "/media", MaxBodyBytes: 100), CancellationToken.None);
        var (second, _) = await far.ReadRequestAsync();
        far.Send(FarEnd.Response(second.StreamId, 200, new string('z', 100), end: true));
        Assert.Equal(100, (await ok.WaitAsync(Wait)).Body.Length);
    }

    [Fact]
    public async Task A_reply_that_declares_a_length_over_the_cap_is_refused_before_any_body_arrives()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var call = gw.RequestAsync(new MuseRequest("GET", "/media", MaxBodyBytes: 100), CancellationToken.None);
        var (frame, _) = await far.ReadRequestAsync();
        far.Send(new MuseServiceFrame(frame.StreamId)
        {
            Response = new MuseAppResponse(200, [new MuseHeader("Content-Length", "5000")], [], false),
        });

        var e = await Assert.ThrowsAsync<InvalidDataException>(() => call.WaitAsync(Wait));
        Assert.Contains("declared 5000", e.Message);

        // A header that is not a number is ignored, and the bytes decide.
        var odd = gw.RequestAsync(new MuseRequest("GET", "/media", MaxBodyBytes: 100), CancellationToken.None);
        var (next, _) = await far.ReadRequestAsync();
        far.Send(new MuseServiceFrame(next.StreamId)
        {
            Response = new MuseAppResponse(200, [new MuseHeader("content-length", "lots")], System.Text.Encoding.UTF8.GetBytes("ok"), true),
        });
        Assert.Equal(2, (await odd.WaitAsync(Wait)).Body.Length);

        // A negative length is no length either.
        var negative = gw.RequestAsync(new MuseRequest("GET", "/media", MaxBodyBytes: 100), CancellationToken.None);
        var (third, _) = await far.ReadRequestAsync();
        far.Send(new MuseServiceFrame(third.StreamId)
        {
            Response = new MuseAppResponse(200, [new MuseHeader("content-length", "-5")], System.Text.Encoding.UTF8.GetBytes("ok"), true),
        });
        Assert.Equal(2, (await negative.WaitAsync(Wait)).Body.Length);
    }

    [Fact]
    public async Task A_Closed_handler_attached_after_the_close_is_called_at_once_with_the_reason()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var early = new List<Exception?>();
        gw.Closed += r => { lock (early) early.Add(r); };
        far.Close();
        await Until(() => { lock (early) return early.Count == 1; });

        // The race: the close landed before this handler was attached.
        var late = new List<Exception?>();
        gw.Closed += r => late.Add(r);
        Assert.IsType<MuseSocketClosedException>(Assert.Single(late));

        // A handler that throws is contained and logged.
        gw.Closed += _ => throw new InvalidOperationException("boom");
    }

    [Fact]
    public async Task A_Closed_handler_that_issues_a_request_does_not_deadlock_on_a_failed_send()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;
        far.Socket.FailSends = new IOException("wire gone");

        // Run on the pump or the sender, the handler waits on a new request: that
        // takes the send lock, which the failed send must already have released.
        var handlerRan = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        gw.Closed += _ =>
        {
            try { gw.RequestAsync(Get("/again"), CancellationToken.None).GetAwaiter().GetResult(); handlerRan.TrySetResult(null); }
            catch (Exception e) { handlerRan.TrySetResult(e); }
        };

        await Assert.ThrowsAsync<MuseSocketClosedException>(() => gw.RequestAsync(Get("/a"), CancellationToken.None).WaitAsync(Wait));

        // The nested request was refused as closed rather than hanging.
        Assert.IsType<MuseSocketClosedException>(await handlerRan.Task.WaitAsync(Wait));
    }

    [Fact]
    public async Task A_removed_Closed_handler_is_not_called()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var calls = 0;
        Action<Exception?> removed = _ => calls++;
        var kept = new TaskCompletionSource();
        gw.Closed += removed;
        gw.Closed += _ => kept.TrySetResult();
        gw.Closed -= removed;
        far.Close();

        await kept.Task.WaitAsync(Wait);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task A_message_that_does_not_decrypt_ends_the_connection()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        Exception? reason = null;
        gw.Closed += r => reason = r;
        far.SendRaw(new byte[40]);

        await Until(() => reason is not null);
        Assert.IsAssignableFrom<CryptographicException>(reason);
    }

    [Fact]
    public async Task A_failed_send_finishes_the_connection_with_that_reason()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        Exception? reason = null;
        gw.Closed += r => reason = r;
        var boom = new IOException("broken pipe");
        far.Socket.FailSends = boom;

        var e = await Assert.ThrowsAsync<MuseSocketClosedException>(() => gw.RequestAsync(Get("/a"), CancellationToken.None));
        Assert.Same(boom, e.InnerException);
        await Until(() => reason is not null);
        Assert.Same(boom, reason);
        Assert.Equal(0, gw.OpenStreams);
    }

    [Fact]
    public async Task A_closed_handler_that_throws_is_logged_not_fatal()
    {
        var (gw, far, log) = await Open();
        gw.Closed += _ => throw new InvalidOperationException("handler bug");

        await gw.DisposeAsync();
        Assert.Contains(log, l => l.Contains("Closed handler threw InvalidOperationException"));
    }

    [Fact]
    public async Task Dispose_closes_the_socket_fires_Closed_with_no_reason_and_is_idempotent()
    {
        var (gw, far, log) = await Open();

        var fired = 0;
        Exception? reason = new();
        gw.Closed += r => { fired++; reason = r; };

        await gw.DisposeAsync();
        await gw.DisposeAsync();

        Assert.Equal(1, fired);
        Assert.Null(reason);
        Assert.Equal(1, far.Socket.Disposals);
        Assert.Empty(log);
    }

    [Fact]
    public async Task An_outbound_request_too_big_for_one_message_is_refused_and_the_connection_survives()
    {
        var (gw, far, _) = await Open();
        await using var _gw = gw;

        var huge = new MuseRequest("POST", "/chat/stream", new byte[MuseNoiseCipher.MaxPlaintextLength]);
        await Assert.ThrowsAsync<ArgumentException>(() => gw.RequestAsync(huge, CancellationToken.None));
        Assert.Equal(0, gw.OpenStreams);

        var call = gw.RequestAsync(Get("/a"), CancellationToken.None);
        var (req, _) = await far.ReadRequestAsync();
        Assert.Equal(2, req.StreamId);
        far.Send(FarEnd.Response(2, 200, "ok", end: true));
        Assert.Equal("ok", Text(await call.WaitAsync(Wait)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(36)]
    [InlineData(200)]
    public async Task Message_two_is_accepted_at_any_payload_length(int length)
    {
        var far = new FarEnd();
        var opening = MuseGateway.OpenAsync(far.Socket, CancellationToken.None, _ => { });
        await far.HandshakeAsync(new byte[length]);
        await using var gw = await opening.WaitAsync(Wait);

        var call = gw.RequestAsync(Get("/a"), CancellationToken.None);
        await far.ReadRequestAsync();
        far.Send(FarEnd.Response(1, 200, "", end: true));
        Assert.Equal(200, (await call.WaitAsync(Wait)).Status);
    }

    [Fact]
    public async Task A_tampered_message_two_fails_the_handshake()
    {
        var far = new FarEnd();
        var opening = MuseGateway.OpenAsync(far.Socket, CancellationToken.None, _ => { });
        await far.HandshakeAsync(tamper: true);

        await Assert.ThrowsAnyAsync<CryptographicException>(() => opening.WaitAsync(Wait));
    }
}
