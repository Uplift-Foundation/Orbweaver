using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orbweaver
{
    // CB-562: a question an agent-team teammate asked, known only by what the hook recorded.
    //
    // Claude Code's PermissionRequest hook (CB-560) does not fire for a tmux teammate: its
    // AskUserQuestion form is drawn in the LEAD's pane, so the one way to see it was to read that
    // screen, and a small lead pane hides it. PreToolUse does fire in the teammate's own session,
    // before the form is drawn, with the full tool_input; OrbweaverHook.sh writes it to
    // <status dir>/ask/teammate/<tool_use_id>.note.json and returns at once (it never waits
    // there: that would hide the form from the terminal, and it never answers).
    //
    // This reads those notes and offers a pending one as the AskFormTranscript.Call the lead's
    // screen is read with, which is all the screen reader needs to rebuild a form its pane is too
    // small to draw. Nothing new is typed: an answer goes through the same checked key path as any
    // form on a screen (FormAnswer, AnswerGate, TypingGate), after the form is seen on that screen.
    //
    // How a note is tied to a lead (measured on Claude Code 2.1.348, CB-562): the teammate's PreToolUse
    // payload has no agent_name and the teammate has no session file, so nothing in either names its
    // lead. What does is the teammate's own transcript: every row carries teamName and agentName, and
    // the team is named "session-" plus the first eight characters of its lead's session id. The team's
    // config.json under the config directory (<config>/teams/<team>/config.json, the config directory
    // being three levels above the transcript) may also name the lead, as leadSessionId.
    //
    // Conservative on purpose. A note counts for a lead only when its transcript can be read, shows a
    // team and a name, the team is that lead's, the transcript still shows the call unanswered, and it
    // is the only such note: two teammates asking at once, or a note nobody can place, leaves the
    // screen's own reading exactly as it was.
    internal sealed class TeammateQuestions
    {
        // The store the app runs, null until startup sets it; a test sets its own.
        internal static TeammateQuestions? Shared { get; set; }

        // Any note is deleted once it is older than a day.
        internal static readonly TimeSpan KeptFor = TimeSpan.FromDays(1);
        internal const long MaxBytes = 1 << 20;

        private static readonly Regex TeamShape = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.Compiled);

        private readonly string _dir;
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<string, IReadOnlyList<string>?> _tail;
        private readonly Func<string, string, string?> _leadOfTeam;

        internal TeammateQuestions(string statusDir, Func<DateTimeOffset> now, Func<string, IReadOnlyList<string>?> tailLines,
            Func<string, string, string?> leadOfTeam)
        {
            _dir = Path.Combine(statusDir, "ask", "teammate");
            _now = now;
            _tail = tailLines;
            _leadOfTeam = leadOfTeam;
        }

        [ExcludeFromCodeCoverage]
        internal static void StartShared(string statusDir)
        {
            Shared ??= new TeammateQuestions(statusDir, () => DateTimeOffset.UtcNow,
                path => File.Exists(path) ? TranscriptReader.TailLines(path) : null, LeadFromConfig);
        }

        // <config dir>/teams/<team>/config.json's leadSessionId, null when there is none to read.
        [ExcludeFromCodeCoverage]
        private static string? LeadFromConfig(string configDir, string team)
        {
            try
            {
                var file = Path.Combine(configDir, "teams", team, "config.json");
                if (!File.Exists(file) || new FileInfo(file).Length > MaxBytes) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                return doc.RootElement.ValueKind == JsonValueKind.Object ? Str(doc.RootElement, "leadSessionId") : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }

        // One recorded question, as the hook wrote it.
        internal sealed record Note(string ToolUseId, string SessionId, string? TranscriptPath, long At, AskFormTranscript.Call Call);

        // The question the lead's teammates have pending, when there is exactly one.
        internal AskFormTranscript.Call? PendingFor(string leadSessionId)
        {
            if (string.IsNullOrEmpty(leadSessionId) || !Directory.Exists(_dir)) return null;
            AskFormTranscript.Call? found = null;
            foreach (var note in Notes())
            {
                if (note.SessionId == leadSessionId) continue;
                if (NameIfOpenFor(note, leadSessionId) is not { } name) continue;
                if (found is not null) return null;
                found = note.Call with { From = name };
            }
            return found;
        }

        // The teammate's name when this note is that lead's teammate's question and its own transcript
        // has the AskUserQuestion row while the form is open (a tool_result for it once answered).
        // A transcript that cannot be read is no evidence either way, so the note is not offered.
        private string? NameIfOpenFor(Note note, string leadSessionId)
        {
            if (string.IsNullOrEmpty(note.TranscriptPath)) return null;
            IReadOnlyList<string>? rows;
            try { rows = _tail(note.TranscriptPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            if (rows is null || rows.Count == 0) return null;
            if (AskFormTranscript.PendingCall(rows)?.ToolUseId != note.ToolUseId) return null;
            if (TeamOf(rows) is not var (team, name) || !TeamShape.IsMatch(team)) return null;
            if (team == "session-" + leadSessionId[..Math.Min(8, leadSessionId.Length)]) return name;
            var configDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(note.TranscriptPath)));
            return !string.IsNullOrEmpty(configDir) && _leadOfTeam(configDir, team) == leadSessionId ? name : null;
        }

        // The team and name the latest row that has both carries.
        private static (string Team, string Name)? TeamOf(IReadOnlyList<string> rows)
        {
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                try
                {
                    using var doc = JsonDocument.Parse(rows[i]);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && Str(doc.RootElement, "teamName") is { Length: > 0 } team && Str(doc.RootElement, "agentName") is { Length: > 0 } name)
                        return (team, name);
                }
                catch (JsonException) { }
            }
            return null;
        }

        private List<Note> Notes()
        {
            var found = new List<Note>();
            string[] files;
            try { files = Directory.GetFiles(_dir, "*.note.json"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return found; }
            foreach (var path in files)
            {
                var info = new FileInfo(path);
                try
                {
                    if (info.LinkTarget is not null || info.Length > MaxBytes) continue;
                    if (_now() - new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) > KeptFor) { File.Delete(path); continue; }
                    if (Parse(File.ReadAllText(path), Path.GetFileName(path)[..^".note.json".Length]) is { } note) found.Add(note);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return found.OrderBy(n => n.At).ThenBy(n => n.ToolUseId, StringComparer.Ordinal).ToList();
        }

        // Null for anything the hook would not have written: the wrong version, a tool that is not
        // AskUserQuestion, a name that is not the id the payload carries, no question the form
        // could be rebuilt from, or a session id that is not a plain one.
        internal static Note? Parse(string json, string idFromName)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("v", out var v) || !v.TryGetInt32(out var ver) || ver != 1
                    || !root.TryGetProperty("at", out var at) || !at.TryGetInt64(out var when)
                    || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return null;
                if (Str(payload, "tool_name") != AskFormTranscript.ToolName) return null;
                if (Str(payload, "tool_use_id") is not { } id || id != idFromName) return null;
                if (Str(payload, "session_id") is not { } sid || !AskRequestFile.SessionShape.IsMatch(sid)) return null;
                if (!payload.TryGetProperty("tool_input", out var input)
                    || AskFormTranscript.QuestionsOf(input) is not { Count: > 0 } questions) return null;
                return new Note(id, sid, Str(payload, "transcript_path"), when, new AskFormTranscript.Call(id, questions));
            }
            catch (JsonException) { return null; }
        }

        private static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }
}
