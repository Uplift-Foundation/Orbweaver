using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orbweaver;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

// Measures each hop of the chain Muse's web app uses to reach a personal VM
// (CB-521), so "which transport does this need" is a measurement rather than
// a reading of muse-cli's notes:
//
//   cookies -> POST muse.ai/api/auth/check   -> access token
//           -> GET  muse.ai/api/session      -> vm id
//           -> POST muse.ai/api/hatch/token  -> hatch token
//   wss://hatch.metaaivm.com/v1/noise        -> Noise XX -> one chat.history
//
//   dotnet run --project tools/muse-probe -- chain [plain|plain-h2|bc|bc12]
//   dotnet run --project tools/muse-probe -- controls
//   dotnet run --project tools/muse-probe -- wake
//   dotnet run --project tools/muse-probe -- watch [seconds] [sessionId]
//   dotnet run --project tools/muse-probe -- call <GET|POST> <path> [jsonBody]
//   dotnet run --project tools/muse-probe -- concurrent
//   dotnet run --project tools/muse-probe -- clips <outDir>   (read-only: GET /identity and the clip media)
//
// Transports: `plain` is HttpClient + ClientWebSocket on the platform's TLS,
// HTTP/1.1; `plain-h2` the same with HTTP/2 for the HTTPS hops; `bc` is
// BouncyCastle's managed TLS with a hand-written HTTP/1.1 request and
// upgrade, the arrangement OpenClawSocket already ships; `bc12` is that
// pinned to TLS 1.2, a hello no browser has sent in years.
//
// `controls` runs the refusals that make a pass mean something: no cookies,
// a POST without Sec-Fetch headers, a corrupted hatch token, and the per-VM
// host muse-cli records as reset at the edge.
//
// Cookies come from MUSE_COOKIES or ~/.config/muse-cli/cookies.txt (a
// Netscape jar). Read-only by construction: `chain` and `controls` send no
// chat message, and `call` refuses anything but GET unless
// MUSE_PROBE_ALLOW_WRITE=1. Nothing secret is ever printed: tokens, cookies
// and the VM id are reported as lengths.

const string UserAgent =
    "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 " +
    "(KHTML, like Gecko) Chrome/153.0.0.0 Safari/537.36";
const string GatewayHost = "hatch.metaaivm.com";

var command = args.Length > 0 ? args[0] : "chain";
var cookiePath = Environment.GetEnvironmentVariable("MUSE_COOKIES")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "muse-cli", "cookies.txt");

if (!File.Exists(cookiePath))
{
    Console.Error.WriteLine($"No cookie jar at {cookiePath}. Set MUSE_COOKIES.");
    return 1;
}

var cookies = CookieHeader(File.ReadAllText(cookiePath));
Console.WriteLine($"cookie header: {cookies.Length} chars, hatch_sess present: {cookies.Contains("hatch_sess=")}");
Console.WriteLine($"runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} on {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");

