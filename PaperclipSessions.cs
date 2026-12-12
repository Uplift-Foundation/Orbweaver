using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // Binding types for the Paperclip arm (CB-421). Names and shapes are fixed
    // by docs/plans/paperclip-orbs-plan.md section 2.1 so the packages that
    // build on them (relay, orb drawing, wiring) compile in parallel; the
    // bodies are package A's.
    public enum PaperclipMark { None, Broke, Paused, OverBudget }

    internal enum PaperclipLink { Off, Connecting, Connected, NeedsReconnect, Unreachable }

    // One thing that needs a person. Kind is "approval", "action", "runtime" or "blocked".
    internal sealed record PaperclipNeed(
        string Kind,
        string Id,
        string Title,
        string Url,
        // What a person needs to tell two of one kind apart, and when it was raised
        // (and, for a tool action, when Paperclip lets it lapse). All optional.
        string? Summary = null,
        DateTime? CreatedAt = null,
        DateTime? ExpiresAt = null,
        // CB-428: what a phone's prompt calls it ("Hire", "Budget override", "Strategy", "Approval",
        // "Tool action"). Null on a need no prompt is minted for.
        string? Tool = null,
        // CB-442: a runtime permission request is answered on its run, with the turn it was raised in.
        string? RunId = null,
        string? TurnId = null,
        // CB-450: the seq of a runtime request's created event, where a confirming read of its run starts.
        long? Seq = null,
        // CB-459: the company the need was raised in, so an answer goes to that company's actions. Stamped by
        // StepAllAsync; null on a need built before the stamp (a test's, or a remembered one), which the router
        // looks up in the snapshot instead.
        string? CompanyId = null,
        string? CompanyName = null);

    internal sealed record PaperclipAgent(
        string Id, string Name, string Role, string Title,
        string Status, string? ReportsTo, string AdapterType,
        string State,                       // "idle" | "generating" | "waiting"
        PaperclipMark Mark, string? MarkReason,
        IReadOnlyList<PaperclipNeed> Needs, // empty unless waiting
        string? Task, string? Activity,
        DateTime? RunStarted, string? LastResult,
        int? BudgetPercent,                 // null = draw no ring
        DateTime LastActivity, string Url,
        bool Sleeping,
        int? RunPid = null, string? RunSessionId = null,
        long BudgetCapCents = 0, long SpentCents = 0,   // the hover's "$0.26 of $50.00"
        DateTime? LastRunFinished = null,   // the newest finished run's own finishedAt, for "last run … ago"
        string? AvatarUrl = null,           // Paperclip's path to the picture (CB-445), a cache key
        string? AvatarFile = null,          // the cached picture, once fetched; null draws initials
        string? CompanyId = null,           // CB-459: whose agent this is, stamped by StepAllAsync
        string? CompanyName = null);        // ...and the name the hover ends with when several are drawn

    // The poll loop (plan 2.5), shaped after ClaudeCloudSessions: a volatile
    // snapshot replaced whole, a pure StepAsync that takes its transport and
    // clock as arguments so every branch is a unit test, and a loop around it
    // that is only a `while` and a delay.
    internal static class PaperclipSessions
    {
        private static readonly object Gate = new();
        private static volatile IReadOnlyList<PaperclipAgent> _snapshot = Array.Empty<PaperclipAgent>();
        private static volatile PaperclipLink _link = PaperclipLink.Off;
        private static volatile string _statusText = "Paperclip is switched off.";
        private static CancellationTokenSource? _cts;

        // Every agent, unfolded; empty unless enabled.
        public static IReadOnlyList<PaperclipAgent> Snapshot() => _snapshot;

        internal static PaperclipLink Link => _link;

        internal static string StatusText => _statusText;

        // Where the loop reads its configuration. Defaults to "off"; the
        // settings wiring replaces it, so this file never reads settings.
        internal static Func<PaperclipConfig> ConfigSource { get; set; } = () => PaperclipConfig.Off;

        // Raised (from the poll loop's thread) when a publish changes anything
        // the orbs draw, so the scan can run now instead of at its next tick.
        // Never raised for an unchanged snapshot, so a healthy idle company adds
        // no scans.
        internal static event Action? Changed;

        // True while what is published is the remembered picture of the company, not
        // a live read: the scan draws every such row parked, with the link's reason.
        private static volatile bool _remembered;
        internal static bool Remembered => _remembered;

        // Where the roster is kept between launches. The app wires a file beside the
        // settings; nothing here reads settings (the probe compiles this file).
        internal static IRosterStore RosterStore { get; set; } = new NullRosterStore();

        private static string _lastRosterSignature = "";

        private static string _lastDraw = "";

        // Everything the orbs draw, and nothing that merely moves with the clock
        // (the hover's "running for 3 m" is recomputed on every scan anyway).
        internal static string DrawSignature(IReadOnlyList<PaperclipAgent> agents, PaperclipLink link, string status)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(link).Append('\u001f').Append(status);
            foreach (var a in agents)
            {
                sb.Append('\n').Append(a.Id).Append('|').Append(a.Name).Append('|').Append(a.ReportsTo)
                  .Append('|').Append(a.State).Append('|').Append(a.Mark).Append('|').Append(a.MarkReason)
                  .Append('|').Append(a.BudgetPercent).Append('|').Append(a.SpentCents).Append('|').Append(a.Sleeping)
                  .Append('|').Append(a.Task).Append('|').Append(a.Activity).Append('|').Append(a.LastResult)
                  .Append('|').Append(a.Url).Append('|').Append(a.AvatarFile);
                foreach (var n in a.Needs) sb.Append('|').Append(n.Kind).Append(':').Append(n.Id).Append(':').Append(n.Title).Append(':').Append(n.Url);
            }
            return sb.ToString();
        }

        // The one way the loop publishes. Sets what Snapshot, Link and StatusText
        // read, and raises Changed only when what is drawn is different.
        internal static void Publish(IReadOnlyList<PaperclipAgent> agents, PaperclipLink link, string status,
            bool remembered = false)
        {
            var signature = DrawSignature(agents, link, status) + (remembered ? "\nremembered" : "");
            _remembered = remembered;
            bool changed;
            // The snapshot and the mark that says when it was published go in together,
            // so a scan that reads one reads the other (CB-425).
            lock (PubGate)
            {
                _snapshot = agents;
                changed = signature != _lastDraw;
                if (changed)
                {
                    _lastDraw = signature;
                    MarkChanged(DateTime.UtcNow);
                }
            }
            _link = link;
            _statusText = status;
            if (changed) Changed?.Invoke();
        }

        // The poll's own live runs, newest finished runs and blocked tasks, as the chat panel
        // needs them to choose which task's thread to show (plan 2.2, rungs 1 to 3). A snapshot
        // replaced whole by PublishStep; nothing reads it back out of the poll's state.
        internal sealed record ChatView(
            IReadOnlyList<PaperclipApi.RawLiveRun> Live,
            IReadOnlyList<PaperclipApi.RawRun> Runs,
            IReadOnlyList<PaperclipApi.RawIssue> Blocked);

        private static volatile ChatView _chatView = new(
            Array.Empty<PaperclipApi.RawLiveRun>(), Array.Empty<PaperclipApi.RawRun>(), Array.Empty<PaperclipApi.RawIssue>());

        internal static ChatView CurrentChatView => _chatView;

        internal static void SetChatViewForTests(ChatView view) => _chatView = view;

        private static readonly object ChatGate = new();
        private static PaperclipHttp? _chatHttp;
        private static string _chatKey = "", _chatUrl = "";

        // The client the open chat panel's feed reads with, and the company that agent is in (CB-459: every
        // company is drawn, so the company is the agent's own, read off the snapshot). One client per key and
        // address, rebuilt when either moves; null while Paperclip is off or the agent is not in the snapshot.
        // A client of its own rather than the actions' one: the feed reads every few seconds and the actions'
        // client logs every success, which would be a line per read.
        internal static (IPaperclipApi Api, string CompanyId)? LiveChatApi(string agentId)
        {
            var cfg = ConfigSource();
            if (!cfg.Enabled) return null;
            if (CompanyOfAgent(_snapshot, agentId) is not { } company) return null;
            lock (ChatGate)
            {
                if (_chatHttp == null || cfg.Key != _chatKey || cfg.BaseUrl != _chatUrl)
                {
                    _chatHttp?.Dispose();
                    _chatHttp = new PaperclipHttp(cfg.BaseUrl, cfg.Key, log: PaperclipHttp.DefaultLog, logSuccess: false);
                    _chatKey = cfg.Key; _chatUrl = cfg.BaseUrl;
                }
                return (_chatHttp, company);
            }
        }

        // The company an agent belongs to in a snapshot, or null when it is not there or was never stamped.
        internal static string? CompanyOfAgent(IReadOnlyList<PaperclipAgent> snapshot, string agentId) =>
            snapshot.FirstOrDefault(a => a.Id == agentId)?.CompanyId is { Length: > 0 } c ? c : null;

        // The company a need was raised in: its own stamp, else the stamp on the same need in the snapshot.
        internal static string? CompanyOfNeed(IReadOnlyList<PaperclipAgent> snapshot, PaperclipNeed need)
        {
            if (!string.IsNullOrEmpty(need.CompanyId)) return need.CompanyId;
            foreach (var a in snapshot)
                foreach (var n in a.Needs)
                    if (n.Kind == need.Kind && n.Id == need.Id && !string.IsNullOrEmpty(n.CompanyId)) return n.CompanyId;
            return null;
        }

        // What the loop publishes after a step. A live snapshot is published (and the roster remembered if it
        // changed). Before the first successful read, the remembered rows stand in, parked with the link's own
        // words, so a refused key or an unreachable host at the first poll after a launch dims every company
        // instead of drawing nothing. Once a live snapshot exists the remembered ones are never used again.
        internal static void PublishStep(MultiState st, PaperclipConfig cfg,
            IReadOnlyList<PaperclipAgent> remembered, IRosterStore store, DateTime now)
        {
            // CB-443: what an open chat panel reads to pick its task, read-only and replaced whole. CB-459: the
            // union of every company's, since a run, a finished run or a blocked task names its own agent.
            _chatView = ChatViewOf(st);
            if (st.Published is { } live)
            {
                Publish(live, st.Link, st.Status);
                RememberRoster(live, st, cfg, store, now);
            }
            else if (remembered.Count > 0)
                Publish(remembered, st.Link, st.Status, remembered: true);
            else
                Publish(Array.Empty<PaperclipAgent>(), st.Link, st.Status);
        }

        internal static ChatView ChatViewOf(MultiState st)
        {
            var polls = st.PerCompany?.Values ?? Enumerable.Empty<PollState>();
            return new ChatView(
                polls.SelectMany(p => p.LiveRuns ?? Array.Empty<PaperclipApi.RawLiveRun>()).ToList(),
                polls.SelectMany(p => p.Runs ?? Array.Empty<PaperclipApi.RawRun>()).ToList(),
                polls.SelectMany(p => p.Blocked ?? Array.Empty<PaperclipApi.RawIssue>()).ToList());
        }

        // Written only when the roster changed: a healthy Paperclip costs no writes.
        private static void RememberRoster(IReadOnlyList<PaperclipAgent> live, MultiState st, PaperclipConfig cfg,
            IRosterStore store, DateTime now)
        {
            if (st.Companies is not { Count: > 0 } companies) return;
            // A company with no live read this tick (its first read failed while another's worked) keeps what was
            // remembered of it, or its agents would be written away and the next launch with the host down would
            // draw nothing for it. The file is read only then: a healthy Paperclip still costs no reads.
            var read = companies.Where(c => st.PerCompany?.GetValueOrDefault(c.Id)?.Published != null)
                .Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            RosterFile? held = null;
            if (read.Count < companies.Count)
                try { held = store.Load(); } catch { }
            var file = PaperclipRoster.FromLive(cfg.BaseUrl, companies, live, now, read, held);
            var signature = PaperclipRoster.Signature(file);
            if (signature == _lastRosterSignature) return;
            // Taken only once the save landed: a write lost to an IO error is tried again at the
            // next poll instead of being counted as written until some agent changes (CB-451).
            if (store.Save(file)) _lastRosterSignature = signature;
        }

        // The picture to draw before the loop's first read, and the signature of what
        // is on disk so an identical live roster is not rewritten.
        internal static IReadOnlyList<PaperclipAgent> LoadRemembered(PaperclipConfig cfg, IRosterStore store)
        {
            var rows = PaperclipRoster.Remembered(store, cfg.BaseUrl, out var file);
            _lastRosterSignature = file is null ? "" : PaperclipRoster.Signature(file);
            return rows;
        }

        // Removed on Disconnect and when the address changes.
        internal static void ForgetRoster()
        {
            _lastRosterSignature = "";
            try { RosterStore.Delete(); } catch { }
        }

        // The seam every downstream test uses, as ClaudeCloudSessions has.
        internal static void SetSnapshotForTests(IReadOnlyList<PaperclipAgent> agents)
        {
            lock (PubGate) _snapshot = agents;
        }

        internal static void SetLinkForTests(PaperclipLink link, string statusText)
        {
            _link = link;
            _statusText = statusText;
        }

        // ---- how long a change takes to reach the orbs (CB-425) --------------------

        // When the poll published the earliest change no orb update has drawn yet.
        // Published together with the snapshot it belongs to (under PubGate), and
        // taken together with it: a scan that took the mark at the start of its pass
        // and read the snapshot later lost the line whenever a poll published in
        // between (the new state was drawn with no mark to report).
        private static readonly object PubGate = new();
        private static long _changedTicks;

        internal static void MarkChanged(DateTime nowUtc) =>
            Interlocked.CompareExchange(ref _changedTicks, nowUtc.Ticks, 0);

        internal static DateTime? TakeChangeSeen()
        {
            lock (PubGate)
            {
                var t = Interlocked.Exchange(ref _changedTicks, 0);
                return t == 0 ? null : new DateTime(t, DateTimeKind.Utc);
            }
        }

        // The snapshot to draw and the earliest change published since the last
        // draw, read as one: the mark is never older or newer than its snapshot.
        internal static (IReadOnlyList<PaperclipAgent> Agents, DateTime? Seen) TakeSnapshotAndSeen()
        {
            lock (PubGate)
            {
                var t = Interlocked.Exchange(ref _changedTicks, 0);
                return (_snapshot, t == 0 ? null : new DateTime(t, DateTimeKind.Utc));
            }
        }

        // ---- answering in place (CB-427) -------------------------------------

        // Wakes the loop now and makes its next step re-read everything, so an
        // answer given in the flyout is seen at once rather than at the next
        // tick. Safe from any thread; a nudge with no loop running is dropped.
        private static readonly SemaphoreSlim NudgeSignal = new(0, 1);
        private static int _nudgePending;

        internal static void PollNow()
        {
            Interlocked.Exchange(ref _nudgePending, 1);
            try { NudgeSignal.Release(); } catch (SemaphoreFullException) { }
        }

        // True once per PollNow, however many were asked for.
        internal static bool TakeNudge() => Interlocked.Exchange(ref _nudgePending, 0) == 1;

        // What a nudge does to the loop's memory: both cadences come due, and a
        // backoff is not waited out. The last answers are kept so a failed read
        // still has something to publish.
        internal static PollState Nudged(PollState st) =>
            st with { LastFast = null, LastSlow = null, NextAttempt = null };

        // The delay between ticks, cut short by PollNow. Returns true when it was
        // cut short. A wake with no nudge behind it (the signal can outlive the
        // nudge that raised it) is ignored and the rest of the wait is served.
        internal static async Task<bool> WaitAsync(TimeSpan wait, CancellationToken ct)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                if (TakeNudge()) { DrainSignal(); return true; }
                var left = wait - clock.Elapsed;
                if (left <= TimeSpan.Zero) return false;
                if (!await NudgeSignal.WaitAsync(left, ct).ConfigureAwait(false)) return false;
            }
        }

        private static void DrainSignal() { NudgeSignal.Wait(0); }

        // The actions the flyout and the menu make, bound to the live key. CB-459: one router over every company,
        // which hands each call to that company's own PaperclipActions; rebuilt only when the key or the address
        // moves, as the poll's own client is; null while Paperclip is switched off.
        // An approve runs a tool inside the call (3.4 s measured), so an answer gets
        // far more than the poll's 5 s: a timeout there would say "can't reach"
        // after Paperclip had in fact approved.
        internal static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(20);

        private static readonly object ActionsGate = new();
        private static PaperclipCompanyRouter? _actions;
        private static PaperclipHttp? _actionsHttp;
        private static string _actionsKey = "", _actionsUrl = "";

        private static volatile IPaperclipActions? _actionsOverride;

        // The seam the flyout, the menu and the phone's answers call. Settable, like
        // RosterStore, so a suite can hand it a fake; otherwise the live one.
        internal static IPaperclipActions? Actions
        {
            get => _actionsOverride ?? LiveActions();
            set => _actionsOverride = value;
        }

        internal static IPaperclipActions? LiveActions()
        {
            var cfg = ConfigSource();
            if (!cfg.Enabled) return null;
            lock (ActionsGate)
            {
                if (_actions == null || cfg.Key != _actionsKey || cfg.BaseUrl != _actionsUrl)
                {
                    _actionsHttp?.Dispose();
                    var http = new PaperclipHttp(cfg.BaseUrl, cfg.Key, timeout: ActionTimeout, log: PaperclipHttp.DefaultLog, logSuccess: true);
                    _actionsHttp = http;
                    _actions = new PaperclipCompanyRouter(company => new PaperclipActions(http, company), Snapshot);
                    _actionsKey = cfg.Key; _actionsUrl = cfg.BaseUrl;
                }
                return _actions;
            }
        }

        // The last Wake pressed on this desktop, per agent. A Wake that fails at
        // once is an event the person caused, so it must not also raise a "broke"
        // alarm on a phone (plan 13.2); BrokeTransitions reads these times.
        private static readonly object WakeGate = new();
        private static readonly Dictionary<string, DateTime> _wakes = new();

        internal static void NoteWake(string agentId, DateTime now)
        {
            lock (WakeGate) _wakes[agentId] = now;
        }

        // Whether a Wake was pressed on this desktop for this agent within the last
        // 30 s: a Broke that follows it is the person's own doing, not news.
        internal static readonly TimeSpan OwnWakeWindow = TimeSpan.FromSeconds(30);

        internal static bool WokeRecently(string agentId, DateTimeOffset now)
        {
            lock (WakeGate)
                return _wakes.TryGetValue(agentId, out var at) && now.UtcDateTime - at >= TimeSpan.Zero
                    && now.UtcDateTime - at <= OwnWakeWindow;
        }

        internal static IReadOnlyDictionary<string, DateTime> Wakes()
        {
            lock (WakeGate) return new Dictionary<string, DateTime>(_wakes);
        }

        // ---- cadences and wording -------------------------------------------

        internal static readonly TimeSpan FastEvery = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan SlowEvery = TimeSpan.FromSeconds(4);
        internal static readonly TimeSpan DisconnectGrace = TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan ExpiryWarning = TimeSpan.FromDays(3);
        internal static readonly TimeSpan[] Backoff =
        {
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
            TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30),
        };

        internal sealed record PaperclipConfig(
            bool Enabled, string BaseUrl, string CompanyId, string Key, DateTime? KeyExpires, string Sleeping)
        {
            internal static readonly PaperclipConfig Off = new(false, "", "", "", null, "fold");
        }

        // Everything the loop remembers between ticks.
        internal sealed record PollState(
            string CompanyId = "",
            string IssuePrefix = "",
            DateTime? LastFast = null,
            DateTime? LastSlow = null,
            IReadOnlyList<PaperclipApi.RawAgent>? Agents = null,
            IReadOnlyList<PaperclipApi.RawLiveRun>? LiveRuns = null,
            IReadOnlyList<PaperclipApi.RawRun>? Runs = null,
            IReadOnlyList<PaperclipApi.RawApproval>? Approvals = null,
            IReadOnlyList<PaperclipApi.RawActionRequest>? Actions = null,
            IReadOnlyList<PaperclipApi.RawIssue>? Blocked = null,
            IReadOnlyDictionary<string, DateTime?>? Heartbeats = null,
            IReadOnlyDictionary<string, string>? TaskTitles = null,
            IReadOnlyDictionary<string, DateTime>? AwakeStamps = null,
            IReadOnlyList<PaperclipAgent>? Published = null,
            int Failures = 0,
            DateTime? FailingSince = null,
            DateTime? NextAttempt = null,
            PaperclipLink Link = PaperclipLink.Connecting,
            string Status = "Connecting to Paperclip…",
            bool NeedRuns = true,
            IReadOnlyList<string>? Degraded = null,
            // CB-442: per running run, what its events said last time and whether that reading is already a tick old.
            IReadOnlyDictionary<string, (IReadOnlyList<PaperclipApi.RawRuntimeRequest> Requests, bool Stale)>? RuntimeByRun = null,
            // The last message a per-run events fault logged, so one odd body is one line, not one per tick.
            string? RuntimeFault = null,
            // CB-446: per running run, the folded state of its events so far, so a read asks only for what came after
            // the last seq seen. Forgotten with the run.
            IReadOnlyDictionary<string, PaperclipApi.RuntimeFold>? RuntimeFolds = null)
        {
            internal static readonly PollState Initial = new();
        }

        internal sealed record StepResult(PollState Next, TimeSpan Wait);

        // CB-446: the events route's page, and a ceiling on pages per run per tick so one enormous run cannot hold a
        // tick; what is not reached resumes from the last seq next tick.
        internal const int EventPageSize = 500;
        internal const int MaxEventPages = 200;

        private static string CompanyPath(PollState st, string tail) => $"/api/companies/{st.CompanyId}/{tail}";

        // One tick. Calls only what this tick is due for (2 s: agents and
        // live-runs; 4 s: approvals, tool action requests, blocked issues; runs
        // when something moved), composes, and reports. A 401/403 on anything
        // means reconnect and keeps the snapshot; anything else is a failure
        // that backs off and, past the grace, says unreachable. Never throws
        // for a transport failure.
        internal static async Task<StepResult> StepAsync(
            IPaperclipApi api, PaperclipConfig cfg, PollState st, DateTime now, CancellationToken ct,
            Action<string>? log = null, PaperclipPictureCache? pictures = null, int maxEventPages = MaxEventPages)
        {
            if (!cfg.Enabled)
                return new StepResult(PollState.Initial with { Link = PaperclipLink.Off, Status = "Paperclip is switched off." }, FastEvery);

            if (st.NextAttempt is { } next && now < next)
                return new StepResult(st, next - now);

            if (st.CompanyId != cfg.CompanyId)
                st = PollState.Initial with { CompanyId = cfg.CompanyId, Link = PaperclipLink.Connecting };

            var fast = st.LastFast == null || now - st.LastFast >= FastEvery;
            var slow = st.LastSlow == null || now - st.LastSlow >= SlowEvery;

            var agents = st.Agents; var live = st.LiveRuns; var runs = st.Runs;
            var approvals = st.Approvals; var actions = st.Actions; var blocked = st.Blocked;
            var heartbeats = st.Heartbeats; var tasks = st.TaskTitles ?? new Dictionary<string, string>();
            var needRuns = st.NeedRuns;
            PaperclipHttpKind? firstFailure = null; string? failureDetail = null;

            void Note(PaperclipResponse r)
            {
                if (firstFailure == null || r.Kind == PaperclipHttpKind.Unauthorized)
                {
                    firstFailure = r.Kind; failureDetail = r.Detail;
                }
            }

            // The issue prefix is what every page URL is made of, and it is on the
            // company row, so it is read once per company, not per tick.
            var prefix = st.IssuePrefix;
            if (prefix.Length == 0)
            {
                var co = await api.GetAsync("/api/companies", ct).ConfigureAwait(false);
                if (co.IsOk)
                    prefix = PaperclipApi.ParseCompanies(co.Body).FirstOrDefault(c => c.Id == cfg.CompanyId)?.IssuePrefix ?? "";
                else Note(co);
            }
            st = st with { IssuePrefix = prefix };

            if (fast)
            {
                var a = await api.GetAsync(CompanyPath(st, "agents"), ct).ConfigureAwait(false);
                if (a.IsOk)
                {
                    agents = PaperclipApi.ParseAgents(a.Body);
                    var hb = agents.ToDictionary(x => x.Id, x => x.LastHeartbeatAt);
                    if (heartbeats == null || hb.Any(k => !heartbeats.TryGetValue(k.Key, out var v) || v != k.Value))
                        needRuns = true;
                    heartbeats = hb;
                }
                else Note(a);

                var l = await api.GetAsync(CompanyPath(st, "live-runs"), ct).ConfigureAwait(false);
                if (l.IsOk)
                {
                    live = PaperclipApi.ParseLiveRuns(l.Body);
                    if (live.Count > 0) needRuns = true;
                }
                else Note(l);
            }

            // Approvals, tool action requests and blocked issues are optional: the
            // link is "connected" when the company and agents reads succeed. A 404
            // means this Paperclip has no such route, so the list is empty; any
            // other failure keeps the last answer and is named in the status line,
            // never a link failure. Only a refused key (401/403) means reconnect.
            var degraded = new List<string>();
            if (slow)
            {
                var ap = await api.GetAsync(CompanyPath(st, "approvals?status=pending"), ct).ConfigureAwait(false);
                if (ap.IsOk) approvals = PaperclipApi.ParseApprovals(ap.Body).Where(x => x.Status is "pending" or "").ToList();
                else if (ap.Kind == PaperclipHttpKind.NotFound) approvals = Array.Empty<PaperclipApi.RawApproval>();
                else if (ap.Kind == PaperclipHttpKind.Unauthorized) Note(ap);
                else degraded.Add("approvals");

                var ac = await api.GetAsync(CompanyPath(st, "tools/action-requests"), ct).ConfigureAwait(false);
                if (ac.IsOk) actions = PaperclipApi.ParseActionRequests(ac.Body);
                else if (ac.Kind == PaperclipHttpKind.NotFound) actions = Array.Empty<PaperclipApi.RawActionRequest>();
                else if (ac.Kind == PaperclipHttpKind.Unauthorized) Note(ac);
                else degraded.Add("tool actions");

                var bl = await api.GetAsync(CompanyPath(st, "issues?status=blocked"), ct).ConfigureAwait(false);
                if (bl.IsOk) blocked = PaperclipApi.ParseIssues(bl.Body);
                else if (bl.Kind == PaperclipHttpKind.NotFound) blocked = Array.Empty<PaperclipApi.RawIssue>();
                else if (bl.Kind == PaperclipHttpKind.Unauthorized) Note(bl);
                else degraded.Add("blocked tasks");
            }
            else if (st.Degraded is { Count: > 0 }) degraded.AddRange(st.Degraded);

            if (needRuns && (fast || slow) && firstFailure == null)
            {
                var r = await api.GetAsync(CompanyPath(st, "heartbeat-runs?limit=20"), ct).ConfigureAwait(false);
                if (r.IsOk) { runs = PaperclipApi.ParseRuns(r.Body); needRuns = false; }
                else if (r.Kind == PaperclipHttpKind.Unauthorized) Note(r);
                else degraded.Add("recent runs");
            }

            // The hover's task line, only for an issue a live run names that is
            // not yet known. The filter value is assumed (plan 2.5); on failure
            // there is simply no task line, and it is not a link failure.
            var unknown = (live ?? Array.Empty<PaperclipApi.RawLiveRun>())
                .Select(x => x.IssueId).Where(i => i != null && !tasks.ContainsKey(i!)).Distinct().ToList();
            if (unknown.Count > 0 && firstFailure == null)
            {
                var t = await api.GetAsync(CompanyPath(st, "issues?status=in_progress"), ct).ConfigureAwait(false);
                if (t.IsOk)
                {
                    var map = tasks.ToDictionary(k => k.Key, k => k.Value);
                    foreach (var i in PaperclipApi.ParseIssues(t.Body)) map[i.Id] = i.Title;
                    tasks = map;
                }
            }

            // CB-442: a run waiting on a permission prompt has no flag anywhere (measured), so each running run's events
            // are read on the slow tick. A failed read keeps that run's last answer for one tick; a second miss drops it.
            var runtime = st.RuntimeByRun;
            var fault = st.RuntimeFault;
            var folds = st.RuntimeFolds;
            if (slow && firstFailure == null && live != null)
            {
                var seen = new Dictionary<string, (IReadOnlyList<PaperclipApi.RawRuntimeRequest>, bool)>();
                var nextFolds = new Dictionary<string, PaperclipApi.RuntimeFold>();
                foreach (var run in live.Where(x => x.Status == "running").DistinctBy(x => x.Id))
                {
                    // Read and parse are one unit: a run whose body throws is treated as a failed read for that run
                    // only, so one odd body never takes the company's poll down with it. The pages fold into a delta
                    // that is merged into the run's state only when every page read.
                    IReadOnlyList<PaperclipApi.RawRuntimeRequest>? read = null;
                    PaperclipApi.RuntimeFold? held = null;
                    try
                    {
                        st.RuntimeFolds?.TryGetValue(run.Id, out held);
                        // A prior state that never saw a seq cannot be paged from, so it is started afresh.
                        if (held is not { LastSeq: not null }) held = new PaperclipApi.RuntimeFold();
                        // The pages fold into a small delta, merged into the run's state only when every page read.
                        var delta = new PaperclipApi.RuntimeFold();
                        var ok = true;
                        var ended = false;
                        for (var page = 0; page < maxEventPages; page++)
                        {
                            var before = delta.LastSeq ?? held.LastSeq;
                            var query = before is { } s0 ? $"?afterSeq={s0}&limit={EventPageSize}" : $"?limit={EventPageSize}";
                            var ev = await api.GetAsync($"/api/heartbeat-runs/{Uri.EscapeDataString(run.Id)}/events{query}", ct).ConfigureAwait(false);
                            if (!ev.IsOk) { ok = false; break; }
                            var rows = delta.Apply(run.Id, ev.Body);
                            // A short page is the end; so is a page that moved nothing (no seq to page on).
                            if (rows < EventPageSize || (delta.LastSeq ?? held.LastSeq) == before) { ended = true; break; }
                        }
                        if (ok)
                        {
                            held.Merge(delta);
                            // Out of pages with more to read: what was read stands, and the next tick resumes from its cursor.
                            if (!ended) log?.Invoke($"runtime events for run {run.Id} paused after {maxEventPages} pages at seq {held.LastSeq}; resuming next tick");
                            read = held.Pending(run.Id).Select(r => r with { AgentId = run.AgentId, IssueId = run.IssueId }).ToList();
                        }
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                    {
                        if (StepFailureLine(ex, ref fault, "runtime events read failed") is { } line) log?.Invoke(line);
                    }
                    if (read != null) { seen[run.Id] = (read, false); nextFolds[run.Id] = held!; }
                    else if (runtime != null && runtime.TryGetValue(run.Id, out var prior) && !prior.Stale)
                    {
                        seen[run.Id] = (prior.Requests, true);
                        if (st.RuntimeFolds != null && st.RuntimeFolds.TryGetValue(run.Id, out var keep)) nextFolds[run.Id] = keep;
                    }
                }
                folds = nextFolds;
                runtime = seen;
            }

            var stamped = st with
            {
                RuntimeByRun = runtime, RuntimeFault = fault, RuntimeFolds = folds,
                LastFast = fast ? now : st.LastFast,
                LastSlow = slow ? now : st.LastSlow,
                Agents = agents, LiveRuns = live, Runs = runs, Approvals = approvals,
                Actions = actions, Blocked = blocked, Heartbeats = heartbeats,
                TaskTitles = tasks, NeedRuns = needRuns, Degraded = degraded,
            };

            if (firstFailure is { } kind)
                return Failed(stamped, kind, failureDetail, cfg, now);

            var composed = agents == null ? Array.Empty<PaperclipAgent>() as IReadOnlyList<PaperclipAgent>
                : PaperclipApi.Compose(new PaperclipApi.ComposeInput(
                    agents, live ?? Array.Empty<PaperclipApi.RawLiveRun>(), runs ?? Array.Empty<PaperclipApi.RawRun>(),
                    approvals ?? Array.Empty<PaperclipApi.RawApproval>(), actions ?? Array.Empty<PaperclipApi.RawActionRequest>(),
                    blocked ?? Array.Empty<PaperclipApi.RawIssue>(), tasks, cfg.BaseUrl, st.IssuePrefix, now,
                    runtime?.Values.SelectMany(v => v.Requests).ToList()));
            // CB-445: the agents' pictures, fetched with the same key. A fetch that fails is initials, and says
            // nothing to the link: it is not one of the reads that decide Connected.
            if (agents != null)
            {
                var cache = pictures ?? PaperclipPictureCache.Shared;
                await cache.SyncAsync(agents.Select(a => a.AvatarUrl), api, ct, log).ConfigureAwait(false);
                composed = composed.Select(a => a with { AvatarFile = cache.FileFor(a.AvatarUrl) }).ToList();
            }
            var (stamps, _) = PaperclipApi.TrackAwake(st.AwakeStamps ?? new Dictionary<string, DateTime>(), composed, now);

            return new StepResult(stamped with
            {
                Published = composed, AwakeStamps = stamps, Failures = 0, FailingSince = null, NextAttempt = null,
                Link = PaperclipLink.Connected,
                Status = ConnectedText(cfg, composed.Count, now) + (degraded.Count > 0 ? " Couldn't read " + string.Join(", ", degraded) + "." : ""),
            }, FastEvery);
        }

        // ---- every company (CB-459) -----------------------------------------

        // How often the list of companies is read again, so one created or removed in Paperclip appears or goes
        // without a restart. Its own cadence: the list changes rarely, and the per-company reads already run
        // every two seconds.
        internal static readonly TimeSpan CompaniesEvery = TimeSpan.FromSeconds(30);

        // Everything the loop remembers between ticks, across every company the key can see. Each company keeps
        // its own PollState, so cadences, backoff and the runtime-events cursors are exactly the one-company ones.
        // List is the state of the /api/companies read itself, which backs off as a company's reads do.
        internal sealed record MultiState(
            IReadOnlyList<PaperclipApi.Company>? Companies = null,
            DateTime? LastCompanies = null,
            IReadOnlyDictionary<string, PollState>? PerCompany = null,
            IReadOnlyList<PaperclipAgent>? Published = null,
            PaperclipLink Link = PaperclipLink.Connecting,
            string Status = "Connecting to Paperclip…",
            PollState? List = null)
        {
            internal static readonly MultiState Initial = new();
        }

        internal sealed record MultiResult(MultiState Next, TimeSpan Wait);

        // What a nudge does across companies: every company's reads come due, and none waits out its backoff.
        // The company list keeps its own cadence; an answer does not create a company.
        internal static MultiState Nudged(MultiState st) => st with
        {
            PerCompany = st.PerCompany?.ToDictionary(k => k.Key, k => Nudged(k.Value)),
            List = st.List is { } l ? Nudged(l) : null,
        };

        // The order a link is worse in: the combined link is the worst of the companies', so one refused or
        // unreachable company is never hidden behind a healthy one.
        internal static int Severity(PaperclipLink link) => link switch
        {
            PaperclipLink.NeedsReconnect => 4,
            PaperclipLink.Unreachable => 3,
            PaperclipLink.Connecting => 2,
            PaperclipLink.Connected => 1,
            _ => 0,
        };

        // One tick across every company: the company list when it is due, then StepAsync for each company with
        // its own state, then one combined picture. Pure in the same way StepAsync is; never throws for a
        // transport failure.
        internal static async Task<MultiResult> StepAllAsync(
            IPaperclipApi api, PaperclipConfig cfg, MultiState st, DateTime now, CancellationToken ct,
            Action<string>? log = null, PaperclipPictureCache? pictures = null)
        {
            if (!cfg.Enabled)
                return new MultiResult(MultiState.Initial with { Link = PaperclipLink.Off, Status = "Paperclip is switched off." }, FastEvery);

            var list = st.List ?? PollState.Initial;
            var companies = st.Companies;
            var lastCompanies = st.LastCompanies;
            if ((lastCompanies == null || now - lastCompanies >= CompaniesEvery) && !(list.NextAttempt is { } next && now < next))
            {
                var co = await api.GetAsync("/api/companies", ct).ConfigureAwait(false);
                if (co.IsOk)
                {
                    companies = PaperclipApi.ParseCompanies(co.Body);
                    lastCompanies = now;
                    list = PollState.Initial with { Link = PaperclipLink.Connected };
                }
                else if (companies != null && co.Kind != PaperclipHttpKind.Unauthorized)
                    lastCompanies = now;   // the list we have stands; asked again at the next cadence
                else
                {
                    // No list yet, or the key was refused: nothing can be polled, and the link says why.
                    var failed = Failed(list, co.Kind, co.Detail, cfg, now);
                    return new MultiResult(st with
                    {
                        List = failed.Next, Link = failed.Next.Link, Status = failed.Next.Status,
                    }, failed.Wait);
                }
            }
            else if (companies == null)
                // Backing off before the first list (the only way to be here with none): the wait left, and nothing else.
                return new MultiResult(st, list.NextAttempt!.Value - now);

            var known = companies!;
            var prior = st.PerCompany ?? new Dictionary<string, PollState>();
            var per = new Dictionary<string, PollState>(StringComparer.Ordinal);
            var published = new List<PaperclipAgent>();
            var anyLive = false;
            var wait = known.Count == 0 ? SlowEvery : Backoff[^1];
            var worst = PaperclipLink.Connected;
            string? worstText = null;
            var degraded = new List<string>();
            foreach (var c in known)
            {
                var cst = prior.TryGetValue(c.Id, out var held) ? held : PollState.Initial with { CompanyId = c.Id };
                // The prefix is on the list just read, so the step never has to read the list again for it.
                if (c.IssuePrefix.Length > 0 && cst.IssuePrefix != c.IssuePrefix) cst = cst with { IssuePrefix = c.IssuePrefix };
                var r = await StepAsync(api, cfg with { CompanyId = c.Id }, cst, now, ct, log, pictures).ConfigureAwait(false);
                per[c.Id] = r.Next;
                if (r.Wait < wait) wait = r.Wait;
                if (Severity(r.Next.Link) > Severity(worst)) { worst = r.Next.Link; worstText = r.Next.Status; }
                foreach (var d in r.Next.Degraded ?? Array.Empty<string>()) if (!degraded.Contains(d)) degraded.Add(d);
                if (r.Next.Published is { } agents)
                {
                    anyLive = true;
                    published.AddRange(agents.Select(a => Stamp(a, c)));
                }
            }

            var agentCount = published.Count;
            // One company keeps today's wording exactly, its own step's line; several name the count.
            var status = worst != PaperclipLink.Connected ? worstText!
                : known.Count == 1 ? per[known[0].Id].Status
                : known.Count == 0 ? $"Connected to {HostOf(cfg.BaseUrl)}. No companies."
                : ConnectedText(cfg, agentCount, now, known.Count)
                  + (degraded.Count > 0 ? " Couldn't read " + string.Join(", ", degraded) + "." : "");

            return new MultiResult(new MultiState(
                companies, lastCompanies, per,
                // Zero companies is a live answer too: an empty picture, not the remembered one.
                anyLive || known.Count == 0 ? published : st.Published,
                worst, status, list), wait);
        }

        // An agent and each of its needs, marked with the company they came from.
        internal static PaperclipAgent Stamp(PaperclipAgent a, PaperclipApi.Company c) => a with
        {
            CompanyId = c.Id, CompanyName = c.Name,
            Needs = a.Needs.Count == 0 ? a.Needs : a.Needs.Select(n => n with { CompanyId = c.Id, CompanyName = c.Name }).ToList(),
        };

        private static StepResult Failed(PollState st, PaperclipHttpKind kind, string? detail, PaperclipConfig cfg, DateTime now)
        {
            if (kind == PaperclipHttpKind.Unauthorized)
                return new StepResult(st with
                {
                    Link = PaperclipLink.NeedsReconnect, Status = "Reconnect to Paperclip",
                    Failures = 0, FailingSince = null, NextAttempt = null,
                }, SlowEvery);

            var since = st.FailingSince ?? now;
            var failures = st.Failures + 1;
            var wait = Backoff[Math.Min(failures - 1, Backoff.Length - 1)];
            var past = now - since >= DisconnectGrace;
            var host = HostOf(cfg.BaseUrl);
            var text = $"Can't reach {host}." + (detail != null && detail.Contains("Local Network") ? " " + detail : "");
            return new StepResult(st with
            {
                Failures = failures, FailingSince = since, NextAttempt = now + wait,
                // Kept as they are until the grace has passed, then dimmed.
                Link = past ? PaperclipLink.Unreachable : (st.Link == PaperclipLink.Connecting ? PaperclipLink.Connecting : PaperclipLink.Connected),
                Status = past || st.Link == PaperclipLink.Connecting ? text : st.Status,
            }, wait);
        }

        internal static string ConnectedText(PaperclipConfig cfg, int agents, DateTime now, int companies = 1)
        {
            var text = $"Connected to {HostOf(cfg.BaseUrl)}. "
                + (companies > 1 ? $"{companies} companies, " : "")
                + $"{agents} agent{(agents == 1 ? "" : "s")}.";
            if (cfg.KeyExpires is { } exp && exp - now <= ExpiryWarning)
            {
                var days = (int)Math.Max(0, Math.Ceiling((exp - now).TotalDays));
                text = days <= 0 ? "Connected. The key expires today."
                    : $"Connected. The key expires in {days} day{(days == 1 ? "" : "s")}.";
            }
            return text;
        }

        internal static string HostOf(string baseUrl) =>
            Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) ? u.Authority : baseUrl;

        // The loop's one decision about its transport, pure so it is a test: a
        // client is built when there is none, or the key or the address moved.
        internal static bool NeedsNewClient(bool haveClient, string lastKey, string lastUrl, PaperclipConfig cfg) =>
            !haveClient || cfg.Key != lastKey || cfg.BaseUrl != lastUrl;

        // CB-442: a step that throws backs the loop off for 30 s, and used to say nothing, which hid a parser
        // fault on the mini for the length of a proof. One line per distinct message: the exception's type and
        // message, cut, never a body, key or address from this code (a message is the framework's own words).
        internal static string? StepFailureLine(Exception ex, ref string? lastMessage, string what = "poll step failed")
        {
            var message = ex.Message.Length <= 200 ? ex.Message : ex.Message[..200];
            if (message == lastMessage) return null;
            lastMessage = message;
            return $"{what} {ex.GetType().Name}: {message}";
        }

        // ---- the loop -------------------------------------------------------

        // Excluded from coverage: a `while` around StepAsync and a delay.
        [ExcludeFromCodeCoverage]
        private static async Task RunAsync(IReadOnlyList<PaperclipAgent> remembered, CancellationToken ct)
        {
            var state = MultiState.Initial;
            string lastKey = "", lastUrl = "";
            string? lastFailure = null;
            IPaperclipApi? api = null;
            while (!ct.IsCancellationRequested)
            {
                var cfg = ConfigSource();
                if (NeedsNewClient(api != null, lastKey, lastUrl, cfg))
                {
                    (api as IDisposable)?.Dispose();
                    api = new PaperclipHttp(cfg.BaseUrl, cfg.Key, log: PaperclipHttp.DefaultLog, logSuccess: false);
                    lastKey = cfg.Key; lastUrl = cfg.BaseUrl;
                }
                TimeSpan wait;
                try
                {
                    var step = await StepAllAsync(api, cfg, state, DateTime.UtcNow, ct, PaperclipHttp.DefaultLog).ConfigureAwait(false);
                    state = step.Next; wait = step.Wait;
                    lastFailure = null;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    state = state with { Status = ex.Message };
                    wait = Backoff[^1];
                    if (StepFailureLine(ex, ref lastFailure) is { } line) PaperclipHttp.DefaultLog(line);
                }
                PublishStep(state, cfg, remembered, RosterStore, DateTime.UtcNow);
                if (state.Published != null) remembered = Array.Empty<PaperclipAgent>();   // never used once live
                try
                {
                    if (await WaitAsync(wait, ct).ConfigureAwait(false)) state = Nudged(state);
                }
                catch { break; }
            }
        }

        [ExcludeFromCodeCoverage]
        public static void Restart()
        {
            lock (Gate)
            {
                _cts?.Cancel();
                _cts = null;
                if (!ConfigSource().Enabled)
                {
                    Publish(Array.Empty<PaperclipAgent>(), PaperclipLink.Off, "Paperclip is switched off.");
                    return;
                }
                var cfg = ConfigSource();
                var remembered = LoadRemembered(cfg, RosterStore);
                Publish(remembered, PaperclipLink.Connecting, "Connecting to Paperclip…", remembered: remembered.Count > 0);
                var cts = new CancellationTokenSource();
                _cts = cts;
                _ = Task.Run(() => RunAsync(remembered, cts.Token), cts.Token);
            }
        }
    }
}
