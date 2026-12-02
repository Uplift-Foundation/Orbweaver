using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbweaver
{
    // CB-436: the shape of the tray's "Agents (N)" submenu as plain data — rows,
    // then a separator, then the Hide and Show hidden lists — decided with no
    // NativeMenu, settings or manager behind it. TrayController.AgentsItem
    // renders the specs.
    internal static class TrayAgentsMenu
    {
        internal enum Kind { Row, Separator, HideList, ShowList, Entry }

        internal sealed record Spec(Kind Kind, string Label, string? SessionId = null, IReadOnlyList<Spec>? Children = null);

        internal static IReadOnlyList<Spec> Build(
            IReadOnlyList<TrayController.SessionEntry> sessions,
            Func<string, bool> leadsATeam)
        {
            var ambiguous = sessions.GroupBy(TrayController.DisplayName)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet();
            bool Dup(TrayController.SessionEntry s) => ambiguous.Contains(TrayController.DisplayName(s));

            var specs = sessions
                .Select(s => new Spec(Kind.Row, TrayController.SessionLabel(s, Dup(s)), s.SessionId))
                .ToList();

            var visible = sessions.Where(s => !s.Hidden).ToList();
            var hidden = sessions.Where(s => s.Hidden).ToList();
            // Every session is visible or hidden, so at least one list follows.
            specs.Add(new Spec(Kind.Separator, ""));

            if (visible.Count > 0)
            {
                specs.Add(new Spec(Kind.HideList, "Hide", null, visible.Select(s =>
                {
                    var name = TrayController.ShortName(s, Dup(s));
                    return new Spec(Kind.Entry,
                        leadsATeam(s.SessionId) ? $"{name} and its team" : name,
                        s.SessionId);
                }).ToList()));
            }

            if (hidden.Count > 0)
            {
                specs.Add(new Spec(Kind.ShowList, $"Show hidden ({hidden.Count})", null, hidden
                    .Select(s => new Spec(Kind.Entry, TrayController.ShortName(s, Dup(s)), s.SessionId))
                    .ToList()));
            }

            return specs;
        }
    }
}
