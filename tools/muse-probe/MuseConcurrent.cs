using System.Diagnostics;
using System.Text.Json;

namespace Orbweaver
{
    // Whether one gateway connection carries a subscription and unary requests at
    // once (CB-521). muse-cli never does it, and MuseGateway is built on the
    // assumption that it can, so this measures the assumption with the shipped
    // gateway rather than a probe-only reimplementation.
    //
    // Read-only: chat.subscribe and GET /api/session/list. Nothing secret is
    // printed, and no record's content is either: only counts, lengths, status
    // codes and key names.
    internal static class MuseConcurrent
    {
        public static async Task<int> RunAsync(Uri upgrade)
        {
            using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = overall.Token;
            var clock = Stopwatch.StartNew();

            IMuseSocket socket;
            try
            {
                socket = await MuseWebSocket.Connector(_ => { })(upgrade, ct);
            }
            catch (MuseUpgradeRefusedException e)
            {
                Console.WriteLine($"RESULT: not measured. The upgrade was refused ({(e.Status is { } s ? "HTTP " + s : "no status")}); a 502 means the VM is asleep. Run `wake`, wait 10 s and run this again.");
                return 3;
            }

            await using var gateway = await MuseGateway.OpenAsync(socket, ct);
            Console.WriteLine($"connected and handshaken at {clock.ElapsedMilliseconds} ms");

            Exception? closed = null;
            var closedFired = 0;
            gateway.Closed += r => { closed = r; Interlocked.Increment(ref closedFired); };

            var records = 0;
            var firstRecordAt = -1L;
            var keys = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            string? subscriptionEnd = null;
            using var subscriptionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var subscription = Task.Run(async () =>
            {
                try
                {
                    await foreach (var r in gateway.SubscribeAsync(MuseRoutes.ChatSubscribe(null), subscriptionCts.Token))
                    {
                        if (Interlocked.Increment(ref records) == 1) firstRecordAt = clock.ElapsedMilliseconds;
                        var kind = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                            ? t.GetString()! : "(no type)";
                        keys.AddOrUpdate(kind, 1, (_, n) => n + 1);
                    }
                    subscriptionEnd = "ended cleanly (end_body, reset or cancelled)";
                }
                catch (Exception e)
                {
                    subscriptionEnd = $"threw {e.GetType().Name}";
                }
            });

            // Let the subscription open before the requests start, so they really
            // do overlap it.
            await Task.Delay(2000, ct);
            Console.WriteLine($"subscription after 2 s: {records} record(s), {(subscription.IsCompleted ? subscriptionEnd : "still open")}");

            var ok = true;
            for (var i = 1; i <= 3; i++)
            {
                var sw = Stopwatch.StartNew();
                ok &= await Describe($"sequential {i}", async () => await gateway.RequestAsync(MuseRoutes.SessionsList(), ct), sw);
            }

            var sw2 = Stopwatch.StartNew();
            var parallel = await Task.WhenAll(Enumerable.Range(1, 3).Select(i =>
                Describe($"parallel {i}", async () => await gateway.RequestAsync(MuseRoutes.SessionsList(), ct), sw2)));
            ok &= parallel.All(x => x);

            // A listener that got nothing back for a while is not proof it died, so
            // hold on a little longer and say what it did.
            await Task.Delay(5000, ct);
            Console.WriteLine($"subscription after the requests: {records} record(s), first at {firstRecordAt} ms, {(subscription.IsCompleted ? subscriptionEnd : "still open")}");
            if (!keys.IsEmpty) Console.WriteLine("record types: " + string.Join(", ", keys.OrderBy(k => k.Key).Select(k => $"{k.Key}x{k.Value}")));
            Console.WriteLine($"gateway: dropped frames={gateway.DroppedFrames}, unparseable records={gateway.UnparseableRecords}, open streams={gateway.OpenStreams}, Closed fired {closedFired} time(s){(closed is null ? "" : " with " + closed.GetType().Name)}");

            subscriptionCts.Cancel();
            await subscription;
            Console.WriteLine(ok ? "RESULT: all six requests answered while the subscription was open" : "RESULT: at least one request failed");
            return ok ? 0 : 2;
        }

        private static async Task<bool> Describe(string label, Func<Task<MuseReply>> call, Stopwatch since)
        {
            try
            {
                var reply = await call();
                var shape = "";
                if (reply.Ok)
                {
                    var result = reply.Result();
                    shape = result.ValueKind == JsonValueKind.Object
                        ? " keys=[" + string.Join(",", result.EnumerateObject().Select(p => p.Name)) + "]"
                          + (result.TryGetProperty("sessions", out var s) && s.ValueKind == JsonValueKind.Array ? $" sessions={s.GetArrayLength()}" : "")
                        : "";
                }
                Console.WriteLine($"{label}: {reply.Status}, {reply.Body.Length} bytes{shape}, answered at +{since.ElapsedMilliseconds} ms");
                return reply.Ok;
            }
            catch (Exception e)
            {
                Console.WriteLine($"{label}: FAILED {e.GetType().Name}");
                return false;
            }
        }
    }
}
