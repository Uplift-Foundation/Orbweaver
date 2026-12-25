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
        // IDENTITY.md proves the persona exists and points at its picture; the
        // name it wears is the label's.
        internal sealed record Persona(string? Voice, double? Rate, byte[]? Avatar);

        // A request that failed (timed out, connection lost) is asked again after
        // RetryAfterMs, MaxAttempts times. A file that is not there, or a method
        // the gateway refuses or lacks, is remembered and looked at again only
        // every MissingRecheckMs.
        internal const long RetryAfterMs = 60_000;
        internal const long MissingRecheckMs = 600_000;
        internal const int MaxAttempts = 5;

        private sealed class Entry
        {
            public Persona? Persona;
            public bool Complete;
            public bool Missing;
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
                else if (entry.Complete || entry.Loading
                         || (entry.Missing
                             ? nowMs - entry.AskedAtMs < MissingRecheckMs
                             : entry.Attempts >= MaxAttempts || nowMs - entry.AskedAtMs < RetryAfterMs))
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

                // Kept before the picture is asked for, so a picture that fails
                // to load does not lose the persona with it.
                var persona = new Persona(fields.Voice, fields.Rate, null);
                lock (Gate) { entry.Persona = persona; entry.Missing = false; }

                var avatar = await ReadPictureAsync(gateway, agentId, slug, fields.Avatar, ct);
                lock (Gate)
                {
                    entry.Persona = persona with { Avatar = avatar };
                    entry.Complete = true;
                }
            }
            catch (OpenClawRequestException ex) when (IsNo(ex))
            {
                // Only IDENTITY.md gets here: ReadPictureAsync takes its own.
                lock (Gate) entry.Missing = true;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Failed: the label stays, and the next attempt is RetryAfterMs away.
            }
            finally
            {
                lock (Gate) entry.Loading = false;
            }
        }

        // The gateway's own "no" (no such file, a path it will not serve, a
        // method it does not have), as against a request that never got an answer.
        private static bool IsNo(OpenClawRequestException ex) => ex.Code == "INVALID_REQUEST";

        // The picture IDENTITY.md names, else helpers/avatars/<slug>.<ext>, else
        // null. A "no" at either is an answer; anything else is thrown to be retried.
        private static async Task<byte[]?> ReadPictureAsync(
            OpenClawGateway gateway, string agentId, string slug, string? named, CancellationToken ct)
        {
            if (PathFromIdentity(named) is { } path)
            {
                try
                {
                    if (await ReadAsync(gateway, agentId, path, ct) is { } bytes) return bytes;
                }
                catch (OpenClawRequestException ex) when (IsNo(ex))
                {
                }
            }

            try
            {
                var listing = await gateway.RequestAsync(
                    "agents.workspace.list",
                    new Dictionary<string, object> { ["agentId"] = agentId, ["path"] = "helpers/avatars" }, ct);

                return PictureIn(listing, slug) is { } found ? await ReadAsync(gateway, agentId, found, ct) : null;
            }
            catch (OpenClawRequestException ex) when (IsNo(ex))
            {
                return null;
            }
        }

        // IDENTITY.md is a file an agent can write, so its picture path is
        // untrusted: relative to helpers/, an image, and nothing absolute or with
        // `..` in it.
        internal static string? PathFromIdentity(string? named)
        {
            if (string.IsNullOrWhiteSpace(named)) return null;

            var path = named.Trim().Replace('\\', '/');
            if (path.StartsWith('/') || path.StartsWith('~') || path.Contains(':')
                || path.Any(char.IsControl) || path.Split('/').Any(part => part == ".."))
                return null;

            if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
            return IsPicture(path) ? "helpers/" + path : null;
        }

        private static bool IsPicture(string name) =>
            Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp";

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
                    && IsPicture(n))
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
