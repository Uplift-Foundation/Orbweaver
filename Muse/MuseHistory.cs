using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // One chat event as the panel needs it. `Resources` are the files the event
    // points at (a path or URL for MuseRoutes.MediaRaw), never fetched here.
    internal sealed record MuseResource(string Kind, string Label, string Mime, string Uri);

    internal sealed record MuseMessage(
        long Seq, string MessageId, string EventName, string Text, string ReplyTo,
        DateTime AtUtc, IReadOnlyList<MuseResource> Resources)
    {
        internal bool IsUser => EventName == "message.user";
        internal bool IsAssistant => EventName == "message.assistant";
    }

    // Pure: chat.history's `result` into messages and turns (CB-521).
    //
    // Measured (docs/muse-findings.md): message.user and message.assistant events,
    // each with seq, message_id, display_text, payload.content,
    // reply_to_message_id and occurred_at_ms, and `has_more` on the result.
    // ASSUMED, never seen live: delta.presentation events (muse-cli's notes) with
    // a fallback_text, either on the payload or in a presentations list, and
    // `resources` entries of {kind,label,mime_type,uri}. Both are read leniently
    // and an event that matches neither shape is simply not a turn.
    internal static class MuseHistory
    {
        // The Unicode bidirectional isolates Muse wraps names in (U+2066 to U+2069).
        private static bool IsIsolate(char c) => c is >= '\u2066' and <= '\u2069';

        internal static string CleanText(string? s) =>
            string.IsNullOrEmpty(s) ? "" : new string(s.Where(c => !IsIsolate(c)).ToArray());

        // Messages in seq order, one per message_id (the highest seq wins, so a
        // re-sent event replaces the earlier copy). Also reports `has_more`.
        internal static IReadOnlyList<MuseMessage> Parse(JsonElement result, out bool hasMore)
        {
            hasMore = result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("has_more", out var hm) && hm.ValueKind == JsonValueKind.True;
            if (result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("chat_events", out var events) || events.ValueKind != JsonValueKind.Array)
                return Array.Empty<MuseMessage>();

            // Keyed on the event name as well as the id: a presentation event may
            // share its message_id with the assistant text it belongs to, and the
            // two are different turns.
            var byId = new Dictionary<(string, string), MuseMessage>();
            var anonymous = new List<MuseMessage>();
            foreach (var e in events.EnumerateArray())
            {
                if (ReadEvent(e) is not { } m) continue;
                if (m.MessageId.Length == 0) anonymous.Add(m);
                else if (!byId.TryGetValue((m.EventName, m.MessageId), out var old) || m.Seq >= old.Seq) byId[(m.EventName, m.MessageId)] = m;
            }
            return byId.Values.Concat(anonymous).OrderBy(m => m.Seq).ToList();
        }

        private static MuseMessage? ReadEvent(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            var name = Str(e, "event_name");
            var isMessage = name is "message.user" or "message.assistant";
            var isPresentation = name.Contains("presentation", StringComparison.Ordinal);
            if (!isMessage && !isPresentation) return null;

            var payload = e.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            var text = Str(e, "display_text");
            if (text.Length == 0 && payload.ValueKind == JsonValueKind.Object) text = Str(payload, "content");
            var resources = new List<MuseResource>();

            if (isPresentation)
            {
                // The fallback is what the card says in words; an html card is shown
                // as that and is never rendered.
                text = FallbackOf(e, payload);
            }
            Collect(e, resources, skipHtml: true);
            // Measured on a real generated picture (2026-11-29): the image is not in
            // `resources` at all (it was empty) but in payload.data.images[], each with a
            // sandbox:// path, mime and label, and payload.image_path; the fallback text is
            // the markdown "![label](sandbox://...)", which reads as "!label" on screen.
            if (isPresentation && CollectImages(payload, resources) is { Length: > 0 } label)
                text = label;

            // TryGetInt64 throws on a value that is not a number at all, so the kind is checked first:
            // a seq or time that is a string or null falls back to its default and the event still
            // reads, and so does a time too large for a DateTime.
            var seq = e.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var sv) ? sv : -1;
            var at = e.TryGetProperty("occurred_at_ms", out var o) && o.ValueKind == JsonValueKind.Number
                && o.TryGetInt64(out var ov) && ov is >= -62135596800000L and <= 253402300799999L
                ? DateTimeOffset.FromUnixTimeMilliseconds(ov).UtcDateTime : DateTime.MinValue;
            return new MuseMessage(seq, Str(e, "message_id"), name, CleanText(text), Str(e, "reply_to_message_id"), at, resources);
        }

        private static string FallbackOf(JsonElement e, JsonElement payload)
        {
            if (payload.ValueKind == JsonValueKind.Object)
            {
                if (Str(payload, "fallback_text") is { Length: > 0 } direct) return direct;
                if (payload.TryGetProperty("presentations", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    var lines = list.EnumerateArray().Select(i => Str(i, "fallback_text")).Where(t => t.Length > 0);
                    var joined = string.Join("\n", lines);
                    if (joined.Length > 0) return joined;
                }
            }
            return Str(e, "display_text");
        }

        private static void Collect(JsonElement e, List<MuseResource> into, bool skipHtml)
        {
            if (!e.TryGetProperty("resources", out var list) || list.ValueKind != JsonValueKind.Array) return;
            foreach (var r in list.EnumerateArray())
            {
                var kind = Str(r, "kind");
                var uri = Str(r, "uri");
                if (uri.Length == 0 || (skipHtml && kind == "html")) continue;
                into.Add(new MuseResource(kind, Str(r, "label"), Str(r, "mime_type"), uri));
            }
        }

        // Adds the pictures a presentation event carries in payload.data.images[] (and, if
        // there were none, payload.image_path). Returns the first label, which is what the
        // turn says beside the picture, or "" when none was found.
        private static string CollectImages(JsonElement payload, List<MuseResource> into)
        {
            if (payload.ValueKind != JsonValueKind.Object) return "";
            var label = "";
            var before = into.Count;
            if (payload.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
            {
                foreach (var img in images.EnumerateArray())
                {
                    var path = Str(img, "path");
                    if (path.Length == 0 || (img.TryGetProperty("missing", out var miss) && miss.ValueKind == JsonValueKind.True)) continue;
                    if (into.Any(r => r.Uri == path)) continue;
                    var mime = Str(img, "mime");
                    var l = Str(img, "label");
                    into.Add(new MuseResource("image", l, mime.Length > 0 ? mime : "image/*", path));
                    if (label.Length == 0) label = l;
                }
            }
            if (into.Count == before && Str(payload, "image_path") is { Length: > 0 } single && !into.Any(r => r.Uri == single))
            {
                into.Add(new MuseResource("image", "", "image/*", single));
            }
            return label;
        }

        // Whether a resource is a picture the panel can draw.
        internal static bool IsImage(MuseResource r) =>
            r.Kind == "image" || r.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

        // The turn for one message. `image` is the bytes of its first
        // picture (the panel draws ImageBytes, and ImageUrl is only for the gateway's own media route), or null when there is none (or it could not be fetched).
        // A message with neither words nor a picture is not a turn.
        internal static ChatTurn? ToTurn(MuseMessage m, byte[]? image)
        {
            if (m.Text.Length == 0 && image == null) return null;
            return new ChatTurn
            {
                Role = m.IsUser ? ChatRole.User : ChatRole.Assistant,
                Text = m.Text,
                IsComplete = true,
                At = m.AtUtc == DateTime.MinValue ? DateTimeOffset.Now : new DateTimeOffset(m.AtUtc, TimeSpan.Zero).ToLocalTime(),
                ImageBytes = image,
            };
        }

        // The reply to a message just sent: the FIRST assistant message with a
        // seq above the baseline read taken before sending AND an empty
        // reply_to_message_id. Muse's notes document proactive pushes as
        // self-referential in that field, so a non-empty value still renders as
        // a turn but is never taken as the reply. The push shape was not
        // observed live; the rule follows muse-cli.
        internal static MuseMessage? FindReply(IEnumerable<MuseMessage> messages, long baselineSeq) =>
            messages.Where(m => m.IsAssistant && m.Seq > baselineSeq && m.ReplyTo.Length == 0)
                .OrderBy(m => m.Seq).FirstOrDefault();

        // The lowest seq of any event in a read, message or not (long.MaxValue for a read with none): the cursor an older
        // page is asked for with, and how a page that holds no message at all is told from the start of the chat.
        internal static long OldestSeq(JsonElement result)
        {
            var oldest = long.MaxValue;
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("chat_events", out var events) && events.ValueKind == JsonValueKind.Array)
                foreach (var e in events.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var v) && v < oldest)
                        oldest = v;
            return oldest;
        }

        // The newest seq in a read, or 0 for none.
        internal static long NewestSeq(IEnumerable<MuseMessage> messages) =>
            messages.Select(m => m.Seq).DefaultIfEmpty(0).Max();

        private static string Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
    }
}
