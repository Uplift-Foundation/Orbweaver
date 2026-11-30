using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Orbweaver.Tests.Muse;

// A stand-in for hatch.metaaivm.com on 127.0.0.1 (CB-521). It does the RFC 6455
// upgrade by hand, hands the stream to WebSocket.CreateFromStream(isServer:
// true), runs the Noise XX responder, and then answers requests from a script.
// It can also answer the upgrade with a chosen status, drop the TCP connection
// instead of answering, or close during the handshake: the nearest a loopback
// gets to the shapes Windows and a sleeping VM produce.
internal sealed class MuseLoopbackGateway : IAsyncDisposable
{
    internal delegate IEnumerable<MuseServiceFrame> Route(MuseAppRequest request, long streamId);

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    private readonly object _gate = new();
    private readonly List<Task> _connections = [];
    private readonly Dictionary<string, Route> _routes = new(StringComparer.Ordinal);
    private readonly List<Conn> _live = [];

    // How the next upgrade is answered. Null: a real 101.
    public int? UpgradeStatus { get; set; }
    // Close the TCP connection without writing a byte of an answer.
    public bool DropBeforeUpgrade { get; set; }
    // Close the WebSocket after reading message 1 of the handshake.
    public bool CloseDuringHandshake { get; set; }
    // Send each server message in WebSocket fragments of this many bytes.
    public int FragmentBytes { get; set; }
    // Accept the TCP connection and then say nothing, as a stalled gateway does.
    public bool HangUpgrade { get; set; }
    // Accept the upgrade and then never answer message 1 of the handshake.
    public bool SilentAfterUpgrade { get; set; }
    // Answer message 1 with a WebSocket text message, which the protocol never sends.
    public bool TextInsteadOfMessage2 { get; set; }
    // The hatch token to accept; anything else gets 403.
    public string? RequiredToken { get; set; }

    // What each upgrade looked like: request target and headers, newest last.
    public List<(string Target, Dictionary<string, string> Headers)> Upgrades { get; } = [];
    // The paths of every decrypted request, in arrival order.
    public List<string> Requests { get; } = [];
    public int Handshakes;

