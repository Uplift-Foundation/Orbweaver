using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Orbweaver
{
    // What the scan draws for Paperclip (plan 2.7 to 2.9), as pure functions of
    // the poll loop's snapshot. SessionManager only calls Entries; everything
    // that decides what an orb says lives here so it is a unit test.
    internal sealed class PaperclipScan
    {
        internal const string KeyPrefix = "paperclip:";

        private readonly object _gate = new();
        private IReadOnlyDictionary<string, DateTime> _stamps = new Dictionary<string, DateTime>();

        internal static string KeyFor(string agentId) => KeyPrefix + agentId;

        // The scan's rows for one pass. `sleeping` is the paperclipSleeping
        // setting; `link` and `linkText` are the poll loop's. A link that needs
        // reconnecting, or has been unreachable past the grace, parks every
        // row: states frozen to idle, no mark, no ring, and one line that says
        // why. Never a silent disappearance.
        internal IReadOnlyList<SessionManager.ScanEntry> Entries(
            IReadOnlyList<PaperclipAgent> snapshot, PaperclipLink link, string linkText,
            string sleeping, DateTime now, bool remembered = false, string? host = null)
        {
            if (snapshot.Count == 0) return Array.Empty<SessionManager.ScanEntry>();

            IReadOnlySet<string> awake;
            lock (_gate)
            {
                var (stamps, set) = PaperclipApi.TrackAwake(_stamps, snapshot, now);
                _stamps = stamps;
                awake = set;
            }

            var folded = PaperclipApi.Fold(snapshot, sleeping, PaperclipApi.DefaultFoldLimit, awake);
            var drawn = folded.Drawn.Select(a => a.Id).ToHashSet();
            // CB-459: with more than one company on screen, two agents can share a name (every company has a CEO),
            // so each orb's hover ends with its company's name. One company draws exactly as before.
            var several = folded.Drawn.Select(a => a.CompanyId).Where(c => !string.IsNullOrEmpty(c)).Distinct().Skip(1).Any();
            // Remembered rows are a picture from the last launch, not a live read, so
            // they are parked exactly as a refused key parks the company (plan 2.4):
            // dimmed, no mark, no ring, one line saying why.
            var parked = remembered || link is PaperclipLink.NeedsReconnect or PaperclipLink.Unreachable;

            var rows = new List<SessionManager.ScanEntry>(folded.Drawn.Count);
            foreach (var a in folded.Drawn)
            {
                var waiting = !parked && a.State == "waiting";
                var count = 0; string? names = null;
                if (!parked && folded.FoldedInto.TryGetValue(a.Id, out var f))
                {
                    count = f.Count;
                    names = string.Join(", ", f.Names);
                }

                var status = new SessionStatus
                {
                    Source = SessionSource.Paperclip,
                    Kind = SessionKind.Unknown,
                    State = parked ? "idle" : a.State,
                    Title = a.Name,
                    Cwd = "",
                    Color = OpenClawSessions.ColourForAgent(a.Id),
                    Url = waiting && a.Needs.Count > 0 ? a.Needs[0].Url : a.Url,
                    Lead = a.ReportsTo != null && drawn.Contains(a.ReportsTo) ? KeyFor(a.ReportsTo) : "",
                    Presence = parked ? OrbPresence.Parked
                        : waiting ? OrbPresence.NeedsInput
                        : a.Sleeping ? OrbPresence.Parked
                        : OrbPresence.Present,
                    Mark = parked ? PaperclipMark.None : a.Mark,
                    MarkReason = parked ? null : a.MarkReason,
                    BudgetPercent = parked ? null : a.BudgetPercent,
                    PaperclipAgentId = a.Id,
                    PaperclipAgentUrl = a.Url,
                    PaperclipHost = host,
                    PaperclipAvatarFile = a.AvatarFile,
                    PaperclipAgentStatus = parked ? "" : a.Status,
                    Needs = waiting ? a.Needs : Array.Empty<PaperclipNeed>(),
                    FoldedCount = count,
                    FoldedNames = names,
                    // The orb's own tooltip composes the folded-count line, so this
                    // is just the agent's lines; parked says only why.
                    HoverLines = WithCompany(parked ? new[] { linkText } : PaperclipHover.Lines(a, now),
                        several ? a.CompanyName : null),
                };

                // The agent's own last activity, never `now`: a scan entry's
                // stamp is a claim about when something last happened.
                status.StatusDetail = status.HoverLines.Count > 0 ? status.HoverLines[0] : null;
                rows.Add(new SessionManager.ScanEntry(KeyFor(a.Id), status, a.LastActivity));
            }
            return rows;
        }

        // The hover's lines with the company's name last, when there is one to add.
        internal static IReadOnlyList<string> WithCompany(IReadOnlyList<string> lines, string? company) =>
            string.IsNullOrEmpty(company) ? lines : lines.Append(company).ToList();
    }

    // CB-524: the machine Paperclip itself runs on, as a phone should name it. Derived from the configured
    // paperclipUrl by the smallest rule that is right: a loopback address (localhost, 127.x.x.x, ::1, 0.0.0.0)
    // means Paperclip runs on this desktop, so it is this desktop's own name (the one it pairs under); anything
    // else is the URL's host as written (a LAN name or address). No URL, or one that does not parse, is null and
    // the phone keeps naming the relaying desktop. It asks Paperclip for nothing.
    internal static class PaperclipHost
    {
        internal static string? Of(string? url, string thisMachine)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            var text = url.Contains("://", StringComparison.Ordinal) ? url.Trim() : "http://" + url.Trim();
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return null;
            var host = uri.Host.Trim('[', ']');
            var loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host == "0.0.0.0" || host == "::1" || host == "::"
                || (System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip));
            var name = loopback ? thisMachine : host;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        internal static string? Current() => Of(OrbweaverSettings.PaperclipUrl, MachineNames.Mine());

        // CB-578: does Paperclip run on this desktop? True for a loopback host, for one of this machine's own network
        // addresses, or for its own host name (the mini reaches its own Paperclip at its LAN address, not localhost).
        // No URL, or one that does not parse, is true: the unconfigured behaviour is unchanged (the desktop relays its
        // Paperclip rows as before), since nothing says Paperclip is elsewhere. Pure: the machine's names and addresses
        // are passed in.
        internal static bool IsLocal(string? url, IEnumerable<string> machineNames, IEnumerable<System.Net.IPAddress> machineAddresses)
        {
            if (string.IsNullOrWhiteSpace(url)) return true;
            var text = url.Contains("://", StringComparison.Ordinal) ? url.Trim() : "http://" + url.Trim();
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return true;
            var host = uri.Host.Trim('[', ']');
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "0.0.0.0" || host == "::") return true;
            if (System.Net.IPAddress.TryParse(host, out var ip))
                return System.Net.IPAddress.IsLoopback(ip) || machineAddresses.Any(a => a.Equals(ip));
            return machineNames.Any(n => !string.IsNullOrWhiteSpace(n)
                && (host.Equals(n.Trim(), StringComparison.OrdinalIgnoreCase)
                    || host.Equals(n.Trim() + ".local", StringComparison.OrdinalIgnoreCase)));
        }

        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage] // the real host names and network interfaces
        internal static bool IsLocalNow()
        {
            var addresses = new List<System.Net.IPAddress>();
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var u in nic.GetIPProperties().UnicastAddresses) addresses.Add(u.Address);
            }
            catch (Exception) { }
            string env;
            try { env = Environment.MachineName; } catch (Exception) { env = ""; }
            return IsLocal(OrbweaverSettings.PaperclipUrl, [MachineNames.Mine(), env], addresses);
        }
    }

    // The tooltip's lines, in the plan's order, each omitted when empty (plan
    // 2.7): need titles; mark reason; task; activity; how long it has been
    // running; the last result and when; spend against the monthly cap.
    // Composed here rather than in the orb so the time-relative parts are
    // computed at scan time (every two seconds) and the order is one test.
    internal static class PaperclipHover
    {
        internal static IReadOnlyList<string> Lines(PaperclipAgent a, DateTime now)
        {
            var lines = new List<string>();
            foreach (var n in a.Needs) lines.Add(n.Title);
            if (a.Mark != PaperclipMark.None && !string.IsNullOrEmpty(a.MarkReason)) lines.Add(a.MarkReason!);
            if (!string.IsNullOrEmpty(a.Task)) lines.Add(a.Task!);
            if (!string.IsNullOrEmpty(a.Activity)) lines.Add(a.Activity!);
            if (a.State == "generating" && a.RunStarted is { } started)
                lines.Add("running for " + Span(now - started));
            // The time is the newest finished run's own finishedAt. LastActivity
            // includes a live run's start, so using it would print an in-flight
            // run's start as when the previous one ended. With no finishedAt the
            // result is printed with no time.
            if (!string.IsNullOrEmpty(a.LastResult) && a.State != "generating"
                && !(a.MarkReason?.StartsWith("Last run", StringComparison.Ordinal) ?? false))
                lines.Add(a.LastRunFinished is { } done
                    ? $"last run {a.LastResult} {Ago(now - done)}"
                    : $"last run {a.LastResult}");
            if (a.BudgetPercent != null)
                lines.Add($"{Money(a.SpentCents)} of {Money(a.BudgetCapCents)} this month");
            return lines;
        }

        // "45 s", "3 m", "2 h", "4 d": the largest whole unit, never fractional.
        internal static string Span(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            if (t.TotalMinutes < 1) return $"{(int)t.TotalSeconds} s";
            if (t.TotalHours < 1) return $"{(int)t.TotalMinutes} m";
            if (t.TotalDays < 1) return $"{(int)t.TotalHours} h";
            return $"{(int)t.TotalDays} d";
        }

        internal static string Ago(TimeSpan t) => t.TotalSeconds < 5 ? "just now" : Span(t) + " ago";

        internal static string Money(long cents) =>
            "$" + (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
    }
}
