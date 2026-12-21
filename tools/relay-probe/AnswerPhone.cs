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
//   unchat <session_id>                      stop the watch
//   persona <hash>                           send a persona_image request (the animated avatar frames)
//   sendtext <session_id> <text>             a frames-v4 input frame. NEVER aimed at a real Muse account without
//                                            the lead's go: it is what the desktop's send switch gates, and the
//                                            printed ok/err is the thing to read
//   launch <cwd> [account=NAME] [cli=claude] [msg=TEXT]
//                                            CB-525: a correctly signed `launch` (LaunchGate, orbweaver-launch-v1).
//                                            No account= is the phone's default (the field is absent and unsigned);
//                                            quote a cwd with spaces. The desktop's reply prints as any action frame,
//                                            with the milliseconds since the request.
//   end <session_id> [--bad-sig]             CB-437: a correctly signed `end_session` (frames-v26, EndFrames,
//                                            orbweaver-end-v1) for one session of the desk. ENDS THE SESSION, so it
//                                            is aimed only at a scratch session. --bad-sig signs a different
//                                            session's body, which the desk must refuse as bad_signature with
//                                            nothing ended: the paired negative control. The reply prints as any
//                                            action frame (ok ended, or err with the desk's sentence).
//   launch-answer yes|no [launch=ID]         CB-516: answer a launch_question (frames-v23) the desktop sent for the
//                                            latest launch, or for the launch id given
//   file <session_id> <path> [out] [--from N --stamp S]
//                                            CB-363: fetch a file a chat linked to (frames-v24 file_request), batch
//                                            after batch, holding every window to the phone's own acceptance rules
//                                            (PhoneFileTransfer). Prints bytes, SHA-256, windows, batches and elapsed
//                                            ms, or the err code and why, or file_same; writes the bytes to out when
//                                            given. --from/--stamp start mid-file, for the `changed` control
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
        string? lastLaunchId = null;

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
        // CB-363: while a `file` command runs, its windows and its ok/err go here as well as to the screen.
        var fileInbox = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
        var fetching = false;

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
                if (cls == "chat" && msg.TryGetProperty("t", out var ft) && ft.GetString() == "file")
                {
                    // A window is up to 48 kB of base64: one line of its numbers, never its data.
                    Console.WriteLine($"{Now()} chat file ref={msg.GetProperty("ref").GetString()} from_byte={msg.GetProperty("from_byte").GetInt64()} bytes_total={msg.GetProperty("bytes_total").GetInt64()} frame={plain.Length}");
                    if (Volatile.Read(ref fetching)) fileInbox.Writer.TryWrite(msg);
                    continue;
                }
                if (cls is "state" or "chat") { Summarise(cls, msg, plain, roster); continue; }
                if (cls != "action") continue;
                var push = f.TryGetProperty("push", out var p) ? p.GetString() : "?";
                var took = msg.TryGetProperty("ref", out var refEl) && refEl.ValueKind == JsonValueKind.String && listDirSentAt.TryGetValue(refEl.GetString()!, out var at0)
                    ? $" (+{(DateTimeOffset.UtcNow - at0).TotalMilliseconds:F0} ms since the request)" : "";
                Console.WriteLine($"{Now()} {cls} push={push} id={f.GetProperty("id").GetString()} {Encoding.UTF8.GetString(plain)}{took}");
                if (f.TryGetProperty("e", out var ee))
                {
                    var pt = PushSeal.Open(phKa, ee.GetString());
                    Console.WriteLine($"{Now()}   e ({ee.GetString()!.Length} chars) {(pt is null ? "DID NOT OPEN" : Encoding.UTF8.GetString(pt))}");
                }
                if (Volatile.Read(ref fetching)) fileInbox.Writer.TryWrite(msg);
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
                case "launch":
                {
                    var lCwd = words.Count > 1 ? words[1] : "";
                    string Opt(string key, string dflt) => words.Skip(2).FirstOrDefault(w => w.StartsWith(key + "=")) is { } w ? w[(key.Length + 1)..] : dflt;
                    var lText = LaunchFrame(phId, lCwd, Opt("cli", "claude"), Opt("msg", ""), Opt("account", ""));
                    var lAt = DateTimeOffset.UtcNow;
                    var lId = await SendSealed(lText);
                    listDirSentAt[lId] = lAt;
                    lastLaunchId = lId;
                    Console.WriteLine($"{Now()} sent launch id={lId} {lText}");
                    break;
                }
                case "end":
                {
                    if (words.Count < 2 || words[1].StartsWith("--", StringComparison.Ordinal)) { Console.WriteLine("end <session_id> [--bad-sig]"); break; }
                    var eText = PhoneEndFrame.Build(phId, words[1], badSig: words.Contains("--bad-sig"));
                    var eAt = DateTimeOffset.UtcNow;
                    var eId = await SendSealed(eText);
                    listDirSentAt[eId] = eAt;
                    Console.WriteLine($"{Now()} sent end id={eId} {eText}");
                    break;
                }
                case "launch-answer":
                {
                    var which = words.Skip(2).FirstOrDefault(w => w.StartsWith("launch=")) is { } w ? w[7..] : lastLaunchId;
                    if (words.Count < 2 || words[1] is not ("yes" or "no") || which is null) { Console.WriteLine("launch-answer yes|no [launch=ID] (after a launch)"); break; }
                    var aText = $"{{\"t\":\"launch_answer\",\"launch\":{JsonSerializer.Serialize(which, Relaxed)},\"answer\":\"{words[1]}\"}}";
                    var aId = await SendSealed(aText);
                    Console.WriteLine($"{Now()} sent {aText} id={aId}");
                    break;
                }
                case "file":
                {
                    if (words.Count < 3) { Console.WriteLine("file <session_id> <path> [out] [--from N --stamp S]"); break; }
                    string? FileOpt(string key) => words.IndexOf(key) is var i and >= 0 && i + 1 < words.Count ? words[i + 1] : null;
                    var outPath = words.Count > 3 && !words[3].StartsWith("--", StringComparison.Ordinal) ? words[3] : null;
                    var transfer = new PhoneFileTransfer(words[1], words[2],
                        FileOpt("--from") is { } fromText ? long.Parse(fromText, System.Globalization.CultureInfo.InvariantCulture) : 0, FileOpt("--stamp"));
                    while (fileInbox.Reader.TryRead(out _)) { }
                    Volatile.Write(ref fetching, true);
                    var started = DateTimeOffset.UtcNow;
                    var step = PhoneFileTransfer.Step.BatchDone;
                    while (step == PhoneFileTransfer.Step.BatchDone)
                    {
                        var request = transfer.NextRequest();
                        transfer.Sent(await SendSealed(request));
                        Console.WriteLine($"{Now()} sent file_request batch {transfer.Batches} from_byte={transfer.Received}");
                        do
                        {
                            // The phones' 30 s: no window or reply for the outstanding request.
                            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                            try { step = transfer.Accept(await fileInbox.Reader.ReadAsync(wait.Token)); }
                            catch (OperationCanceledException) { step = PhoneFileTransfer.Step.Failed; Console.WriteLine($"{Now()} FAIL  file: no reply in 30 s"); }
                        } while (step == PhoneFileTransfer.Step.Continue);
                    }
                    Volatile.Write(ref fetching, false);
                    var elapsed = DateTimeOffset.UtcNow - started;
                    switch (step)
                    {
                        case PhoneFileTransfer.Step.Complete:
                            if (outPath is not null) await File.WriteAllBytesAsync(outPath, transfer.Bytes);
                            Console.WriteLine($"{Now()} file OK {transfer.Report(elapsed)}{(outPath is null ? "" : " written")}");
                            break;
                        case PhoneFileTransfer.Step.Same:
                            Console.WriteLine($"{Now()} file SAME stamp={transfer.Stamp}");
                            break;
                        case PhoneFileTransfer.Step.Refused:
                            Console.WriteLine($"{Now()} file ERR code={transfer.Code}{(transfer.Why is null ? "" : $" why=\"{transfer.Why}\"")} after {transfer.Report(elapsed)}");
                            break;
                        default:
                            Console.WriteLine($"{Now()} FAIL  file {transfer.Failure ?? "timed out"} after {transfer.Report(elapsed)}");
                            break;
                    }
                    break;
                }
                case "send-pictures":
                {
                    // CB-584 (frames-v31): send-pictures <session_id> <file>... [--text <caption words>]. The files go as they are (PNG
                    // or JPEG by their first bytes), so a text file is a picture the desk must refuse.
                    var textAt = words.IndexOf("--text");
                    var files = words.Skip(2).Take(textAt < 0 ? int.MaxValue : Math.Max(0, textAt - 2)).ToList();
                    if (words.Count < 3 || files.Count == 0) { Console.WriteLine("send-pictures <session_id> <file>... [--text <caption>]"); break; }
                    var send = new PhonePictureSend(words[1], textAt < 0 ? "" : string.Join(' ', words.Skip(textAt + 1)),
                        files.Select(file => PhonePictureSend.Of(File.ReadAllBytes(file))).ToList());

                    while (fileInbox.Reader.TryRead(out _)) { }
                    Volatile.Write(ref fetching, true);
                    var picStarted = DateTimeOffset.UtcNow;
                    async Task<JsonElement?> PicReply(string id, int seconds)
                    {
                        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
                        try
                        {
                            while (true)
                            {
                                var m = await fileInbox.Reader.ReadAsync(wait.Token);
                                if (m.TryGetProperty("ref", out var r) && r.GetString() == id) return m;
                            }
                        }
                        catch (OperationCanceledException) { return null; }
                    }

                    var picId = await SendSealed(send.Header());
                    Console.WriteLine($"{Now()} sent pic_send id={picId} pictures={send.Pictures.Count}");
                    var picReady = await PicReply(picId, 10);
                    if (picReady is null) Console.WriteLine($"{Now()} FAIL  send-pictures: no answer to the header in 10 s (the phone would send the caption as input)");
                    else if (PhonePictureSend.Want(picReady.Value) is not { } want) Console.WriteLine($"{Now()} send-pictures header refused: {PhonePictureSend.Describe(picReady.Value)}");
                    else
                    {
                        var partCount = 0;
                        foreach (var part in send.PartsFor(picId, want))
                        {
                            await SendSealed(part);
                            partCount++;
                            await Task.Delay(100);   // frames-v5's ten a second
                        }
                        Console.WriteLine($"{Now()} sent {partCount} pic_part(s) for {want.Count} wanted picture(s)");
                        var picFinal = await PicReply(picId, 60);
                        Console.WriteLine(picFinal is null
                            ? $"{Now()} FAIL  send-pictures: nothing in 60 s (the phone would say the desk did not confirm)"
                            : $"{Now()} send-pictures {PhonePictureSend.Describe(picFinal.Value)} after {(DateTimeOffset.UtcNow - picStarted).TotalSeconds:F1} s");
                    }
                    Volatile.Write(ref fetching, false);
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

    private static bool IsMuse(JsonElement row) =>
        (row.TryGetProperty("cli", out var c) && c.ValueKind == JsonValueKind.String && c.GetString()!.Contains("muse", StringComparison.OrdinalIgnoreCase))
        || (row.TryGetProperty("session_id", out var i) && i.ValueKind == JsonValueKind.String && i.GetString()!.StartsWith("muse", StringComparison.OrdinalIgnoreCase));

    private static void PrintRow(JsonElement row)
    {
        string S(string n) => row.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var persona = row.TryGetProperty("persona", out var p) && p.ValueKind == JsonValueKind.Object
            ? $" persona={(p.TryGetProperty("name", out var pn) ? pn.GetString() : "?")} image_hash={(p.TryGetProperty("image_hash", out var ih) ? ih.GetString()![..Math.Min(8, ih.GetString()!.Length)] + "…" : "none")}" : "";
        Console.WriteLine($"{Now()}   {(IsMuse(row) ? "*" : " ")} {S("session_id")} cli={S("cli")} state={S("state")} title=\"{S("title")}\"{persona}{(PhoneStateFrame.Color(row) is { } color ? $" color={color}" : "")}");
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
                    foreach (var row in msg.GetProperty("sessions").EnumerateArray())
                        if (PhoneStateFrame.SessionId(row) is { } sid) roster[sid] = row.Clone();
                    Console.WriteLine($"{Now()} {cls} roster seq={PhoneStateFrame.Seq(msg)?.ToString() ?? "none"} rows={roster.Count} muse={roster.Values.Count(IsMuse)}");
                    foreach (var row in roster.Values) PrintRow(row);
                }
                break;
            case "delta":
                Console.WriteLine($"{Now()} {cls} delta {Encoding.UTF8.GetString(plain)}");
                break;
            default:
            {
                var raw = Encoding.UTF8.GetString(plain);
                var lines = msg.TryGetProperty("lines", out var l) && l.ValueKind == JsonValueKind.Array ? $" lines={l.GetArrayLength()}" : "";
                var pics = System.Text.RegularExpressions.Regex.Matches(raw, "(?i)(image|picture|media|\\.png|\\.jpe?g|\\.gif|\\.webp)").Count;
                Console.WriteLine($"{Now()} {cls} {t}{lines} bytes={plain.Length} picture-ish-mentions={pics} :: {(raw.Length > 300 ? raw[..300] + "…" : raw)}");
                break;
            }
        }
    }

    // The signed `launch` plaintext, built the way the phone builds it. Its own function so a harness can feed
    // exactly these bytes to LaunchGate without a desk (CB-525).
    internal static string LaunchFrame(KeyPair phoneId, string cwd, string cli, string message, string account)
    {
        var lf = new LaunchFields(cwd, cli, "", "", "", message,
            Base64Url(RandomNumberGenerator.GetBytes(16)), DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120, account);
        var body = new Dictionary<string, object>
        {
            ["t"] = "launch", ["cwd"] = lf.Cwd, ["cli"] = lf.Cli, ["persona"] = "", ["model"] = "",
            ["first_message"] = lf.FirstMessage, ["nonce"] = lf.Nonce, ["expires_at"] = lf.ExpiresAt,
        };
        if (lf.Account.Length > 0) body["account"] = lf.Account;
        body["sig"] = Base64Url(Sign(phoneId, LaunchGate.Message(LaunchGate.Body(lf))));
        return JsonSerializer.Serialize(body, Relaxed);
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
