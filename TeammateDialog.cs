using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orbweaver
{
    // CB-568: one teammate's open approval, as far as finding its dialog needs to know. Agent is the name
    // in the dialog's heading, Input the request's whole input.
    internal sealed record TeammateAsk(string Id, string Agent, string Tool, JsonElement Input)
    {
        // Null for a request that names no teammate or holds no input: nothing on screen could be matched to it.
        internal static TeammateAsk? Of(AskRequest r) =>
            r is { Teammate: { Length: > 0 } name, ToolInput: { ValueKind: JsonValueKind.Object } input } ? new(r.Id, name, r.Tool, input) : null;
    }

    // CB-568: reads the approval dialog Claude Code draws in the LEAD's pane for a teammate in its own
    // tmux pane, and says whether it is the one for a given request. Pure: a screen in, an answer out.
    // AskKeyAnswer owns the keys, and docs/cb-568-plan.md sections 3 and 3T are the rules.
    //
    // Everything here is from real captures of Claude Code 2.1.348 (tests/UnitTests/Fixtures/
    // teammate-dialog, whose README lists them). What was measured and shapes the rules:
    //  - The dialog's rules start in column 0 and everything inside it starts with a space, so a command
    //    that holds a drawn-looking rule can never be taken for the dialog's own. One that holds a
    //    drawn-looking option can, so the options are the last ones on the screen, with the footer under them.
    //  - A dialog taller than the pane loses its top, never its options, and says so (`↑ 66 more lines`). The
    //    number is not checked: it counts drawn rows, heading included, and the plan says why that is not worth it.
    //  - A command is wrapped without losing a character: a row breaks before a space, which then leads
    //    the next row, or inside a word that is wider than the row. Nothing marks a wrap, so a row break
    //    is accepted only where this command really would have wrapped at this width. A break anywhere
    //    else is a line break the request does not have: `echo ok # rm x` is one command and the same
    //    text on two rows is two.
    //  - What is left is a line break at exactly the column a wrap would use, which draws the same as
    //    the wrap. The screen cannot tell those apart, and one teammate can have two requests open at once
    //    (two read-only commands, two fetches), so the caller also asks the store about every other open one.
    //  - "1 of 2" beside the heading grows while the dialog is up, so it is left out of the signature.
    internal static class TeammateDialog
    {
        internal sealed record Reading(AskKeyAnswer.Shown? Shown, string Why);

        // A cut dialog shows only its end. Fewer rows than this that hold a letter or a digit are too easily
        // another's: many files end in the same brackets and blank lines.
        internal const int LeastRows = 4;

        private static bool Says(string text) => text.Any(char.IsLetterOrDigit);

        private static readonly Regex Heading = new(@"^ (?<what>\S.*?) · from the (?<agent>.+) agent(?:\s+\d+ of \d+)?$", RegexOptions.Compiled);
        private static readonly Regex SplitHeading = new(@"^ (?<what>\S+(?: \S+)*)\s+(?<from>· from\b.*)$", RegexOptions.Compiled);
        private static readonly Regex Option = new(@"^ (?<mark>[❯ ]) (?<n>\d)\. (?<label>.+)$", RegexOptions.Compiled);
        private static readonly Regex CutRow = new(@"^ ↑ (?<n>\d+) more\b", RegexOptions.Compiled);
        private static readonly Regex DiffRow = new(@"^(?<gutter> +\d+ )(?<sign>[ +-])(?<text>.*)$", RegexOptions.Compiled);
        private static readonly string[] Footers = ["tab to amend · esc to cancel", "enter to confirm · esc to cancel"];
        // What is left of the footer while the highlight is on an option between Yes and No.
        private const string ShortFooter = "esc to cancel";
        private const string NoToFetch = "No, and tell Claude what to do differently";

        private static Reading No(string why) => new(null, why);

        internal static Reading Read(string screen, TeammateAsk ask, string cwd)
        {
            var lines = ChatTranscript.ScreenLines(screen).Select(l => l.TrimEnd()).ToList();

            var top = lines.FindLastIndex(l => IsRule(l, '─'));
            var one = lines.FindLastIndex(l => Option.Match(l).Groups["n"].Value == "1");
            if (one <= top) return No(lines.Skip(top + 1).Any(l => Option.IsMatch(l)) ? AskKeyAnswer.Unreadable : AskKeyAnswer.ToolNotShown);

            var (options, after, why) = Options(lines, one, ask.Tool);
            if (options is null) return No(why);

            // Under the options: how much is cut off, when something is, and the footer.
            var under = lines.Skip(after).Where(l => l.Length > 0).ToList();
            var hidden = under.Count > 0 && CutRow.Match(under[0]) is { Success: true } c ? int.Parse(c.Groups["n"].Value, CultureInfo.InvariantCulture) : 0;
            var footer = string.Join(" ", under.Skip(hidden > 0 ? 1 : 0).Select(l => l.Trim()));
            var whole = Footers.Any(f => footer.StartsWith(f, StringComparison.Ordinal)) || (footer == ShortFooter && options.Skip(1).SkipLast(1).Any(o => o.Mark));
            if (!whole || under.Skip(1).Any(l => CutRow.IsMatch(l) || Option.IsMatch(l) || IsRule(l, '╌'))) return No(AskKeyAnswer.Unreadable);
            // The top is on screen or it is said to be cut off. Neither is a screen half drawn.
            if (top >= 0 == hidden > 0) return No(AskKeyAnswer.Unreadable);

            var close = lines.FindLastIndex(one, one - top, l => IsRule(l, '╌'));
            var question = lines.FindLastIndex(one, one - top, l => l.StartsWith(" Do you want to", StringComparison.Ordinal));
            if (question < close || question < 0 || (close < 0 && top < 0)) return No(AskKeyAnswer.Unreadable);
            // Only an MCP dialog has anything between the two: what the tool says about itself.
            if (close >= 0 && !ask.Tool.StartsWith("mcp__", StringComparison.Ordinal) && lines.Skip(close + 1).Take(question - close - 1).Any(l => l.Length > 0))
                return No(AskKeyAnswer.Unreadable);
            var open = close < 1 ? -1 : lines.FindLastIndex(close - 1, close - 1 - top, l => IsRule(l, '╌'));
            if (top >= 0 && close >= 0 && open < 0) return No(AskKeyAnswer.Unreadable);

            // Whose it is. Only where the name can be read in one piece does it count as read.
            var body = new Body(lines.Take(close >= 0 ? close : question).ToList(), open, lines[close >= 0 ? close : top].Length, cwd, hidden > 0);
            string? what = null;
            if (top >= 0)
            {
                if (Heading.Match(lines[top + 1]) is { Success: true } h)
                {
                    if (h.Groups["agent"].Value != ask.Agent) return No(AskKeyAnswer.NotFirst);
                    what = h.Groups["what"].Value;
                    body = body with { Named = true, Above = lines.Skip(top + 2).Take((open >= 0 ? open : question) - top - 2).ToList() };
                }
                else
                {
                    // A narrow pane draws the heading as two columns side by side. A dialog that names nobody is the lead's own.
                    if (SplitHeading.Match(lines[top + 1]) is not { Success: true } s) return No(AskKeyAnswer.OtherAgent);
                    if (SplitName(lines, top + 1, s.Groups["from"].Index) is { } other && other != ask.Agent) return No(AskKeyAnswer.NotFirst);
                    what = s.Groups["what"].Value;
                    body = body with { Above = lines.Skip(top + 2).Take((open >= 0 ? open : question) - top - 2).ToList() };
                }
            }
            else if (open >= 0) body = body with { Above = lines.Take(open).ToList() };

            var asks = Asks(ask);
            if (asks.Count == 0) return No(AskKeyAnswer.NotMeasured);
            var asked = lines.Skip(question).Take(one - question).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var shape = asks.FirstOrDefault(a => AskKeyAnswer.RowsSpell(asked, a.Question));
            var same = shape is not null && (what is null || (body.Named ? what == shape.Heading : shape.Heading.StartsWith(what, StringComparison.Ordinal)))
                ? shape.Shown(body) : false;
            if (!same) return No(hidden > 0 ? AskKeyAnswer.TooTall : AskKeyAnswer.InputNotShown);

            var signature = string.Join("\n", lines.Take(one).Skip(top < 0 ? 0 : top + 2).Concat(options.Select(o => o.Label)).Prepend(what ?? hidden.ToString(CultureInfo.InvariantCulture)));
            return new(new AskKeyAnswer.Shown(options[0].Mark, options[^1].Key, signature, screen) { Sure = body.Named, Alone = hidden > 0 }, "");
        }

        // Whose dialog is at the foot of this screen, read off its heading alone (CB-568, for the screen paths that
        // have no request to hold it to): false when the heading names nobody, so it is the lead's own; true and the
        // name when it names an agent; true and no name when the heading is in two columns that do not spell one;
        // null when the heading is not on screen at all, cut off above a dialog too tall for the pane.
        internal static (bool? Teammate, string? Name) Whose(string screen)
        {
            var lines = ChatTranscript.ScreenLines(screen).Select(l => l.TrimEnd()).ToList();
            var top = lines.FindLastIndex(l => IsRule(l, '─'));
            if (top < 0 || top + 1 >= lines.Count || lines.Skip(top + 1).Any(l => CutRow.IsMatch(l))) return (null, null);
            if (Heading.Match(lines[top + 1]) is { Success: true } h) return (true, h.Groups["agent"].Value);
            if (SplitHeading.Match(lines[top + 1]) is { Success: true } s) return (true, SplitName(lines, top + 1, s.Groups["from"].Index));
            return (false, null);
        }

        private static bool IsRule(string l, char c) => l.Length >= 8 && l.All(x => x == c);

        // The name out of a heading in two columns: the right column's rows, joined. Null when they do not spell
        // one. It is only ever used to say no: a heading in pieces never proves whose dialog this is.
        private static string? SplitName(List<string> lines, int first, int column)
        {
            var right = "";
            for (var i = first; i < Math.Min(first + 4, lines.Count) && lines[i].Length > column && (i == first || lines[i][column - 1] == ' '); i++)
            {
                right = (right + " " + lines[i][column..].Trim()).Trim();
                if (right.StartsWith("· from the ", StringComparison.Ordinal) && right.EndsWith(" agent", StringComparison.Ordinal) && right.Length > 17) return right[11..^6];
            }

            return null;
        }

        // The plain "Yes" first, the plain "No" last, each whole on one row, and only "Yes, and …" between them,
        // numbered from 1. Anything else is no answer: a label being amended is a person typing, and a label the
        // pane has wrapped or cut can read as another one (option 2 at 24 columns begins with "Yes"). `After` is
        // the first row past the last option.
        private static (IReadOnlyList<(bool Mark, string Key, string Label)>? Options, int After, string Why) Options(List<string> lines, int first, string tool)
        {
            var found = new List<(bool Mark, string Key, string Label, int Rows)>();
            var i = first;
            for (; i < lines.Count; i++)
                if (Option.Match(lines[i]) is { Success: true } o) found.Add((o.Groups["mark"].Value == "❯", o.Groups["n"].Value, o.Groups["label"].Value, 1));
                else if (lines[i].StartsWith("      ", StringComparison.Ordinal)) found[^1] = found[^1] with { Label = found[^1].Label + " " + lines[i].Trim(), Rows = found[^1].Rows + 1 };
                else break;

            // WebFetch has no plain "No". This label is its third option, and its digit was seen to refuse at once.
            var no = tool == "WebFetch" ? NoToFetch : "No";
            if (found.Count < 2 || found[0].Label != "Yes" || found[^1].Label != no
                || found.Skip(1).SkipLast(1).Any(o => !o.Label.StartsWith("Yes, ", StringComparison.Ordinal))
                || found.Where((o, n) => o.Key != (n + 1).ToString(CultureInfo.InvariantCulture)).Any()
                || found.Count(o => o.Mark) > 1) return (null, i, AskKeyAnswer.OptionsDiffer);
            if (found[^1].Rows > 1 || found.Any(o => o.Label.Contains('…'))) return (null, i, AskKeyAnswer.Unreadable);
            return (found.Select(o => (o.Mark, o.Key, o.Label)).ToList(), i, "");
        }

        // ---- what each tool's dialog has to show ----

        // Everything above the question. Rows run to the lower dashed rule; Open is the upper one, or -1 when it
        // is cut off. TopGone is whether anything is, and Cut whether some of the content is.
        private sealed record Body(List<string> Lines, int Open, int Width, string Cwd, bool TopGone)
        {
            internal bool Named { get; init; }
            internal List<string> Above { get; init; } = [];
            internal bool Cut => TopGone && Open < 0;
            internal List<string> Rows => Lines.Skip(Open + 1).ToList();
        }

        private sealed record Ask(string Heading, string Question, Func<Body, bool> Shown);

        // The dialogs this request could be drawn as. None for a tool nobody has captured, and for an input with a
        // field this does not know (a sandbox switched off, say), because the dialog may not be showing it.
        private static List<Ask> Asks(TeammateAsk ask)
        {
            bool Only(params string[] names) => ask.Input.EnumerateObject().All(p => names.Contains(p.Name));
            string? Text(string name) => ask.Input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var path = Text("file_path") ?? "";
            var file = path[(path.LastIndexOf('/') + 1)..];

            if (ask.Tool.StartsWith("mcp__", StringComparison.Ordinal))
                return [new("Tool use", "Do you want to proceed?", b => !b.Cut && McpShown(b, ask))];

            switch (ask.Tool)
            {
                case "Bash" when Only("command", "description", "timeout", "run_in_background") && Text("command") is { } command:
                    return [new("Bash command", "Do you want to proceed?", b => Spelled(b, [command], s =>
                        b.Cut ? CommandEnds(b.Rows, b.Width, s[0]) : CommandShown(b.Rows, b.Width, s[0], b.Named)))];

                case "Write" when Only("file_path", "content") && file.Length > 0 && Text("content") is { } content:
                    return
                    [
                        new("Create file", $"Do you want to create {file}?", b => SameFile(b, path) && Spelled(b, [content], s =>
                            b.Cut ? CreateEnds(b.Rows, b.Width, s[0]) : CreateShown(b.Rows, b.Width, s[0]))),
                        new("Overwrite file", $"Do you want to overwrite {file}?", b => SameFile(b, path) && Spelled(b, [content], s => OverwriteShown(b.Rows, b.Width, s[0], b.Cut))),
                    ];

                // replace_all changes places the dialog may not show, so it is never matched.
                case "Edit" when Only("file_path", "old_string", "new_string", "replace_all") && file.Length > 0
                    && !(ask.Input.TryGetProperty("replace_all", out var all) && all.ValueKind == JsonValueKind.True)
                    && Text("old_string") is { } old && Text("new_string") is { } now:
                    // The two are pieces of lines, so what their last line ends in is in the middle of a drawn one.
                    return [new("Edit file", $"Do you want to make this edit to {file}?", b => SameFile(b, path) && Spelled(b, [old + ".", now + "."], s =>
                        EditShown(b.Rows, b.Width, s[0][..^1], s[1][..^1], b.Cut)))];

                case "WebFetch" when Only("url", "prompt") && Text("url") is { } url:
                    return [new("Fetch", "Do you want to allow Claude to fetch this content?", b => !b.Cut && FetchShown(b.Rows, url, Text("prompt")))];

                default: return [];
            }
        }

        // The path is the row over the upper dashed rule. Where that is cut off, the question has named the file.
        private static bool SameFile(Body b, string path)
        {
            var above = b.Above.Where(l => l.Length > 0).ToList();
            return b.TopGone ? above.Count == 0 || Resolve(b.Cwd, above[^1].Trim()) == path
                : above.Count > 0 && (!b.Named || above.Count == 1) && Resolve(b.Cwd, above[^1].Trim()) == path;
        }

        // A tab is drawn as spaces (eight in a command, two in a new file) and the spaces at a line's end are not
        // drawn at all. With the name on screen a text that has either may be drawn that way; without it, never.
        private static bool Spelled(Body b, string[] texts, Func<string[], bool> shown)
        {
            if (!texts.All(Drawable)) return false;
            var tabs = texts.Any(t => t.Contains('\t'));
            if (!tabs && !texts.Any(t => t.Split('\n').Any(l => l.EndsWith(' ')))) return shown(texts);
            return b.Named && (tabs ? new[] { 2, 4, 8 } : [0]).Any(width =>
                shown(texts.Select(t => string.Join("\n", t.Replace("\t", new string(' ', width)).Split('\n').Select(l => l.TrimEnd(' ')))).ToArray()));
        }

        // A teammate's MCP dialog names the tool in full, where the lead's own shows `server — title`. With no
        // input there are no dashed rules and no field rows at all.
        private static bool McpShown(Body b, TeammateAsk ask)
        {
            var title = ask.Tool + " Tool: (MCP)";
            if (!b.Above.Where(l => l.Length > 0).Select(l => l.Trim()).Contains(title)) return false;
            return AskKeyAnswer.Fields(b.Open < 0 ? [] : b.Rows) is { } fields && AskKeyAnswer.FieldsAre(fields, ask.Input);
        }

        // `url: …` and then `prompt: …`, unquoted, every row behind a bar when there is a lot of it. The spaces at
        // a row's end are lost here, so whitespace is not compared where one row joins the next.
        internal static bool FetchShown(IReadOnlyList<string> rows, string url, string? prompt)
        {
            var text = rows.Select(r => (r.StartsWith(" │", StringComparison.Ordinal) ? r[2..] : r).Trim()).Where(r => r.Length > 0).ToList();
            return AskKeyAnswer.RowsSpell(text, "url: " + url) || (prompt is not null && AskKeyAnswer.RowsSpell(text, "url: " + url + "\nprompt: " + prompt));
        }

        // ---- a Bash command ----

        // One space before the text, or " │ " on every row of a long or many-line command.
        private static (int Lead, int Room) Margins(IReadOnlyList<string> rows, int width)
        {
            var lead = rows.All(r => r.StartsWith(" │", StringComparison.Ordinal)) ? 3 : 1;
            return (lead, width - lead - 1);
        }

        internal static bool CommandShown(IReadOnlyList<string> rows, int width, string command, bool named = false) =>
            rows.Count > 0 && CommandFrom(rows, width, command, 0, named);

        // The rows spell the command from `at` to its last character. Spaces that end a row are not drawn, which is
        // forgiven like those that end a line: only with the name on screen.
        private static bool CommandFrom(IReadOnlyList<string> rows, int width, string command, int at, bool named)
        {
            var (lead, room) = Margins(rows, width);
            var before = "";
            for (var i = 0; i < rows.Count; i++)
            {
                var text = rows[i].Length > lead ? rows[i][lead..] : "";
                if (i > 0)
                {
                    if (at < command.Length && command[at] == '\n') at++;
                    else
                    {
                        var used = before.Length;
                        while (!WrapsAt(command, at, used, room))
                        {
                            if (!named || at >= command.Length || command[at] != ' ' || used >= room) return false;
                            (at, used) = (at + 1, used + 1);
                        }
                    }
                }

                if (string.CompareOrdinal(command, at, text, 0, text.Length) != 0) return false;
                at += text.Length;
                before = text;
            }

            return at == command.Length;
        }

        // Whether Claude Code would end a row of `used` columns here. A word takes the one space before it along
        // to the next row when it does not fit. A word wider than a whole row is not moved but cut, filling the
        // row first, unless there is no room to start it (seen moved with 1 column left, filled with 3).
        private static bool WrapsAt(string s, int at, int used, int room)
        {
            if (at >= s.Length || !Narrow(s[(at - used)..at])) return false;
            if (s[at] != ' ') return used == room;

            var end = at + 1;
            while (end < s.Length && s[end] is not (' ' or '\n')) end++;
            var word = end - at;
            return Narrow(s[at..end]) && used + word > room && (word <= room || room - used <= 2);
        }

        // A command whose start is cut off: the rows are its end.
        internal static bool CommandEnds(IReadOnlyList<string> rows, int width, string command) =>
            rows.Count(Says) >= LeastRows && Enumerable.Range(0, command.Length).Any(at => CommandFrom(rows, width, command, at, named: false));

        // ---- a file: numbered rows, cut at a fixed column ----

        private static List<string> FileLines(string content) => (content.EndsWith('\n') ? content[..^1] : content).Split('\n').ToList();

        // The whole drawing, predicted: two spaces, the number, a space, the text. Null stands for a line whose
        // wraps depend on widths not measured, and matches no row.
        private static List<string?> Drawing(int width, string content)
        {
            var lines = FileLines(content);
            var digits = lines.Count.ToString(CultureInfo.InvariantCulture).Length;
            var room = width - digits - 4;
            var drawn = new List<string?>();
            for (var i = 0; i < lines.Count; i++)
            {
                if (room <= 0 || (!Narrow(lines[i]) && lines[i].Length * 2 > room)) { drawn.Add(null); continue; }
                var gutter = "  " + (i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(digits) + " ";
                for (var at = 0; at == 0 || at < lines[i].Length; at += room)
                {
                    drawn.Add((gutter + lines[i][at..Math.Min(at + room, lines[i].Length)]).TrimEnd());
                    gutter = new string(' ', gutter.Length);
                }
            }

            return drawn;
        }

        internal static bool CreateShown(IReadOnlyList<string> rows, int width, string content) => Drawing(width, content).SequenceEqual(rows);

        // A new file whose start is cut off: the end of its drawing. A line's number is not something it says.
        internal static bool CreateEnds(IReadOnlyList<string> rows, int width, string content)
        {
            var drawn = Drawing(width, content);
            var gutter = FileLines(content).Count.ToString(CultureInfo.InvariantCulture).Length + 3;
            return rows.Count(r => r.Length > gutter && Says(r[gutter..])) >= LeastRows
                && rows.Count <= drawn.Count && drawn.TakeLast(rows.Count).SequenceEqual(rows);
        }

        // An overwrite is drawn as a diff. The request is the whole new file, so every line of it has to be there, or
        // every line from the cut to the end.
        internal static bool OverwriteShown(IReadOnlyList<string> rows, int width, string content, bool cut = false)
        {
            if (Diff(rows, width - 1, cut) is not { } diff) return false;
            var now = diff.Where(d => d.Sign != '-').ToList();
            var lines = FileLines(content);
            var skip = lines.Count - now.Count;
            if (cut ? skip < 0 || now.Sum(d => d.Says) < LeastRows : skip != 0) return false;
            return now.Select((d, i) => (d.Number == 0 ? lines[skip + i].EndsWith(d.Text, StringComparison.Ordinal) : d.Text == lines[skip + i])
                && (d.Sign == ' ' || d.Number == 0 || d.Number == skip + i + 1)).All(x => x);
        }

        // The change on screen is the request's and nothing else. One side of the diff is the text before the
        // change, the old string and the text after it; the other is the same two around the new string. What
        // stands around it is the file's, which the request does not hold and nobody has to check: it is the same
        // on both sides, so the edit does not change it. Cut, the two sides are only their ends.
        internal static bool EditShown(IReadOnlyList<string> rows, int width, string old, string now, bool cut = false)
        {
            if (old.Length == 0 || Diff(rows, width, cut) is not { } diff) return false;
            var was = new Side(diff, '-');
            var becomes = new Side(diff, '+');

            // Cut, one side may be shorter than what follows the change, with the rest of it off the top.
            var (shorter, longer) = (Math.Min(was.Text.Length, becomes.Text.Length), Math.Max(was.Text.Length, becomes.Text.Length));
            for (var tail = 0; tail <= (cut ? longer : shorter) && (tail == 0 || tail > shorter || was.Text[^tail] == becomes.Text[^tail]); tail++)
            {
                var (from, to) = (was.Text.Length - tail - old.Length, becomes.Text.Length - tail - now.Length);
                if (!cut && (from < 0 || to < 0)) break;
                if (!was.Ends(old, tail) || !becomes.Ends(now, tail)) continue;
                var (a, b) = (was.Text[..Math.Max(from, 0)], becomes.Text[..Math.Max(to, 0)]);
                if (cut ? !a.EndsWith(b, StringComparison.Ordinal) && !b.EndsWith(a, StringComparison.Ordinal) : a != b) continue;
                // A changed row that lies wholly outside the change is one the request does not make.
                if (!was.ChangesLieIn(from, old.Length) || !becomes.ChangesLieIn(to, now.Length)) continue;
                if (!cut || was.SaysIn(from, old.Length) + becomes.ChangedSays >= LeastRows) return true;
            }

            return false;
        }

        // One side of a diff as text, and where each of its lines lies in it.
        private sealed class Side
        {
            private readonly List<(int From, int To, bool Changed, int Says)> _lines = [];
            internal string Text { get; }

            internal Side(List<Line> diff, char sign)
            {
                var text = new StringBuilder();
                foreach (var d in diff.Where(d => d.Sign == ' ' || d.Sign == sign))
                {
                    var from = text.Length;
                    text.Append(d.Text).Append('\n');
                    _lines.Add((from, text.Length, d.Sign == sign, d.Says));
                }

                Text = text.ToString();
            }

            // The part before the last `tail` characters ends with `s`, or is the end of it.
            internal bool Ends(string s, int tail)
            {
                var head = Text.AsSpan(0, Math.Max(Text.Length - tail, 0));
                return head.Length >= s.Length ? head.EndsWith(s, StringComparison.Ordinal) : s.AsSpan().EndsWith(head, StringComparison.Ordinal);
            }

            // An empty text (nothing is put in the old one's place) lies in the line it is taken out of.
            private static bool Meets((int From, int To, bool Changed, int Says) l, int at, int length) =>
                length == 0 ? l.From <= at && at <= l.To : l.From < at + length && at < l.To;

            internal bool ChangesLieIn(int at, int length) => _lines.Where(l => l.Changed).All(l => Meets(l, at, length));
            internal int SaysIn(int at, int length) => _lines.Where(l => Meets(l, at, length)).Sum(l => l.Says);
            internal int ChangedSays => _lines.Where(l => l.Changed).Sum(l => l.Says);
        }

        // Number is 0 for a line whose start is cut off. Says is how many of its rows hold a letter or a digit.
        private sealed record Line(int Number, char Sign, string Text, int Rows, int Says);

        // Rows of `number, sign, text`. A long line goes on under its sign with no number, and the row before it
        // was full, so a space the capture dropped at that row's end is put back. Null for any other row, such
        // as one that stands for lines left out, and for numbers that skip.
        private static List<Line>? Diff(IReadOnlyList<string> rows, int right, bool cut)
        {
            Match Numbered(string drawn) => DiffRow.Match(drawn.PadRight(drawn.Length + 2));
            // The numbers are right-aligned, so a row that only looks numbered has a wider gutter.
            var gutter = rows.Select(Numbered).Where(m => m.Success).Select(m => m.Groups["gutter"].Length).DefaultIfEmpty(0).Min();
            if (gutter == 0) return null;

            var found = new List<Line>();
            foreach (var drawn in rows)
            {
                if (Numbered(drawn) is { Success: true } m && m.Groups["gutter"].Length == gutter
                    && int.TryParse(m.Groups["gutter"].Value, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var number))
                {
                    var sign = m.Groups["sign"].Value[0];
                    if (found.Count > 0 && found[^1].Number > 0 && found[^1].Sign == sign && number != found[^1].Number + 1) return null;
                    found.Add(new(number, sign, m.Groups["text"].Value.TrimEnd(), 1, Says(m.Groups["text"].Value) ? 1 : 0));
                    continue;
                }

                var row = drawn.PadRight(gutter + 1);
                var text = row[(gutter + 1)..].TrimEnd();
                if (!string.IsNullOrWhiteSpace(row[..gutter])) return null;
                if (found.Count == 0)
                {
                    if (!cut || row[gutter] is not (' ' or '+' or '-')) return null;
                    found.Add(new(0, row[gutter], text, 1, Says(text) ? 1 : 0));
                    continue;
                }

                if (row[gutter] != found[^1].Sign || !Narrow(found[^1].Text)) return null;
                found[^1] = found[^1] with { Text = found[^1].Text.PadRight(found[^1].Rows * (right - gutter - 1)) + text, Rows = found[^1].Rows + 1, Says = found[^1].Says + (Says(text) ? 1 : 0) };
            }

            return found;
        }

        // The path is drawn from the session's folder: `notes.md`, `../outside/o.txt`. Slashes only, since a
        // teammate in a tmux pane is never a Windows path, and nothing here touches the disk.
        internal static string Resolve(string cwd, string shown)
        {
            var parts = new List<string>();
            foreach (var part in (shown.StartsWith('/') ? shown : cwd + "/" + shown).Split('/'))
                if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
                else if (part is not ("" or ".")) parts.Add(part);
            return "/" + string.Join("/", parts);
        }

        // ---- what a capture can show ----

        // Every character one column wide, so a length is a width.
        private static bool Narrow(string s) => s.All(c => c < 0x300);

        // No character that is drawn as nothing, as something else, or not known how.
        private static bool Drawable(string s)
        {
            if (s.Length == 0) return false;
            foreach (var r in s.EnumerateRunes())
                if (r.Value is not ('\n' or ' ' or '\t') && Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.SpaceSeparator
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            return true;
        }
    }
}