switch (command)
{
    case "chain":
    {
        var transport = Transport(args.Length > 1 ? args[1] : "plain");
        var ok = await Chain(transport, cookies, null);
        return ok ? 0 : 2;
    }

    case "controls":
        return await Controls(cookies) ? 0 : 2;

    // Asks muse.ai to start a sleeping VM, which is what the web app does on
    // load. The one state-changing thing here, and it changes nothing a user
    // would see: no message is sent and nothing is read.
    case "wake":
    {
        var plain = Transport("plain");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var access = JsonDocument.Parse((await plain.SendAsync("POST", "https://muse.ai/api/auth/check", Headers(cookies, null), [], cts.Token)).Body)
            .RootElement.GetProperty("access_token").GetString()!;
        var vm = JsonDocument.Parse((await plain.SendAsync("GET", "https://muse.ai/api/session", Headers(cookies, null), null, cts.Token)).Body)
            .RootElement.GetProperty("vm_id").GetString()!;
        var r = await plain.SendAsync("POST", "https://muse.ai/api/hatch/vm/wake", Headers(cookies, access),
            JsonSerializer.SerializeToUtf8Bytes(new { vm_id = vm, retry_count = 0 }), cts.Token);
        Console.WriteLine($"wake: {r.Status} {r.Protocol} body={r.Body.Length} bytes shape={Shape(r.Body)}");
        return r.Status == 200 ? 0 : 2;
    }

    // Opens chat.subscribe and then issues GET /api/session/list on the same
    // connection, three in a row and three at once, through the shipped
    // MuseGateway. Read-only; prints counts, lengths and key names only.
    case "concurrent":
    {
        var plain = Transport("plain");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var access = JsonDocument.Parse((await plain.SendAsync("POST", "https://muse.ai/api/auth/check", Headers(cookies, null), [], cts.Token)).Body)
            .RootElement.GetProperty("access_token").GetString()!;
        var vm = JsonDocument.Parse((await plain.SendAsync("GET", "https://muse.ai/api/session", Headers(cookies, null), null, cts.Token)).Body)
            .RootElement.GetProperty("vm_id").GetString()!;
        var hatch = JsonDocument.Parse((await plain.SendAsync("POST", "https://muse.ai/api/hatch/token", Headers(cookies, access),
            JsonSerializer.SerializeToUtf8Bytes(new { vmAddress = $"wss://{vm}.metaaivm.com/", vmName = vm }), cts.Token)).Body)
            .RootElement.GetProperty("token").GetString()!;
        return await MuseConcurrent.RunAsync(new Uri($"wss://{GatewayHost}/v1/noise?vm_id={vm}&auth_token={Uri.EscapeDataString(hatch)}"));
    }

    // Downloads the agent's animated clips, read-only, for measuring (CB-521): GET /identity and the raw media
    // for each state. Never sends a chat message and never wakes the VM.
    case "clips":
    {
        if (args.Length < 2) { Console.Error.WriteLine("clips <outDir>"); return 1; }
        var plain = Transport("plain");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var access = JsonDocument.Parse((await plain.SendAsync("POST", "https://muse.ai/api/auth/check", Headers(cookies, null), [], cts.Token)).Body)
            .RootElement.GetProperty("access_token").GetString()!;
        var vm = JsonDocument.Parse((await plain.SendAsync("GET", "https://muse.ai/api/session", Headers(cookies, null), null, cts.Token)).Body)
            .RootElement.GetProperty("vm_id").GetString()!;
        var hatch = JsonDocument.Parse((await plain.SendAsync("POST", "https://muse.ai/api/hatch/token", Headers(cookies, access),
            JsonSerializer.SerializeToUtf8Bytes(new { vmAddress = $"wss://{vm}.metaaivm.com/", vmName = vm }), cts.Token)).Body)
            .RootElement.GetProperty("token").GetString()!;
        return await MuseClipsProbe.RunAsync(new Uri($"wss://{GatewayHost}/v1/noise?vm_id={vm}&auth_token={Uri.EscapeDataString(hatch)}"), args[1]);
    }

    case "call":
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("call <GET|POST> <path> [jsonBody]");
            return 1;
        }

        var verb = args[1].ToUpperInvariant();
        if (verb != "GET" && Environment.GetEnvironmentVariable("MUSE_PROBE_ALLOW_WRITE") != "1")
        {
            Console.Error.WriteLine("Refusing a non-GET call without MUSE_PROBE_ALLOW_WRITE=1.");
            return 1;
        }

        var ok = await Chain(Transport("plain"), cookies, (verb, args[2], args.Length > 3 ? args[3] : null));
        return ok ? 0 : 2;
    }

    // Opens chat.subscribe the way the web client does and prints the shape
    // of each ndjson record as it arrives, for N seconds. A listener: it
    // sends nothing into the chat.
    case "watch":
    {
        var seconds = args.Length > 1 && int.TryParse(args[1], out var n) ? n : 20;
        var body = args.Length > 2
            ? JsonSerializer.Serialize(new { capabilities = new[] { "chat_cancel", "delta_stream" }, session_id = args[2] })
            : "{\"capabilities\":[\"chat_cancel\",\"delta_stream\"]}";
        await Chain(Transport("plain"), cookies, ("POST", "/chat/subscribe", body), seconds);
        return 0;
    }

    // The one-message capture (see MuseCapture). Sends the lead-approved text
    // once, and only with the explicit switch and an unused marker.
    case "capture":
    {
        var marker = args.Length > 1 ? args[1] + ".sent" : "muse-capture.sent";
        if (Environment.GetEnvironmentVariable("MUSE_PROBE_ALLOW_WRITE") != "1"
            || args.Length < 3 || args[2] != MuseCapture.ApprovedText || File.Exists(marker))
        {
            Console.Error.WriteLine("capture <logPath> \"<the approved text>\" with MUSE_PROBE_ALLOW_WRITE=1, once. Refusing.");
            return 1;
        }

        File.WriteAllText(marker, DateTime.UtcNow.ToString("o"));
        var ok = await Chain(Transport("plain"), cookies, null, capture: (args[1], args[2]));
        return ok ? 0 : 2;
    }

    default:
        Console.Error.WriteLine($"Unknown command '{command}'.");
        return 1;
}

static ITransport Transport(string name) => name switch
{
    "plain" => new PlainTransport(HttpVersion.Version11),
    "plain-h2" => new PlainTransport(HttpVersion.Version20),
    "bc" => new BcTransport(tls12Only: false),
    "bc12" => new BcTransport(tls12Only: true),
    _ => throw new ArgumentException($"unknown transport '{name}'"),
};

