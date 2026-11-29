using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orbweaver;
using static Orbweaver.RelayCrypto;

// CB-315: a stand-in phone that answers amber prompts, for QA's gate controls.
//
//   dotnet run --project tools/relay-probe -- [relay] --answer-phone --qr <qr text | @file>
//
// Pairs with whatever desktop made the QR (the installed app under
// ORBWEAVER_RELAY_TEST_HOOKS=1), then prints every action frame the desktop
// sends — prompt (with its e opened), resolved, err — and reads commands on
// stdin to answer the LAST prompt seen, signing exactly as the iPhone does:
// ECDSA P-256 over UTF-8("orbweaver-answer-v1") || the canonical body, by this
// phone's identity key. Every field can be forged, one per control:
//
//   answer <action> [scope=…] [note=…]       a correctly signed answer to the
//          [prompt:N]                        latest prompt, or to the Nth seen
//          [set:<field>=<value>]...          change a field AFTER signing
//                                            (request_id session_id action scope
//                                            note nonce expires_at screen_hash sig)
//          [signbody:<field>=<value>]...     sign a body with this field changed,
//                                            send the real one (a bad signature)
//          [sign:other]                      sign with a different key
//          [sign:watch]                      sign with the watch key and mark
//                                            it key:"watch" (CB-323); key=<v>
//                                            forges the marker on its own
//   watch add [at=N] [sign:watch]            CB-323: publish this phone's watch
//                                            key (key.add, signed by the
//                                            identity key; sign:watch is the
//                                            "key vouches for itself" control)
//   watch remove [at=N] [sign:id]            withdraw it (key.remove, signed by
//                                            the watch key; sign:id is a control)
//   watch new                                make a fresh watch key (not sent)
//   hold / answer … held                     snapshot the latest prompt now, answer it later
//   replay                                   resend the last answer, same nonce
//   wait <seconds>                           sleep before the next command
//   list_dir <path> [hidden]                 CB-339: send a frames-v11 list_dir (empty path = the top level;
//                                            quote a path with spaces) and print each dir/err reply with the
//                                            milliseconds since the request, so a timeout or a stall shows
//   roster                                   CB-521: reprint the latest roster the desktop sent (the state-class
//                                            roster and every delta are also printed as they arrive; a row whose
//                                            cli or id says muse is starred)
//   chat <session_id> [before=N]             CB-521: send a watch request for one session (a Muse chat is
//                                            "muse:<id>") and print every chat window that comes back — line
//                                            count, first/last line number, any picture refs; before=N pages older
//   prefs [muse_rows] [paperclip_personas]   CB-521: send the phone's prefs frame (class pair, done_alerts "leads"); the
//                                            named keys are sent true. A desk admits Muse rows to a phone only
//                                            after muse_rows:true, so send it, then `roster`. `prefs` alone is the
//                                            negative control (the roster must lose its Muse rows again)
//   images [n]                               fetch the first n (default 3) picture hashes seen on chat lines as
//                                            chat_image requests; the transfer is reassembled and its SHA-256
//                                            checked against the hash
//   unchat <session_id>                      stop the watch
//   persona <hash>                           send a persona_image request (the animated avatar frames)
//   sendtext <session_id> <text>             a frames-v4 input frame. NEVER aimed at a real Muse account without
//                                            the lead's go: it is what the desktop's send switch gates, and the
//                                            printed ok/err is the thing to read
//   unlink                                   unlink from the phone side and exit
//   quit                                     exit without unlinking
//
// For tell and other, scope defaults to the SHA-256 hex of note, as the phone computes it.
internal static class AnswerPhone
{
    private static string Now() => DateTimeOffset.UtcNow.ToString("HH:mm:ss.fff");

