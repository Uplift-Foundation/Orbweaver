using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // CB-591: who a helper is, read through the gateway from its agent's
    // workspace: `helpers/<name>/IDENTITY.md`, and the picture at
    // `helpers/avatars/<name>.<ext>`. Through the gateway and never off the
    // disk, because the desktop asking is usually not the machine the workspace
    // is on. agents.workspace.get/list are operator.read.
    //
    // A label before a colon is only a name once this has found a persona for
    // it, so until then, and for a label like "Pipeline refill: …" that has
    // none, the caller keeps the whole label.
    internal static class OpenClawHelperPersonas
    {
        internal sealed record Persona(string Name, string? Voice, double? Rate, byte[]? Avatar);

        // A lookup that found nothing, or that lost the picture, is asked again
        // after this long, a few times, and then left until the next connection.
        internal const long RetryAfterMs = 60_000;
        internal const int MaxAttempts = 5;

        private sealed class Entry
        {
            public Persona? Persona;
            public bool Complete;
            public bool Loading;
            public int Attempts;
            public long AskedAtMs;
        }

        private static readonly object Gate = new();
        private static readonly Dictionary<(string Agent, string Slug), Entry> Entries = new();

        internal static Persona? Get(string agentId, string slug)
        {
            lock (Gate) return Entries.TryGetValue((agentId, slug), out var entry) ? entry.Persona : null;
        }

        internal static void Clear()
        {
            lock (Gate) Entries.Clear();
        }

        internal static void SetForTests(string agentId, string slug, Persona persona)
        {
            lock (Gate) Entries[(agentId, slug)] = new Entry { Persona = persona, Complete = true };
        }

        // Does nothing when the answer is already in hand, being fetched, or was
        // asked for too recently.
        internal static async Task LoadAsync(
            OpenClawGateway gateway, string agentId, string slug, long nowMs, CancellationToken ct)
        {
            Entry entry;
            lock (Gate)
            {
                if (!Entries.TryGetValue((agentId, slug), out entry!))
                    Entries[(agentId, slug)] = entry = new Entry();
                else if (entry.Complete || entry.Loading || entry.Attempts >= MaxAttempts
                         || nowMs - entry.AskedAtMs < RetryAfterMs)
                    return;

                entry.Loading = true;
                entry.Attempts++;
                entry.AskedAtMs = nowMs;
            }

            try
            {
                var text = await ReadAsync(gateway, agentId, $"helpers/{slug}/IDENTITY.md", ct);
                if (text is null) return;

                var fields = PersonaMarkdown.Parse(Encoding.UTF8.GetString(text).Split('\n'));
                var name = string.IsNullOrWhiteSpace(fields.Name) ? null : fields.Name!.Trim();

                // The name is kept before the picture is asked for, so a picture
                // that fails to load does not lose the name with it.
                var persona = new Persona(name ?? slug, fields.Voice, fields.Rate, null);
                lock (Gate) entry.Persona = persona;

                var (avatar, complete) = await ReadPictureAsync(gateway, agentId, slug, ct);
                lock (Gate)
                {
                    entry.Persona = persona with { Avatar = avatar };
                    entry.Complete = complete;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Refused, timed out or not supported: the label stays, and the
                // next attempt is RetryAfterMs away.
            }
            finally
            {
                lock (Gate) entry.Loading = false;
            }
        }

        // The picture, and whether there is nothing left to ask: true when it was
        // read or the folder holds none for this name.
        private static async Task<(byte[]? Bytes, bool Complete)> ReadPictureAsync(
            OpenClawGateway gateway, string agentId, string slug, CancellationToken ct)
        {
            var listing = await gateway.RequestAsync(
                "agents.workspace.list",
                new Dictionary<string, object> { ["agentId"] = agentId, ["path"] = "helpers/avatars" }, ct);

            var path = PictureIn(listing, slug);
            if (path is null) return (null, true);

            var bytes = await ReadAsync(gateway, agentId, path, ct);
            return (bytes, bytes is not null);
        }

        // The file in the listing whose name without its extension is the slug.
        internal static string? PictureIn(JsonElement listing, string slug)
        {
            if (listing.ValueKind != JsonValueKind.Object
                || !listing.TryGetProperty("entries", out var entries)
                || entries.ValueKind != JsonValueKind.Array)
                return null;

            return entries.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.Object
                    && e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                .Select(e => e.GetProperty("name").GetString()!)
                .Where(n => string.Equals(Path.GetFileNameWithoutExtension(n), slug, StringComparison.OrdinalIgnoreCase)
                    && Path.GetExtension(n).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp")
                .OrderBy(n => n, StringComparer.Ordinal)
                .Select(n => "helpers/avatars/" + n)
                .FirstOrDefault();
        }

        private static async Task<byte[]?> ReadAsync(
            OpenClawGateway gateway, string agentId, string path, CancellationToken ct)
        {
            var reply = await gateway.RequestAsync(
                "agents.workspace.get",
                new Dictionary<string, object> { ["agentId"] = agentId, ["path"] = path }, ct);

            return ContentOf(reply);
        }

        // { "file": { "encoding": "utf8" | "base64", "content": "…" } }
        internal static byte[]? ContentOf(JsonElement reply)
        {
            if (reply.ValueKind != JsonValueKind.Object
                || !reply.TryGetProperty("file", out var file) || file.ValueKind != JsonValueKind.Object
                || !file.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                return null;

            var text = content.GetString()!;
            var base64 = file.TryGetProperty("encoding", out var e) && e.ValueKind == JsonValueKind.String
                && e.GetString() == "base64";

            if (!base64) return Encoding.UTF8.GetBytes(text);

            try { return Convert.FromBase64String(text); }
            catch (FormatException) { return null; }
        }
    }
}