// The muse.ai rows of a Netscape jar as one Cookie header. curl marks
// HttpOnly rows, hatch_sess among them, with a #HttpOnly_ prefix.
static string CookieHeader(string jar)
{
    var parts = new List<string>();

    foreach (var raw in jar.Split('\n'))
    {
        var line = raw.TrimEnd('\r');
        if (line.StartsWith("#HttpOnly_", StringComparison.Ordinal)) line = line["#HttpOnly_".Length..];
        if (line.Length == 0 || line.StartsWith('#')) continue;

        var cols = line.Split('\t');
        if (cols.Length < 7) continue;
        if (cols[0] is "muse.ai" or ".muse.ai") parts.Add($"{cols[5]}={cols[6]}");
    }

    return string.Join("; ", parts);
}

static Dictionary<string, string> Headers(string? cookies, string? bearer, bool secFetch = true)
{
    var h = new Dictionary<string, string>
    {
        ["User-Agent"] = UserAgent,
        ["Referer"] = "https://muse.ai/",
        ["Origin"] = "https://muse.ai",
        ["Accept"] = "application/json",
    };

    if (secFetch)
    {
        h["Sec-Fetch-Site"] = "same-origin";
        h["Sec-Fetch-Mode"] = "cors";
        h["Sec-Fetch-Dest"] = "empty";
    }

    if (cookies is not null) h["Cookie"] = cookies;
    if (bearer is not null) h["Authorization"] = $"Bearer {bearer}";
    return h;
}

static async Task<T?> Hop<T>(string name, Func<Task<(T? Value, string Detail)>> run)
{
    var clock = Stopwatch.StartNew();

    try
    {
        var (value, detail) = await run();
        Console.WriteLine($"  {(value is null ? "FAIL" : "pass")}  {name,-34} {clock.ElapsedMilliseconds,5} ms  {detail}");
        return value;
    }
    catch (Exception e)
    {
        // The innermost exception is the one that says reset vs alert vs timeout.
        var inner = e;
        while (inner.InnerException is not null) inner = inner.InnerException;
        Console.WriteLine($"  FAIL  {name,-34} {clock.ElapsedMilliseconds,5} ms  {e.GetType().Name}: {inner.GetType().Name}: {inner.Message}");
        return default;
    }
}

