using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-560: answering Allow on an approval a hook allow cannot answer (an MCP tool marked
    // always-ask: Claude Code ignores the hook's allow and keeps its own dialog up). The only
    // way through is the dialog's own keys, so this is the one procedure the panel, the mirror
    // and the phone's pipeline all call, and it presses nothing it has not just read.
    //
    //  1. Capture, and read the dialog in either layout: `❯ 1. Yes` / `2. No`, or the
    //     unnumbered `❯ No` / `Yes`. Confirm it names this request's tool and shows this
    //     request's input values. A pane too small to show the tool whole is zoomed (the
    //     Zoom seam) and read again; one that still does not show it is refused.
    //  2. Find `Yes` wherever it is and move the highlight to it one key at a time, never
    //     assuming what is preselected.
    //  3. Capture again. It must be the same dialog (every row but the highlight marker
    //     unchanged) with `Yes` highlighted. Only then Enter.
    //
    // Anything else refuses with a fixed word and the card stays: a failed capture, a value
    // cut off on screen (unless this is the session's only open request and the dialog itself
    // marks the cut), a dialog that could belong to another open request (two calls to the
    // same tool in one turn is real, and a Yes on the wrong one cannot be undone), a dialog
    // that changed between the two captures. The request stays open after Enter; the store
    // withdraws it when the dialog is gone or the tool's result appears.
    //
    // **The dialog's text is not yet measured.** How Claude Code names an MCP tool, how it
    // wraps and marks a cut value, are read from the plan, not from captures; NamesTool and
    // ShowsInput are the two places that change when Ines's captures arrive.
    internal static class AskKeyAnswer
    {
        internal const string NoCapture = "no-capture", Unreadable = "dialog-unreadable", ToolNotShown = "tool-not-shown",
            InputNotShown = "input-not-shown", Ambiguous = "ambiguous", DialogChanged = "dialog-changed",
            NotOnYes = "highlight-not-on-yes", ZoomUnavailable = "zoom-unavailable", PressFailed = "press-failed";

        // Capture and Press are the pane's. Zoom returns a lease that puts the pane back, or null when
        // it cannot zoom; null Zoom means the caller has no zoom to offer.
        internal sealed record Seams(
            Func<SessionStatus, Task<string?>> Capture,
            Func<SessionStatus, string, Task<bool>> Press,
            Func<SessionStatus, Task<Func<Task>?>>? Zoom = null);

        internal sealed record Result(bool Pressed, string Why)
        {
            internal static Result Refused(string why) => new(false, why);
            internal static readonly Result Done = new(true, "");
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
            Func<Task>? release = null;
            try
            {
                var (reading, why) = await ReadAsync(status, request, others, seams).ConfigureAwait(false);

                // A pane that cannot show the tool whole is zoomed for the read and put back after the press.
                if (reading is null && why is ToolNotShown or Unreadable && seams.Zoom is not null)
                {
                    release = await seams.Zoom(status).ConfigureAwait(false);
                    if (release is null) return Result.Refused(ZoomUnavailable);
                    (reading, why) = await ReadAsync(status, request, others, seams).ConfigureAwait(false);
                }

                if (reading is null) return Result.Refused(why);
                if (reading.YesAt < 0 || reading.HighlightedAt < 0) return Result.Refused(Unreadable);

                var steps = reading.YesAt - reading.HighlightedAt;
                for (var i = 0; i < Math.Abs(steps); i++)
                    if (!await PressAsync(seams, status, steps > 0 ? "Down" : "Up").ConfigureAwait(false))
                        return Result.Refused(PressFailed);

                var (again, againWhy) = await ReadAsync(status, request, others, seams).ConfigureAwait(false);
                if (again is null) return Result.Refused(againWhy);
                if (again.Signature != reading.Signature) return Result.Refused(DialogChanged);
                if (again.HighlightedAt != again.YesAt) return Result.Refused(NotOnYes);

                return await PressAsync(seams, status, "Enter").ConfigureAwait(false) ? Result.Done : Result.Refused(PressFailed);
            }
            finally
            {
                if (release is not null)
                {
                    try { await release().ConfigureAwait(false); }
                    catch (Exception) { /* the lease also expires on its own */ }
                }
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

            var reading = Read(screen);
            if (reading is null) return (null, Unreadable);

            var text = Squash(string.Join("", reading.Lines));
            if (!NamesTool(text, request.Tool)) return (null, ToolNotShown);

            // Another open request of the same tool that this dialog could equally be: refuse both.
            var sameTool = others.Where(o => o.Id != request.Id && o.Tool == request.Tool).ToList();
            if (sameTool.Any(o => ShowsInput(text, o, soleRequest: false) == InputShown.Whole)) return (null, Ambiguous);

            return ShowsInput(text, request, soleRequest: others.All(o => o.Id == request.Id) && sameTool.Count == 0) switch
            {
                InputShown.Whole or InputShown.CutAndMarked => (reading, ""),
                _ => (null, InputNotShown),
            };
        }

        // ---- reading the dialog ----

        private static readonly Regex OptionRow = new(@"^(?<mark>❯\s*)?(?:\d+\.\s*)?(?<label>(?:Yes|No)(?:,.*)?)$", RegexOptions.Compiled);

        internal static Reading? Read(string screen)
        {
            var lines = ChatTranscript.ScreenLines(screen)
                .Select(l => l.Trim().Trim('│', '┃', '|', '║').Trim())
                .Where(l => l.Length > 0 && !ChatTranscript.IsHorizontalRule(l))
                .ToList();

            var options = new List<Row>();
            foreach (var line in lines)
                if (OptionRow.Match(line) is { Success: true } m)
                {
                    options.Add(new Row(line, m.Groups["mark"].Success, m.Groups["label"].Value));
                }

            // One Yes and at least one No: anything else is not a dialog this procedure may press in.
            if (options.Count(o => o.Label == "Yes") != 1 || !options.Any(o => o.Label.StartsWith("No"))) return null;
            if (options.Count(o => o.Highlighted) > 1) return null;
            return new Reading(lines, options);
        }

        // Case and whitespace do not count: a terminal wraps a long value across rows.
        private static string Squash(string s) => new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

        // The dialog names the tool: its own name, after the `mcp__<server>__` prefix. How Claude Code spells the
        // server beside it is unmeasured, so only the name is required here. **Assumed.**
        internal static bool NamesTool(string squashedText, string tool)
        {
            var name = tool.Contains("__") ? tool[(tool.LastIndexOf("__", StringComparison.Ordinal) + 2)..] : tool;
            return name.Length > 0 && squashedText.Contains(Squash(name), StringComparison.Ordinal);
        }

        internal enum InputShown { None, Whole, CutAndMarked }

        // Every input line the request carries (its preview) must be on the screen. A value the screen
        // cut is accepted only when this is the session's only open request and the dialog marks the cut
        // with an ellipsis straight after what it did show, and what it showed is the start of the value.
        // A request with no input to show is Whole (nothing to compare). **The cut marker is assumed.**
        internal static InputShown ShowsInput(string squashedText, AskRequest request, bool soleRequest)
        {
            var cut = false;
            foreach (var line in request.Preview.Select(Squash).Where(l => l.Length > 0))
            {
                if (squashedText.Contains(line, StringComparison.Ordinal)) continue;
                if (soleRequest && ShowsStartOfThenEllipsis(squashedText, line)) { cut = true; continue; }
                return InputShown.None;
            }

            return cut ? InputShown.CutAndMarked : InputShown.Whole;
        }

        private const int MinVisibleBeforeCut = 8;

        private static bool ShowsStartOfThenEllipsis(string text, string value)
        {
            for (var at = text.IndexOf('…'); at >= 0; at = text.IndexOf('…', at + 1))
                for (var k = Math.Min(at, value.Length - 1); k >= MinVisibleBeforeCut; k--)
                    if (value.StartsWith(text[(at - k)..at], StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
