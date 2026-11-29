using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // The only place a Muse route's path or body shape is spelled (CB-521).
    // Pure: each builder returns a MuseRequest and touches nothing.
    //
    // Paths and verbs are the ones in muse-cli's routes.json, which it took
    // from the web app's own bundle, and every GET below was answered on the
    // real account during the spike (docs/muse-findings.md, "Reply shapes").
    // The two POST bodies are muse-cli's: subscribe's capabilities list is the
    // one the spike's watch used, and stream's is what muse-cli sends but this
    // project has not yet sent itself, since the first real send waits on the
    // lead.
    //
    // A GET's params go in the query string, never a body: the gateway is an
    // HTTP proxy and muse-cli moves a GET's body into the query for exactly
    // that reason. A null param is left out rather than sent empty.
    internal static class MuseRoutes
    {
        private static readonly string[] SubscribeCapabilities = ["chat_cancel", "delta_stream"];

        // Measured on the real account (docs/muse-findings.md): a read returns at most 200 events whatever `limit` says, so
        // a growing limit stops at 200. `before_seq` is the cursor that goes further back: it returns the events with a
        // seq below it, newest first up to the limit, and history is thousands deep.
        public static MuseRequest ChatHistory(string? sessionId, int limit, long? beforeSeq = null) =>
            Get("/chat/history", ("limit", Num(limit)), ("session_id", sessionId),
                ("before_seq", beforeSeq is { } b ? b.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));

        public static MuseRequest ChatSubscribe(string? sessionId)
        {
            var body = new Dictionary<string, object> { ["capabilities"] = SubscribeCapabilities };
            if (sessionId is not null) body["session_id"] = sessionId;
            return Post("/chat/subscribe", body);
        }

        // Sends one message into the user's chat. Callers gate this behind
        // museReplyEnabled; this builder only shapes it.
        public static MuseRequest ChatStream(string? sessionId, string text, string nodeId)
        {
            var body = new Dictionary<string, object>
            {
                ["items"] = new[] { new Dictionary<string, string> { ["type"] = "text", ["text"] = text } },
                ["node_id"] = nodeId,
                ["capabilities"] = new Dictionary<string, object>(),
            };
            if (sessionId is not null) body["session_id"] = sessionId;
            return Post("/chat/stream", body);
        }

        // Who the agent is: name, chat theme colour and avatar paths (CB-521 addendum).
        public static MuseRequest Identity() => Get("/identity");

        public static MuseRequest SessionsList() => Get("/api/session/list");

        public static MuseRequest TasksList() => Get("/tasks");

        public static MuseRequest TasksRuns(int limit, string? jobId) =>
            Get("/tasks/runs", ("limit", Num(limit)), ("job_id", jobId));

        // A file the agent produced, fetched raw over the tunnel. Accepts a
        // `sandbox://workspace/…` path, an `https://<vm>.metaaivm.com/media/raw/…`
        // URL, a `/media/raw/…` path or a bare `workspace/…` path, as the
        // reference client does. The reference names a path on the user's VM
        // and arrives in a chat event, so it is refused when empty or when any
        // segment, once decoded, is "..": nothing outside the media root.
        public static MuseRequest MediaRaw(string reference)
        {
            string rel;
            if (reference.StartsWith("sandbox://", StringComparison.Ordinal))
                rel = reference["sandbox://".Length..];
            else if (reference.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                     || reference.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                rel = Uri.TryCreate(reference, UriKind.Absolute, out var uri)
                    ? uri.AbsolutePath
                    : throw new ArgumentException("the media reference is not a valid URL", nameof(reference));
            else
                rel = reference;

            rel = rel.TrimStart('/');
            if (rel.StartsWith("media/raw/", StringComparison.Ordinal))
                rel = rel["media/raw/".Length..];
            rel = Uri.UnescapeDataString(rel);

            var segments = rel.Split('/');
            if (rel.Length == 0 || segments.Contains(".."))
                throw new ArgumentException("the media reference is empty or leaves the media folder", nameof(reference));

            return Get("/media/raw/" + string.Join('/', segments.Select(Uri.EscapeDataString)));
        }

        private static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Repeated keys are how a list goes in a query: pass the key once per
        // value.
        internal static MuseRequest Get(string path, params (string Key, string? Value)[] query)
        {
            var sb = new StringBuilder(path);
            var first = true;
            foreach (var (key, value) in query)
            {
                if (value is null) continue;
                sb.Append(first ? '?' : '&').Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
                first = false;
            }
            return new MuseRequest("GET", sb.ToString());
        }

        private static MuseRequest Post(string path, object body) =>
            new("POST", path, JsonSerializer.SerializeToUtf8Bytes(body));
    }
}