static async Task<bool> Chain(ITransport transport, string cookies, (string Verb, string Path, string? Body)? call, int watchSeconds = 0, (string LogPath, string Text)? capture = null)
{
    Console.WriteLine($"== transport: {transport.Name}");
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    var ct = cts.Token;

    var access = await Hop("POST muse.ai/api/auth/check", async () =>
    {
        var r = await transport.SendAsync("POST", "https://muse.ai/api/auth/check", Headers(cookies, null), [], ct);
        var token = r.Status == 200 ? JsonDocument.Parse(r.Body).RootElement.GetProperty("access_token").GetString() : null;
        return (token, $"{r.Status} {r.Protocol} access_token={token?.Length ?? 0} chars");
    });
    if (access is null) return false;

    var vm = await Hop("GET  muse.ai/api/session", async () =>
    {
        var r = await transport.SendAsync("GET", "https://muse.ai/api/session", Headers(cookies, null), null, ct);
        string? id = null;
        var keys = "";
        if (r.Status == 200)
        {
            var root = JsonDocument.Parse(r.Body).RootElement;
            keys = string.Join(",", root.EnumerateObject().Select(p => p.Name));
            if (root.TryGetProperty("vm_id", out var v)) id = v.GetString();
        }

        // The state words are an enum the service publishes, not account data.
        var state = r.Status == 200 ? string.Join(" ", new[] { "status", "vm_state", "vm_state_source", "vm_type", "migration_state" }
            .Select(k => JsonDocument.Parse(r.Body).RootElement.TryGetProperty(k, out var v) ? $"{k}={v}" : $"{k}=(absent)")) : "";

        return (id, $"{r.Status} {r.Protocol} vm_id={id?.Length ?? 0} chars {state} keys=[{keys}]");
    });
    if (vm is null) return false;

    var hatch = await Hop("POST muse.ai/api/hatch/token", async () =>
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { vmAddress = $"wss://{vm}.metaaivm.com/", vmName = vm });
        var r = await transport.SendAsync("POST", "https://muse.ai/api/hatch/token", Headers(cookies, access), body, ct);
        var token = r.Status == 200 ? JsonDocument.Parse(r.Body).RootElement.GetProperty("token").GetString() : null;
        return (token, $"{r.Status} {r.Protocol} token={token?.Length ?? 0} chars");
    });
    if (hatch is null) return false;

    var uri = new Uri($"wss://{GatewayHost}/v1/noise?vm_id={vm}&auth_token={Uri.EscapeDataString(hatch)}");

    var socket = await Hop($"WSS  {GatewayHost}/v1/noise", async () =>
    {
        var ws = await transport.ConnectAsync(uri, ct);
        return ((WebSocket?)ws, $"state={ws.State}");
    });
    if (socket is null) return false;

    using var socketLifetime = socket;

    var tunnel = await Hop("Noise XX handshake", async () =>
    {
        var noise = new MuseNoiseHandshake(true, RandomNumberGenerator.GetBytes(32));
        await socket.SendAsync(noise.WriteMessage(), WebSocketMessageType.Binary, true, ct);

        var second = await Receive(socket, ct);
        var payload = noise.ReadMessage(second);

        var third = noise.WriteMessage();
        await socket.SendAsync(third, WebSocketMessageType.Binary, true, ct);

        (MuseNoiseCipher Send, MuseNoiseCipher Receive)? pair = noise.Split();
        var detail = $"msg2={second.Length} bytes payload={payload.Length} ({DescribePayload(payload)}) msg3={third.Length} bytes rs={noise.RemoteStatic?.Length} bytes (sha256 prefix {Convert.ToHexStringLower(SHA256.HashData(noise.RemoteStatic!))[..6]}; payload's last 32 bytes are rs: {payload.Length >= 32 && payload.AsSpan(payload.Length - 32).SequenceEqual(noise.RemoteStatic)})";
        return (pair, detail);
    });
    if (tunnel is null) return false;

    if (capture is { } cap)
    {
        using var capCts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var code = await MuseCapture.RunAsync(
            async m => await socket.SendAsync(m, WebSocketMessageType.Binary, true, capCts.Token),
            t => Receive(socket, t), tunnel.Value.Send, tunnel.Value.Receive, cap.Text, cap.LogPath, capCts.Token);
        try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch { }
        return code == 0;
    }

    var (verb, path, bodyJson) = call ?? ("GET", "/chat/history?limit=1", null);

    var reply = await Hop($"{verb} {path}", async () =>
    {
        var body = bodyJson is null ? [] : Encoding.UTF8.GetBytes(bodyJson);
        var headers = new List<MuseHeader> { new("x-request-id", Guid.NewGuid().ToString()) };
        if (body.Length > 0) headers.Add(new MuseHeader("content-type", "application/json"));

        var frame = new MuseServiceFrame(1) { Request = new MuseAppRequest(verb, path, headers, body, true) };
        var outer = MuseEnvelope.EncodeRequest(MuseService.Daemon, frame.Encode());
        var transportFrame = new MuseTransportFrame(BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)), 0, 1, outer);
        await socket.SendAsync(tunnel.Value.Send.Encrypt(transportFrame.Encode()), WebSocketMessageType.Binary, true, ct);

        var assembler = new MuseChunkAssembler();
        using var collected = new MemoryStream();
        int? status = null;
        var contentType = "";
        int wsFrames = 0, chunked = 0;

        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (watchSeconds > 0) watch.CancelAfter(TimeSpan.FromSeconds(watchSeconds));
        var printed = 0L;
        var records = 0;

        while (true)
        {
            byte[] cipher;
            try
            {
                cipher = await Receive(socket, watch.Token);
            }
            catch (OperationCanceledException) when (watchSeconds > 0)
            {
                return ((byte[]?)collected.ToArray(), $"watched {watchSeconds}s status={status} type={contentType} records={records} wsFrames={wsFrames}");
            }

            var decrypted = MuseTransportFrame.Decode(tunnel.Value.Receive.Decrypt(cipher));
            wsFrames++;
            if (decrypted.TotalChunks > 1) chunked++;

            var whole = assembler.Offer(decrypted);
            if (whole is null) continue;

            var sf = MuseServiceFrame.Decode(MuseEnvelope.DecodeResponse(whole));
            if (sf.StreamId != 1) continue;

            if (sf.Response is { } resp)
            {
                status = resp.Status;
                contentType = resp.Headers.FirstOrDefault(h => h.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase))?.Value ?? "";
                collected.Write(resp.Body);
                if (resp.EndBody) break;
            }
            else if (sf.BodyChunk is { } chunk)
            {
                collected.Write(chunk.Data);
                if (chunk.EndBody) break;
            }
            else if (sf.Reset is { } reset)
            {
                return (null, $"stream reset code={reset.Code} reason={reset.Reason}");
            }

            // Each complete line so far, as a shape.
            while (watchSeconds > 0)
            {
                var all = collected.GetBuffer().AsSpan((int)printed, (int)(collected.Length - printed));
                var eol = all.IndexOf((byte)'\n');
                if (eol < 0) break;

                if (eol > 0) Console.WriteLine($"    record {++records}: {eol} bytes {Words(all[..eol].ToArray())} {Shape(all[..eol].ToArray())}");
                printed += eol + 1;
            }
        }

        var bytes = collected.ToArray();
        return ((byte[]?)bytes, $"status={status} type={contentType} body={bytes.Length} bytes wsFrames={wsFrames} chunkedFrames={chunked} shape={Shape(bytes)}");
    });

    if (reply is not null && call is not null && Environment.GetEnvironmentVariable("MUSE_PROBE_DUMP") is { Length: > 0 } dump)
    {
        File.WriteAllBytes(dump, reply);
        Console.WriteLine($"  body written to {dump}");
    }

    try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct); } catch { }

    return reply is not null;
}

