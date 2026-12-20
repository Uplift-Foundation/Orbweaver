using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Orbweaver
{
    // What the app remembers of a Paperclip company between launches, so a key that
    // is refused (or a Paperclip that is unreachable) at the very first poll after a
    // restart still draws the company, dimmed, with the reason, instead of drawing
    // nothing. The product promise is "orbs dim and one line says Reconnect, never a
    // silent disappearance"; without a snapshot there was nothing to dim.
    //
    // Only what is needed to draw sleeping orbs: ids, names, roles, titles, who
    // reports to whom, and the issue prefix the page URLs are made of. Deliberately
    // not the key, a task, spend, an error reason or an adapter setting (which
    // carries local paths). It is a cache of a picture, not of Paperclip's data.
    internal sealed record RosterAgent(string Id, string Name, string Role, string Title, string? ReportsTo);

    // CB-459: one company's part of the picture. Name is what the hover ends with when several are drawn.
    internal sealed record RosterCompany(string CompanyId, string Name, string IssuePrefix, List<RosterAgent> Agents);

    // Every company the key could see at the last live read. The file used to hold exactly one company, flat:
    // CompanyId, IssuePrefix and Agents at the top level. Those three are still read, so a file written before
    // CB-459 loads as one company, and are never written (null is skipped), so the next live save is the new shape.
    internal sealed record RosterFile(string Url, DateTime SavedUtc, List<RosterCompany>? Companies,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CompanyId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IssuePrefix = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<RosterAgent>? Agents = null);

    // The seam. The app's one is a private file beside the settings
    // (FileRosterStore); the suites hand over an in-memory one or a scratch directory.
    internal interface IRosterStore
    {
        RosterFile? Load();
        // True when the roster reached the store; false when the write was lost (the store never throws).
        bool Save(RosterFile roster);
        void Delete();
    }

    internal sealed class NullRosterStore : IRosterStore
    {
        public RosterFile? Load() => null;
        public bool Save(RosterFile roster) => true;
        public void Delete() { }
    }

    internal static class PaperclipRoster
    {
        internal static string Normalise(string url) => url.Trim().TrimEnd('/').ToLowerInvariant();

        // The companies in a file, whichever shape it was written in. An old single-company file is one company
        // with no name; a file in neither shape is none.
        internal static IReadOnlyList<RosterCompany> CompaniesOf(RosterFile f) =>
            f.Companies is { } list ? list.Where(c => c is not null && c.Agents is not null).ToList()
            : f.Agents is { } agents ? new[] { new RosterCompany(f.CompanyId ?? "", "", f.IssuePrefix ?? "", agents) }
            : Array.Empty<RosterCompany>();

        // The live picture as a file: every listed company, in the list's order, with the agents stamped with it.
        // `read` names the companies that were actually read this tick (null: all of them). One that was not keeps
        // its agents from `held`, the file as it was, so a company whose read failed is not remembered as empty.
        internal static RosterFile FromLive(string baseUrl, IReadOnlyList<PaperclipApi.Company> companies,
            IReadOnlyList<PaperclipAgent> agents, DateTime now,
            IReadOnlySet<string>? read = null, RosterFile? held = null) =>
            new(Normalise(baseUrl), now, companies.Select(c => new RosterCompany(c.Id, c.Name, c.IssuePrefix,
                read is null || read.Contains(c.Id)
                    ? agents.Where(a => a.CompanyId == c.Id)
                        .Select(a => new RosterAgent(a.Id, a.Name, a.Role, a.Title, a.ReportsTo)).ToList()
                    : HeldAgents(held, baseUrl, c.Id))).ToList());

        // What the file on disk says of one company, if it is this address's file; otherwise nothing.
        private static List<RosterAgent> HeldAgents(RosterFile? held, string baseUrl, string companyId) =>
            held is not null && held.Url == Normalise(baseUrl)
                ? CompaniesOf(held).FirstOrDefault(c => c.CompanyId == companyId)?.Agents
                    .Where(a => a is not null && !string.IsNullOrEmpty(a.Id)).ToList() ?? new List<RosterAgent>()
                : new List<RosterAgent>();

        // What decides whether the file needs rewriting: everything but the time.
        internal static string Signature(RosterFile f) =>
            f.Url + "\n" + string.Join("\n", CompaniesOf(f).Select(c =>
                c.CompanyId + "|" + c.Name + "|" + c.IssuePrefix + "\n"
                + string.Join("\n", c.Agents.Select(a => $"{a.Id}|{a.Name}|{a.Role}|{a.Title}|{a.ReportsTo}"))));

        // The file's rows as sleeping orbs: idle, no mark, no ring, nothing waiting.
        // The scan parks them and says why. LastActivity is when the picture was
        // saved, never now, so the stamp stays a true claim about the data. Each row
        // carries its company, so a remembered orb folds into its own company's lead.
        internal static IReadOnlyList<PaperclipAgent> Rows(RosterFile f, string baseUrl) =>
            CompaniesOf(f).SelectMany(c => c.Agents.Select(a => new PaperclipAgent(
                a.Id, a.Name, a.Role, a.Title, "idle", a.ReportsTo, "",
                "idle", PaperclipMark.None, null, Array.Empty<PaperclipNeed>(), null, null, null, null, null,
                f.SavedUtc, PaperclipApi.AgentUrl(baseUrl, c.IssuePrefix, a.Id), true,
                CompanyId: c.CompanyId.Length > 0 ? c.CompanyId : null,
                CompanyName: c.Name.Length > 0 ? c.Name : null))).ToList();

        // The rows to draw before the first successful read, if the file is for this
        // address. A file for another is stale and is removed: switching address
        // forgets the old picture. Every company is drawn, so the company is not matched.
        internal static IReadOnlyList<PaperclipAgent> Remembered(IRosterStore store, string baseUrl, out RosterFile? file)
        {
            file = null;
            RosterFile? loaded;
            try { loaded = store.Load(); }
            catch { return Array.Empty<PaperclipAgent>(); }
            if (loaded is null || CompaniesOf(loaded).Count == 0) return Array.Empty<PaperclipAgent>();

            if (loaded.Url != Normalise(baseUrl))
            {
                try { store.Delete(); } catch { }
                return Array.Empty<PaperclipAgent>();
            }

            // A row with no id cannot be drawn or keyed; the rest are kept. Read into the new shape, so the
            // signature compared with the first live save is the new shape's too.
            loaded = new RosterFile(loaded.Url, loaded.SavedUtc, CompaniesOf(loaded).Select(c => c with
            {
                CompanyId = c.CompanyId ?? "", Name = c.Name ?? "", IssuePrefix = c.IssuePrefix ?? "",
                Agents = c.Agents.Where(a => a is not null && !string.IsNullOrEmpty(a.Id)).ToList(),
            }).ToList());
            file = loaded;
            return Rows(loaded, baseUrl);
        }
    }
}
