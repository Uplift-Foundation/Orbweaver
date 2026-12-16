using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbweaver
{
    // CB-436 / CB-570: the shape of the tray's "Agents (N)" submenu as plain
    // data, decided with no NativeMenu, settings or manager behind it.
    // Visible agents come first grouped Needs you, Working, Idle under header
    // rows, then one Hidden (N) group; every agent row carries a Focus entry
    // and a "Show orb" toggle, and bulk items close the menu.
    // TrayController.AgentsItem renders the specs.
    internal static class TrayAgentsMenu
    {
        internal enum Kind { Header, Row, Focus, Toggle, Separator, BulkHideIdle, BulkShowAll }

        // Checked is the toggle's state: true when the orb is showing.
        internal sealed record Spec(
            Kind Kind, string Label, string? SessionId = null,
            IReadOnlyList<Spec>? Children = null, bool Checked = false);

        private static readonly (string State, string Header)[] Groups =
        {
            ("waiting", "Needs you"),
            ("generating", "Working"),
            ("idle", "Idle"),
        };

        // Anything that is neither waiting nor generating reads as idle, which
        // is what SessionLabel's text does too.
        internal static string Group(TrayController.SessionEntry s) =>
            s.Status.State is "waiting" or "generating" ? s.Status.State! : "idle";

        internal static IReadOnlyList<Spec> Build(
            IReadOnlyList<TrayController.SessionEntry> sessions,
            Func<string, bool> leadsATeam,
            Func<string, bool>? hiddenViaAnother = null)
        {
            var ambiguous = sessions.GroupBy(TrayController.DisplayName)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet();
            bool Dup(TrayController.SessionEntry s) => ambiguous.Contains(TrayController.DisplayName(s));

            Spec RowOf(TrayController.SessionEntry s) => new(
                Kind.Row, TrayController.SessionLabel(s, Dup(s)), s.SessionId,
                new[]
                {
                    new Spec(Kind.Focus, "Focus terminal", s.SessionId),
                    new Spec(Kind.Toggle,
                        // Restoring a member hidden through its lead brings the
                        // lead's whole team back, so the label says so too.
                        leadsATeam(s.SessionId) || (s.Hidden && hiddenViaAnother?.Invoke(s.SessionId) == true)
                            ? "Show orb (and its team)" : "Show orb",
                        s.SessionId, null, Checked: !s.Hidden),
                });

            var specs = new List<Spec>();
            void Section(string header, IEnumerable<TrayController.SessionEntry> rows)
            {
                var list = rows.ToList();
                if (list.Count == 0) return;
                specs.Add(new Spec(Kind.Header, header));
                specs.AddRange(list.Select(RowOf));
            }

            var visible = sessions.Where(s => !s.Hidden).ToList();
            var hidden = sessions.Where(s => s.Hidden).ToList();
            foreach (var (state, header) in Groups)
                Section(header, visible.Where(s => Group(s) == state));

            if (hidden.Count > 0)
            {
                // Same order inside the hidden section; OrderBy is stable.
                var order = Groups.Select(g => g.State).ToList();
                specs.Add(new Spec(Kind.Header, $"Hidden ({hidden.Count})"));
                specs.AddRange(hidden.OrderBy(s => order.IndexOf(Group(s))).Select(RowOf));
            }

            var idleVisible = visible.Any(s => Group(s) == "idle");
            if (idleVisible || hidden.Count > 0) specs.Add(new Spec(Kind.Separator, ""));
            if (idleVisible) specs.Add(new Spec(Kind.BulkHideIdle, "Hide all idle"));
            if (hidden.Count > 0) specs.Add(new Spec(Kind.BulkShowAll, $"Show all ({hidden.Count})"));

            return specs;
        }
    }
}