// The reply's structure with every value removed: key names and types only,
// which is all a findings file needs and nothing a transcript should not hold.
static string Shape(byte[] json)
{
    try
    {
        return Describe(JsonDocument.Parse(json).RootElement, 0);
    }
    catch (JsonException)
    {
        return "(not JSON)";
    }

    static int ShapeDepth() => int.TryParse(Environment.GetEnvironmentVariable("MUSE_PROBE_DEPTH"), out var d) ? d : 3;

    static string Describe(JsonElement e, int depth) => e.ValueKind switch
    {
        JsonValueKind.Object when depth >= ShapeDepth() => "{..}",
        JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().Select(p => p.Name + ":" + Describe(p.Value, depth + 1))) + "}",
        JsonValueKind.Array => $"[{e.GetArrayLength()}" + (e.GetArrayLength() > 0 ? " x " + Describe(e[0], depth + 1) : "") + "]",
        JsonValueKind.String => "str",
        // MUSE_PROBE_DIGITS=1 says how many digits a number has (10 is epoch seconds,
        // 13 milliseconds) without printing the number.
        JsonValueKind.Number when Environment.GetEnvironmentVariable("MUSE_PROBE_DIGITS") == "1" =>
            $"num({e.GetRawText().TrimStart('-').Split('.')[0].Length}d)",
        JsonValueKind.Number => "num",
        JsonValueKind.True or JsonValueKind.False => "bool",
        _ => "null",
    };
}

// The structure of the handshake payload without its bytes: whether it is
// text, and if it parses as protobuf, each field's number, wire type and
// length. Varints at or under 1000 are printed, since a mode flag is the
// thing being looked for; anything longer is reported by size alone.
static string DescribePayload(byte[] payload)
{
    if (payload.Length == 0) return "empty";

    var printable = payload.All(b => b is >= 0x20 and < 0x7f);
    var fields = new List<string>();

    try
    {
        var r = new MuseProtoReader(payload);
        while (r.Next(out var field, out var wire))
        {
            if (field == 0 || fields.Count > 16) throw new InvalidDataException();

            if (wire == 0)
            {
                var v = r.Varint();
                fields.Add($"{field}:varint={(v <= 1000 ? v.ToString() : "(large)")}");
            }
            else if (wire == 2)
            {
                var inner = r.Bytes();
                var bytes = inner.ToArray();
                var nested = bytes.Length is > 2 and < 64 && !ReferenceEquals(bytes, payload) && payload.Length != bytes.Length
                    ? DescribePayload(bytes) : "";
                var distinct = bytes.Distinct().Count();
                fields.Add($"{field}:bytes[{bytes.Length}] distinct={distinct}{(bytes.All(b => b is >= 0x20 and < 0x7f) ? " ascii" : "")}{(nested.Contains("does not parse") || nested.Length == 0 ? "" : " {" + nested + "}")}");
            }
            else
            {
                r.Skip(wire);
                fields.Add($"{field}:wire{wire}");
            }
        }
    }
    catch (InvalidDataException)
    {
        fields.Clear();
    }

    var tag = Convert.ToHexStringLower(SHA256.HashData(payload))[..6];
    return $"sha256 prefix {tag}; printable ascii: {printable}; as protobuf: {(fields.Count > 0 ? string.Join(" ", fields) : "does not parse")}";
}

// The enum-like words of a subscription record: which event it is and what
// state it reports. Never the text fields.
static string Words(byte[] json)
{
    try
    {
        var root = JsonDocument.Parse(json).RootElement;
        var words = new List<string>();

        foreach (var key in new[] { "event", "type" })
            if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String) words.Add($"{key}={v.GetString()}");

        if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
            foreach (var key in new[] { "status", "activity_code", "is_thread" })
                if (payload.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null) words.Add($"payload.{key}={v}");

        return string.Join(" ", words);
    }
    catch (JsonException)
    {
        return "";
    }
}

static async Task<byte[]> Receive(WebSocket socket, CancellationToken ct)
{
    using var message = new MemoryStream();
    var buffer = new byte[64 * 1024];

    while (true)
    {
        var r = await socket.ReceiveAsync(buffer, ct);
        if (r.MessageType == WebSocketMessageType.Close)
            throw new IOException($"gateway closed the socket: {(int?)socket.CloseStatus} {socket.CloseStatusDescription}");

        message.Write(buffer, 0, r.Count);
        if (r.EndOfMessage) return message.ToArray();
    }
}

