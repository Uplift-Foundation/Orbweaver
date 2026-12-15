using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-560: answering Allow on an approval a hook allow cannot answer (an MCP tool marked
    // always-ask: Claude Code ignores the hook's allow and keeps its own dialog up). The only
    // way through is the dialog's own keys, so this is the one procedure the panel, the mirror
    // and the phone's pipeline all call, and it presses nothing it has not just read. Deny is
    // not here: a hook deny is honoured, so it is the ordinary verdict.
    //
    // Held under the pane's lock from the first capture to the restore:
    //  1. Capture and read the numbered dialog (`❯ 1. Yes` / `2. No`, measured on 2.1.348). Confirm
    //     it names this request's tool WHOLE (a pane that cuts the title is zoomed and read again,
    //     and refused if the zoomed read does not show it either) and shows every one of the
    //     request's input values, whole.
    //  2. Move the highlight to Yes with Up/Down, never relying on what is preselected, and never
    //     with the digit (which answers at once, before the second read).
    //  3. Capture again: the same dialog, Yes highlighted. Only then Enter.
    //  4. Report success once a successful capture no longer shows THIS request's dialog (the next
    //     call's dialog appears the moment this one is answered, so "gone" is about this one). A
    //     failed capture is not "gone"; the same dialog still up after the window is "didn't take".
    //
    // Refused with a fixed word, nothing pressed beyond what is named, and the card stays: a failed
    // capture, a dialog for another tool or other input, a cut tool name or input value (no clear
    // cut mark has been measured, so a cut value is never accepted), a dialog that could belong to
    // another open request, a dialog that changes between the two captures, and the unnumbered
    // No-first layout (seen once on a permanent delete, never captured, its keys never measured).
    //
    // **Measured** (Ines, one trial each on 2.1.348): the numbered dialog at 80x23, 55x11 and
    // 24x23. **Assumed:** how the dialog spells a tool whose title differs from its name; that is
    // only accepted when the title contains the name.
    internal static class AskKeyAnswer
    {
        internal const string NoCapture = "no-capture", Unreadable = "dialog-unreadable", ToolNotShown = "tool-not-shown",
            InputNotShown = "input-not-shown", Ambiguous = "ambiguous", DialogChanged = "dialog-changed",
            NotOnYes = "highlight-not-on-yes", ZoomUnavailable = "zoom-unavailable", PressFailed = "press-failed",
            UnmeasuredLayout = "layout-not-measured", PaneBusy = "pane-busy", DidNotTake = "did-not-take";

        internal static readonly TimeSpan Window = TimeSpan.FromSeconds(6), Poll = TimeSpan.FromMilliseconds(500);

        // Capture and Press are the pane's. Hold takes the pane's lock (null = busy). Zoom returns a lease
        // that puts the pane back, or null when it cannot zoom; no Zoom seam means none is offered.
        internal sealed record Seams(
            Func<SessionStatus, Task<string?>> Capture,
            Func<SessionStatus, string, Task<bool>> Press,
            Func<SessionStatus, Task<Func<Task>?>>? Zoom = null,
            Func<SessionStatus, Task<Func<Task>?>>? Hold = null,
            Func<TimeSpan, Task>? Delay = null);

        // Pressed: Enter went. Taken: this request's dialog was then seen gone. Pressed without Taken
        // is "didn't take": the card stays.
        internal sealed record Result(bool Pressed, bool Taken, string Why)
        {
            internal static Result Refused(string why) => new(false, false, why);
            internal static readonly Result Done = new(true, true, "");
        }

        internal sealed record Row(string Text, bool Highlighted, string Label);

        internal sealed record Reading(IReadOnlyList<string> Lines, IReadOnlyList<Row> Options)
        {
            internal int YesAt => Options.ToList().FindIndex(o => o.Label == "Yes");
            internal int HighlightedAt => Options.ToList().FindIndex(o => o.Highlighted);

            // The dialog without its highlight marker: what "the same dialog" means across two captures.
            internal string Signature => string.Join("\n", Lines.Select(l => Squash(l.TrimStart('❯', ' '))));
        }

        // ---- the entry point ----

        // others: the session's other open requests, so a dialog that could be theirs is refused.
        internal static async Task<Result> AllowAsync(
            SessionStatus status, AskRequest request, IReadOnlyList<AskRequest> others, Seams seams)
        {
            Func<Task>? unlock = null;
            if (seams.Hold is not null)
            {
                unlock = await seams.Hold(status).ConfigureAwait(false);
                if (unlock is null) return Result.Refused(PaneBusy);
            }

            Func<Task>? unzoom = null;
            try
            {
                var (reading, why) = await ReadAsync(status, request, others, seams).ConfigureAwait(false);

                // A pane that cannot show the tool whole is zoomed for the read and put back after.
                if (reading is null && why is ToolNotShown && seams.Zoom is not null)
                {
                    unzoom = await seams.Zoom(status).ConfigureAwait(false);
                    if (unzoom is null) return Result.Refused(ZoomUnavailable);
                    (reading, why) = await ReadAsync(status, request, others, seams).ConfigureAwait(false);
                }

                if (reading is null) return Result.Refused(why);

                var steps = reading.YesAt - reading.HighlightedAt;
                if (reading.HighlightedAt < 0) return Result.Refused(Unreadable);
                for (var i = 0; i < Math.Abs(steps); i++)
                    if (!await PressAsync(seams, status, steps > 0 ? "Down" : "Up").ConfigureAwait(false))
                        return Result.Refused(PressFailed);

                var (again, againWhy) = await ReadAsync(status, request, others, seams).ConfigureAwait(false);
                if (again is null) return Result.Refused(againWhy);
                if (again.Signature != reading.Signature) return Result.Refused(DialogChanged);
                if (again.HighlightedAt != again.YesAt) return Result.Refused(NotOnYes);

                if (!await PressAsync(seams, status, "Enter").ConfigureAwait(false)) return Result.Refused(PressFailed);
                return await AwaitGoneAsync(status, request, others, seams).ConfigureAwait(false);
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

        private static async Task<Result> AwaitGoneAsync(SessionStatus status, AskRequest request, IReadOnlyList<AskRequest> others, Seams seams)
        {
            for (var spent = TimeSpan.Zero; ; spent += Poll)
            {
                var (reading, why) = await ReadAsync(status, request, others, seams).ConfigureAwait(false);
                // A failed capture is not "gone"; any successful one that no longer shows this request's
                // dialog (the next call's, the prompt, anything else) is.
                if (why != NoCapture && reading is null) return Result.Done;
                if (spent >= Window) return new Result(true, false, DidNotTake);
                if (seams.Delay is not null) await seams.Delay(Poll).ConfigureAwait(false);
            }
        }

        private static async Task<bool> PressAsync(Seams seams, SessionStatus status, string key)
        {
            try { return await seams.Press(status, key).ConfigureAwait(false); }
            catch (Exception) { return false; }
        }

        private static async Task<(Reading? Reading, string Why)> ReadAsync(
            SessionStatus status, AskRequest request, IReadOnlyList<AskRequest> others, Seams seams)
        {
            string? screen;
            try { screen = await seams.Capture(status).ConfigureAwait(false); }
            catch (Exception) { screen = null; }
            if (string.IsNullOrWhiteSpace(screen)) return (null, NoCapture);

            var lines = ScreenRows(screen);
            if (IsUnnumberedNoFirst(lines)) return (null, UnmeasuredLayout);
            var reading = Read(lines);
            if (reading is null) return (null, Unreadable);

            if (!ShowsToolWhole(reading.Lines, request.Tool)) return (null, ToolNotShown);

            var text = Squash(string.Join("", reading.Lines));

            if (!ShowsInput(text, request)) return (null, InputNotShown);

            // Another open request of the same tool whose input is on screen too: this dialog could be
            // theirs, and a Yes on the wrong one cannot be undone. Both are refused.
            if (others.Any(o => o.Id != request.Id && o.Tool == request.Tool && ShowsInput(text, o))) return (null, Ambiguous);

            return (reading, "");
        }

        // ---- reading the dialog ----

        private static readonly Regex Numbered = new(@"^(?<mark>❯\s*)?\d+\.\s*(?<label>Yes|No)\b.*$", RegexOptions.Compiled);
        private static readonly Regex Bare = new(@"^(?<mark>❯\s*)?(?<label>Yes|No)$", RegexOptions.Compiled);

        private static List<string> ScreenRows(string screen) =>
            ChatTranscript.ScreenLines(screen)
                .Select(l => l.Trim().Trim('│', '┃', '|', '║').Trim())
                .Where(l => l.Length > 0 && !l.All(c => c is '─' or '╌' or '━' or '-' or '┄'))
                .ToList();

        // `No` listed first with no numbers: the layout nobody has captured.
        private static bool IsUnnumberedNoFirst(List<string> lines)
        {
            var bare = lines.Select(l => Bare.Match(l)).Where(m => m.Success).Select(m => m.Groups["label"].Value).ToList();
            return bare.Count >= 2 && bare[0] == "No" && bare.Contains("Yes");
        }

        internal static Reading? Read(string screen) => Read(ScreenRows(screen));

        private static Reading? Read(List<string> lines)
        {
            var options = new List<Row>();
            foreach (var line in lines)
                if (Numbered.Match(line) is { Success: true } m)
                    options.Add(new Row(line, m.Groups["mark"].Success, m.Groups["label"].Value));

            // Exactly one Yes and one No, and at most one highlighted.
            if (options.Count(o => o.Label == "Yes") != 1 || options.Count(o => o.Label == "No") != 1) return null;
            if (options.Count(o => o.Highlighted) > 1) return null;
            return new Reading(lines, options);
        }

        // Case, whitespace and quote marks do not count: a terminal wraps a long value across rows, and
        // shows a string value quoted where the payload carries it bare.
        private static string Squash(string s) =>
            new string(s.Where(c => !char.IsWhiteSpace(c) && c != '"').ToArray()).ToLowerInvariant();

        private static string Alnum(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        private static readonly Regex Header = new(@"^(?<server>.+?)\s+—\s+(?<title>.+?)\s*\(MCP\)\s*$", RegexOptions.Compiled);

        // The dialog's header line, `<server> — <tool title> (MCP)`, must be on screen with nothing cut
        // (no ellipsis), name this request's server, and carry the tool's name in its title.
        internal static bool ShowsToolWhole(IReadOnlyList<string> lines, string tool)
        {
            var parts = tool.Split("__", StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || parts[0] != "mcp") return false;
            var server = Alnum(parts[1]);
            var name = Alnum(string.Join("", parts.Skip(2)));
            if (server.Length == 0 || name.Length == 0) return false;

            return lines.Any(l => Header.Match(l) is { Success: true } m
                && !l.Contains('…')
                && Alnum(m.Groups["server"].Value) == server
                && Alnum(m.Groups["title"].Value).Contains(name, StringComparison.Ordinal));
        }

        // Every input line of the request (`name: value`) is on the screen whole. The first line of a
        // preview is the tool's name, which the header already covers. A value the payload itself cut
        // (its preview says so) or one the screen would have to cut is never matched, so never pressed.
        internal static bool ShowsInput(string squashedText, AskRequest request)
        {
            foreach (var line in request.Preview.Skip(1))
            {
                if (line.TrimEnd().EndsWith('…') || line.Contains("… (cut,", StringComparison.Ordinal)) return false;
                var squashed = Squash(line);
                if (squashed.Length > 0 && !squashedText.Contains(squashed, StringComparison.Ordinal)) return false;
            }

            return true;
        }
    }
}
