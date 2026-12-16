using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.Json;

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
    // Conservative on purpose. A note counts for a lead only when its session is one the app
    // already knows belongs to that lead (SessionStatus.Lead), the teammate's own transcript
    // still shows the call unanswered, and it is the only such note: two teammates asking at
    // once, or a note nobody can place, leaves the screen's own reading exactly as it was.
    internal sealed class TeammateQuestions
    {
        // The store the app runs, null until startup sets it; a test sets its own.
        internal static TeammateQuestions? Shared { get; set; }

        // A note whose teammate transcript cannot be read is believed this long, and any note is
        // deleted once it is older than a day.
        internal static readonly TimeSpan UnverifiedFor = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan KeptFor = TimeSpan.FromDays(1);
        internal const long MaxBytes = 1 << 20;

        private readonly string _dir;
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<string, SessionStatus?> _statusFor;
        private readonly Func<string, IReadOnlyList<string>?> _tail;

        internal TeammateQuestions(string statusDir, Func<DateTimeOffset> now, Func<string, SessionStatus?> statusFor,
            Func<string, IReadOnlyList<string>?> tailLines)
        {
            _dir = Path.Combine(statusDir, "ask", "teammate");
            _now = now;
            _statusFor = statusFor;
            _tail = tailLines;
        }

        [ExcludeFromCodeCoverage]
        internal static void StartShared(string statusDir)
        {
            Shared ??= new TeammateQuestions(statusDir, () => DateTimeOffset.UtcNow,
                id => SessionManager.Instance?.StatusFor(id),
                path => File.Exists(path) ? TranscriptReader.TailLines(path) : null);
        }

        // One recorded question, as the hook wrote it.
        internal sealed record Note(string ToolUseId, string SessionId, string? TranscriptPath, string? Name,
            long At, AskFormTranscript.Call Call);

        // The question the lead's teammates have pending, when there is exactly one.
        internal AskFormTranscript.Call? PendingFor(string leadSessionId)
        {
            if (string.IsNullOrEmpty(leadSessionId) || !Directory.Exists(_dir)) return null;
            AskFormTranscript.Call? found = null;
            foreach (var note in Notes())
            {
                if (note.SessionId == leadSessionId) continue;
                if (_statusFor(note.SessionId) is not { } member || member.Lead != leadSessionId) continue;
                if (!StillAsking(note)) continue;
                if (found is not null) return null;
                found = note.Call;
            }
            return found;
        }

        // The teammate's own transcript has the AskUserQuestion row while its form is open and a
        // tool_result for it once answered. A transcript that cannot be read is no evidence either
        // way, so the note is believed only for a short while.
        private bool StillAsking(Note note)
        {
            IReadOnlyList<string>? rows = null;
            if (!string.IsNullOrEmpty(note.TranscriptPath))
            {
                try { rows = _tail(note.TranscriptPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { rows = null; }
            }
            if (rows is null || rows.Count == 0) return _now().ToUnixTimeSeconds() - note.At < UnverifiedFor.TotalSeconds;
            return AskFormTranscript.PendingCall(rows)?.ToolUseId == note.ToolUseId;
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
                var name = Str(payload, "agent_name") is { Length: > 0 } n ? n : null;
                return new Note(id, sid, Str(payload, "transcript_path"), name, when, new AskFormTranscript.Call(id, questions, name));
            }
            catch (JsonException) { return null; }
        }

        private static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }
}