// Each of these must FAIL for the chain's passes to mean anything; a control
// that passes is printed as UNEXPECTED and fails the run.
static async Task<bool> Controls(string cookies)
{
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
    var ct = cts.Token;
    // MUSE_PROBE_CONTROLS=bc runs the same refusals over BouncyCastle, which
    // reads the status line itself: on Windows the platform TLS reports a
    // refused upgrade as an SChannel error with no status at all.
    ITransport plain = Environment.GetEnvironmentVariable("MUSE_PROBE_CONTROLS") == "bc"
        ? new BcTransport(tls12Only: false)
        : new PlainTransport(HttpVersion.Version11);
    Console.WriteLine($"== controls over: {plain.Name}");
    var good = true;

    // `control: false` is a question rather than a control: it is printed
    // either way and never fails the run.
    async Task Refused(string name, Func<Task<string>> run, bool control = true)
    {
        string outcome;
        bool refused;

        try
        {
            outcome = await run();
            refused = !outcome.StartsWith("200", StringComparison.Ordinal) && !outcome.StartsWith("open", StringComparison.Ordinal);
        }
        catch (Exception e)
        {
            var inner = e;
            while (inner.InnerException is not null) inner = inner.InnerException;
            outcome = $"{e.GetType().Name}: {inner.GetType().Name}: {inner.Message}";
            refused = true;
        }

        var verdict = refused ? "refused   " : control ? "UNEXPECTED" : "accepted  ";
        Console.WriteLine($"  {(control ? "control" : "info   ")}  {verdict}  {name,-46} {outcome}");
        if (control) good &= refused;
    }

    Console.WriteLine("== controls (each should be refused)");

    await Refused("session, no cookies", async () =>
        Status(await plain.SendAsync("GET", "https://muse.ai/api/session", Headers(null, null), null, ct)));

    await Refused("auth/check, no cookies", async () =>
        Status(await plain.SendAsync("POST", "https://muse.ai/api/auth/check", Headers(null, null), [], ct)));

    await Refused("auth/check, cookies but no Sec-Fetch-*", async () =>
        Status(await plain.SendAsync("POST", "https://muse.ai/api/auth/check", Headers(cookies, null, secFetch: false), [], ct)));

    await Refused("auth/check, cookies, no Origin/Referer/UA", async () =>
        Status(await plain.SendAsync("POST", "https://muse.ai/api/auth/check",
            new Dictionary<string, string> { ["Cookie"] = cookies, ["Accept"] = "application/json" }, [], ct)));

    // The rest need a real vm id and token to corrupt.
    var access = JsonDocument.Parse((await plain.SendAsync("POST", "https://muse.ai/api/auth/check", Headers(cookies, null), [], ct)).Body)
        .RootElement.GetProperty("access_token").GetString()!;
    var session = JsonDocument.Parse((await plain.SendAsync("GET", "https://muse.ai/api/session", Headers(cookies, null), null, ct)).Body).RootElement;
    var vm = session.GetProperty("vm_id").GetString()!;

    // Where the session says the VM itself lives, reported only as whether
    // it is the name muse-cli's notes assume.
    var endpoint = session.TryGetProperty("endpoint_url", out var ep) && Uri.TryCreate(ep.GetString(), UriKind.Absolute, out var parsed) ? parsed : null;
    Console.WriteLine($"  endpoint_url: scheme={endpoint?.Scheme ?? "(none)"} host is <vm_id>.metaaivm.com: {endpoint?.Host == $"{vm}.metaaivm.com"} host ends .metaaivm.com: {endpoint?.Host.EndsWith(".metaaivm.com")}");

    await Refused("session, cookies but no Sec-Fetch-*", async () =>
        Status(await plain.SendAsync("GET", "https://muse.ai/api/session", Headers(cookies, null, secFetch: false), null, ct)), control: false);

    var tokenBody = JsonSerializer.SerializeToUtf8Bytes(new { vmAddress = $"wss://{vm}.metaaivm.com/", vmName = vm });

    await Refused("hatch/token, cookies but no bearer", async () =>
        Status(await plain.SendAsync("POST", "https://muse.ai/api/hatch/token", Headers(cookies, null), tokenBody, ct)), control: false);

    await Refused("hatch/token, bearer but no cookies", async () =>
        Status(await plain.SendAsync("POST", "https://muse.ai/api/hatch/token", Headers(null, access), tokenBody, ct)), control: false);

    var hatch = JsonDocument.Parse((await plain.SendAsync("POST", "https://muse.ai/api/hatch/token", Headers(cookies, access), tokenBody, ct)).Body)
        .RootElement.GetProperty("token").GetString()!;

    // One character changed in the middle of the token.
    var chars = hatch.ToCharArray();
    chars[chars.Length / 2] = chars[chars.Length / 2] == 'A' ? 'B' : 'A';
    var corrupted = new string(chars);

    await Refused("noise socket, corrupted auth_token", async () =>
        await Open(plain, new Uri($"wss://{GatewayHost}/v1/noise?vm_id={vm}&auth_token={Uri.EscapeDataString(corrupted)}"), ct));

    await Refused("noise socket, no auth_token", async () =>
        await Open(plain, new Uri($"wss://{GatewayHost}/v1/noise?vm_id={vm}"), ct));

    await Refused("noise socket, good token, wrong vm_id", async () =>
        await Open(plain, new Uri($"wss://{GatewayHost}/v1/noise?vm_id={Guid.NewGuid()}&auth_token={Uri.EscapeDataString(hatch)}"), ct));

    await Refused("noise socket, no Origin or User-Agent", async () =>
        await Open(new PlainTransport(HttpVersion.Version11, bare: true),
            new Uri($"wss://{GatewayHost}/v1/noise?vm_id={vm}&auth_token={Uri.EscapeDataString(hatch)}"), ct), control: false);

    if (endpoint is not null)
        await Refused("noise socket on the session's endpoint host", async () =>
            await Open(plain, new Uri($"wss://{endpoint.Host}/v1/noise?vm_id={vm}&auth_token={Uri.EscapeDataString(hatch)}"), ct), control: false);

    return good;

    static string Status(HttpResult r) => $"{r.Status} {r.Protocol} body={r.Body.Length} bytes";

    // A socket that opens is only half the question: the gateway may accept
    // the upgrade and refuse at the first Noise message, so send one.
    static async Task<string> Open(ITransport transport, Uri uri, CancellationToken ct)
    {
        using var ws = await transport.ConnectAsync(uri, ct);
        var noise = new MuseNoiseHandshake(true, RandomNumberGenerator.GetBytes(32));
        await ws.SendAsync(noise.WriteMessage(), WebSocketMessageType.Binary, true, ct);
        var second = await Receive(ws, ct);
        noise.ReadMessage(second);
        return $"open and answered the handshake ({second.Length} bytes)";
    }
}

