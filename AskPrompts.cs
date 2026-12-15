using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // CB-560: the pure half of the store. A request's payload in, the prompt shapes
    // the panel, the peer and the phone already draw out; an answer in, the verdict
    // line the helper prints out. No file, clock or window is read here, so every
    // rule has a test per outcome.
    internal static class AskPrompts
    {
        internal const string DeclinedText = "Declined from Orbweaver.";
        internal const string FreeTextLabel = "Type something.";
        internal const string PlanTitle = "Claude has written up a plan and is ready to execute. Would you like to proceed?";
        internal const int MaxPreviewLines = 14, MaxValueChars = 1500, MaxTextBytes = 10_000, MaxNoteBytes = AnswerGate.MaxNoteBytes;

        internal sealed record Question(string Text, string Header, bool Multi, IReadOnlyList<(string Label, string Description)> Options);

        // The questions of an AskUserQuestion payload, or null when it holds none or any
        // of them cannot be shown whole (no text, no option, a label that is not text).
        // Such a request is never offered: the terminal form carries on as it does.
        internal static IReadOnlyList<Question>? QuestionsOf(JsonElement toolInput)
        {
            if (!toolInput.TryGetProperty("questions", out var qs) || qs.ValueKind != JsonValueKind.Array || qs.GetArrayLength() == 0) return null;
            var list = new List<Question>();
            foreach (var q in qs.EnumerateArray())
            {
                if (q.ValueKind != JsonValueKind.Object || Str(q, "question") is not { Length: > 0 } text) return null;
                if (!q.TryGetProperty("options", out var os) || os.ValueKind != JsonValueKind.Array || os.GetArrayLength() == 0) return null;
                var options = new List<(string, string)>();
                foreach (var o in os.EnumerateArray())
                {
                    if (o.ValueKind != JsonValueKind.Object || Str(o, "label") is not { Length: > 0 } label) return null;
                    options.Add((Clean(label), Clean(Str(o, "description") ?? "")));
                }
                var multi = q.TryGetProperty("multiSelect", out var m) && m.ValueKind == JsonValueKind.True;
                list.Add(new Question(Clean(text), Clean(Str(q, "header") ?? ""), multi, options));
            }
            return list;
        }

        // The request as it shows at one step. Null when it cannot be shown at all.
        // step only means anything for a question with several of them.
        internal static AskRequest? Build(AskRequestFile f, int step)
        {
            if (f.IsQuestion) return BuildQuestion(f, step);
            return BuildPermission(f);
        }

        private static AskRequest? BuildQuestion(AskRequestFile f, int step)
        {
            if (QuestionsOf(f.ToolInput) is not { } questions || step < 0 || step >= questions.Count) return null;
            var q = questions[step];
            var options = q.Options.Select((o, i) => new ChatPromptOption((i + 1).ToString(), o.Label)).ToList();
            string? freeKey = null;
            if (!q.Multi)
            {
                freeKey = (q.Options.Count + 1).ToString();
                options.Add(new ChatPromptOption(freeKey, FreeTextLabel, FreeText: true));
            }
            var tabs = questions.Select((x, i) => new AskTab(x.Header.Length > 0 ? x.Header : $"Q{i + 1}", i < step ? AskTabState.Answered : AskTabState.Open)).ToList();
            var progress = questions.Count > 1 ? $"Question {step + 1} of {questions.Count}" : null;
            var prompt = new ChatPrompt(q.Text, options, Progress: progress);
            var form = new AskForm(prompt, tabs, step, freeKey, null, q.Multi, new List<string>(), HasSubmitRow: q.Multi);
            var preview = new List<string>();
            if (progress is not null) preview.Add(progress);
            preview.Add(q.Text);
            preview.AddRange(q.Options.Select(o => o.Description.Length > 0 ? $"• {o.Label} — {o.Description}" : $"• {o.Label}"));
            return new AskRequest(f.Id, f.SessionId, f.Tool, AskRequest.QuestionKind, form, prompt, preview,
                StepHash(f.Id, step, q.Text, options.Select(o => o.Label), q.Multi ? "multi" : ""), null);
        }

        private static AskRequest BuildPermission(AskRequestFile f)
        {
            var plan = f.IsPlan && Str(f.ToolInput, "plan") is { Length: > 0 } p ? Clean(p, keepNewlines: true) : null;
            var options = PermissionOptions(f).Select(o => new ChatPromptOption(o.Key, o.Label)).ToList();
            var title = f.IsPlan ? PlanTitle : $"Allow {f.Tool}?";
            var preview = PreviewOf(f.Tool, f.ToolInput);
            var prompt = new ChatPrompt(title, options, PlanApproval: f.IsPlan, Plan: plan);
            return new AskRequest(f.Id, f.SessionId, f.Tool, AskRequest.PermissionKind, null, prompt, preview,
                StepHash(f.Id, 0, title, options.Select(o => o.Label), string.Join("\n", preview)), plan);
        }

        internal sealed record PermissionOption(string Key, string Label, string Kind, string? Scope);

        // Allow, then "don't ask again" when the payload carries a suggestion this app
        // may pass on, then No, then No-and-tell. None is preselected: a person picks.
        internal static IReadOnlyList<PermissionOption> PermissionOptions(AskRequestFile f)
        {
            var list = new List<PermissionOption>();
            var allow = f.IsPlan ? "Yes, proceed" : "Yes";
            list.Add(new("1", allow, OptionKinds.Approve, null));
            if (OfferableSuggestions(f.Suggestions) is { Count: > 0 } offered)
            {
                var scope = Describe(offered);
                list.Add(new("2", $"Yes, and don't ask again: {scope}", OptionKinds.Always, scope));
            }
            var deny = f.IsPlan ? "No, keep planning" : "No";
            list.Add(new((list.Count + 1).ToString(), deny, OptionKinds.Deny, null));
            list.Add(new((list.Count + 1).ToString(), "No, and tell Claude what to do differently", OptionKinds.Tell, null));
            return list;
        }

        // The suggestions this app will hand back as updatedPermissions: whatever Claude Code
        // offered, except a change of the session's mode. Switching the mode is something a
        // person does at the terminal (OptionModes), never as a side effect of "Yes".
        internal static IReadOnlyList<JsonElement> OfferableSuggestions(JsonElement? suggestions)
        {
            if (suggestions is not { ValueKind: JsonValueKind.Array } arr) return [];
            return arr.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.Object && Str(e, "type") is { Length: > 0 } t && t != "setMode")
                .ToList();
        }

        // What "don't ask again" would remember, in words a person can check. Built from
        // the suggestion itself: its rules, or its directories, or its type.
        internal static string Describe(IReadOnlyList<JsonElement> offered)
        {
            var parts = new List<string>();
            foreach (var e in offered)
            {
                var type = Str(e, "type")!;
                if (type == "addRules" && e.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
                    parts.AddRange(rules.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object && Str(r, "toolName") is { Length: > 0 })
                        .Select(r => Str(r, "ruleContent") is { Length: > 0 } c ? $"{Str(r, "toolName")}({c})" : Str(r, "toolName")!));
                else if (type == "addDirectories" && e.TryGetProperty("directories", out var dirs) && dirs.ValueKind == JsonValueKind.Array)
                    parts.AddRange(dirs.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String).Select(d => "access to " + d.GetString()!));
                else parts.Add(type);
            }
            var text = Clean(string.Join(", ", parts));
            return text.Length > 120 ? text[..119] + "…" : text;
        }

        // The tool's name, then its input, so a person sees what they are allowing before
        // they allow it (some of these are deletes). Never summarised away: a command, a
        // path or a value is cut only at MaxValueChars, and says so when it is.
        internal static IReadOnlyList<string> PreviewOf(string tool, JsonElement input)
        {
            var lines = new List<string> { Clean(tool) };
            foreach (var p in input.EnumerateObject())
            {
                if (lines.Count >= MaxPreviewLines) { lines.Add("…"); break; }
                var value = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText();
                value = Clean(value, keepNewlines: true);
                if (value.Length > MaxValueChars) value = value[..MaxValueChars] + $"… (cut, {value.Length} characters in all)";
                lines.Add($"{Clean(p.Name)}: {value}");
            }
            return lines;
        }

        // Control characters (a payload can carry an escape sequence) become spaces; a
        // newline survives only where the value is shown as lines.
        internal static string Clean(string s, bool keepNewlines = false)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
                sb.Append(c == '\n' && keepNewlines ? c : c < 0x20 || (c >= 0x7f && c <= 0x9f) ? ' ' : c);
            return sb.ToString().Trim();
        }

        // base64url SHA-256 over "ask", the request id, the step index and the step's title,
        // options and ticks. A different step is a different hash, so an answer drawn for
        // one can never land on another.
        internal static string StepHash(string id, int step, string title, IEnumerable<string> labels, string ticks)
        {
            var text = string.Join("\n", new[] { "ask", id, step.ToString(), title }.Concat(labels).Append(ticks));
            return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        // What one step's answer means as text: an option's label, a multi-select's labels
        // joined with ", " in the order the question lists them (measured), or what was
        // typed. Null is Refused: not an option of this step, empty, too long or two kinds
        // of answer at once.
        internal static string? AnswerText(Question q, AskRequest step, AskAnswer a)
        {
            var kinds = (a.Key is not null ? 1 : 0) + (a.Keys is not null ? 1 : 0) + (a.Text is not null ? 1 : 0);
            if (kinds != 1 || a.Note is not null) return null;
            if (a.Text is { } typed)
            {
                if (q.Multi || step.Form?.FreeTextKey is null || typed.Trim().Length == 0 || Encoding.UTF8.GetByteCount(typed) > MaxTextBytes) return null;
                return typed;
            }
            if (a.Key is { } key)
            {
                if (q.Multi || !int.TryParse(key, out var i) || i < 1 || i > q.Options.Count || i.ToString() != key) return null;
                return q.Options[i - 1].Label;
            }
            var keys = a.Keys!;
            if (!q.Multi || keys.Count == 0 || keys.Distinct().Count() != keys.Count) return null;
            var picked = new List<int>();
            foreach (var k in keys)
            {
                if (!int.TryParse(k, out var i) || i < 1 || i > q.Options.Count || i.ToString() != k) return null;
                picked.Add(i);
            }
            return string.Join(", ", picked.OrderBy(i => i).Select(i => q.Options[i - 1].Label));
        }

        internal enum Choice { Allow, Always, Deny }

        // An approval's answer: which option, and for a refusal the reason. Null is Refused.
        internal static (Choice Choice, string? Note)? Decide(AskRequestFile f, AskAnswer a)
        {
            if (a.Key is null || a.Keys is not null || a.Text is not null || a.Commit) return null;
            var option = PermissionOptions(f).FirstOrDefault(o => o.Key == a.Key);
            if (option is null) return null;
            switch (option.Kind)
            {
                case OptionKinds.Approve:
                case OptionKinds.Always:
                    return a.Note is not null ? null : (option.Kind == OptionKinds.Approve ? Choice.Allow : Choice.Always, null);
                default:
                    if (a.Note is { } n && (n.Trim().Length == 0 || Encoding.UTF8.GetByteCount(n) > MaxNoteBytes)) return null;
                    if (option.Kind == OptionKinds.Tell && a.Note is null) return null;
                    return (Choice.Deny, a.Note is null ? null : Clean(a.Note));
            }
        }

        // Line 2 of the verdict, exactly what the helper prints.
        internal static string QuestionVerdict(AskRequestFile f, IReadOnlyList<string> answers)
        {
            var questions = QuestionsOf(f.ToolInput)!;
            return Verdict(w =>
            {
                w.WriteString("behavior", "allow");
                w.WritePropertyName("updatedInput");
                w.WriteStartObject();
                foreach (var p in f.ToolInput.EnumerateObject())
                    if (p.Name != "answers") p.WriteTo(w);
                w.WritePropertyName("answers");
                w.WriteStartObject();
                for (var i = 0; i < questions.Count; i++)
                    w.WriteString(RawQuestion(f.ToolInput, i), answers[i]);
                w.WriteEndObject();
                w.WriteEndObject();
            });
        }

        // The answers map is keyed by the question text exactly as Claude Code sent it, not
        // as it was cleaned for display.
        private static string RawQuestion(JsonElement input, int i) =>
            input.GetProperty("questions")[i].GetProperty("question").GetString()!;

        internal static string PermissionVerdict(AskRequestFile f, Choice choice, string? note) => Verdict(w =>
        {
            if (choice == Choice.Deny)
            {
                w.WriteString("behavior", "deny");
                w.WriteString("message", note is { Length: > 0 } ? note : DeclinedText);
                return;
            }
            w.WriteString("behavior", "allow");
            if (f.IsPlan) { w.WritePropertyName("updatedInput"); f.ToolInput.WriteTo(w); }
            if (choice == Choice.Always)
            {
                w.WritePropertyName("updatedPermissions");
                w.WriteStartArray();
                foreach (var s in OfferableSuggestions(f.Suggestions)) s.WriteTo(w);
                w.WriteEndArray();
            }
        });

        private static string Verdict(Action<Utf8JsonWriter> decision)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                w.WritePropertyName("hookSpecificOutput");
                w.WriteStartObject();
                w.WriteString("hookEventName", "PermissionRequest");
                w.WritePropertyName("decision");
                w.WriteStartObject();
                decision(w);
                w.WriteEndObject();
                w.WriteEndObject();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        internal static string Envelope(string id, string kind) => JsonSerializer.Serialize(new { v = 1, id, kind });

        private static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }
}
