using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orbweaver
{
    // CB-560: one `<id>.req.json` as the helper wrote it, read once. The payload
    // is Claude Code's stdin and none of it is trusted: a field that is missing
    // or the wrong kind makes the whole file unreadable, and an unreadable file
    // is never adopted, so nothing is ever shown (or answered) from a half-read
    // request.
    internal sealed record AskRequestFile(string Id, int Pid, long At, long Deadline, string SessionId, string Tool,
        JsonElement ToolInput, JsonElement? Suggestions, string? TranscriptPath, string? AgentId = null, string? McpServer = null, bool Detached = false,
        // CB-563: the mode a plan-mode session was in before plan mode, read from its transcript. Not in
        // the payload; null when the transcript does not say, and then a plan is not offered.
        string? PriorMode = null)
    {
        internal const long MaxBytes = 1 << 20;

        // The name's id and nothing else: 32 lowercase hex, then ".req.json".
        private static readonly Regex NameShape = new("^(?<id>[0-9a-f]{32})\\.req\\.json$", RegexOptions.CultureInvariant);
        internal static readonly Regex SessionShape = new("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant);

        // The id a file name carries, or null for any other name (a temp file, a
        // verdict, something a person dropped in).
        internal static string? IdOfName(string fileName) =>
            NameShape.Match(fileName) is { Success: true } m ? m.Groups["id"].Value : null;

        // Null when the text is not a version-1 request whose id is the one its
        // file name gave, or lacks a session id, a tool name or an object input.
        internal static AskRequestFile? Parse(string json, string idFromName)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var ver) || ver != 1) return null;
                if (Str(root, "id") != idFromName) return null;
                if (!Int(root, "pid", out var pid) || !Int(root, "at", out var at) || !Int(root, "deadline", out var deadline)) return null;
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return null;
                if (Str(payload, "session_id") is not { } sid || !SessionShape.IsMatch(sid)) return null;
                if (Str(payload, "tool_name") is not { Length: > 0 } tool) return null;
                if (!payload.TryGetProperty("tool_input", out var input) || input.ValueKind != JsonValueKind.Object) return null;
                JsonElement? suggestions = payload.TryGetProperty("permission_suggestions", out var s) && s.ValueKind == JsonValueKind.Array
                    ? s.Clone() : null;
                // CB-566: a background subagent's helper writes the request and exits at once, so its card
                // outlives it. Only a request that really carries an agent_id can be detached.
                var agentId = Str(payload, "agent_id") is { Length: > 0 } agent ? agent : null;
                var detached = agentId is not null && root.TryGetProperty("detached", out var d) && d.ValueKind == JsonValueKind.True;
                return new AskRequestFile(idFromName, (int)pid, at, deadline, sid, tool, input.Clone(), suggestions, Str(payload, "transcript_path"),
                    agentId,
                    payload.TryGetProperty("mcp_server", out var mcp) && mcp.ValueKind == JsonValueKind.Object && Str(mcp, "name") is { Length: > 0 } server ? server : null,
                    detached);
            }
            catch (JsonException) { return null; }
        }

        private static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        private static bool Int(JsonElement o, string name, out long value)
        {
            value = 0;
            return o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out value);
        }

        // An approval a hook allow cannot answer: an `mcp__` tool whose payload carries no
        // permission_suggestions (measured: an ordinary MCP approval carries one, an always-ask one
        // none; `mcp_server` is on both, so it is not the sign). The one function that says so, so a
        // later measurement replaces it in one place.
        internal bool TerminalOnly =>
            Tool.StartsWith("mcp__", StringComparison.Ordinal) && (Suggestions is null || Suggestions.Value.GetArrayLength() == 0);

        // A subagent's tool calls are written to its own transcript, not the main one (measured:
        // 140 of 141 calls of 12 subagents are absent from the main file). The id goes into a path,
        // so only this shape is accepted.
        internal static readonly Regex AgentShape = new("^[A-Za-z0-9_-]{1,64}\\z", RegexOptions.CultureInvariant);

        // The transcript this request's call appears in, given the session's main transcript path:
        // the main one, or for a subagent's request its own file beside it. Null (unknown) when the
        // agent id is not the accepted shape or the main path does not end in .jsonl.
        internal string? TranscriptFor(string? mainPath)
        {
            if (string.IsNullOrEmpty(mainPath)) return null;
            if (AgentId is null) return mainPath;
            if (!AgentShape.IsMatch(AgentId) || !mainPath.EndsWith(".jsonl", StringComparison.Ordinal)) return null;
            return mainPath[..^".jsonl".Length] + "/subagents/agent-" + AgentId + ".jsonl";
        }

        // CB-585: the file Claude Code writes beside a subagent's transcript when it starts, which says
        // `"finished": true` once the subagent has ended (measured on 2.1.354: 191 files, 177 finished, and 73
        // of those never wrote an agent-<id>.jsonl, so the transcript above is Unknown for ever).
        internal string? MetaFor(string? mainPath)
        {
            if (string.IsNullOrEmpty(mainPath) || AgentId is null) return null;
            if (!AgentShape.IsMatch(AgentId) || !mainPath.EndsWith(".jsonl", StringComparison.Ordinal)) return null;
            return mainPath[..^".jsonl".Length] + "/subagents/agent-" + AgentId + ".meta.json";
        }

        internal bool IsQuestion => Tool == AskFormTranscript.ToolName;
        internal bool IsPlan => Tool == AskFormTranscript.PlanToolName;
    }
}
