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
            // Answers are keyed by question text, so two questions with the same text would overwrite
            // each other: such a form is not presented.
            if (list.Select(x => x.Text).Distinct().Count() != list.Count) return null;
            return list;
        }

        // How many steps a question request has: one per question, and for more than one
        // question a review step after them, as the terminal's form has.
        internal static int StepCount(IReadOnlyList<Question> questions) => questions.Count > 1 ? questions.Count + 1 : 1;

        // The request as it shows at one step. Null when it cannot be shown at all.
        // ticks: the boxes ticked on a multi-select step, as option keys. answers: the
        // answers given to the questions before this step (the review lists them).
        internal static AskRequest? Build(AskRequestFile f, int step, IReadOnlyList<string>? ticks = null, IReadOnlyList<string>? answers = null) =>
            (f.IsQuestion ? BuildQuestion(f, step, ticks ?? [], answers ?? []) : BuildPermission(f)) is { } built
                ? built with { AskedAt = DateTimeOffset.FromUnixTimeSeconds(f.At) } : null;

        // CB-568: a teammate's approval as it shows on its lead. Yes and No and nothing else: each is a
        // key on the lead's dialog, "don't ask again" has no measured key, and a reason has nowhere to
        // go. The name comes first in the preview because the phone shows no title for an approval.
        internal static AskRequest BuildTeammate(string id, string leadSessionId, TeamMailbox.Request r, DateTimeOffset at)
        {
            var name = AgentTeam.SanitizeName(r.Teammate);
            var tool = Clean(r.Tool);
            var title = $"Allow {tool} for {name}?";
            // An Edit with replace_all changes places its dialog may not show, so no key is ever matched to it
            // (TeammateDialog): its card has no buttons and is answered at the terminal, as the plan says.
            var replaceAll = r.Tool == "Edit" && r.Input.ValueKind == JsonValueKind.Object
                && r.Input.TryGetProperty("replace_all", out var all) && all.ValueKind == JsonValueKind.True;
            var options = replaceAll ? new List<ChatPromptOption>() : new List<ChatPromptOption> { new("1", "Yes"), new("2", "No") };
            var preview = new List<string> { $"From teammate {name}" };
            preview.AddRange(PreviewOf(r.Tool, r.Input));
            return new AskRequest(id, leadSessionId, r.Tool, AskRequest.PermissionKind, null, new ChatPrompt(title, options), preview,
                StepHash(id, 0, title, options.Select(o => o.Label), string.Join("\n", preview)), null)
            {
                TerminalOnly = true, KeyOnly = true, Teammate = name, ToolInput = r.Input, ToolUseId = r.ToolUseId, AskedAt = at,
            };
        }

        private static AskRequest? BuildQuestion(AskRequestFile f, int step, IReadOnlyList<string> ticks, IReadOnlyList<string> answers)
        {
            if (QuestionsOf(f.ToolInput) is not { } questions || step < 0 || step >= StepCount(questions)) return null;
            if (step == questions.Count) return BuildReview(f, questions, answers);
            var q = questions[step];
            var options = q.Options.Select((o, i) => new ChatPromptOption((i + 1).ToString(), o.Label)).ToList();
            string? freeKey = null;
            if (!q.Multi)
            {
                freeKey = (q.Options.Count + 1).ToString();
                options.Add(new ChatPromptOption(freeKey, FreeTextLabel, FreeText: true));
            }
            var tabs = Tabs(questions, step);
            var progress = questions.Count > 1 ? $"Question {step + 1} of {questions.Count}" : null;
            var prompt = new ChatPrompt(q.Text, options, Progress: progress);
            var ticked = q.Multi ? ticks.OrderBy(int.Parse).ToList() : new List<string>();
            var form = new AskForm(prompt, tabs, step, freeKey, null, q.Multi, ticked, HasSubmitRow: q.Multi);
            var preview = new List<string>();
            if (progress is not null) preview.Add(progress);
            preview.Add(q.Text);
            preview.AddRange(q.Options.Select(o => o.Description.Length > 0 ? $"• {o.Label} — {o.Description}" : $"• {o.Label}"));
            return new AskRequest(f.Id, f.SessionId, f.Tool, AskRequest.QuestionKind, form, prompt, preview,
                StepHash(f.Id, step, q.Text, options.Select(o => o.Label), string.Join(",", ticked)), null);
        }

        private static List<AskTab> Tabs(IReadOnlyList<Question> questions, int step)
        {
            var tabs = questions.Select((x, i) => new AskTab(x.Header.Length > 0 ? x.Header : $"Q{i + 1}",
                i < step ? AskTabState.Answered : AskTabState.Open)).ToList();
            if (questions.Count > 1) tabs.Add(new AskTab("Submit", AskTabState.Submit));
            return tabs;
        }

        internal const string SubmitKey = "1", CancelKey = "2";

        private static AskRequest BuildReview(AskRequestFile f, IReadOnlyList<Question> questions, IReadOnlyList<string> answers)
        {
            var options = new List<ChatPromptOption> { new(SubmitKey, ChatTranscript.SubmitAnswersLabel), new(CancelKey, ChatTranscript.CancelLabel) };
            var prompt = new ChatPrompt(ChatTranscript.ReviewHeading, options);
            var items = questions.Select((q, i) => new AskReviewItem(q.Text, i < answers.Count ? answers[i] : "")).ToList();
            var tabs = questions.Select((x, i) => new AskTab(x.Header.Length > 0 ? x.Header : $"Q{i + 1}", AskTabState.Answered)).ToList();
            tabs.Add(new AskTab("Submit", AskTabState.Submit));
            var form = new AskForm(prompt, tabs, questions.Count, null, null, IsReview: true, Review: items, SubmitAnswersKey: SubmitKey, CancelKey: CancelKey);
            var preview = new List<string> { ChatTranscript.ReviewHeading };
            preview.AddRange(items.Select(i => $"● {i.Question} → {i.Answer}"));
            return new AskRequest(f.Id, f.SessionId, f.Tool, AskRequest.QuestionKind, form, prompt, preview,
                StepHash(f.Id, questions.Count, prompt.Title, options.Select(o => o.Label), string.Join("\n", items.Select(i => i.Answer))), null);
        }

        private static AskRequest BuildPermission(AskRequestFile f)
        {
            var plan = f.IsPlan && Str(f.ToolInput, "plan") is { Length: > 0 } p ? Clean(p, keepNewlines: true) : null;
            // "No, and tell Claude what to do differently" takes the person's words, so it is free text
            // wherever an option can be (the panel and the peer mirror send a reason only for one).
            var options = PermissionOptions(f).Select(o => new ChatPromptOption(o.Key, o.Label, FreeText: o.Kind == OptionKinds.Tell)).ToList();
            var title = f.IsPlan ? PlanTitle : $"Allow {f.Tool}?";
            var preview = PreviewOf(f.Tool, f.ToolInput);
            // No option is preselected: CursorKey stays null, so a person picks.
            var prompt = new ChatPrompt(title, options, PlanApproval: f.IsPlan, Plan: plan);
            var request = new AskRequest(f.Id, f.SessionId, f.Tool, AskRequest.PermissionKind, null, prompt, preview,
                StepHash(f.Id, 0, title, options.Select(o => o.Label), string.Join("\n", preview)), plan);
            // An always-ask tool: Allow is only ever a key press at the terminal (AskKeyAnswer), compared
            // to the payload's own input, so the request carries the server and that input.
            // A background subagent's approval (CB-566) is answered only by key press, Yes and No both.
            if (f.Detached) return request with { Detached = true, McpServer = f.McpServer, ToolInput = f.ToolInput };
            return f.TerminalOnly ? request with { TerminalOnly = true, McpServer = f.McpServer, ToolInput = f.ToolInput } : request;
        }

        // Entry is the suggestion this option forwards as updatedPermissions, for "don't
        // ask again" options; null for the others.
        // PlanMode is the mode a plan choice leaves the session in (CB-563), sent as a setMode.
        internal sealed record PermissionOption(string Key, string Label, string Kind, string? Scope, JsonElement? Entry = null, string? PlanMode = null);

        // The mode before plan mode, from the transcript's permission-mode rows, given that the newest row
        // is plan: the last earlier row that is not plan, or "plan" when every row is plan (a session
        // started in plan mode). Null when the newest row is not plan or the lines hold no row. The payload
        // does not carry it (CB-563), so this is the only place it is learned, and it never guesses.
        internal static string? PriorModeOf(IEnumerable<string> lines)
        {
            var modes = new List<string>();
            foreach (var line in lines)
            {
                if (!line.Contains("permission-mode", StringComparison.Ordinal)) continue;
                var one = PeerInbound.LastPermissionMode([line]);
                if (one is not null) modes.Add(one);
            }
            if (modes.Count == 0 || modes[^1] != "plan") return null;
            for (var i = modes.Count - 2; i >= 0; i--)
                if (modes[i] != "plan") return modes[i];
            return "plan";
        }

        // The Yes the CLI draws for a plan, as captured on 2.1.348 (Fixtures/plan-cb563): leaving a plan
        // that began in plan mode switches to default; leaving one entered from auto mode returns to auto.
        // A prior mode nobody captured has no entry, and then the plan is not offered through the hook.
        private static readonly Dictionary<string, (string Label, string Mode)> PlanYes = new()
        {
            ["plan"] = ("Yes, and switch to default (ask each time) for this session", "default"),
            ["auto"] = ("Yes, and use auto mode", "auto"),
        };

        internal static bool PlanOffered(string? priorMode) => priorMode is not null && PlanYes.ContainsKey(priorMode);

        private static List<PermissionOption> PlanOptions(AskRequestFile f)
        {
            var (label, mode) = PlanYes[f.PriorMode!];
            return
            [
                new("1", label, OptionKinds.Approve, null, null, mode),
                new("2", "No", OptionKinds.Deny, null),
            ];
        }

        // Yes, then one option per usable suggestion, then No and No-and-tell. Which
        // suggestions are usable, and their words, is Usable below. Numbered in that order.
        internal static IReadOnlyList<PermissionOption> PermissionOptions(AskRequestFile f)
        {
            if (f.IsPlan) return PlanOptions(f);
            var list = new List<PermissionOption> { new("1", "Yes", OptionKinds.Approve, null) };
            foreach (var (entry, label) in UsableSuggestions(f.Suggestions))
                list.Add(new((list.Count + 1).ToString(), label, OptionKinds.Always, OptionKinds.ScopeOf(label), entry));
            list.Add(new((list.Count + 1).ToString(), "No", OptionKinds.Deny, null));
            list.Add(new((list.Count + 1).ToString(), "No, and tell Claude what to do differently", OptionKinds.Tell, null));
            return list;
        }

        // The suggestions this app offers, each with the words that say what it does.
        // Only what a measurement has shown (CB-560 plan, section 2): a Bash `addRules`
        // entry is written to disk and outlives the session, so its words say it is
        // saved; `acceptEdits` for this session is the terminal's own option. Any other
        // mode change, a directory, and any type not listed here is not offered.
        internal static IReadOnlyList<(JsonElement Entry, string Label)> UsableSuggestions(JsonElement? suggestions)
        {
            var list = new List<(JsonElement, string)>();
            if (suggestions is not { ValueKind: JsonValueKind.Array } arr) return list;
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                // Only the shapes measured are offered: an entry with any other key would be forwarded
                // with something in it the person was never shown.
                var label = Str(e, "type") switch
                {
                    "addRules" when Keys(e, "type", "rules", "behavior", "destination") => RulesLabel(e),
                    "setMode" when Keys(e, "type", "mode", "destination") && Str(e, "mode") == "acceptEdits" && Str(e, "destination") == "session" => "Yes, allow all edits during this session",
                    _ => null,
                };
                // A label that `start with` would make ScopeOf read as a prefix is not offered:
                // the scope a phone signs must be the whole of what the option says.
                if (label is not null && OptionKinds.ScopeOf(label) == label) list.Add((e.Clone(), label));
            }
            return list;
        }

        private static bool Keys(JsonElement e, params string[] names) =>
            e.ValueKind == JsonValueKind.Object && e.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal)
                .SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal), StringComparer.Ordinal);

        private static bool HasFormatChar(string s) =>
            s.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator);

        // The words for a "don't ask again" rule, never shortened: the phone signs the whole label as
        // its scope, so a person must be able to read all of what is being allowed for good.
        //   Bash, with a command:        "...for <the exact command> in this project, from now on"
        //   another tool with content:   "...for <Tool>(<content>) in this project, from now on"
        //   a rule with no content:      "...for any use of <Tool> in this project, from now on"
        // (a rule with no ruleContent covers every use of the tool, whatever the input, so the
        // current input is never shown as if it limited the rule). Only the project's local settings
        // are offered: any other destination has not been measured. A value a control character would
        // have to be rewritten to show is not offered, since what is shown would differ from what is
        // granted.
        private static string? RulesLabel(JsonElement e)
        {
            if (Str(e, "destination") != "localSettings" || Str(e, "behavior") != "allow") return null;
            if (!e.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array) return null;
            var phrases = new List<string>();
            foreach (var r in rules.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object || Str(r, "toolName") is not { Length: > 0 } tool) return null;
                if (!(Keys(r, "toolName") || Keys(r, "toolName", "ruleContent"))) return null;
                var content = Str(r, "ruleContent");
                if (Clean(tool) != tool || (content is not null && Clean(content) != content)) return null;
                // Format characters (zero-width, right-to-left override) read differently from what they are.
                if (HasFormatChar(tool) || (content is not null && HasFormatChar(content))) return null;
                phrases.Add(string.IsNullOrEmpty(content) ? $"any use of {tool}"
                    : tool == "Bash" ? content : $"{tool}({content})");
            }
            if (phrases.Count == 0) return null;
            return $"Yes, and don't ask again for {string.Join(", ", phrases)} in this project, from now on";
        }

        // The tool's name, then its input, so a person sees what they are allowing before
        // they allow it (some of these are deletes). Never summarised away: a command, a
        // path or a value is cut only at MaxValueChars, and says so when it is.
        internal static IReadOnlyList<string> PreviewOf(string tool, JsonElement input)
        {
            var lines = new List<string> { Clean(tool) };
            var all = input.EnumerateObject().ToList();
            foreach (var p in all)
            {
                if (lines.Count >= MaxPreviewLines)
                {
                    // Says how many lines were left out, not just that some were.
                    var hidden = all.Count - (lines.Count - 1);
                    lines.Add($"… ({hidden} more line{(hidden == 1 ? "" : "s")} not shown)");
                    break;
                }
                var value = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText();
                value = Clean(value, keepNewlines: true);
                // A line inside a value is indented, so it cannot pass for another "name: value" field.
                if (value.Contains('\n')) value = value.Replace("\n", "\n    ");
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

        // What one answer does to a question step.
        //   Refused:  not an option of this step, empty, too long, or two kinds at once.
        //   Toggled:  a box ticked or unticked on a multi-select; nothing is answered yet.
        //   Answered: the step's answer, as text: an option's label, a multi-select's labels
        //             joined with ", " in the question's own order (measured), or what was typed.
        internal enum StepKind { Refused, Toggled, Answered }
        internal sealed record StepResult(StepKind Kind, string? Text = null, IReadOnlyList<string>? Ticks = null);
        private static readonly StepResult Refused = new(StepKind.Refused);

        internal static StepResult AnswerStep(Question q, AskRequest step, IReadOnlyList<string> ticks, AskAnswer a)
        {
            var kinds = (a.Key is not null ? 1 : 0) + (a.Keys is not null ? 1 : 0) + (a.Text is not null ? 1 : 0) + (a.Commit ? 1 : 0);
            if (kinds != 1 || a.Note is not null) return Refused;
            if (a.Text is { } typed)
            {
                if (q.Multi || step.Form?.FreeTextKey is null || typed.Trim().Length == 0 || Encoding.UTF8.GetByteCount(typed) > MaxTextBytes) return Refused;
                return new(StepKind.Answered, typed);
            }
            if (a.Key is { } key)
            {
                if (!OptionNumber(key, q.Options.Count, out var i)) return Refused;
                if (!q.Multi) return new(StepKind.Answered, q.Options[i - 1].Label);
                var now = ticks.Contains(key) ? ticks.Where(t => t != key).ToList() : ticks.Append(key).ToList();
                return new(StepKind.Toggled, Ticks: now);
            }
            if (a.Commit) return q.Multi && ticks.Count > 0 ? new(StepKind.Answered, Joined(q, ticks)) : Refused;
            var keys = a.Keys!;
            if (!q.Multi || keys.Count == 0 || keys.Distinct().Count() != keys.Count || keys.Any(k => !OptionNumber(k, q.Options.Count, out _))) return Refused;
            return new(StepKind.Answered, Joined(q, keys));
        }

        private static string Joined(Question q, IEnumerable<string> keys) =>
            string.Join(", ", keys.Select(int.Parse).OrderBy(i => i).Select(i => q.Options[i - 1].Label));

        private static bool OptionNumber(string key, int count, out int number) =>
            int.TryParse(key, out number) && number >= 1 && number <= count && number.ToString() == key;

        internal enum Choice { Allow, Always, Deny }

        // An approval's answer: which option, for "don't ask again" the suggestion it
        // forwards, and for a refusal the reason. Null is Refused.
        internal sealed record Decision(Choice Choice, string? Note, JsonElement? Entry = null, string? PlanMode = null);

        internal static Decision? Decide(AskRequestFile f, AskAnswer a)
        {
            if (a.Key is null || a.Keys is not null || a.Text is not null || a.Commit) return null;
            var option = PermissionOptions(f).FirstOrDefault(o => o.Key == a.Key);
            if (option is null) return null;
            switch (option.Kind)
            {
                case OptionKinds.Approve:
                case OptionKinds.Always:
                    return a.Note is not null ? null
                        : option.Kind == OptionKinds.Approve ? new Decision(Choice.Allow, null, null, option.PlanMode) : new Decision(Choice.Always, null, option.Entry);
                default:
                    if (a.Note is { } n && (n.Trim().Length == 0 || Encoding.UTF8.GetByteCount(n) > MaxNoteBytes)) return null;
                    if (option.Kind == OptionKinds.Tell && a.Note is null) return null;
                    return new Decision(Choice.Deny, a.Note is null ? null : Clean(a.Note));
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

        // An ordinary allow is the bare {"behavior":"allow"} (measured on Bash; an echoed input is
        // checked again against deny and ask rules, so echoing can only cause trouble). Only a
        // plan approval echoes its input (a bare allow did not approve ExitPlanMode). A "don't
        // ask again" adds updatedPermissions holding only the one entry the person picked,
        // verbatim. A plain "No" from the main session is a deny with interrupt:true: measured on
        // Claude Code 2.1.348, the terminal's plain No gives Claude the generic rejection and the
        // turn STOPS, which a deny without interrupt does not do (Claude carries on). A subagent's
        // plain No keeps the deny without interrupt until what interrupt stops there is measured.

        internal static string PermissionVerdict(AskRequestFile f, Decision d) => Verdict(w =>
        {
            if (d.Choice == Choice.Deny)
            {
                var told = d.Note is { Length: > 0 };
                w.WriteString("behavior", "deny");
                w.WriteString("message", told ? d.Note : DeclinedText);
                // "No, and tell Claude what to do differently" never interrupts: Claude carries on
                // with the person's words.
                if (!told && f.AgentId is null) w.WriteBoolean("interrupt", true);
                return;
            }
            w.WriteString("behavior", "allow");
            // Measured: a plan approval is ignored unless its input is echoed; every other
            // tool takes a bare allow (the lead's ruling, 2026-12-15).
            if (f.Tool == "ExitPlanMode")
            {
                w.WritePropertyName("updatedInput");
                f.ToolInput.WriteTo(w);
            }
            if (d.PlanMode is { } mode)
            {
                w.WritePropertyName("updatedPermissions");
                w.WriteStartArray();
                w.WriteStartObject();
                w.WriteString("type", "setMode");
                w.WriteString("mode", mode);
                w.WriteString("destination", "session");
                w.WriteEndObject();
                w.WriteEndArray();
            }
            else if (d.Choice == Choice.Always && d.Entry is { } entry)
            {
                w.WritePropertyName("updatedPermissions");
                w.WriteStartArray();
                entry.WriteTo(w);
                w.WriteEndArray();
            }
        });

        // Cancel on a form's review step: the form is declined, as it is at the terminal.
        internal static string DeclineVerdict() => Verdict(w =>
        {
            w.WriteString("behavior", "deny");
            w.WriteString("message", DeclinedText);
            // Matches the terminal's Cancel (measured): Claude stops and waits for the person.
            w.WriteBoolean("interrupt", true);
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
