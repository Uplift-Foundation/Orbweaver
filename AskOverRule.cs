using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Orbweaver
{
    // CB-560: when is an open request over? Kept in this one place on purpose,
    // because QA is still measuring which signal really means "over" and every
    // answer so far has surprised us. Withdrawing a request that is still being
    // asked takes a question away from a person who has not answered it; keeping
    // one that is over only leaves a card the phone clears when the helper goes.
    // So the rule is conservative and short.
    internal static class AskOverRule
    {
        // What the transcript says about this request's tool call.
        //   Resulted: a tool_result for the matching call is in it: the call was answered.
        //   Pending:  the matching call is in it with no result yet.
        //   Unknown:  no matching call, no path, no file or no readable rows. Never "over":
        //             a transcript that has not been written yet, or has been cut at its
        //             tail window, says nothing about the call.
        internal enum Transcript { Resulted, Pending, Unknown }

        // The session as the app sees it right now.
        internal sealed record Facts(bool StatusGone, bool Idle, bool ProcessDead, string? TranscriptPath);

        // A session that says `idle` may still be asked a question by a background subagent
        // or a teammate (ruling 3, 2026-12-15), so idle alone does not end a request. Flip
        // this one constant if QA's measurement says it should.
        internal const bool IdleEndsRequest = false;

        // interrupted: Interrupts(...) for this request.
        internal static bool IsOver(Transcript transcript, Facts facts, bool interrupted = false) =>
            transcript == Transcript.Resulted
            || facts.StatusGone
            || facts.ProcessDead
            || interrupted
            || (IdleEndsRequest && facts.Idle);

        // An interrupt (Esc) ends the main conversation's turn, so it closes the main
        // session's requests asked before it, and never a background subagent's: a
        // request whose payload carries an agent_id was asked by one. A teammate's approval
        // arrives as the lead's own, with no agent field, so an interrupt in the lead also
        // closes it. That fails safe: the helper ends, the dialog stays at the terminal and
        // the screen reader takes over; nothing is approved.
        internal static bool Interrupts(long askedAtUnixSeconds, string? agentId, DateTimeOffset? markerTouched) =>
            agentId is null && markerTouched is { } m && m.ToUnixTimeMilliseconds() > askedAtUnixSeconds * 1000;

        // Finds the call the request stands for among transcript rows: the latest tool_use
        // with the request's tool name and an input equal to the request's (the payload has
        // no tool_use_id, measured), then whether a tool_result names it. Identical
        // questions asked one after the other are told apart by order: of the `of` open
        // requests with this tool and input (oldest first), this one is number `rank`
        // (from 0), and the calls they stand for are the transcript's last `of` matches
        // in the same order. A transcript with fewer matches than that says nothing
        // about the extra requests: Unknown.
        internal static Transcript Read(IEnumerable<string> lines, string tool, JsonElement input, int rank = 0, int of = 1)
        {
            var calls = new List<(string Id, bool Done)>();
            var wanted = Canonical(input);
            foreach (var line in lines)
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("message", out var message)
                        || message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content)
                        || content.ValueKind != JsonValueKind.Array) continue;
                    foreach (var block in content.EnumerateArray())
                    {
                        if (block.ValueKind != JsonValueKind.Object) continue;
                        var type = Str(block, "type");
                        if (type == "tool_use" && Str(block, "name") == tool && Str(block, "id") is { } id
                            && block.TryGetProperty("input", out var got) && Canonical(got) == wanted)
                            calls.Add((id, false));
                        else if (type == "tool_result" && Str(block, "tool_use_id") is { } used)
                        {
                            var i = calls.FindIndex(c => c.Id == used);
                            if (i >= 0) calls[i] = (used, true);
                        }
                    }
                }
            }
            var at = calls.Count - of + rank;
            if (at < 0 || at >= calls.Count) return Transcript.Unknown;
            return calls[at].Done ? Transcript.Resulted : Transcript.Pending;
        }

        // A JSON value with its object properties in a fixed order, so two inputs that
        // differ only in the order a writer chose compare equal.
        internal static string Canonical(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canonical(p.Value))) + "}",
            JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Canonical)) + "]",
            _ => e.GetRawText(),
        };

        private static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }
}
