using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-560: answering Allow on an approval a hook allow cannot answer (an MCP tool marked
    // always-ask: Claude Code ignores the hook's allow and keeps its own dialog up). The only
    // way through is the dialog's own key, so this is the one procedure the panel, the mirror
    // and the phone's pipeline all call. Deny is not here: a hook deny is honoured.
    //
    // It presses Enter and nothing else, on the one layout that has been captured (numbered, Yes
    // first and preselected, Claude Code 2.1.348). Under the pane's lock, from the first capture to
    // the restore:
    //  1. Capture, and take only the dialog's own rows: from the last full-width rule and its
    //     "Tool use" row down to the options, which must be consecutive. Nothing above it is read, so
    //     an earlier call's values still on screen can never stand in for this one's.
    //  2. The heading `<server> — <title> (MCP)` must be whole and not another agent's. The server
    //     must match, this must be the session's only open request, and the field rows between the
    //     dashed rules must equal the payload's own input exactly: the same fields, each value whole,
    //     case kept. A tool with no input is tied to its dialog by its name in the title instead.
    //     A pane that cannot show this is zoomed and read again, and refused if it still cannot.
    //  3. Yes must already be highlighted. Capture again: the same dialog. Make the store re-read,
    //     and refuse if this request has closed or another has opened.
    //  4. Enter. Then success is reported only once a successful capture no longer shows this
    //     request's dialog (the next call's dialog counts as gone; a failed capture does not); the
    //     same dialog after the window is "did not take", and the card stays.
    //
    // Never accepted: a cut value (no clear cut mark has been measured), the unnumbered No-first
    // layout (Claude Code's `defaultToNo`: an ask that must not be approvable by a single stray
    // keystroke, so it opens on No and takes no digit shortcut; refusing it is the final behaviour,
    // and the person is told to answer at the terminal), an arrow key (Up was never measured), a
    // digit (it answers before the second read).
    internal static class AskKeyAnswer
    {
        internal const string NoCapture = "no-capture", Unreadable = "dialog-unreadable", ToolNotShown = "tool-not-shown",
            InputNotShown = "input-not-shown", NotOnlyRequest = "not-the-only-request", DialogChanged = "dialog-changed",
            NotOnYes = "highlight-not-on-yes", ZoomUnavailable = "zoom-unavailable", PressFailed = "press-failed",
            UnmeasuredLayout = "layout-not-measured", PaneBusy = "pane-busy", DidNotTake = "did-not-take",
            OtherAgent = "another-agents-dialog", ServerMismatch = "server-mismatch", Closed = "request-closed", KeyUnwired = "key-unwired";

        internal static readonly TimeSpan Window = TimeSpan.FromSeconds(6), Poll = TimeSpan.FromMilliseconds(500);

        // Hold takes the pane's lock (the typing gate's own) and is required: it returns the release, or
        // null when the pane is busy. Zoom returns a lease that puts the pane back, or null when it cannot.
        internal sealed record Seams(
            Func<SessionStatus, Task<string?>> Capture,
            Func<SessionStatus, string, Task<bool>> Press,
            Func<SessionStatus, Task<Func<Task>?>> Hold,
            Func<SessionStatus, Task<Func<Task>?>>? Zoom = null,
            Func<TimeSpan, Task>? Delay = null);

        // Pressed: Enter went. Taken: this request's dialog was then seen gone. Pressed without Taken is
        // "did not take": the card stays.
        internal sealed record Result(bool Pressed, bool Taken, string Why)
        {
            internal static Result Refused(string why) => new(false, false, why);
            internal static readonly Result Done = new(true, true, "");
        }

        // What to tell the person when the answer was not taken: the card stays, and the terminal is where to answer.
        internal static string Explain(string why) => why switch
        {
            UnmeasuredLayout => "This approval opens on No on purpose, so it can only be answered at the terminal.",
            DidNotTake => "The terminal did not take the answer. Check it there.",
            _ => "This could not be answered safely from here (" + why + "). Answer it at the terminal.",
        };

        // The one path for the panel, a peer and the phone: Allow on an always-ask approval, built on the
        // panel's. No status or no key seam refuses (never a fallback to the real keys, so a test that
        // forgot a seam can not press one), an exception from the procedure is a refusal, and a taken
        // answer ends the request with Withdraw, whose own failure does not undo it.
        internal static Task<Result> AllowAndWithdrawAsync(SessionStatus? status, AskRequest request, IAskRequests store, Seams? seams) =>
            AnswerAndWithdrawAsync(status, request, store, seams, deny: false);

        // CB-566: a background subagent's card has no verdict to give, so No is a key press too: the dialog's
        // own No row by its digit, "2" (what a person pressing No at the terminal does), after the same checks.
        // The dialog must be this request's whatever the answer; only Yes needs the highlight on Yes.
        internal static async Task<Result> AnswerAndWithdrawAsync(SessionStatus? status, AskRequest request, IAskRequests store, Seams? seams, bool deny)
        {
            if (status is null) return Result.Refused(NoCapture);
            if (seams is null) return Result.Refused(KeyUnwired);

            Result result;
            try { result = await AnswerAsync(status, request, store, seams, deny).ConfigureAwait(false); }
            catch (Exception) { return Result.Refused(PressFailed); }

            if (!result.Taken) return result;
            try { store.Withdraw(request.Id); }
            catch (Exception) { /* the dialog is gone; the store's own scan drops the request */ }
            return result;
        }

        // Whether option `key` is the Allow this procedure answers: the classifier's Approve kind, never a label's text.
        internal static bool IsAllow(AskRequest request, string? key) =>
            key is not null && AnswerGate.ClassifiedOptions(request).FirstOrDefault(o => o.Key == key)?.Kind == OptionKinds.Approve;

        internal sealed record Field(string Name, IReadOnlyList<string> Rows);

        internal sealed record Block(string Server, string Title, IReadOnlyList<Field> Fields, bool YesHighlighted, string Signature);

        internal static Task<Result> AllowAsync(SessionStatus status, AskRequest request, IAskRequests store, Seams seams) =>
            AnswerAsync(status, request, store, seams, deny: false);

        internal static async Task<Result> AnswerAsync(SessionStatus status, AskRequest request, IAskRequests store, Seams seams, bool deny)
        {
            var unlock = await seams.Hold(status).ConfigureAwait(false);
            if (unlock is null) return Result.Refused(PaneBusy);

            Func<Task>? unzoom = null;
            try
            {
                var (block, why) = await ReadAsync(status, request, seams).ConfigureAwait(false);

                // A pane that cannot show this dialog whole is zoomed for the read and put back after.
                if (block is null && why is ToolNotShown or Unreadable or InputNotShown && seams.Zoom is not null)
                {
                    unzoom = await seams.Zoom(status).ConfigureAwait(false);
                    if (unzoom is null) return Result.Refused(ZoomUnavailable);
                    (block, why) = await ReadAsync(status, request, seams).ConfigureAwait(false);
                }

                if (block is null) return Result.Refused(why);
                if (OnlyRequestProblem(store, request) is { } first) return Result.Refused(first);
                if (!deny && !block.YesHighlighted) return Result.Refused(NotOnYes);

                var (again, againWhy) = await ReadAsync(status, request, seams).ConfigureAwait(false);
                if (again is null) return Result.Refused(againWhy);
                if (again.Signature != block.Signature) return Result.Refused(DialogChanged);
                if (!deny && !again.YesHighlighted) return Result.Refused(NotOnYes);

                // The last look before Enter: the store re-reads, and this must still be the one request.
                if (OnlyRequestProblem(store, request) is { } last) return Result.Refused(last);

                if (!await PressAsync(seams, status, deny ? "2" : "Enter").ConfigureAwait(false)) return Result.Refused(PressFailed);
                return await AwaitGoneAsync(status, request, seams).ConfigureAwait(false);
            }
            finally
            {
                foreach (var release in new[] { unzoom, unlock })
                    if (release is not null)
                    {
                        try { await release().ConfigureAwait(false); }
                        catch (Exception) { /* the lease also expires on its own */ }
                    }
            }
        }

        private static string? OnlyRequestProblem(IAskRequests store, AskRequest request)
        {
            IReadOnlyList<AskRequest> open;
            try { store.Refresh(); open = store.AllOpenFor(request.SessionId); }
            catch (Exception) { return Closed; }
            if (open.All(o => o.Id != request.Id)) return Closed;
            return open.Count == 1 ? null : NotOnlyRequest;
        }

        private static async Task<Result> AwaitGoneAsync(SessionStatus status, AskRequest request, Seams seams)
        {
            var goneInARow = 0;
            for (var spent = TimeSpan.Zero; ; spent += Poll)
            {
                var (block, why) = await ReadAsync(status, request, seams).ConfigureAwait(false);
                // A failed capture is not "gone", and one successful capture without this dialog could be a
                // half-drawn frame: two in a row, neither showing it (the next call's dialog, the prompt,
                // anything else), is.
                goneInARow = block is null && why != NoCapture ? goneInARow + 1 : 0;
                if (goneInARow >= 2) return Result.Done;
                if (spent >= Window) return new Result(true, false, DidNotTake);
                if (seams.Delay is not null) await seams.Delay(Poll).ConfigureAwait(false);
            }
        }

        private static async Task<bool> PressAsync(Seams seams, SessionStatus status, string key)
        {
            try { return await seams.Press(status, key).ConfigureAwait(false); }
            catch (Exception) { return false; }
        }

        private static async Task<(Block? Block, string Why)> ReadAsync(SessionStatus status, AskRequest request, Seams seams)
        {
            string? screen;
            try { screen = await seams.Capture(status).ConfigureAwait(false); }
            catch (Exception) { screen = null; }
            if (string.IsNullOrWhiteSpace(screen)) return (null, NoCapture);

            var (block, why) = Parse(screen);
            if (block is null) return (null, why);
            return Matches(block, request) is { } mismatch ? (null, mismatch) : (block, "");
        }

        // ---- the dialog's own rows ----

        private static readonly Regex Header = new(@"^(?<server>.+?)\s+—\s+(?<title>.+?)\s*\(MCP\)$", RegexOptions.Compiled);
        private static readonly Regex FromAgent = new(@"\bfrom the .+ agent\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex Option = new(@"^(?<mark>❯\s*)?\d+\.\s*(?<label>.+)$", RegexOptions.Compiled);
        private static readonly Regex Bare = new(@"^(?:❯\s*)?(?<label>Yes|No)$", RegexOptions.Compiled);
        private static readonly Regex FieldRow = new(@"^(?<name>[A-Za-z_][\w.\-]*):\s*(?<value>.*)$", RegexOptions.Compiled);

        private static bool IsSolid(string l) => l.Trim().Length >= 8 && l.Trim().All(c => c == '─');
        private static bool IsDashed(string l) => l.Trim().Length >= 8 && l.Trim().All(c => c == '╌');

        internal static (Block? Block, string Why) Parse(string screen)
        {
            var lines = ChatTranscript.ScreenLines(screen).Select(l => l.TrimEnd()).ToList();

            var t = -1;
            for (var i = lines.Count - 1; i >= 1; i--)
                if (lines[i].Trim() == "Tool use" && IsSolid(lines[i - 1])) { t = i; break; }
            if (t < 0 || t + 2 >= lines.Count) return (null, ToolNotShown);

            var heading = lines[t + 1].Trim();
            // Nobody has captured where a teammate's MCP dialog says it is from, so every row from the
            // heading down is looked at, not only the heading.
            if (lines.Skip(t).Any(l => FromAgent.IsMatch(l))) return (null, OtherAgent);
            if (heading.Contains('…') || Header.Match(heading) is not { Success: true } h) return (null, ToolNotShown);
            if (!IsDashed(lines[t + 2])) return (null, Unreadable);

            var end = -1;
            for (var i = t + 3; i < lines.Count; i++) if (IsDashed(lines[i])) { end = i; break; }
            if (end < 0) return (null, Unreadable);

            var rows = lines.Skip(t + 3).Take(end - t - 3).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var fields = new List<Field>();
            foreach (var row in rows)
                if (FieldRow.Match(row) is { Success: true } f) fields.Add(new Field(f.Groups["name"].Value, new List<string> { f.Groups["value"].Value.Trim() }));
                else if (fields.Count > 0) ((List<string>)fields[^1].Rows).Add(row);
                else return (null, Unreadable);

            // The unnumbered layout with No first: recognised and refused, never pressed in.
            var bare = lines.Skip(end + 1).Select(l => Bare.Match(l.Trim())).Where(m => m.Success).Select(m => m.Groups["label"].Value).ToList();
            if (bare.Count >= 2 && bare[0] == "No" && bare.Contains("Yes")) return (null, UnmeasuredLayout);

            var first = -1;
            for (var i = end + 1; i < lines.Count; i++) if (Option.IsMatch(lines[i].Trim())) { first = i; break; }
            if (first < 0) return (null, Unreadable);

            var options = new List<(bool Mark, string Label)>();
            var last = first;
            for (; last < lines.Count && Option.Match(lines[last].Trim()) is { Success: true } o; last++)
                options.Add((o.Groups["mark"].Success, o.Groups["label"].Value.Trim()));
            last--;
            if (options.Count != 2 || options[0].Label != "Yes" || options[1].Label != "No") return (null, Unreadable);
            if (options.Count(o => o.Mark) > 1) return (null, Unreadable);

            // Only the footer may sit below the options: another rule or another highlighted row there means
            // this block is quoted output with a different, live dialog under it.
            if (lines.Skip(last + 1).Any(l => IsSolid(l) || l.TrimStart().StartsWith('❯'))) return (null, Unreadable);

            // The signature is the dialog's rows with the highlight marker off, so a clock or spinner
            // elsewhere on the screen can never read as "the dialog changed".
            var signature = string.Join("\n", lines.Skip(t).Take(last - t + 1).Select(l => l.Trim().TrimStart('❯', ' ')));
            return (new Block(h.Groups["server"].Value, h.Groups["title"].Value, fields, options[0].Mark, signature), "");
        }

        // null when this dialog is this request's: the server matches, the fields are exactly the payload's
        // own input, and a tool with no input has its name in the title.
        internal static string? Matches(Block block, AskRequest request)
        {
            var parts = request.Tool.Split("__", StringSplitOptions.RemoveEmptyEntries);
            var server = Alnum(request.McpServer ?? (parts.Length >= 3 && parts[0] == "mcp" ? parts[1] : ""));
            if (server.Length == 0 || Alnum(block.Server) != server) return ServerMismatch;

            if (request.ToolInput is not { ValueKind: JsonValueKind.Object } input) return InputNotShown;
            var expected = input.EnumerateObject().ToDictionary(p => p.Name, p => Drawn(p.Value), StringComparer.Ordinal);
            if (block.Fields.Count != expected.Count || block.Fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != expected.Count)
                return InputNotShown;
            foreach (var f in block.Fields)
                if (!expected.TryGetValue(f.Name, out var v) || v is null || !RowsSpell(f.Rows, v)) return InputNotShown;

            if (expected.Count == 0)
            {
                var name = Alnum(string.Join("", parts.Skip(2)));
                if (name.Length == 0 || !Alnum(block.Title).Contains(name, StringComparison.Ordinal)) return ToolNotShown;
            }

            return null;
        }

        // A string value is drawn in quotes, anything else as its JSON text. A value holding a quote, a
        // backslash or a line break (or an object or array, which carry quotes) is null: nobody has measured how
        // Claude Code draws those, so it is never matched, which is a limit worth saying in the PR.
        private static string? Drawn(JsonElement v)
        {
            var text = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
            if (text.IndexOfAny(['"', '\\', '\n', '\r']) >= 0) return null;
            return v.ValueKind == JsonValueKind.String ? "\"" + text + "\"" : text;
        }

        // The rows spell the value exactly, character for character. Whitespace may be skipped only where one
        // row joins the next, the one place a terminal's wrap really loses a space.
        internal static bool RowsSpell(IReadOnlyList<string> rows, string value)
        {
            var at = 0;
            for (var i = 0; i < rows.Count; i++)
            {
                if (i > 0) while (at < value.Length && char.IsWhiteSpace(value[at])) at++;
                if (rows[i].Length == 0 || string.CompareOrdinal(value, at, rows[i], 0, rows[i].Length) != 0) return false;
                at += rows[i].Length;
            }

            return at == value.Length;
        }
        private static string Alnum(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }
}
