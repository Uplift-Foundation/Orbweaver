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
    //
    // CB-568: the same procedure answers a teammate's approval, whose dialog is drawn in the lead's pane
    // (TeammateDialog reads it; docs/cb-568-plan.md sections 3 and 3T). What differs, because no hook carries a
    // No there and because more than one request can be open at once:
    //  - No is answered too, by one digit: the number of the dialog's own "No". It needs no highlight, and
    //    moving the highlight first would leave an Enter that says Yes to whatever dialog came up next.
    //  - Other requests may be open, as long as none of them would also pass for the dialog on screen.
    //  - A dialog whose name cannot be read, or whose top is cut off, counts only after the zoom, and a cut one
    //    only while nothing else at all could be asking in that pane.
    //  - The store confirms, right before the key, that this very tool call is still unanswered.
    //  - The next dialog is up within 0.05 s of an answer, in the same place (measured). So the key is sent
    //    once and never again, "gone" means this request's dialog and not any dialog, and where the terminal
    //    can say what screen the key landed on, that screen is checked as well.
    internal static class AskKeyAnswer
    {
        internal const string NoCapture = "no-capture", Unreadable = "dialog-unreadable", ToolNotShown = "tool-not-shown",
            InputNotShown = "input-not-shown", NotOnlyRequest = "not-the-only-request", DialogChanged = "dialog-changed",
            NotOnYes = "highlight-not-on-yes", ZoomUnavailable = "zoom-unavailable", PressFailed = "press-failed",
            UnmeasuredLayout = "layout-not-measured", PaneBusy = "pane-busy", DidNotTake = "did-not-take",
            OtherAgent = "another-agents-dialog", ServerMismatch = "server-mismatch", Closed = "request-closed", KeyUnwired = "key-unwired",
            NotFirst = "another-request-is-first", OptionsDiffer = "options-not-plain", LandedElsewhere = "landed-on-another-screen",
            NotMeasured = "dialog-not-measured", TooTall = "too-tall-to-check", OtherDialog = "another-dialog-may-be-open",
            LeadBusy = "lead-may-be-asking", NotConfirmed = "not-confirmed-unanswered", NoKeyForIt = "no-key-for-this-answer",
            HasStopped = "teammate-has-stopped";

        internal static readonly TimeSpan Window = TimeSpan.FromSeconds(6), Poll = TimeSpan.FromMilliseconds(500), Redraw = TimeSpan.FromSeconds(2);

        // Hold takes the pane's lock (the typing gate's own) and is required: it returns the release, or
        // null when the pane is busy. Zoom returns a lease that puts the pane back, or null when it cannot.
        internal sealed record Seams(
            Func<SessionStatus, Task<string?>> Capture,
            Func<SessionStatus, string, Task<bool>> Press,
            Func<SessionStatus, Task<Func<Task>?>> Hold,
            Func<SessionStatus, Task<Func<Task>?>>? Zoom = null,
            Func<TimeSpan, Task>? Delay = null)
        {
            // One last look and the key with nothing of ours in between, handing back the screen the key landed
            // on (TerminalFocuser.CaptureAndPress). Used instead of Press when it is there.
            internal Func<SessionStatus, string, Func<string?, bool>, Task<(bool Pressed, string? Landed)>>? PressOn { get; init; }
        }

        // Pressed: Enter went. Taken: this request's dialog was then seen gone. Pressed without Taken is
        // "did not take": the card stays.
        internal sealed record Result(bool Pressed, bool Taken, string Why)
        {
            internal static Result Refused(string why) => new(false, false, why);
            internal static readonly Result Done = new(true, true, "");
        }

        // What to tell the person when the answer was not taken: the card stays, and the terminal is where to answer.
        // `teammate` is whose request it was, for the one sentence that names it. The code alone goes to the log.
        internal static string Explain(string why, string? teammate = null) => why switch
        {
            HasStopped => (teammate ?? "The teammate") + " has stopped, so this can't run. Choose No to clear it.",
            UnmeasuredLayout => "This approval opens on No on purpose, so it can only be answered at the terminal.",
            DidNotTake => "The terminal did not take the answer. Check it there.",
            NotFirst => "Another teammate's approval is in front of this one at the terminal. Answer that one first.",
            LandedElsewhere => "The terminal's screen changed just as the key went in, so it may have answered something else. Check it there.",
            TooTall => "This approval is too tall to check from here. Answer it at the terminal.",
            NotConfirmed => "This may have been answered already, so nothing was pressed. Check the terminal.",
            _ => "This could not be answered safely from here (" + why + "). Answer it at the terminal.",
        };

        internal static Task<Result> AllowAndWithdrawAsync(SessionStatus? status, AskRequest request, IAskRequests store, Seams? seams) =>
            AnswerAndWithdrawAsync(status, request, OptionKinds.Approve, store, seams);

        // The one path for the panel, a peer and the phone: an answer only the dialog's own key can give, built
        // on the panel's. kind is the classifier's: Approve, or Deny where no hook is waiting for one: a
        // teammate's (KeyOnly, CB-568) or a background subagent's whose helper has gone (Detached, CB-566).
        // No status or no key seam refuses (never a fallback to the real keys, so a test that forgot a seam can
        // not press one), an exception from the procedure is a refusal, and a taken answer ends the request with
        // Withdraw, whose own failure does not undo it.
        internal static async Task<Result> AnswerAndWithdrawAsync(SessionStatus? status, AskRequest request, string? kind, IAskRequests store, Seams? seams)
        {
            if (kind != OptionKinds.Approve && !(kind == OptionKinds.Deny && (request.KeyOnly || request.Detached))) return Result.Refused(NoKeyForIt);
            // A stopped teammate's Yes is refused in its own words whatever else is missing: nothing needs the pane.
            if (request.KeyOnly && kind == OptionKinds.Approve && store.TeammateStopped(request.Id)) return Result.Refused(HasStopped);
            if (status is null) return Result.Refused(NoCapture);
            if (seams is null) return Result.Refused(KeyUnwired);

            Result result;
            try
            {
                result = await (request.KeyOnly ? AnswerTeammateAsync(status, request, kind == OptionKinds.Approve, store, seams)
                    : AnswerHookDialogAsync(status, request, store, seams, kind == OptionKinds.Approve)).ConfigureAwait(false);
            }
            catch (Exception) { return Result.Refused(PressFailed); }

            if (!result.Taken) return result;
            try { store.Withdraw(request.Id); }
            catch (Exception) { /* the dialog is gone; the store's own scan drops the request */ }
            return result;
        }

        // What option `key` answers, by the classifier and never by a label's text. Null for a key it does not have.
        internal static string? KindOf(AskRequest request, string? key) =>
            key is null ? null : AnswerGate.ClassifiedOptions(request).FirstOrDefault(o => o.Key == key)?.Kind;

        internal static bool IsAllow(AskRequest request, string? key) => KindOf(request, key) == OptionKinds.Approve;

        internal sealed record Field(string Name, IReadOnlyList<string> Rows);

        internal sealed record Block(string Server, string Title, IReadOnlyList<Field> Fields, bool YesHighlighted, string Signature);

        // What a reader found: this request's dialog, whole. NoKey is what answers No. Signature is everything
        // that has to stay the same between two looks.
        internal sealed record Shown(bool YesHighlighted, string NoKey, string Signature, string Screen)
        {
            // Read in full, name and all. One that is not counts only when the pane is as large as it gets.
            internal bool Sure { get; init; } = true;

            // Matched on its end only, so nothing on the screen says whose it is.
            internal bool Alone { get; init; }
        }

        internal static Task<Result> AllowAsync(SessionStatus status, AskRequest request, IAskRequests store, Seams seams) =>
            AnswerHookDialogAsync(status, request, store, seams, yes: true);

        // An always-ask approval's dialog. CB-566: on a background subagent's card No is a key press too, the
        // dialog's own No row by its digit, "2" (what a person pressing No at the terminal does), after the same
        // checks. The dialog must be this request's whatever the answer; only Yes needs the highlight on Yes.
        private static Task<Result> AnswerHookDialogAsync(SessionStatus status, AskRequest request, IAskRequests store, Seams seams, bool yes) =>
            AnswerAsync(status, yes, seams, screen =>
            {
                var (block, why) = Parse(screen);
                if (block is null) return (null, why);
                return Matches(block, request) is { } mismatch ? (null, mismatch) : (new Shown(block.YesHighlighted, "2", block.Signature, screen), "");
            }, _ => OnlyRequestProblem(store, request), _ => true, () => null);

        // Yes or No to one teammate's approval, in its lead's pane.
        private static Task<Result> AnswerTeammateAsync(SessionStatus lead, AskRequest request, bool yes, IAskRequests store, Seams seams)
        {
            // Said before the pane is touched, whatever its dialog looks like, and asked again before the key.
            if (yes && store.TeammateStopped(request.Id)) return Task.FromResult(Result.Refused(HasStopped));
            if (TeammateAsk.Of(request) is not { } ask) return Task.FromResult(Result.Refused(NotMeasured));
            IReadOnlyList<AskRequest> open = [];

            (Shown?, string) Read(string screen)
            {
                var (shown, why) = TeammateDialog.Read(screen, ask, lead.Cwd);
                return (shown, why);
            }

            bool StillOpen()
            {
                store.Refresh();
                open = store.AllOpenFor(request.SessionId);
                return open.Any(o => o.Id == request.Id);
            }

            string? Problem(Shown shown)
            {
                if (!StillOpen()) return Closed;
                var others = open.Where(o => o.Id != request.Id).ToList();
                // A request that was let go, an always-ask one of the lead's own, or a background subagent's whose
                // helper has gone (Detached, CB-566), has a dialog in this pane too, in an order nobody knows. One the
                // hook holds has none: it keeps its own way of being answered.
                if (store.JustLetGo(request.SessionId) || others.Any(o => (o.TerminalOnly || o.Detached) && !o.KeyOnly)) return OtherDialog;
                if (shown.Alone && others.Count > 0) return NotOnlyRequest;
                // Exactly one open request may pass for what is on the screen. One that cannot be compared might.
                if (others.Any(o => o.KeyOnly && (TeammateAsk.Of(o) is not { } other || TeammateDialog.Read(shown.Screen, other, lead.Cwd).Shown is not null)))
                    return NotOnlyRequest;
                if (shown.Alone && !store.LeadHasNoOpenCall(request.Id)) return LeadBusy;
                if (yes && store.TeammateStopped(request.Id)) return HasStopped;
                return store.StillAsked(request.Id) ? null : NotConfirmed;
            }

            // What the store has heard since the key went in. Its word that this request is over is better than any
            // look at the screen, and another teammate's ending while this one stays is the key having answered that.
            // Not one the hook holds: it has no dialog a key could land on, and ends in its own way.
            Result? Heard()
            {
                var before = open;
                try { if (!StillOpen()) return Result.Done; }
                catch (Exception) { return null; }
                var ended = before.Any(b => b.KeyOnly && open.All(o => o.Id != b.Id));
                if (!ended) open = before;
                return ended ? new Result(true, false, LandedElsewhere) : null;
            }

            // A dialog that cannot be read whole may still be this one, so only a screen with no dialog, another
            // request's, or other input counts as gone.
            return AnswerAsync(lead, yes, seams, Read, Problem, why => why is ToolNotShown or OtherAgent or NotFirst or InputNotShown, Heard);
        }

        private static async Task<Result> AnswerAsync(SessionStatus status, bool yes, Seams seams,
            Func<string, (Shown? Shown, string Why)> read, Func<Shown, string?> problem, Func<string, bool> gone, Func<Result?> heard)
        {
            var unlock = await seams.Hold(status).ConfigureAwait(false);
            if (unlock is null) return Result.Refused(PaneBusy);

            Func<Task>? unzoom = null;
            try
            {
                var (block, why) = await ReadAsync(status, read, seams).ConfigureAwait(false);

                // A pane that cannot show this dialog whole is zoomed for the read and put back after. The
                // session redraws a moment after the zoom, so the first look may still be the old size.
                // A dialog read only in part is zoomed for as well, and taken as it is once it has been drawn
                // anew or the time for that is up.
                var small = block;
                if (block is { Sure: false } && seams.Zoom is null) return Result.Refused(ZoomUnavailable);
                if (seams.Zoom is not null && (block is null ? CouldBeSize(why) : !block.Sure))
                {
                    unzoom = await seams.Zoom(status).ConfigureAwait(false);
                    if (unzoom is null) return Result.Refused(ZoomUnavailable);
                    for (var spent = TimeSpan.Zero; ; spent += Poll)
                    {
                        (block, why) = await ReadAsync(status, read, seams).ConfigureAwait(false);
                        if (block is null ? !CouldBeSize(why) : block.Sure || (small is not null && small.Signature != block.Signature)) break;
                        if (spent >= Redraw) break;
                        if (seams.Delay is not null) await seams.Delay(Poll).ConfigureAwait(false);
                    }
                }

                if (block is null) return Result.Refused(why);
                if (problem(block) is { } first) return Result.Refused(first);
                if (yes && !block.YesHighlighted) return Result.Refused(NotOnYes);

                var (again, againWhy) = await ReadAsync(status, read, seams).ConfigureAwait(false);
                if (again is null) return Result.Refused(againWhy);
                if (again.Signature != block.Signature) return Result.Refused(DialogChanged);
                if (yes && !again.YesHighlighted) return Result.Refused(NotOnYes);

                // The last look before the key: the store re-reads, and this must still be the one request.
                if (problem(again) is { } last) return Result.Refused(last);

                bool Same(string? look) => look is not null && read(look).Shown is { } s && s.Signature == block.Signature && (!yes || s.YesHighlighted);
                if (await PressAsync(seams, status, yes ? "Enter" : block.NoKey, Same).ConfigureAwait(false) is { } failed) return failed;
                return await AwaitGoneAsync(status, read, gone, heard, seams).ConfigureAwait(false);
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

        private static bool CouldBeSize(string why) => why is ToolNotShown or Unreadable or InputNotShown or TooTall;

        private static string? OnlyRequestProblem(IAskRequests store, AskRequest request)
        {
            IReadOnlyList<AskRequest> open;
            try { store.Refresh(); open = store.AllOpenFor(request.SessionId); }
            catch (Exception) { return Closed; }
            if (open.All(o => o.Id != request.Id)) return Closed;
            return open.Count == 1 ? null : NotOnlyRequest;
        }

        private static async Task<Result> AwaitGoneAsync(SessionStatus status, Func<string, (Shown? Shown, string Why)> read, Func<string, bool> gone, Func<Result?> heard, Seams seams)
        {
            var goneInARow = 0;
            for (var spent = TimeSpan.Zero; ; spent += Poll)
            {
                var (block, why) = await ReadAsync(status, read, seams).ConfigureAwait(false);
                // A failed capture is not "gone", and one successful capture without this dialog could be a
                // half-drawn frame: two in a row, neither showing it (the next call's dialog, the prompt,
                // anything else), is.
                goneInARow = block is null && why != NoCapture && gone(why) ? goneInARow + 1 : 0;
                if (heard() is { } over) return over;
                if (goneInARow >= 2) return Result.Done;
                if (spent >= Window) return new Result(true, false, DidNotTake);
                if (seams.Delay is not null) await seams.Delay(Poll).ConfigureAwait(false);
            }
        }

        // null when the key went in on this request's dialog, as far as the terminal can say.
        private static async Task<Result?> PressAsync(Seams seams, SessionStatus status, string key, Func<string?, bool> same)
        {
            try
            {
                if (seams.PressOn is null) return await seams.Press(status, key).ConfigureAwait(false) ? null : Result.Refused(PressFailed);
                var (pressed, landed) = await seams.PressOn(status, key, same).ConfigureAwait(false);
                if (!pressed) return Result.Refused(landed is null || same(landed) ? PressFailed : DialogChanged);
                return landed is null || same(landed) ? null : new Result(true, false, LandedElsewhere);
            }
            catch (Exception) { return Result.Refused(PressFailed); }
        }

        private static async Task<(Shown? Shown, string Why)> ReadAsync(SessionStatus status, Func<string, (Shown? Shown, string Why)> read, Seams seams)
        {
            string? screen;
            try { screen = await seams.Capture(status).ConfigureAwait(false); }
            catch (Exception) { screen = null; }
            return string.IsNullOrWhiteSpace(screen) ? (null, NoCapture) : read(screen);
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

            if (Fields(lines.Skip(t + 3).Take(end - t - 3)) is not { } fields) return (null, Unreadable);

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

        // `name: value` rows, a value going on over the rows under it; null when the first row is not one.
        internal static IReadOnlyList<Field>? Fields(IEnumerable<string> rows)
        {
            var fields = new List<Field>();
            foreach (var row in rows.Select(l => l.Trim()).Where(l => l.Length > 0))
                if (FieldRow.Match(row) is { Success: true } f) fields.Add(new Field(f.Groups["name"].Value, new List<string> { f.Groups["value"].Value.Trim() }));
                else if (fields.Count > 0) ((List<string>)fields[^1].Rows).Add(row);
                else return null;
            return fields;
        }

        // The fields on screen are exactly the input's own: the same names, each value whole.
        internal static bool FieldsAre(IReadOnlyList<Field> fields, JsonElement input)
        {
            var expected = input.EnumerateObject().ToDictionary(p => p.Name, p => Drawn(p.Value), StringComparer.Ordinal);
            return fields.Count == expected.Count && fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() == expected.Count
                && fields.All(f => expected.TryGetValue(f.Name, out var v) && v is not null && RowsSpell(f.Rows, v));
        }

        // null when this dialog is this request's: the server matches, the fields are exactly the payload's
        // own input, and a tool with no input has its name in the title.
        internal static string? Matches(Block block, AskRequest request)
        {
            var parts = request.Tool.Split("__", StringSplitOptions.RemoveEmptyEntries);
            var server = Alnum(request.McpServer ?? (parts.Length >= 3 && parts[0] == "mcp" ? parts[1] : ""));
            if (server.Length == 0 || Alnum(block.Server) != server) return ServerMismatch;

            if (request.ToolInput is not { ValueKind: JsonValueKind.Object } input) return InputNotShown;
            if (!FieldsAre(block.Fields, input)) return InputNotShown;

            if (block.Fields.Count == 0)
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
