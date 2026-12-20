using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbweaver
{
    // CB-570: the tray's "Hidden orbs (N)" submenu as plain data, decided with
    // no NativeMenu, settings or manager behind it. Hiding happens on the orb
    // itself (the flyout's Hide button and the orb's right-click menu), so the
    // tray no longer lists every agent: it lists only what is hidden, so a
    // hidden orb that needs you can be found and shown again, plus two bulk
    // actions. TrayController.HiddenOrbsItem renders the specs.
    internal static class TrayAgentsMenu
    {
        internal enum Kind { HideAllIdle, Separator, Hidden, ShowAll, NoHidden }

        internal sealed record Spec(Kind Kind, string Label, string? SessionId = null);

        internal sealed record Menu(string Header, IReadOnlyList<Spec> Items);

        private static readonly string[] Order = { "waiting", "generating", "idle" };

        // Anything that is neither waiting nor generating reads as idle, which
        // is what SessionLabel's text does too.
        internal static string Group(TrayController.SessionEntry s) =>
            s.Status.State is "waiting" or "generating" ? s.Status.State! : "idle";

        // A remote (peer) row says where it lives, because a row that reads
        // "Paperclip org — idle" is ambiguous between two machines.
        internal static string RowLabel(TrayController.SessionEntry s, bool disambiguate)
        {
            var label = TrayController.SessionLabel(s, disambiguate);
            return s.Status.Source == SessionSource.RemoteControl && s.Status.RemoteMachine.Length > 0
                ? $"{label} — on {s.Status.RemoteMachine}"
                : label;
        }

        internal static Menu Build(IReadOnlyList<TrayController.SessionEntry> sessions)
        {
            var ambiguous = sessions.GroupBy(TrayController.DisplayName)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet();

            var hidden = sessions.Where(s => s.Hidden)
                .OrderBy(s => Array.IndexOf(Order, Group(s))) // stable: keeps the scan's order inside a group
                .ToList();
            var idleVisible = sessions.Count(s => !s.Hidden && Group(s) == "idle");
            var needYou = hidden.Count(s => Group(s) == "waiting");

            var header = hidden.Count == 0 ? "Hidden orbs (0)"
                : needYou == 0 ? $"Hidden orbs ({hidden.Count})"
                : $"Hidden orbs ({hidden.Count} · {needYou} need you)";

            var items = new List<Spec>();
            if (idleVisible > 0)
            {
                items.Add(new Spec(Kind.HideAllIdle, $"Hide all idle orbs ({idleVisible})"));
                items.Add(new Spec(Kind.Separator, ""));
            }

            if (hidden.Count == 0)
            {
                items.Add(new Spec(Kind.NoHidden, "No hidden orbs"));
                return new Menu(header, items);
            }

            items.AddRange(hidden.Select(s => new Spec(
                Kind.Hidden, RowLabel(s, ambiguous.Contains(TrayController.DisplayName(s))), s.SessionId)));
            items.Add(new Spec(Kind.Separator, ""));
            items.Add(new Spec(Kind.ShowAll, $"Show all ({hidden.Count})"));
            return new Menu(header, items);
        }
    }
}
