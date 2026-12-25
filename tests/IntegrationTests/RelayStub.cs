using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Orbweaver.Tests;

// CB-314: a stand-in for the phone relay on loopback, speaking plan §2.1's
// HTTP and socket grammar over a real HttpListener, so RelayClient is tested
// through a real ClientWebSocket and a real HttpClient rather than fakes of
// either. It does exactly what the desktop needs and nothing the relay's own
// suite owns: it checks the registration signature, hands out tokens, issues
// offers, welcomes or refuses a hello, records every frame the desktop sends,
// and lets a test push frames back.
internal sealed class RelayStub : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    // CB-337: one accepted socket and the request it came in on. Every reply
    // goes out on the socket whose frame it answers; nothing is addressed to
    // "the newest socket", which is what let a socket accepted mid-handshake
    // take another desktop's welcome.
    private sealed record Session(WebSocket Ws, HttpListenerContext Ctx);

    // "The desktop": whichever session was last welcomed, set when its hello is
    // answered and never on accept, so a socket that has not said hello cannot
    // be the target of a frame a test sends. Read through Volatile, cleared
    // only by compare-exchange against the session that set it.
    private Session? _current;

    // How long any one stub I/O may take before it fails naming itself (CB-337).
    internal TimeSpan IoDeadline { get; set; } = TimeSpan.FromSeconds(10);

    // Awaited inside every reply the stub makes on a session; only a test
    // forcing a stuck await sets it.
    internal Func<CancellationToken, Task>? BeforeReply { get; set; }

    // Run just before the listener is closed; only a test forcing a stuck Close sets it.
    internal Action? BeforeListenerClose { get; set; }

    // Run just before a session is aborted; only a test forcing a stuck Abort sets it.
    internal Action? BeforeAbort { get; set; }

    // The synchronous aborts, off this thread and bounded, so a stuck one
    // fails naming itself (CB-378).
    private Task AbortBounded(string name, Action abort) =>
        Bounded(name, IoDeadline, ct => Task.Run(() => { BeforeAbort?.Invoke(); abort(); }).WaitAsync(ct));

    // Deadlines that fired inside a session, where Handle's catch would
    // otherwise end the session silently and the test would fail later at a
    // bare timeout that never mentions the stub. DisposeAsync rethrows the first.
    internal readonly ConcurrentQueue<TimeoutException> Faults = new();

    // An await bounded by a deadline that, when it fires, says which await it
    // was. A bare WaitAsync or cancelled token throws a message with no name.
    internal static async Task Bounded(string name, TimeSpan deadline, Func<CancellationToken, Task> op)
    {
        using var cts = new CancellationTokenSource(deadline);
        try { await op(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"RelayStub: {name} did not complete in {deadline.TotalSeconds:0.##} s");
        }
    }

    public Uri Base { get; }
    public string DeviceId { get; set; } = "dsk_stub000000000001";
    public HashSet<string> ValidTokens { get; } = new();
    public int Registrations;
    public int Connections;
    public const int MaxFrameBytes = 64 * 1024;   // relay Limits.MaxFrameBytes
    public int TooBigCloses;
    public string? LastIdPub;
    public string HelloCode { get; set; } = "welcome";   // or "unauthorized" / "version"
    public bool AcceptSockets { get; set; } = true;
    public bool AckUnlinks { get; set; } = true;
    public int RefuseUnlinks;
    public TimeSpan RegisterDelay { get; set; }   // makes concurrent registrations overlap
    private readonly Dictionary<string, string> _tokenByIdPub = new();   // this many unlinks are answered err rate_limited ref unlink, unprocessed
    // CB-530: the peers the stub holds linked to the desktop, as the relay does. A `link` frame adds one, an
    // `unlink` removes one, and every welcome lists them: the desktop drops a stored phone its welcome does not
    // list. A test that seeds a paired phone straight into the desktop's identity names it here.
    private readonly HashSet<string> _linked = new(StringComparer.Ordinal);
    public void LinkPhone(string phoneId) { lock (_linked) _linked.Add(phoneId); }
    private string[] Linked() { lock (_linked) return [.. _linked]; }

    public readonly Channel<string> Received = Channel.CreateUnbounded<string>();
    public readonly ConcurrentQueue<string> Requests = new();

    public RelayStub()
    {
        // Bound once, never probed and released: see LoopbackHttp.
        (_listener, var root) = LoopbackHttp.Start();
        Base = new Uri(root);
        _accept = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            // Raced against _stop as well as ended by Close(): on macOS the
            // managed HttpListener does not always fault a pending
            // GetContextAsync when it is closed, and the loop then outlived
            // DisposeAsync's ten-second bound on a loaded CI runner.
            try { ctx = await _listener.GetContextAsync().WaitAsync(_stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private async Task Handle(HttpListenerContext ctx)
    {
        var path = ctx.Request.Url!.AbsolutePath;
        Requests.Enqueue($"{ctx.Request.HttpMethod} {path}");
        try
        {
            if (path == "/v1/socket" && ctx.Request.IsWebSocketRequest)
            {
                if (!AcceptSockets) { ctx.Response.StatusCode = 503; ctx.Response.Close(); return; }
                var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                Interlocked.Increment(ref Connections);
                await SocketSession(new Session(ws, ctx));
                return;
            }

            var body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
            if (path == "/v1/register") await Register(ctx, body);
            else if (path == "/v1/offers") await Offer(ctx);
            else { ctx.Response.StatusCode = 404; ctx.Response.Close(); }
        }
        catch (TimeoutException ex) { Faults.Enqueue(ex); }   // one of our own deadlines: surfaced by DisposeAsync
        catch (Exception) { /* a torn-down test: nothing to report to */ }
    }

    private async Task Register(HttpListenerContext ctx, string body)
    {
        var json = JsonDocument.Parse(body).RootElement;
        var idPub = Convert.FromHexString(json.GetProperty("id_pub").GetString()!);
        LastIdPub = json.GetProperty("id_pub").GetString();
        if (!json.TryGetProperty("sig", out var sig))
        {
            // As the relay does (addendum 1): 32 random bytes, base64url.
            await Json(ctx, 200, new { challenge = RelayCrypto.Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) });
            return;
        }
        var challenge = json.GetProperty("challenge").GetString()!;
        if (!RelayCrypto.Verify(idPub, RelayCrypto.RegisterMessage(RelayCrypto.FromBase64Url(challenge)!), RelayCrypto.FromBase64Url(sig.GetString())))
        {
            await Json(ctx, 401, new { code = "bad_signature" });
            return;
        }
        await Task.Delay(RegisterDelay);
        var token = "token-" + Interlocked.Increment(ref Registrations);
        lock (ValidTokens)
        {
            // As the relay does (addendum 1): the same identity key
            // registering again kills its previous token at that moment.
            var key = json.GetProperty("id_pub").GetString()!;
            if (_tokenByIdPub.TryGetValue(key, out var old)) ValidTokens.Remove(old);
            _tokenByIdPub[key] = token;
            ValidTokens.Add(token);
        }
        await Json(ctx, 200, new { device_id = DeviceId, token });
    }

    private async Task Offer(HttpListenerContext ctx)
    {
        var auth = ctx.Request.Headers["Authorization"] ?? "";
        bool ok;
        lock (ValidTokens) ok = auth.StartsWith("Bearer ") && ValidTokens.Contains(auth[7..]);
        if (!ok) { await Json(ctx, 401, new { code = "unauthorized" }); return; }
        await Json(ctx, 200, new { offer_id = "off_stub", expires_at = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() });
    }

    private static async Task Json(HttpListenerContext ctx, int status, object body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private Task SendOn(Session me, string frame, string what) =>
        // A deadline, because a send with none that never completes hangs the
        // whole suite with no stack (CB-337); it bounds a failure, never a pass.
        Bounded($"reply {what}", IoDeadline, async ct =>
        {
            if (BeforeReply is { } hook) await hook(ct);
            await me.Ws.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, ct);
        });

    private async Task SocketSession(Session me)
    {
        // The clear runs however the loop ends: SendOn can throw now (its
        // deadline, a socket that died), and a dead session must not stay the
        // desktop for the next frame a test sends.
        try { await SocketLoop(me); }
        finally { Interlocked.CompareExchange(ref _current, null, me); }
    }

    private async Task SocketLoop(Session me)
    {
        var ws = me.Ws;
        var buffer = new byte[8192];
        while (ws.State == WebSocketState.Open)
        {
            // The real relay's read (Router.ReadTextAsync): fragments assembled
            // to the end of the message, and anything over its 64 KB frame cap
            // closes the socket with MessageTooBig (CB-316 — the cap a large
            // backfill once ran into, which this stub used not to have).
            using var message = new MemoryStream();
            WebSocketReceiveResult r;
            var tooBig = false;
            try
            {
                do
                {
                    r = await ws.ReceiveAsync(buffer, _stop.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    message.Write(buffer, 0, r.Count);
                    if (message.Length > MaxFrameBytes) { tooBig = true; break; }
                } while (!r.EndOfMessage);
            }
            catch (Exception) { break; }
            if (r.MessageType == WebSocketMessageType.Close) break;
            if (tooBig)
            {
                Interlocked.Increment(ref TooBigCloses);
                try { await Bounded("close after a too-big frame", IoDeadline, ct => ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "frame too large", ct)); }
                catch (TimeoutException) { throw; }
                catch { }
                break;
            }
            var text = Encoding.UTF8.GetString(message.ToArray());
            await Received.Writer.WriteAsync(text);

            var tName = JsonDocument.Parse(text).RootElement.TryGetProperty("t", out var tt) ? tt.GetString() : null;
            if (tName == "unlink" && RefuseUnlinks > 0)
            {
                RefuseUnlinks--;
                await SendOn(me, JsonSerializer.Serialize(new { t = "err", @ref = "unlink", code = "rate_limited" }), "err unlink");
                continue;
            }
            if (tName == "link" && JsonDocument.Parse(text).RootElement.TryGetProperty("phone_id", out var linkedPhone) && linkedPhone.GetString() is { } lp)
                LinkPhone(lp);
            if (tName == "unlink" && JsonDocument.Parse(text).RootElement.TryGetProperty("peer_id", out var unlinkedPeer) && unlinkedPeer.GetString() is { } up)
                lock (_linked) _linked.Remove(up);
            if (tName == "unlink" && AckUnlinks)
                await SendOn(me, JsonSerializer.Serialize(new { t = "ok", @ref = "unlink", code = "unlinked" }), "ok unlink");
            if (tName == "link")
                await SendOn(me, JsonSerializer.Serialize(new { t = "ok", @ref = "link", code = "linked" }), "ok link");
            if (JsonDocument.Parse(text).RootElement.TryGetProperty("t", out var t) && t.GetString() == "hello")
            {
                var token = JsonDocument.Parse(text).RootElement.GetProperty("token").GetString() ?? "";
                bool valid;
                lock (ValidTokens) valid = ValidTokens.Contains(token);
                if (HelloCode == "welcome" && valid)
                {
                    // Before the welcome goes out, so a test that sees the
                    // desktop connected can already address it.
                    Volatile.Write(ref _current, me);
                    await SendOn(me, JsonSerializer.Serialize(new { t = "ok", @ref = "hello", code = "welcome", links = Linked() }), "welcome");
                }
                else
                {
                    var code = HelloCode == "welcome" ? "unauthorized" : HelloCode;
                    await SendOn(me, JsonSerializer.Serialize(new { t = "err", @ref = "hello", code }), "err hello");
                    await Bounded("close after a refused hello", IoDeadline,
                        ct => ws.CloseAsync(code == "version" ? (WebSocketCloseStatus)4002 : (WebSocketCloseStatus)4001, code, ct));
                    break;
                }
            }
        }
    }

    private Session Desktop() => Volatile.Read(ref _current) ?? throw new InvalidOperationException("no desktop connected");

    public async Task Send(string frame)
    {
        var ws = Desktop().Ws;
        await Bounded("Send", IoDeadline, ct => ws.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, ct));
    }

    public async Task SendRaw(byte[] payload, WebSocketMessageType type)
    {
        var ws = Desktop().Ws;
        await Bounded("SendRaw", IoDeadline, ct => ws.SendAsync(payload, type, true, ct));
    }

    public async Task DropConnection()
    {
        // WebSocket.Abort alone leaves HttpListener's TCP connection open (the
        // client then only notices through its silence limit, which is the
        // half-open case and a different test); aborting the response under
        // it is what a dropped network looks like from the desktop.
        // One snapshot, and only that session is cleared, by compare-exchange: a
        // reconnect that lands between the abort and the clear keeps its own.
        if (Volatile.Read(ref _current) is { } me)
        {
            Interlocked.CompareExchange(ref _current, null, me);
            await AbortBounded("DropConnection's abort", () => { me.Ws.Abort(); me.Ctx.Response.Abort(); });
        }
        await Task.Yield();
    }

    public async Task CloseConnection()
    {
        if (Volatile.Read(ref _current) is { } me && me.Ws.State == WebSocketState.Open)
        {
            await Bounded("CloseConnection", IoDeadline, ct => me.Ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", ct));
        }
    }

    // The next frame the desktop sent whose `t` (or, for an envelope, class)
    // matches, within a deadline that bounds a failure and never a pass (long
    // enough for a loaded CI runner; a frame that arrives returns at once).
    //
    // Bounded twice (CB-542): by `seconds` for this call, and by a budget shared by every Next on this stub, so a
    // test that waits for many frames cannot add up their deadlines into the job's. Either one fails naming itself
    // (a bare cancelled read names nothing, and a hung job names no test).
    private long _waitedTicks;
    internal TimeSpan WaitBudget { get; set; } = TimeSpan.FromMinutes(3);

    // How long a wait took, as the budget is charged for it. A seam so a test
    // can force the clock the race below depends on; the stub itself only ever
    // reads the stopwatch.
    internal Func<TimeSpan, TimeSpan> MeasureWait { get; set; } = measured => measured;

    public async Task<JsonElement> Next(Func<JsonElement, bool> match, int seconds = 60)
    {
        var left = WaitBudget - TimeSpan.FromTicks(Interlocked.Read(ref _waitedTicks));
        var allowed = TimeSpan.FromSeconds(seconds) < left ? TimeSpan.FromSeconds(seconds) : left;
        if (allowed <= TimeSpan.Zero)
            throw new TimeoutException($"RelayStub: Next had no wait budget left (the stub's {WaitBudget.TotalSeconds:0.##} s were spent on earlier waits)");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(allowed);
        var cutAtItsDeadline = false;
        try
        {
            while (true)
            {
                var text = await Received.Reader.ReadAsync(cts.Token);
                var e = JsonDocument.Parse(text).RootElement;
                if (match(e)) return e;
            }
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            // Still an OperationCanceledException: tests that expect no frame catch exactly that.
            cutAtItsDeadline = true;
            throw new OperationCanceledException($"RelayStub: Next saw no matching frame in {allowed.TotalSeconds:0.##} s", ex, cts.Token);
        }
        finally
        {
            // A wait cut at its deadline spent all it was allowed, and is charged
            // that, never less. The deadline is a timer and the charge was a
            // stopwatch, and the two clocks disagree: on Windows a timer can fire
            // a tick (about 15.6 ms) before the stopwatch says the time is up.
            // A wait cut at the budget was then charged a few ms short of it, so
            // the next Next found a sliver of budget left, waited that, and threw
            // the plain OperationCanceledException instead of the
            // TimeoutException that names the spent budget.
            var spent = MeasureWait(timer.Elapsed);
            if (cutAtItsDeadline && spent < allowed) spent = allowed;
            Interlocked.Add(ref _waitedTicks, spent.Ticks);
        }
    }

    public Task<JsonElement> NextT(string t, int seconds = 60) =>
        Next(e => e.TryGetProperty("t", out var v) && v.GetString() == t, seconds);

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (Volatile.Read(ref _current) is { } live) await AbortBounded("DisposeAsync's abort", live.Ws.Abort);
        // Close alone: QA's stack traces were on the Close() after a Stop(),
        // and Close already stops and releases the prefix.
        // Run off this thread and bounded: it is a synchronous call that can
        // wait on a connection that never lets go (CB-378). A timeout names it.
        await Bounded("the listener's Close", IoDeadline, ct => Task.Run(() => { BeforeListenerClose?.Invoke(); _listener.Close(); }).WaitAsync(ct));
        // Bounded, and a timeout is not swallowed: it names this await (CB-337).
        try { await Bounded("the accept loop's exit", IoDeadline, ct => _accept.WaitAsync(ct)); }
        catch (TimeoutException) { throw; }
        catch { }
        if (Faults.TryDequeue(out var fault)) throw new TimeoutException(fault.Message, fault);
    }
}
