using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orbweaver;

// The one-message capture CB-521 needs before MuseLiveState can be finalised:
// what chat.subscribe says while a message is sent and answered, and what
// chat.history says before and after, on ONE connection (so it also answers
// whether a subscription and unary calls can share a socket).
//
// It sends exactly one chat message, and only the text the lead approved. The
// guards are deliberate and redundant: MUSE_PROBE_ALLOW_WRITE=1, an exact text
// match, and a marker file that makes a second run refuse. It never retries a
// send. Everything it prints or writes is scrubbed: ids become ordinals, strings
// become their length, and only enum-like words (event names, status words,
// roles) are kept, which is the point of the capture.
internal static class MuseCapture
{
    internal const string ApprovedText = "Orbweaver CB-521 test: reply with the single word ok";

    private static readonly HashSet<string> KeepWords = new(StringComparer.Ordinal)
    {
        "event", "event_name", "type", "role", "status", "activity_code", "kind", "source",
        "visibility", "transcript_surface", "state", "channel", "mime_type", "phase", "mode",
    };

    private sealed class Stream
    {
        public readonly MemoryStream Body = new();
        public int? Status;
        public bool Done;
        public string? ResetReason;
        public long Printed;
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static async Task<int> RunAsync(
        Func<byte[], Task> sendWs, Func<CancellationToken, Task<byte[]>> receiveWs,
        MuseNoiseCipher send, MuseNoiseCipher receive, string text, string logPath, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var log = new List<string>();
        void Say(string line)
        {
            var l = $"[{clock.ElapsedMilliseconds,6} ms] {line}";
            lock (log) log.Add(l);
            Console.WriteLine(l);
        }

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        string Ord(string id) => id.Length == 0 ? "" : ids.TryGetValue(id, out var o) ? o : ids[id] = "id" + (ids.Count + 1);

        string Scrub(JsonElement e, string key = "")
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    return "{" + string.Join(",", e.EnumerateObject().Select(p => $"\"{p.Name}\":{Scrub(p.Value, p.Name)}")) + "}";
                case JsonValueKind.Array:
                {
                    var items = e.EnumerateArray().Take(5).Select(i => Scrub(i, key)).ToList();
                    var more = e.GetArrayLength() - items.Count;
                    return "[" + string.Join(",", items) + (more > 0 ? $",\"…{more} more\"" : "") + "]";
                }
                case JsonValueKind.String:
                {
                    var s = e.GetString() ?? "";
                    if (key.EndsWith("_id", StringComparison.Ordinal) || key == "id") return $"\"{Ord(s)}\"";
                    if (KeepWords.Contains(key) && s.Length <= 40) return $"\"{s}\"";
                    return s.Length == 0 ? "\"\"" : $"\"<{s.Length} chars>\"";
                }
                case JsonValueKind.Number: return e.GetRawText();
                case JsonValueKind.True: return "true";
                case JsonValueKind.False: return "false";
                default: return "null";
            }
        }

        string ScrubJson(byte[] bytes)
        {
            try { return Scrub(JsonDocument.Parse(bytes).RootElement); }
            catch (JsonException) { return $"(not JSON, {bytes.Length} bytes)"; }
        }

        var streams = new ConcurrentDictionary<long, Stream>();
        var assembler = new MuseChunkAssembler();
        var sendLock = new SemaphoreSlim(1, 1);

