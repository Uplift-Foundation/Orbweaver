using Orbweaver;

namespace Orbweaver.Tests;

// CB-554: real `tmux capture-pane -p` output of one Claude Code 2.1.346 session,
// idle at its prompt, in a detached tmux pane of the stated height (80 columns),
// captured 2026-12-12. Heights 3-5 draw no prompt box at all, 6-7 draw its top
// rule and the `❯` line but not its bottom rule, and 8 and up draw all of it:
// that is where PaneGeometry.MinReadableRows comes from.
internal static class ShortPaneFixtures
{
    private static string Lf(string s) => s.Replace("\r\n", "\n");

    internal static readonly string Rows3 = Lf("""""
  ⎿  SessionStart:startup says: 👋 Jennifer Voss here. Most recently touched:
     tools/screen-read-probe/ScreenReadProbe.csproj.
""""");

    internal static readonly string Rows6 = Lf("""""

  ⎿  SessionStart:startup says: 👋 Jennifer Voss here. Most recently touched:
     tools/screen-read-probe/ScreenReadProbe.csproj.

────────────────────────────────────────────────────────────────────────────────
❯ Try "edit TranscriptSuite.cs to…"
""""");

    internal static readonly string Rows9 = Lf("""""
▝▜██████▀  Opus 5.5 with medium effort · Claude Team
 ▝▝   ▝▝   ~/Source/Orbweaver · /rc

  ⎿  SessionStart:startup says: 👋 Jennifer Voss here. Most recently touched:
     tools/screen-read-probe/ScreenReadProbe.csproj.

────────────────────────────────────────────────────────────────────────────────
❯ Try "how do I log an error?"
────────────────────────────────────────────────────────────────────────────────
""""");
}
