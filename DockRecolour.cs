using System.Collections.Concurrent;
using Avalonia.Media;

namespace Orbweaver
{
    // CB-592: the rule for rebuilding one profile's tinted Dock clone, kept
    // apart from ClaudeDesktopManager.RecolourDockIcon (which copies a real
    // bundle and scans real processes, and is excluded from coverage) so the
    // suites can hold it to account.
    //
    // One folder's recolours run one at a time, each reads the colour only once
    // it holds the folder, and none rebuilds a clone already wearing that
    // colour. So two changes in quick succession (linking a profile and then
    // picking its account's colour, or two picks in Settings) end in the later
    // colour with at most one rebuild per real change. Before, each change
    // started its own unserialised rebuild of the same bundle and whichever
    // finished last won, which the CB-592 live proof caught leaving the Dock
    // icon in the old colour (2 failed runs of 7 before, 15 of 15 passed
    // after). The lock is per folder: two profiles still rebuild in parallel.
    internal static class DockRecolour
    {
        private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.Ordinal);

        internal static object GateFor(string folder) => Gates.GetOrAdd(folder, _ => new object());

        // read: the colour the profile should wear now. wears: whether its clone
        // already does. rebuild: the real work. Monitor locks are re-entrant,
        // so a caller already holding the gate (RecolourDockIcon) is fine.
        internal static void Run(string folder, Func<Color> read, Func<string, Color, bool> wears, Action<string, Color> rebuild)
        {
            lock (GateFor(folder))
            {
                var tint = read();
                if (wears(folder, tint)) return;
                rebuild(folder, tint);
            }
        }
    }
}
