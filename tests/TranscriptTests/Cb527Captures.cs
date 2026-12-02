using System.Runtime.CompilerServices;
using Orbweaver;

namespace Orbweaver.Tests
{
    // One check per real capture in Captures/cb527 (CB-527): what the typing gate
    // makes of a Claude Code lead with a five-member agent team, and who the
    // refusal names when the pane really is a teammate's view. Loaded from the
    // files for the reason Cb327Captures gives; the README beside them says how
    // each screen was reached.
    internal static class Cb527Captures
    {
        private static readonly string Dir = Path.Combine(
            Path.GetDirectoryName(Where())!, "Captures", "cb527");

        private static string Where([CallerFilePath] string path = "") => path;

        internal static string Load(string name) => File.ReadAllText(Path.Combine(Dir, name + ".txt"));

        private static readonly string Rule = new('─', 30);

        internal static string[] Lines(string name) =>
            ChatTranscript.ScreenLines(Load(name)).Select(l => l.Trim()).ToArray();

        internal static void Run(CheckFn check)
        {
            // Every state of the lead in view that was reachable: at rest, a
            // selected row, the overflow row selected and expanded, back from a
            // view, mid-turn. None draws `◯ main` or an `@` title.
            foreach (var name in new[]
            {
                "idle-main-w47", "idle5-w47", "sel5-6-w47", "ovf-enter-w47",
                "returned-w47", "lead-busy-w47",
            })
            {
                var (reading, why) = PaneScreen.Read(Load(name));
                check($"cb527 {name} reads as the prompt", reading == PaneReading.Prompt && why == "prompt", $"{reading} ({why})");
            }

            // A teammate in view, and who.
            foreach (var (name, who) in new[]
            {
                ("view-w47", "sleep-one"), ("view5-w47", "sleep-five"), ("view5-esc-w47", "sleep-five"),
            })
            {
                var (reading, why) = PaneScreen.Read(Load(name));
                check($"cb527 {name} is refused as a teammate's view", reading == PaneReading.Unknown && why == "teammate-view", $"{reading} ({why})");
                check($"cb527 {name} names {who}", PaneScreen.ViewedTeammate(Lines(name)) == who, PaneScreen.ViewedTeammate(Lines(name)) ?? "null");
            }

            // The filled footer row names the teammate when the title is gone.
            var noTitle = Lines("view5-w47").Select(l => l.Contains("@sleep-five ─", StringComparison.Ordinal) ? new string('─', 47) : l)
                .Where(l => !l.StartsWith("Viewing", StringComparison.Ordinal)).ToArray();
            check("cb527: the footer's filled row names the teammate without the title",
                PaneScreen.ViewedTeammate(noTitle) == "sleep-five", PaneScreen.ViewedTeammate(noTitle) ?? "null");

            // The lead in view names nobody, and the lead's own filled row is not a teammate.
            check("cb527: the lead in view names no teammate", PaneScreen.ViewedTeammate(Lines("idle5-w47")) is null);
            check("cb527: `⏺ main` is not a teammate", PaneScreen.ViewedTeammate([Rule, "⏺ main", "◯ sleep-one  x  idle"]) is null);
            check("cb527: a selected filled row names its teammate", PaneScreen.ViewedTeammate([Rule, "◯ main", "❯ ⏺ sleep-two  x  idle"]) == "sleep-two");
            check("cb527: a bare `⏺` row names nobody", PaneScreen.ViewedTeammate([Rule, "⏺ ", "⏺"]) is null);
            check("cb527: an `@` in prose is not a title", PaneScreen.ViewedTeammate(["⏺ Teammate @sleep-three finished", Rule, "◯ main"]) is null);
            check("cb527: a lone `@` title names nobody", PaneScreen.ViewedTeammate(["────── @ ─"]) is null);

            // The background-tasks dialog (Enter on the shells pill) is not a prompt.
            var (dlg, dlgWhy) = PaneScreen.Read(Load("background-tasks-dialog-w47"));
            check("cb527 background-tasks-dialog-w47 is not a prompt", dlg != PaneReading.Prompt, $"{dlg} ({dlgWhy})");

            // The log shape keeps structure and drops words.
            var shape = PaneScreen.Shape(Lines("view-w47"));
            check("cb527: the shape keeps the `@` title", shape.Contains("@sleep-one", StringComparison.Ordinal), shape);
            check("cb527: the shape keeps `◯ main` and the filled row", shape.Contains("◯ main", StringComparison.Ordinal) && shape.Contains("⏺ sleep-one", StringComparison.Ordinal), shape);
            check("cb527: the shape drops the teammate's prompt text", !shape.Contains("Run", StringComparison.Ordinal) && !shape.Contains("bash", StringComparison.Ordinal) && !shape.Contains("cb527work", StringComparison.Ordinal), shape);
            check("cb527: the shape is capped at the last lines", shape.Split('|').Length <= PaneScreen.MaxShapeLines);
            // A transcript `⏺ <word>` line above the box is prose, not a team row.
            var prose = PaneScreen.Shape(["⏺ Waiting for the build", Rule, "❯", Rule, "◯ main", "⏺ sleep-one  task  idle"]);
            check("cb527: a transcript `⏺` line above the box has its word reduced", prose.StartsWith("⏺ w7 w3 w3 w5|", StringComparison.Ordinal) && !prose.Contains("Waiting", StringComparison.Ordinal), prose);
            check("cb527: a footer row under the box keeps its name", prose.EndsWith("⏺ sleep-one w4 w4", StringComparison.Ordinal), prose);
            check("cb527: a long line is cut", PaneScreen.Shape([new string('─', 200)]).Length <= PaneScreen.MaxShapeWidth + 1);
            check("cb527: a word is reduced to its length", PaneScreen.Shape(["secret words"]) == "w6 w5");
            check("cb527: blank lines are not kept", PaneScreen.Shape(["", "  ", "❯"]) == "❯");
        }
    }
}