        async Task Start(long id, string verb, string path, string? body)
        {
            streams[id] = new Stream();
            var bytes = body is null ? [] : Encoding.UTF8.GetBytes(body);
            var headers = new List<MuseHeader> { new("x-request-id", Guid.NewGuid().ToString()) };
            if (bytes.Length > 0) headers.Add(new MuseHeader("content-type", "application/json"));
            var frame = new MuseServiceFrame(id) { Request = new MuseAppRequest(verb, path, headers, bytes, true) };
            var outer = MuseEnvelope.EncodeRequest(MuseService.Daemon, frame.Encode());
            var tf = new MuseTransportFrame(BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)), 0, 1, outer);
            await sendLock.WaitAsync(ct);
            try { await sendWs(send.Encrypt(tf.Encode())); }
            finally { sendLock.Release(); }
        }

        // The single receive pump: nothing else reads the socket.
        var pump = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var tf = MuseTransportFrame.Decode(receive.Decrypt(await receiveWs(ct)));
                    var whole = assembler.Offer(tf);
                    if (whole is null) continue;
                    var sf = MuseServiceFrame.Decode(MuseEnvelope.DecodeResponse(whole));
                    if (!streams.TryGetValue(sf.StreamId, out var st)) { Say($"frame for unknown stream (dropped)"); continue; }

                    if (sf.Response is { } r)
                    {
                        st.Status = r.Status;
                        st.Body.Write(r.Body);
                        if (r.EndBody) { st.Done = true; }
                    }
                    else if (sf.BodyChunk is { } c)
                    {
                        st.Body.Write(c.Data);
                        if (c.EndBody) st.Done = true;
                    }
                    else if (sf.Reset is { } rs)
                    {
                        st.ResetReason = $"{rs.Code}";
                        st.Done = true;
                    }

                    if (sf.StreamId == 1) PrintLines(st);   // the subscription: line by line, as it arrives
                    if (st.Done) st.Finished.TrySetResult();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                Say($"pump ended: {e.GetType().Name}");
                foreach (var s in streams.Values) s.Finished.TrySetResult();
            }
        }, ct);

        void PrintLines(Stream st)
        {
            while (true)
            {
                var all = st.Body.GetBuffer().AsSpan((int)st.Printed, (int)(st.Body.Length - st.Printed));
                var eol = all.IndexOf((byte)'\n');
                if (eol < 0) break;
                if (eol > 0)
                {
                    var line = all[..eol].ToArray();
                    string summary;
                    try
                    {
                        var root = JsonDocument.Parse(line).RootElement;
                        var name = root.TryGetProperty("event", out var ev) ? ev.GetString() : "?";
                        // approvals.snapshot is 56 KB of approvals: its size is the whole finding.
                        summary = name == "approvals.snapshot" ? $"approvals.snapshot ({line.Length} bytes, not expanded)" : Scrub(root);
                    }
                    catch (JsonException) { summary = $"(unparseable line, {line.Length} bytes)"; }
                    Say("SUB " + summary);
                }
                st.Printed += eol + 1;
            }
        }

        async Task<(int? Status, byte[] Body, string? Reset)> Unary(long id, string verb, string path, string? body, TimeSpan timeout)
        {
            await Start(id, verb, path, body);
            var st = streams[id];
            await Task.WhenAny(st.Finished.Task, Task.Delay(timeout, ct));
            return (st.Status, st.Body.ToArray(), st.ResetReason ?? (st.Done ? null : "timeout"));
        }

        long next = 1;
        long baseline = 0;
        var seen = new HashSet<long>();
        string? sendError = null;
        long sendWallMs = 0, replyWallMs = 0;

        void Events(byte[] body, bool report)
        {
            JsonElement result;
            try { result = JsonDocument.Parse(body).RootElement.GetProperty("result"); }
            catch (Exception) { Say("HIST unreadable"); return; }
            if (!result.TryGetProperty("chat_events", out var evs)) return;
            foreach (var e in evs.EnumerateArray())
            {
                var seq = e.TryGetProperty("seq", out var s) && s.TryGetInt64(out var v) ? v : -1;
                if (report && seq > baseline && seen.Add(seq))
                {
                    Say("HIST NEW " + Scrub(e));
                    var isAssistant = e.TryGetProperty("event_name", out var n) && n.GetString() == "message.assistant";
                    var reply = e.TryGetProperty("reply_to_message_id", out var rt) ? rt.GetString() ?? "" : "";
                    if (isAssistant && reply.Length == 0 && replyWallMs == 0) replyWallMs = clock.ElapsedMilliseconds;
                }
                else if (!report) baseline = Math.Max(baseline, seq);
            }
        }

        // 1. Subscribe, and let the snapshot arrive.
        await Start(next++, "POST", "/chat/subscribe", "{\"capabilities\":[\"chat_cancel\",\"delta_stream\"]}");
        await Task.Delay(4000, ct);

        // 2. Baseline history. A failure here means nothing is sent.
        var before = await Unary(next++, "GET", "/chat/history?limit=6", null, TimeSpan.FromSeconds(20));
        if (before.Status != 200)
        {
            Say($"baseline history failed ({before.Status}, {before.Reset}); NOTHING WAS SENT");
            File.WriteAllLines(logPath, log);
            return 3;
        }
        Events(before.Body, report: false);
        Say($"baseline: newest seq {baseline}, history shape {ScrubJson(before.Body)[..Math.Min(600, ScrubJson(before.Body).Length)]}");

        // 3. The one send. Never retried.
        var nodeId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var sendBody = JsonSerializer.Serialize(new
        {
            items = new[] { new { type = "text", text } },
            node_id = nodeId,
            capabilities = new { },
        });
        Say("SENDING the approved message (once)");
        sendWallMs = clock.ElapsedMilliseconds;
        var sent = await Unary(next++, "POST", "/chat/stream", sendBody, TimeSpan.FromSeconds(30));
        sendError = sent.Status is >= 200 and < 300 ? null : $"status={sent.Status} reset={sent.Reset}";
        Say($"send answered: status={sent.Status} reset={sent.Reset} body={ScrubJson(sent.Body)}");

        // 4. Poll history until the reply lands, then a little longer for trailing events.
        var deadline = clock.ElapsedMilliseconds + 90_000;
        var tail = 0L;
        while (clock.ElapsedMilliseconds < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(2000, ct);
            var h = await Unary(next++, "GET", "/chat/history?limit=10", null, TimeSpan.FromSeconds(20));
            if (h.Status == 200) Events(h.Body, report: true);
            else Say($"history poll: status={h.Status} {h.Reset}");
            if (replyWallMs != 0)
            {
                if (tail == 0) tail = clock.ElapsedMilliseconds + 12_000;
                if (clock.ElapsedMilliseconds > tail) break;
            }
        }

        Say($"summary: send at {sendWallMs} ms, reply seen in history at {(replyWallMs == 0 ? "never" : replyWallMs + " ms")}, send error: {sendError ?? "none"}");
        Say($"ids seen (as ordinals): {ids.Count}");
        File.WriteAllLines(logPath, log);
        return replyWallMs != 0 && sendError is null ? 0 : 4;
    }
}
