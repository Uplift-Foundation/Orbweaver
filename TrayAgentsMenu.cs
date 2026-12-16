using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbweaver
{
    // CB-436 / CB-570: the shape of the tray's "Agents (N)" submenu as plain
    // data, decided with no NativeMenu, settings or manager behind it.
    // Top level: visible agents sorted Needs you, Working, Idle with no header
    // rows (each label already carries its state), then a separator, a
    // "Hidden (N)" submenu holding every hidden agent (Show all first), and
    // "Hide all idle". The menu has to be shorter than the flat list it
    // replaced, which is why hidden agents are not inline. Every agent row
    // carries a Focus entry and a "Show orb" toggle.
    // TrayController.AgentsItem renders the specs.
    internal static class TrayAgentsMenu
    {
        internal enum Kind { Row, Focus, Toggle, Separator, HiddenList, BulkHideIdle, BulkShowAll }

        // Checked is the toggle's state: true when the orb is showing.
        internal sealed record Spec(
            Kind Kind, string Label, string? SessionId = null,
            IReadOnlyList<Spec>? Children = null, bool Checked = false);

        private static readonly string[] Order = { "waiting", "generating", "idle" };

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

            IEnumerable<Spec> Sorted(IEnumerable<TrayController.SessionEntry> rows) =>
                rows.OrderBy(r => Array.IndexOf(Order, Group(r))).Select(RowOf); // OrderBy is stable

            var visible = sessions.Where(s => !s.Hidden).ToList();
            var hidden = sessions.Where(s => s.Hidden).ToList();
            var specs = Sorted(visible).ToList();

            var idleVisible = visible.Any(s => Group(s) == "idle");
            if (idleVisible || hidden.Count > 0) specs.Add(new Spec(Kind.Separator, ""));
            if (hidden.Count > 0)
            {
                var inner = new List<Spec>
                {
                    new(Kind.BulkShowAll, $"Show all ({hidden.Count})"),
                    new(Kind.Separator, ""),
                };
                inner.AddRange(Sorted(hidden));
                specs.Add(new Spec(Kind.HiddenList, $"Hidden ({hidden.Count})", null, inner));
            }

            if (idleVisible) specs.Add(new Spec(Kind.BulkHideIdle, "Hide all idle"));

            return specs;
        }
    }
}