    internal static async Task<int> RunAsync(Uri baseUrl, string qrText)
    {
        var q = qrText[(qrText.IndexOf('?') + 1)..].Split('&').Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]);
        var k = FromBase64Url(q["k"])!;
        var (dIdPub, dKaPub, desktopId) = (k[..65], k[65..], q["d"]);
        var phId = GenerateKeyPair();
        var phKa = GenerateKeyPair();
        var other = GenerateKeyPair();
        var watch = GenerateKeyPair();
        using var http = new HttpClient { BaseAddress = baseUrl };
        var body = new Dictionary<string, string> { ["platform"] = "ios", ["app_version"] = "probe", ["name"] = "Probe iPhone", ["id_pub"] = Hex(phId.Public), ["ka_pub"] = Hex(phKa.Public) };
        var first = await (await http.PostAsJsonAsync("/v1/register", body)).Content.ReadFromJsonAsync<JsonElement>();
        body["challenge"] = first.GetProperty("challenge").GetString()!;
        body["sig"] = Base64Url(Sign(phId, RegisterMessage(FromBase64Url(body["challenge"])!)));
        var reg = await (await http.PostAsJsonAsync("/v1/register", body)).Content.ReadFromJsonAsync<JsonElement>();
        var phoneId = reg.GetProperty("device_id").GetString()!;

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new UriBuilder(baseUrl) { Scheme = baseUrl.Scheme == "http" ? "ws" : "wss", Path = "/v1/socket" }.Uri, default);
        var sendLock = new SemaphoreSlim(1, 1);
        async Task Send(object f)
        {
            await sendLock.WaitAsync();
            try { await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(f), WebSocketMessageType.Text, true, default); }
            finally { sendLock.Release(); }
        }

        var buf = new byte[256 * 1024];
        async Task<JsonElement?> Receive(int seconds)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            try
            {
                var len = 0;
                ValueWebSocketReceiveResult r;
                do { r = await ws.ReceiveAsync(buf.AsMemory(len), cts.Token); len += r.Count; } while (!r.EndOfMessage);
                return JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, len)).RootElement.Clone();
            }
            catch (OperationCanceledException) { return null; }
        }

        await Send(new { t = "hello", device_id = phoneId, token = reg.GetProperty("token").GetString(), platform = "ios", app_version = "probe", proto = 2 });
        await Receive(10);
        var pairKey = PairKey(FromBase64Url(q["s"])!, q["o"], desktopId, phoneId);
        var req = $"{{\"t\":\"pair.request\",\"phone_id\":\"{phoneId}\",\"name\":\"Probe iPhone\",\"id_pub\":\"{Hex(phId.Public)}\",\"ka_pub\":\"{Hex(phKa.Public)}\"}}";
        await Send(new { v = 2, id = RelayLink.Ulid(DateTimeOffset.UtcNow), from = phoneId, to = desktopId, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), @class = "pair", push = "none", ck = "",
            ct = Seal(pairKey, Nonce(PhoneToDesktop, 0, 0), Encoding.UTF8.GetBytes(req), Aad(phoneId, desktopId, "pair")), offer = q["o"] });
        Console.WriteLine($"{Now()} phone {phoneId} sent pair.request; check code {CheckCodeDisplay(CheckCode(dIdPub, dKaPub, phId.Public, phKa.Public))}");

        JsonElement? accept = null;
        for (var i = 0; i < 200 && accept is null; i++)
        {
            var e = await Receive(120);
            if (e is null) break;
            if (e.Value.TryGetProperty("v", out _) && e.Value.GetProperty("class").GetString() == "pair") accept = e;
        }
        var acc = accept is null ? null : Open(pairKey, accept.Value.GetProperty("ct").GetString(), Aad(desktopId, phoneId, "pair"), DesktopToPhone);
        if (acc is null || !Verify(dIdPub, AcceptMessage(desktopId, phoneId, dIdPub, dKaPub, phId.Public, phKa.Public),
                FromBase64Url(JsonDocument.Parse(acc).RootElement.GetProperty("sig").GetString())))
        {
            Console.WriteLine($"{Now()} FAIL  no verified pair.accept");
            return 1;
        }
        Console.WriteLine($"{Now()} paired with {desktopId}; waiting for prompts (commands on stdin)");

        var basis = SessionBase(SharedSecret(phKa, dKaPub), desktopId, phoneId);
        ulong sent = 0;
        JsonElement? lastPrompt = null;
        var prompts = new List<JsonElement>();   // every prompt, in arrival order, for prompt:N
        JsonElement? held = null;                 // `hold` snapshots the latest prompt; `answer … held` answers it
        object? lastAnswer = null;

        async Task<string> SendSealed(string plaintext, string cls = "action")
        {
            var id = RelayLink.Ulid(DateTimeOffset.UtcNow);
            await Send(new { v = 2, id, from = phoneId, to = desktopId, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                @class = cls, push = "none", ck = "",
                ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, sent++), Encoding.UTF8.GetBytes(plaintext), Aad(phoneId, desktopId, cls)) });
            return id;
        }
        var roster = new Dictionary<string, JsonElement>(StringComparer.Ordinal);   // session_id -> latest row
        var listDirSentAt = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>();   // request id -> when it went

        // Reader: print every frame; remember the last prompt.
        var done = new CancellationTokenSource();
        var reader = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                var e = await Receive(3600);
                if (e is null) continue;
                var f = e.Value;
                if (f.TryGetProperty("t", out var tt))
                {
                    if (tt.GetString() == "ping") { await Send(new { t = "pong" }); continue; }
                    Console.WriteLine($"{Now()} relay {f.GetRawText()}");
                    continue;
                }
                var cls = f.GetProperty("class").GetString()!;
                var ct = f.GetProperty("ct").GetString()!;
                var plain = Open(EpochKey(basis, PeekNonce(ct)!.Value.Epoch), ct, Aad(desktopId, phoneId, cls), DesktopToPhone);
                if (plain is null) { Console.WriteLine($"{Now()} FAIL  a {cls} frame did not open"); continue; }
                var msg = JsonDocument.Parse(plain).RootElement.Clone();
                // CB-323: the desktop's key.ok / key.err for a watch key frame.
                if (cls == "pair" && msg.TryGetProperty("t", out var kt) && kt.GetString()!.StartsWith("key.", StringComparison.Ordinal))
                {
                    Console.WriteLine($"{Now()} pair {Encoding.UTF8.GetString(plain)}");
                    continue;
                }
                // CB-521: rosters, deltas, personas and chat windows, summarised, so one run shows
                // whether a Muse orb reached the phone and what its chat sends back.
                if (cls is "state" or "chat") { Summarise(cls, msg, plain, roster); continue; }
                if (cls != "action") continue;
                var push = f.TryGetProperty("push", out var p) ? p.GetString() : "?";
                var took = msg.TryGetProperty("ref", out var refEl) && refEl.ValueKind == JsonValueKind.String && listDirSentAt.TryGetValue(refEl.GetString()!, out var at0)
                    ? $" (+{(DateTimeOffset.UtcNow - at0).TotalMilliseconds:F0} ms since list_dir)" : "";
                Console.WriteLine($"{Now()} {cls} push={push} id={f.GetProperty("id").GetString()} {Encoding.UTF8.GetString(plain)}{took}");
                if (f.TryGetProperty("e", out var ee))
                {
                    var pt = PushSeal.Open(phKa, ee.GetString());
                    Console.WriteLine($"{Now()}   e ({ee.GetString()!.Length} chars) {(pt is null ? "DID NOT OPEN" : Encoding.UTF8.GetString(pt))}");
                }
                if (msg.GetProperty("t").GetString() == "prompt")
                {
                    lock (prompts) prompts.Add(msg);
                    lastPrompt = msg;
                    Console.WriteLine($"{Now()}   (prompt #{prompts.Count})");
                }
            }
        });

        string? line;
        while ((line = Console.ReadLine()) is not null)
        {
            var words = Tokens(line);
            if (words.Count == 0) continue;
            switch (words[0])
            {
                case "quit":
                    done.Cancel();
                    return 0;
                case "unlink":
                    await Send(new { t = "unlink", peer_id = desktopId });
                    await Task.Delay(1000);
                    done.Cancel();
                    return 0;
                case "wait":
                    await Task.Delay(TimeSpan.FromSeconds(double.Parse(words[1], System.Globalization.CultureInfo.InvariantCulture)));
                    break;
                case "hold":
                    held = lastPrompt;
                    Console.WriteLine($"{Now()} held {(held is { } h ? h.GetProperty("request_id").GetString() : "nothing")}");
                    break;
                case "watch":
                    if (words.Count > 1 && words[1] == "new")
                    {
                        watch = GenerateKeyPair();
                        Console.WriteLine($"{Now()} new watch key {Hex(watch.Public)[..16]}…");
                        break;
                    }
                    var op = words.Count > 1 && words[1] == "remove" ? "remove" : "add";
                    var at = words.FirstOrDefault(w => w.StartsWith("at=")) is { } atw ? long.Parse(atw[3..]) : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var keySigner = op == "add" ? (words.Contains("sign:watch") ? watch : phId) : (words.Contains("sign:id") ? phId : watch);
                    var keySig = Sign(keySigner, RelayWatchKey.Message(RelayWatchKey.Body(op, "watch", Hex(watch.Public), phoneId, at)));
                    var keyText = JsonSerializer.Serialize(new { t = "key." + op, kind = "watch", pub = Hex(watch.Public), at, sig = Base64Url(keySig) });
                    await SendSealed(keyText, "pair");
                    Console.WriteLine($"{Now()} sent {keyText}");
                    break;
                case "list_dir":
                    // The canonical form frames-v11.json pins: t, path, then hidden only when true; non-ASCII and quotes as the relaxed escaper writes them.
                    var ldPath = words.Count > 1 && words[1] != "hidden" ? words[1] : "";
                    var ldText = words.Contains("hidden")
                        ? JsonSerializer.Serialize(new { t = "list_dir", path = ldPath, hidden = true }, Relaxed)
                        : JsonSerializer.Serialize(new { t = "list_dir", path = ldPath }, Relaxed);
                    var ldSentAt = DateTimeOffset.UtcNow;
                    var ldId = await SendSealed(ldText);
                    listDirSentAt[ldId] = ldSentAt;
                    Console.WriteLine($"{Now()} sent list_dir id={ldId} {ldText}");
                    break;
                case "roster":
                    lock (roster) foreach (var row in roster.Values) PrintRow(row);
                    Console.WriteLine($"{Now()} roster: {roster.Count} row(s)");
                    break;
                case "chat":
                case "unchat":
                {
                    var before = words.FirstOrDefault(w => w.StartsWith("before=")) is { } bw ? $",\"before\":{long.Parse(bw[7..])}" : "";
                    var ct0 = words[0] == "chat" ? "watch" : "unwatch";
                    var frame = $"{{\"t\":\"{ct0}\",\"session_id\":{JsonSerializer.Serialize(words[1], Relaxed)}{(words[0] == "chat" ? before : "")}}}";
                    var id = await SendSealed(frame);
                    Console.WriteLine($"{Now()} sent {frame} id={id}");
                    break;
                }
                case "prefs":
                {
                    var keys = words.Skip(1).Where(w => w is "muse_rows" or "paperclip_personas").ToList();
                    var frame = "{\"t\":\"prefs\",\"done_alerts\":\"leads\"" + string.Concat(keys.Select(k => $",\"{k}\":true")) + "}";
                    await SendSealed(frame, "pair");
                    Console.WriteLine($"{Now()} sent {frame}");
                    break;
                }
                case "older":
                {
                    // CB-521: page back from the newest window with watch before=<first held index> until a reset
                    // renumbers from 0 or the first held index is 0 (or N pages), timing each page.
                    var maxPages = words.Count > 1 ? int.Parse(words[1]) : 1000;
                    var started = DateTimeOffset.UtcNow;
                    var pages = 0;
                    var sidOlder = words.Count > 2 ? words[2] : "muse:main";
                    while (pages < maxPages && FirstHeld != 0 && !ResetSeen && FirstHeld != long.MaxValue)
                    {
                        var before = FirstHeld;
                        await SendSealed($"{{\"t\":\"watch\",\"session_id\":{JsonSerializer.Serialize(sidOlder, Relaxed)},\"before\":{before}}}");
                        var t0 = DateTimeOffset.UtcNow;
                        while (FirstHeld == before && !ResetSeen && (DateTimeOffset.UtcNow - t0).TotalSeconds < 12) await Task.Delay(50);
                        if (FirstHeld == before && !ResetSeen) { Console.WriteLine($"{Now()} older: no page for before={before} within 12 s; stopping"); break; }
                        pages++;
                    }
                    Console.WriteLine($"{Now()} older: {pages} page(s) in {(DateTimeOffset.UtcNow - started).TotalSeconds:F1}s; first held index {FirstHeld}, total {LastTotal}, reset {(ResetSeen ? "seen" : "not seen")}");
                    break;
                }
                case "images":
                {
                    string[] hs; lock (ImgHashes) hs = ImgHashes.Distinct().ToArray();
                    Console.WriteLine($"{Now()} {hs.Length} picture hash(es) seen on lines");
                    foreach (var imgHash in hs.Take(words.Count > 1 ? int.Parse(words[1]) : 3))
                    {
                        var frame = $"{{\"t\":\"chat_image\",\"hash\":\"{imgHash}\"}}";
                        await SendSealed(frame);
                        Console.WriteLine($"{Now()} sent chat_image request {imgHash[..12]}…");
                    }
                    break;
                }
                case "personas":
                {
                    // CB-521: request the picture of every Muse row's persona: image_hash and each clip hash.
                    var hashes = new List<(string, string)>();
                    lock (roster)
                        foreach (var row in roster.Values.Where(IsMuse))
                            if (row.TryGetProperty("persona", out var pp) && pp.ValueKind == JsonValueKind.Object)
                            {
                                if (pp.TryGetProperty("image_hash", out var ih) && ih.GetString() is { } h0) hashes.Add(("image_hash", h0));
                                if (pp.TryGetProperty("clips", out var cl) && cl.ValueKind == JsonValueKind.Object)
                                    foreach (var o in cl.EnumerateObject()) hashes.Add(("clip " + o.Name, o.Value.GetString()!));
                            }
                    foreach (var (what, ph) in hashes.DistinctBy(x => x.Item2))
                    {
                        await SendSealed($"{{\"t\":\"persona_image\",\"hash\":\"{ph}\"}}");
                        Console.WriteLine($"{Now()} requested {what} {ph[..12]}…");
                    }
                    break;
                }
                case "persona":
                {
                    var frame = $"{{\"t\":\"persona_image\",\"hash\":\"{words[1]}\"}}";
                    await SendSealed(frame);
                    Console.WriteLine($"{Now()} sent {frame}");
                    break;
                }
                case "sendtext":
                {
                    var frame = $"{{\"t\":\"input\",\"session_id\":{JsonSerializer.Serialize(words[1], Relaxed)},\"text\":{JsonSerializer.Serialize(string.Join(' ', words.Skip(2)), Relaxed)}}}";
                    var id = await SendSealed(frame);
                    Console.WriteLine($"{Now()} sent {frame} id={id}");
                    break;
                }
                case "replay":
                    if (lastAnswer is null) { Console.WriteLine("no answer to replay"); break; }
                    await SendSealed(JsonSerializer.Serialize(lastAnswer));
                    Console.WriteLine($"{Now()} sent replay");
                    break;
                case "answer":
                    // prompt:N answers the Nth prompt seen (1-based) instead of the
                    // latest — what a rule-6 control needs, since the desktop
                    // retires a redrawn dialog's prompt and sends a new one.
                    var pick = words.FirstOrDefault(w => w.StartsWith("prompt:"));
                    JsonElement? chosen;
                    lock (prompts) chosen = words.Contains("held") ? held
                        : pick is null ? lastPrompt : int.TryParse(pick[7..], out var nth) && nth >= 1 && nth <= prompts.Count ? prompts[nth - 1] : null;
                    words = words.Where(w => w != "held").ToList();
                    if (chosen is not { } pr) { Console.WriteLine("no such prompt"); break; }
                    words = words.Where(w => !w.StartsWith("prompt:")).ToList();
                    var f = new Dictionary<string, object>
                    {
                        ["t"] = "answer",
                        ["request_id"] = pr.GetProperty("request_id").GetString()!,
                        ["session_id"] = pr.GetProperty("session_id").GetString()!,
                        ["action"] = words[1],
                        ["scope"] = "",
                        ["note"] = "",
                        ["nonce"] = Base64Url(RandomNumberGenerator.GetBytes(16)),
                        ["expires_at"] = pr.GetProperty("expires_at").GetInt64(),
                        ["screen_hash"] = pr.GetProperty("screen_hash").GetString()!,
                    };
                    var sets = new List<(string, string)>();
                    var signBody = new Dictionary<string, object>();
                    var signer = phId;
                    foreach (var w in words.Skip(2))
                    {
                        if (w == "sign:other") signer = other;
                        else if (w == "sign:watch") { signer = watch; f["key"] = "watch"; }
                        else if (w.StartsWith("set:")) sets.Add(Split(w[4..]));
                        else if (w.StartsWith("signbody:")) { var (a, b) = Split(w[9..]); signBody[a] = Typed(a, b); }
                        else { var (a, b) = Split(w); f[a] = b; }
                    }
                    // tell and (CB-323) other bind their note through scope.
                    if ((string)f["action"] is "tell" or "other" && (string)f["scope"] == "") f["scope"] = AnswerSigning.TellScope((string)f["note"]);
                    var s = new Dictionary<string, object>(f);
                    foreach (var (a, b) in signBody) s[a] = b;
                    var bodyText = AnswerSigning.Body((string)s["request_id"], (string)s["session_id"], (string)s["action"], (string)s["scope"], (string)s["nonce"], (long)s["expires_at"]);
                    f["sig"] = Base64Url(Sign(signer, AnswerSigning.Message(bodyText)));
                    foreach (var (a, b) in sets) f[a] = Typed(a, b);
                    lastAnswer = f;
                    var text = JsonSerializer.Serialize(f);
                    await SendSealed(text);
                    Console.WriteLine($"{Now()} sent {text}");
                    break;
                default:
                    Console.WriteLine($"unknown command {words[0]}");
                    break;
            }
        }
        done.Cancel();
        await Task.WhenAny(reader, Task.Delay(100));
        return 0;
    }

    private static readonly HashSet<string> SeenLines = new();
    private static readonly List<string> ImgHashes = new();
    internal static long FirstHeld = long.MaxValue;   // lowest from_line of a settled window; 0 after a reset
    internal static bool ResetSeen;
    internal static long LastTotal;
    private static readonly Dictionary<string, (string Mime, long Total, SortedDictionary<long, byte[]> Parts)> Transfers = new();

    private static bool IsMuse(JsonElement row) =>
        (row.TryGetProperty("cli", out var c) && c.ValueKind == JsonValueKind.String && c.GetString()!.Contains("muse", StringComparison.OrdinalIgnoreCase))
        || (row.TryGetProperty("session_id", out var i) && i.ValueKind == JsonValueKind.String && i.GetString()!.StartsWith("muse", StringComparison.OrdinalIgnoreCase));

    private static void PrintRow(JsonElement row)
    {
        string S(string n) => row.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var persona = row.TryGetProperty("persona", out var p) && p.ValueKind == JsonValueKind.Object
            ? $" persona={(p.TryGetProperty("name", out var pn) ? pn.GetString() : "?")} image_hash={(p.TryGetProperty("image_hash", out var ih) ? ih.GetString()![..Math.Min(8, ih.GetString()!.Length)] + "…" : "none")}" : "";
        // CB-521: the v21 row keys, when present.
        var extra = "";
        foreach (var k in new[] { "parent_session_id", "kind", "dim", "clip", "detail" })
            if (row.TryGetProperty(k, out var kv)) extra += $" {k}={(kv.ValueKind == JsonValueKind.String ? "\"" + kv.GetString() + "\"" : kv.ToString())}";
        if (row.TryGetProperty("persona", out var pp) && pp.ValueKind == JsonValueKind.Object)
        {
            if (pp.TryGetProperty("clips", out var cl)) extra += $" clips={cl.GetRawText().Length}b[{string.Join(",", cl.EnumerateObject().Select(o => o.Name))}]";
            if (pp.TryGetProperty("tint", out var tn)) extra += $" tint={tn}";
        }
        Console.WriteLine($"{Now()}   {(IsMuse(row) ? "*" : " ")} {S("session_id")} cli={S("cli")} state={S("state")} title=\"{S("title")}\"{persona}{extra}");
    }

    // A roster/delta/personas/chat-window frame in a line each; a picture's bytes and a chat line's text are
    // truncated to 300 chars (a chat line can be a person's words, a frame a 48 kB window).
    private static void Summarise(string cls, JsonElement msg, byte[] plain, Dictionary<string, JsonElement> roster)
    {
        var t = msg.TryGetProperty("t", out var te) ? te.GetString() : "?";
        switch (t)
        {
            case "roster":
                lock (roster)
                {
                    roster.Clear();
                    foreach (var row in msg.GetProperty("sessions").EnumerateArray()) roster[row.GetProperty("session_id").GetString()!] = row.Clone();
                    Console.WriteLine($"{Now()} {cls} roster seq={msg.GetProperty("seq").GetInt64()} rows={roster.Count} muse={roster.Values.Count(IsMuse)}");
                    foreach (var row in roster.Values) PrintRow(row);
                }
                break;
            case "chat_image":
            {
                var hash = msg.GetProperty("hash").GetString()!;
                var from = msg.GetProperty("from_byte").GetInt64();
                var part = FromBase64Url(msg.GetProperty("data").GetString())!;
                var total = msg.GetProperty("bytes_total").GetInt64();
                var mime = msg.GetProperty("mime").GetString() ?? "?";
                if (!Transfers.TryGetValue(hash, out var tr)) Transfers[hash] = tr = (mime, total, new SortedDictionary<long, byte[]>());
                tr.Parts[from] = part;
                var have = tr.Parts.Values.Sum(b => (long)b.Length);
                var done = have >= total ? $" COMPLETE sha256 {(Hex(System.Security.Cryptography.SHA256.HashData(tr.Parts.Values.SelectMany(b => b).ToArray())) == hash ? "MATCHES the hash" : "DOES NOT MATCH")}" : "";
                Console.WriteLine($"{Now()} chat chat_image {hash[..12]}… {mime} window from_byte={from} {have}/{total}{done}");
                break;
            }
            case "persona_image":
            {
                var ph = msg.GetProperty("hash").GetString()!;
                long N(string n) => msg.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : -1;
                var fr = msg.TryGetProperty("frames", out var fa) && fa.ValueKind == JsonValueKind.Array ? fa.GetArrayLength() : 0;
                var fb = msg.TryGetProperty("frames", out var fa2) && fa2.ValueKind == JsonValueKind.Array ? fa2.EnumerateArray().Sum(x => (long)FromBase64Url(x.GetProperty("data").GetString())!.Length) : 0;
                // Every frame's magic bytes, and, with PROBE_DUMP_DIR set, the frames written out as <hash>-<index>.<ext>
                // so an image decoder can open them (sips on a Mac): a frame that is not a real image shows here.
                var kinds = new SortedDictionary<string, int>();
                if (msg.TryGetProperty("frames", out var fz) && fz.ValueKind == JsonValueKind.Array)
                {
                    var idx = N("from_frame");
                    foreach (var f1 in fz.EnumerateArray())
                    {
                        var bytes = FromBase64Url(f1.GetProperty("data").GetString())!;
                        var kind = bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 ? "png"
                            : bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? "jpeg"
                            : bytes.Length >= 12 && bytes[0] == 0x52 && bytes[8] == 0x57 ? "webp"
                            : bytes.Length >= 4 && bytes[0] == 0x47 && bytes[1] == 0x49 ? "gif" : "UNKNOWN";
                        kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
                        if (Environment.GetEnvironmentVariable("PROBE_DUMP_DIR") is { Length: > 0 } dd)
                        {
                            Directory.CreateDirectory(dd);
                            File.WriteAllBytes(Path.Combine(dd, $"{ph[..12]}-{idx:D3}.{(kind == "UNKNOWN" ? "bin" : kind)}"), bytes);
                        }
                        idx++;
                    }
                }
                Console.WriteLine($"{Now()}   frame formats: {string.Join(", ", kinds.Select(k => k.Key + "=" + k.Value))}");
                Console.WriteLine($"{Now()} chat persona_image {ph[..12]}… {N("w")}x{N("h")} frames_total={N("frames_total")} from_frame={N("from_frame")} in_window={fr} ({fb} decoded bytes) wire={plain.Length}");
                break;
            }
            case "delta":
                Console.WriteLine($"{Now()} {cls} delta {Encoding.UTF8.GetString(plain)}");
                break;
            default:
            {
                var raw = Encoding.UTF8.GetString(plain);
                var lines = msg.TryGetProperty("lines", out var l) && l.ValueKind == JsonValueKind.Array ? $" lines={l.GetArrayLength()}" : "";
                var pics = System.Text.RegularExpressions.Regex.Matches(raw, "(?i)(image|picture|media|\\.png|\\.jpe?g|\\.gif|\\.webp)").Count;
                // A chat window's numbers, never its words: from_line, total, live, reset, how many lines carry an img
                // hash, and how many of its lines (by hash of role+text+at) this run has already seen, so a page of
                // "older" that repeats the newest page shows up as dup>0.
                var win = "";
                if (t == "window" && msg.TryGetProperty("lines", out var wl) && wl.ValueKind == JsonValueKind.Array)
                {
                    int imgs = 0, dups = 0;
                    foreach (var ln in wl.EnumerateArray())
                    {
                        if (ln.TryGetProperty("img", out var ih) && ih.ValueKind == JsonValueKind.String) { imgs++; lock (ImgHashes) ImgHashes.Add(ih.GetString()!); }
                        var key = Hex(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(ln.GetRawText())))[..12];
                        if (!SeenLines.Add(key)) dups++;
                    }
                    long N(string n) => msg.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : -1;
                    {
                        var rsT = msg.TryGetProperty("reset", out var rsv) && rsv.ValueKind == JsonValueKind.True;
                        var lvT = msg.TryGetProperty("live", out var lvv) && lvv.ValueKind == JsonValueKind.True;
                        if (rsT) { ResetSeen = true; FirstHeld = 0; }
                        else if (!lvT && N("from_line") >= 0 && N("from_line") < FirstHeld) FirstHeld = N("from_line");
                        LastTotal = N("total");
                    }
                    win = $" from_line={N("from_line")} total={N("total")} live={(msg.TryGetProperty("live", out var lv) ? lv.ToString() : "?")} reset={(msg.TryGetProperty("reset", out var rs) ? rs.ToString() : "no")} img={imgs} dup={dups}";
                }
                Console.WriteLine($"{Now()} {cls} {t}{lines}{win} bytes={plain.Length} picture-ish-mentions={pics}" + (win.Length > 0 ? "" : $" :: {(raw.Length > 300 ? raw[..300] + "…" : raw)}"));
                break;
            }
        }
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static object Typed(string field, string value) => field == "expires_at" ? long.Parse(value) : value;

    private static (string, string) Split(string kv)
    {
        var i = kv.IndexOf('=');
        return (kv[..i], kv[(i + 1)..]);
    }

    // Words separated by spaces; a value may be "double quoted" to hold spaces.
    private static List<string> Tokens(string line)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (c == ' ' && !quoted) { if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); } continue; }
            sb.Append(c);
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }
}
