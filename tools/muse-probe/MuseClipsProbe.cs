using System.Text.Json;

namespace Orbweaver
{
    // Reads the agent's /identity and downloads each animated clip once, read-only (CB-521): two GETs per clip
    // at most (/identity, then the raw media for each state), no chat, no send, no wake. Writes the video
    // files to a directory the caller names and prints state, theme and byte counts only. Nothing secret, no
    // VM path and no file name is printed: a clip is reported as "<state> <theme>".
    internal static class MuseClipsProbe
    {
        public static async Task<int> RunAsync(Uri upgrade, string outDir)
        {
            using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = overall.Token;
            IMuseSocket socket;
            try { socket = await MuseWebSocket.Connector(_ => { })(upgrade, ct); }
            catch (MuseUpgradeRefusedException e)
            {
                Console.WriteLine($"RESULT: not measured. The upgrade was refused ({(e.Status is { } s ? "HTTP " + s : "no status")}); a 502 means the VM is asleep. This probe never wakes it.");
                return 3;
            }

            await using var gateway = await MuseGateway.OpenAsync(socket, ct);
            var identity = await gateway.RequestAsync(MuseRoutes.Identity(), ct);
            if (!identity.Ok) { Console.WriteLine($"GET /identity failed: status {identity.Status}"); return 2; }

            var result = identity.Result();
            if (!result.TryGetProperty("avatar", out var avatar) || avatar.ValueKind != JsonValueKind.Object)
            {
                Console.WriteLine("identity has no avatar object");
                return 2;
            }

            Directory.CreateDirectory(outDir);
            var found = 0;
            foreach (var (theme, key) in new[] { ("light", "video_variants"), ("dark", "darkmode_video_variants") })
            {
                if (!avatar.TryGetProperty(key, out var map) || map.ValueKind != JsonValueKind.Object)
                {
                    Console.WriteLine($"{theme}: no clips");
                    continue;
                }

                foreach (var state in new[] { "idle", "working", "waking", "waiting_for_subagents" })
                {
                    if (!map.TryGetProperty(state, out var path) || path.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(path.GetString())) continue;
                    var reply = await gateway.RequestAsync(MuseRoutes.MediaRaw(path.GetString()!) with { MaxBodyBytes = 4 * 1024 * 1024 }, ct);
                    if (!reply.Ok || reply.Body.Length == 0)
                    {
                        Console.WriteLine($"{state} {theme}: not fetched (status {reply.Status})");
                        continue;
                    }

                    await File.WriteAllBytesAsync(Path.Combine(outDir, $"{state}-{theme}.mp4"), reply.Body, ct);
                    Console.WriteLine($"{state} {theme}: {reply.Body.Length} bytes");
                    found++;
                }
            }

            Console.WriteLine($"RESULT: {found} clip(s) written to {outDir}");
            return found > 0 ? 0 : 2;
        }
    }
}