internal sealed record HttpResult(int Status, string Protocol, byte[] Body);

internal interface ITransport
{
    string Name { get; }
    Task<HttpResult> SendAsync(string method, string url, Dictionary<string, string> headers, byte[]? body, CancellationToken ct);
    Task<WebSocket> ConnectAsync(Uri uri, CancellationToken ct);
}

// What the app would use if nothing more is needed: the platform's own TLS
// (SecureTransport/Network.framework on macOS, SChannel on Windows).
internal sealed class PlainTransport : ITransport
{
    private readonly Version _version;
    private readonly HttpClient _http;

    private readonly bool _bare;

    public PlainTransport(Version version, bool bare = false)
    {
        _version = version;
        _bare = bare;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        });
    }

    public string Name => $"plain (HttpClient/ClientWebSocket, HTTP/{_version})";

    public async Task<HttpResult> SendAsync(string method, string url, Dictionary<string, string> headers, byte[]? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url)
        {
            Version = _version,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        }

        foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);

        using var response = await _http.SendAsync(request, ct);
        return new HttpResult((int)response.StatusCode, $"HTTP/{response.Version}", await response.Content.ReadAsByteArrayAsync(ct));
    }

    public async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        if (_bare)
        {
            await ws.ConnectAsync(uri, ct);
            return ws;
        }

        ws.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/153.0.0.0 Safari/537.36");
        ws.Options.SetRequestHeader("Origin", "https://muse.ai");
        await ws.ConnectAsync(uri, ct);
        return ws;
    }
}

// BouncyCastle's managed TLS, one connection per request, HTTP/1.1 written by
// hand. Sequential use only, so the blocking stream is safe here; the app's
// OpenClawSocket has the non-blocking arrangement a concurrent reader needs.
internal sealed class BcTransport : ITransport
{
    private readonly bool _tls12Only;

    public BcTransport(bool tls12Only) => _tls12Only = tls12Only;

    public string Name => _tls12Only
        ? "bc12 (BouncyCastle TLS 1.2 only, HTTP/1.1)"
        : "bc (BouncyCastle TLS 1.3+1.2 default hello, HTTP/1.1)";

    private async Task<Stream> OpenAsync(string host, CancellationToken ct)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(host, 443, ct);