    public MuseLoopbackGateway()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _accept = Task.Run(AcceptAsync);
    }

    public Uri BaseUri => new($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

    public MuseLoopbackGateway On(string path, Route route)
    {
        lock (_gate) _routes[path] = route;
        return this;
    }

    // A unary reply in one frame: {ok: true, result: <json>} for a 2xx.
    public MuseLoopbackGateway OnJson(string path, string resultJson, int status = 200) =>
        On(path, (_, id) => [Json(id, status, $"{{\"ok\":{(status is >= 200 and < 300 ? "true" : "false")},\"result\":{resultJson}}}")]);

    public static MuseServiceFrame Json(long id, int status, string body) =>
        new(id) { Response = new MuseAppResponse(status, [new MuseHeader("content-type", "application/json")], Encoding.UTF8.GetBytes(body), true) };

    public static MuseServiceFrame Chunk(long id, string data, bool end) =>
        new(id) { BodyChunk = new MuseBodyChunk(Encoding.UTF8.GetBytes(data), end) };

    public static MuseServiceFrame Open(long id) =>
        new(id) { Response = new MuseAppResponse(200, [], [], false) };

    // Pushes frames onto a stream the server answered earlier, as a
    // subscription's records arrive: whenever the server decides.
    public async Task PushAsync(string path, Func<long, IEnumerable<MuseServiceFrame>> frames)
    {
        Conn conn;
        lock (_gate) conn = _live.Last();
        var id = conn.StreamFor(path);
        foreach (var f in frames(id)) await conn.SendFrameAsync(f);
    }

    // Closes the TCP connection under the client, as a dropped network does.
    public void KillConnections()
    {
        lock (_gate) foreach (var c in _live) c.Kill();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                var task = Task.Run(() => ServeAsync(tcp));
                lock (_gate) _connections.Add(task);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient tcp)
    {
        try
        {
            using var _t = tcp;
            var stream = tcp.GetStream();
            var (target, headers) = await ReadRequestAsync(stream);
            lock (_gate) Upgrades.Add((target, headers));

            if (DropBeforeUpgrade) return;
            if (HangUpgrade) { await Task.Delay(Timeout.Infinite, _stop.Token); return; }

            var status = UpgradeStatus;
            if (status is null && RequiredToken is { } want && !target.Contains("auth_token=" + Uri.EscapeDataString(want), StringComparison.Ordinal))
                status = 403;
            if (status is { } code)
            {
                var head = $"HTTP/1.1 {code} Refused\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
                return;
            }

            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["sec-websocket-key"] + WebSocketGuid)));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token);

            using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            var conn = new Conn(ws, FragmentBytes);
            lock (_gate) _live.Add(conn);
            await conn.RunAsync(this, _stop.Token);
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        catch (IOException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task<(string Target, Dictionary<string, string> Headers)> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one) == 0) throw new IOException("closed before the upgrade request");
            buffer.Add(one[0]);
            var n = buffer.Count;
            if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n') break;
        }

        var lines = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var target = lines[0].Split(' ')[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var i = line.IndexOf(':');
            if (i > 0) headers[line[..i].Trim().ToLowerInvariant()] = line[(i + 1)..].Trim();
        }
        return (target, headers);
    }

    private Route? RouteFor(string path)
    {
        lock (_gate) return _routes.TryGetValue(path, out var r) ? r : null;
    }

    // One accepted WebSocket, after the upgrade.
    private sealed class Conn
    {
        private readonly WebSocket _ws;
        private readonly int _fragment;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly Dictionary<string, long> _streams = new();
        private MuseNoiseCipher? _send, _receive;

        public Conn(WebSocket ws, int fragmentBytes) { _ws = ws; _fragment = fragmentBytes; }

        public long StreamFor(string path) { lock (_streams) return _streams[path]; }

        public void Kill() => _ws.Abort();

        public async Task RunAsync(MuseLoopbackGateway owner, CancellationToken ct)
        {
            var noise = new MuseNoiseHandshake(false, RandomNumberGenerator.GetBytes(32));
            noise.ReadMessage(await ReceiveAsync(ct));
            if (owner.CloseDuringHandshake)
            {
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
                return;
            }
            if (owner.SilentAfterUpgrade) await Task.Delay(Timeout.Infinite, ct);
            if (owner.TextInsteadOfMessage2)
            {
                await _ws.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, ct);
                await Task.Delay(Timeout.Infinite, ct);
            }
            await SendMessageAsync(noise.WriteMessage(new byte[36]), ct);
            noise.ReadMessage(await ReceiveAsync(ct));
            (_send, _receive) = noise.Split();
            Interlocked.Increment(ref owner.Handshakes);

            while (true)
            {
                var transport = MuseTransportFrame.Decode(_receive.Decrypt(await ReceiveAsync(ct)));
                var (_, frameBytes) = MuseEnvelope.DecodeRequest(transport.Payload);
                var frame = MuseServiceFrame.Decode(frameBytes);
                if (frame.Request is not { } request) continue;

                lock (owner._gate) owner.Requests.Add(request.Path);
                var path = request.Path.Split('?')[0];
                lock (_streams) _streams[path] = frame.StreamId;

                var route = owner.RouteFor(path);
                IEnumerable<MuseServiceFrame> replies = route is null
                    ? [Json(frame.StreamId, 404, "{\"ok\":false,\"error\":{\"code\":\"not_found\"}}")]
                    : route(request, frame.StreamId);
                foreach (var reply in replies) await SendFrameAsync(reply, ct);
            }
        }

        public Task SendFrameAsync(MuseServiceFrame frame) => SendFrameAsync(frame, CancellationToken.None);

        public async Task SendFrameAsync(MuseServiceFrame frame, CancellationToken ct)
        {
            var payload = MuseEnvelope.EncodeResponse(frame.Encode());
            await _sendLock.WaitAsync(ct);
            try
            {
                var transport = new MuseTransportFrame(1, 0, 1, payload).Encode();
                await SendMessageAsync(_send!.Encrypt(transport), ct);
            }
            finally { _sendLock.Release(); }
        }

        private async Task SendMessageAsync(byte[] message, CancellationToken ct)
        {
            if (_fragment <= 0 || message.Length <= _fragment)
            {
                await _ws.SendAsync(message, WebSocketMessageType.Binary, true, ct);
                return;
            }

            for (var offset = 0; offset < message.Length; offset += _fragment)
            {
                var n = Math.Min(_fragment, message.Length - offset);
                await _ws.SendAsync(message.AsMemory(offset, n), WebSocketMessageType.Binary, offset + n >= message.Length, ct);
            }
        }

        private async Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            using var message = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var r = await _ws.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close) throw new IOException("client closed");
                message.Write(buffer, 0, r.Count);
                if (r.EndOfMessage) return message.ToArray();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_gate) foreach (var c in _live) c.Kill();
        try { await _accept.WaitAsync(Wait); } catch (Exception) { }
        Task[] tasks;
        lock (_gate) tasks = _connections.ToArray();
        try { await Task.WhenAll(tasks).WaitAsync(Wait); } catch (Exception) { }
        _stop.Dispose();
    }
}
