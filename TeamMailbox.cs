using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Orbweaver
{
    // CB-568: what an agent-team mailbox file says about approvals. A teammate in
    // its own tmux pane fires no PermissionRequest hook anywhere, but it writes the
    // whole request, the full command included, to
    // `<config dir>/teams/<team>/inboxes/team-lead.json`, and the lead writes the
    // verdict to that teammate's own file in the same folder.
    //
    // The file is an array of rows, and each row's `text` is a string that is
    // sometimes JSON itself: a person's words, an idle notice and an approval all
    // travel the same way. Measured on Claude Code 2.1.348, macOS. Claude Code
    // documents the path and not the message, so a row that is not exactly the
    // shape recorded is skipped rather than guessed at: the cost of skipping is a
    // card that falls back to "a teammate is waiting", the cost of guessing is the
    // wrong command above a Yes button.
    //
    // Only ever read. The verdict is the lead's to sign, so nothing here can write
    // one, and nothing in this app edits, locks or deletes a mailbox.
    //
    // Pure, for the reason the transcript parsers are: the caller decides which
    // bytes to hand over.
    internal static class TeamMailbox
    {
        // The lead's name in every team recorded, as a sender and as a file name.
        internal const string LeadName = "team-lead";

        // A teammate asking. Teammate is the name its pane, its dialog and its own
        // mailbox file carry. Input is the tool's input as sent, whole. At is the row's
        // own time, null when it has none: a lead that died leaves its last requests
        // in the file, and their age is how a reader tells those from a new one.
        internal sealed record Request(string RequestId, string Teammate, string Tool, string ToolUseId,
            string Description, JsonElement Input, JsonElement? Suggestions, DateTimeOffset? At);

        // The lead's verdict, in the teammate's mailbox. ToolUseId repeats the request's.
        internal sealed record Response(string RequestId, string ToolUseId, bool Allowed);

        // A teammate's turn has ended, which it cannot have done with a call still waiting.
        internal sealed record Idle(string Teammate, DateTimeOffset At);

        internal sealed record Mail(IReadOnlyList<Request> Requests, IReadOnlyList<Response> Responses, IReadOnlyList<Idle> Idles)
        {
            // Something asked for an approval in a way this cannot use. Its dialog may be on the
            // lead's screen all the same, which is worth knowing before anything is typed there.
            internal bool Unusable { get; init; }

            // Read because somebody looked, not because it was just written: it may have been
            // lying there since a lead that died.
            internal bool Found { get; init; }
        }

        // Null when the text is not a mailbox at all (empty, cut off, not an array),
        // so a caller can tell "nothing was asked" from "this could not be read".
        internal static Mail? Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            var requests = new List<Request>();
            var responses = new List<Response>();
            var idles = new List<Idle>();
            var unusable = false;
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
                foreach (var row in doc.RootElement.EnumerateArray())
                    if (row.ValueKind == JsonValueKind.Object) unusable |= !ReadRow(row, requests, responses, idles);
            }
            catch (JsonException) { return null; }

            return new Mail(requests, responses, idles) { Unusable = unusable };
        }

        // False only for a request for approval that cannot be used.
        private static bool ReadRow(JsonElement row, List<Request> requests, List<Response> responses, List<Idle> idles)
        {
            string from = Str(row, "from"), text = Str(row, "text");
            // Most rows are plain words; only one that could be an object is parsed.
            if (from.Length == 0 || !text.StartsWith('{')) return true;
            try
            {
                using var doc = JsonDocument.Parse(text);
                var body = doc.RootElement;
                switch (Str(body, "type"))
                {
                    case "permission_request" when RequestIn(body, from, Time(row)) is { } request: requests.Add(request); break;
                    case "permission_request": return false;
                    case "permission_response" when ResponseIn(body, from) is { } response: responses.Add(response); break;
                    case "idle_notification" when Str(body, "from") == from && Time(body) is { } at: idles.Add(new Idle(from, at)); break;
                }
            }
            catch (JsonException) { /* a message that only starts like JSON: somebody's words */ }
            return true;
        }

        // agent_id must be the row's own sender. Both were the same name in every
        // recording, and a message can hold any text its sender likes, so a row that
        // claims to ask for somebody else is not believed.
        private static Request? RequestIn(JsonElement body, string from, DateTimeOffset? at)
        {
            string id = Str(body, "request_id"), tool = Str(body, "tool_name"), call = Str(body, "tool_use_id");
            if (id.Length == 0 || tool.Length == 0 || call.Length == 0 || Str(body, "agent_id") != from) return null;
            if (!body.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object) return null;
            JsonElement? suggestions = body.TryGetProperty("permission_suggestions", out var s) && s.ValueKind == JsonValueKind.Array
                ? s.Clone() : null;
            return new Request(id, from, tool, call, Str(body, "description"), input.Clone(), suggestions, at);
        }

        // `success` is a Yes and `error` a No (three and two recorded). Any other
        // subtype still says the question is over, which is what closes a card, and
        // is never reported as a Yes.
        private static Response? ResponseIn(JsonElement body, string from)
        {
            string id = Str(body, "request_id"), call = Str(body, "tool_use_id");
            return id.Length == 0 || call.Length == 0 || from != LeadName
                ? null : new Response(id, call, Str(body, "subtype") == "success");
        }

        private static DateTimeOffset? Time(JsonElement o) =>
            DateTimeOffset.TryParse(Str(o, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

        // GetString throws on half of a surrogate pair, which is what a message cut in
        // the middle of an emoji holds; that field is missing, not the whole file.
        internal static string Str(JsonElement o, string name)
        {
            if (!o.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.String) return "";
            try { return p.GetString()!; }
            catch (InvalidOperationException) { return ""; }
        }
    }
}