        var protocol = new TlsClientProtocol(tcp.GetStream());
        protocol.Connect(new ProbeTlsClient(host, _tls12Only));
        return protocol.Stream;
    }

    public async Task<HttpResult> SendAsync(string method, string url, Dictionary<string, string> headers, byte[]? body, CancellationToken ct)
    {
        var uri = new Uri(url);
        await using var stream = await OpenAsync(uri.Host, ct);

        var sb = new StringBuilder();
        sb.Append($"{method} {uri.PathAndQuery} HTTP/1.1\r\nHost: {uri.Host}\r\nConnection: close\r\n");
        foreach (var (key, value) in headers) sb.Append($"{key}: {value}\r\n");
        if (body is not null) sb.Append($"Content-Type: application/json\r\nContent-Length: {body.Length}\r\n");
        sb.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
        if (body is { Length: > 0 }) await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);

        using var all = new MemoryStream();
        var buffer = new byte[16 * 1024];

        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0) all.Write(buffer, 0, read);
        }
        catch (TlsNoCloseNotifyException)
        {
            // A server that drops the socket without close_notify after a
            // Connection: close response; the bytes already read are whole.
        }

        var raw = all.ToArray();
        var split = raw.AsSpan().IndexOf("\r\n\r\n"u8);
        if (split < 0) throw new IOException($"no HTTP response ({raw.Length} bytes read)");

        var head = Encoding.ASCII.GetString(raw, 0, split);
        var status = int.Parse(head.Split(' ')[1]);
        var payload = raw[(split + 4)..];

        if (head.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase)) payload = Dechunk(payload);

        return new HttpResult(status, "HTTP/1.1", payload);
    }

    private static byte[] Dechunk(byte[] data)
    {
        using var output = new MemoryStream();
        var at = 0;

        while (at < data.Length)
        {
            var eol = data.AsSpan(at).IndexOf("\r\n"u8);
            if (eol < 0) break;

            var size = Convert.ToInt32(Encoding.ASCII.GetString(data, at, eol).Split(';')[0].Trim(), 16);
            at += eol + 2;
            if (size == 0) break;

            output.Write(data, at, size);
            at += size + 2;
        }

        return output.ToArray();
    }

    public async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken ct)
    {
        var stream = await OpenAsync(uri.Host, ct);
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));

        var request =
            $"GET {uri.PathAndQuery} HTTP/1.1\r\nHost: {uri.Host}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\nOrigin: https://muse.ai\r\n" +
            "User-Agent: Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/153.0.0.0 Safari/537.36\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), ct);
        await stream.FlushAsync(ct);

        // One byte at a time: the first WebSocket frame follows the headers
        // on the same stream and a buffered read would swallow it.
        var head = new StringBuilder();
        var one = new byte[1];

        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, ct) == 0) throw new IOException("closed during the WebSocket upgrade");
            head.Append((char)one[0]);
            if (head.Length > 16 * 1024) throw new IOException("no end of upgrade headers");
        }

        var statusLine = head.ToString().Split("\r\n")[0];
        if (!statusLine.StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
            throw new IOException($"upgrade refused: {statusLine}");

        return WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = false });
    }

    // Validates the chain against the platform trust store, by name: unlike
    // OpenClaw's self-signed LAN gateway, these are public hosts with public
    // certificates, and a probe that skipped the check would be measuring a
    // different client from any the app could ship.
    private sealed class ProbeTlsClient : DefaultTlsClient
    {
        private readonly string _host;
        private readonly bool _tls12Only;

        public ProbeTlsClient(string host, bool tls12Only)
            : base(new BcTlsCrypto(new Org.BouncyCastle.Security.SecureRandom()))
        {
            _host = host;
            _tls12Only = tls12Only;
        }

        protected override ProtocolVersion[] GetSupportedVersions() =>
            _tls12Only ? ProtocolVersion.TLSv12.Only() : ProtocolVersion.TLSv13.DownTo(ProtocolVersion.TLSv12);

        protected override IList<ServerName> GetSniServerNames() =>
            [new ServerName(NameType.host_name, Encoding.ASCII.GetBytes(_host))];

        protected override IList<ProtocolName> GetProtocolNames() => [ProtocolName.Http_1_1];

        public override TlsAuthentication GetAuthentication() => new Auth(_host);

        private sealed class Auth : TlsAuthentication
        {
            private readonly string _host;

            public Auth(string host) => _host = host;

            public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                var chain = serverCertificate.Certificate.GetCertificateList();
                using var leaf = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(chain[0].GetEncoded());
                using var x509 = new System.Security.Cryptography.X509Certificates.X509Chain();

                for (var i = 1; i < chain.Length; i++)
                    x509.ChainPolicy.ExtraStore.Add(System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(chain[i].GetEncoded()));

                if (!x509.Build(leaf) || !leaf.MatchesHostname(_host))
                    throw new TlsFatalAlert(AlertDescription.bad_certificate);
            }

            public TlsCredentials GetClientCredentials(CertificateRequest certificateRequest) => null!;
        }
    }
}
