using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // What one poll step leaves behind, mutable because it is the loop's own
    // memory: the open gateway (if any), whether it has closed, and the sign-in
    // a SignInExpired answer was given for.
    internal sealed class MuseStepState
    {
        internal IMuseGateway? Gateway;
        internal volatile bool Closed;
        internal string? ExpiredFor;
        internal bool GatewayChanged;
        // What /identity last said and when it was asked, so it is read once per
        // connection and then every IdentityEvery, never on the 5 s poll.
        internal MuseIdentity? Identity;
        internal DateTime? IdentityAt;
    }

    internal sealed record MuseStepResult(MuseSnapshot Snapshot, TimeSpan Wait);

    // The Muse poll loop (CB-521), shaped on PaperclipSessions: a snapshot
    // replaced whole, a pure StepAsync that takes its transport, its clock and its
    // settings as arguments, and a loop around it that is only a while and a wait.
    internal static partial class MuseSessions
    {
        internal static readonly TimeSpan ConnectedEvery = TimeSpan.FromSeconds(5);
        internal static readonly TimeSpan IdleEvery = TimeSpan.FromSeconds(30);
        private const int RunsLimit = 40;
        internal static readonly TimeSpan IdentityEvery = TimeSpan.FromMinutes(1);
        private static readonly IReadOnlyDictionary<string, string> EmptyClips = new Dictionary<string, string>();
        internal static readonly TimeSpan IdentityRetry = TimeSpan.FromSeconds(30);

        private static volatile MuseSnapshot _snapshot = MuseSnapshot.Empty;
        private static string _signature = "";
        private static int _nudgePending;
        private static readonly SemaphoreSlim NudgeSignal = new(0, 1);

        public static MuseSnapshot Snapshot() => _snapshot;

        // A published change that alters what an orb draws or what Settings says.
        internal static event Action? Changed;

        internal static void Publish(MuseSnapshot snapshot)
        {
            var sig = Signature(snapshot);
            _snapshot = snapshot;
            if (sig == _signature) return;
            _signature = sig;
            Changed?.Invoke();
        }

        // What a running loop publishes. A step that was already in flight when Restart or Stop ran (a connect
        // that returns after the switch went off) must not put its answer over the Empty snapshot the stop
        // published, so the cancelled check and the store happen under the lock Restart and Stop take: either
        // the loop stores first and the stop's Empty replaces it, or the stop's cancel is seen and nothing is
        // stored. The event fires outside the lock so a handler can never wait on a thread holding it.
        private static void PublishLive(MuseSnapshot snapshot, CancellationToken ct)
        {
            var sig = Signature(snapshot);
            lock (LoopGate)
            {
                if (ct.IsCancellationRequested) return;
                _snapshot = snapshot;
                if (sig == _signature) return;
                _signature = sig;
            }
            Changed?.Invoke();
        }

        internal static string Signature(MuseSnapshot s) =>
            $"{s.Link}|{s.StatusText}|" +
            string.Join(";", s.Chats.Select(c => $"{c.SessionId},{c.Title},{c.IsPrimary},{c.Pinned},{c.Archived},{c.State},{c.Snippet},{c.Unread},{c.LastActivityUtc.Ticks}")) + "|" +
            string.Join(";", s.Tasks.Select(t => $"{t.Id},{t.Title},{t.Enabled},{t.IsHeartbeat},{t.CadenceKind},{t.NextRunUtc?.Ticks},{t.LastRunStatus},{t.LastRunSummary},{t.LastRunUtc?.Ticks}")) + "|" +
            $"{s.Identity?.Name},{s.Identity?.ThemeColor},{s.Identity?.ImageFile},{s.Identity?.DarkImageFile},{s.Identity?.Clips?.Revision},{s.Identity?.Clips?.UpdatedMs}";

        // Something a drawn picture depends on changed outside the snapshot (a clip finished
        // decoding, the theme flipped): scan again without publishing a new snapshot.
        internal static void NotifyChanged() => Changed?.Invoke();

        internal static void SetSnapshotForTests(MuseSnapshot s) { _snapshot = s; _signature = Signature(s); }

        internal static void PollNow()
        {
            Interlocked.Exchange(ref _nudgePending, 1);
            try { NudgeSignal.Release(); } catch (SemaphoreFullException) { }
        }

        internal static bool TakeNudge() => Interlocked.Exchange(ref _nudgePending, 0) == 1;

        // The delay between steps, cut short by PollNow. True when cut short.
        internal static async Task<bool> WaitAsync(TimeSpan wait, CancellationToken ct)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                if (TakeNudge()) { NudgeSignal.Wait(0); return true; }
                var left = wait - clock.Elapsed;
                if (left <= TimeSpan.Zero) return false;
                if (!await NudgeSignal.WaitAsync(left, ct).ConfigureAwait(false)) return false;
            }
        }

        // ---- one step ----------------------------------------------------------

        internal static string StatusFor(MuseLinkState link) => link switch
        {
            MuseLinkState.Connected => "Connected",
            MuseLinkState.Connecting => "Connecting…",
            MuseLinkState.Waking => MuseScan.WakingLine,
            MuseLinkState.SignInExpired => "Muse sign-in expired. Sign in again below",
            MuseLinkState.Unreachable => "Could not reach muse.ai",
            _ => "",
        };

        // One step: ensure a gateway, read the three lists, fold in the live
        // state, publish. With museEnabled off it makes no call on any seam, and
        // after SignInExpired it makes none until the stored sign-in changes (a
        // dead cookie is not retried every five seconds). A failed read drops the
        // gateway, keeps the last lists on screen and says why.
        internal static async Task<MuseStepResult> StepAsync(
            bool enabled,
            Func<CancellationToken, Task<(IMuseGateway? Gateway, MuseLinkState State)>> connect,
            Func<string?> signInStamp,
            MuseStepState st, MuseLiveState live, DateTime now, CancellationToken ct,
            Action<string>? log = null, MuseAvatarCache? avatars = null)
        {
            var before = _snapshot;
            st.GatewayChanged = false;

            if (!enabled)
            {
                await Drop(st);
                st.Identity = null;
                var off = MuseSnapshot.Empty;
                PublishLive(off, ct);
                return new MuseStepResult(off, IdleEvery);
            }

            if (st.ExpiredFor != null)
            {
                if (st.ExpiredFor == (signInStamp() ?? ""))
                {
                    var still = before with { Link = MuseLinkState.SignInExpired, StatusText = StatusFor(MuseLinkState.SignInExpired) };
                    PublishLive(still, ct);
                    return new MuseStepResult(still, IdleEvery);
                }
                st.ExpiredFor = null;   // the sign-in changed: try again
            }

            // Signed out while connected: the open gateway is a ticket's worth of
            // access to an account the user has just left, so it goes, and the next
            // connect finds no sign-in and makes no request.
            if (st.Gateway != null && signInStamp() == null) await Drop(st);

            if (st.Gateway != null && st.Closed) await Drop(st);

            if (st.Gateway == null)
            {
                var (gateway, state) = await connect(ct).ConfigureAwait(false);
                if (gateway == null)
                {
                    if (state == MuseLinkState.SignInExpired) st.ExpiredFor = signInStamp() ?? "";
                    var failed = before with { Link = state, StatusText = StatusFor(state) };
                    PublishLive(failed, ct);
                    return new MuseStepResult(failed, IdleEvery);
                }
                st.Gateway = gateway;
                st.Closed = false;
                st.GatewayChanged = true;
                gateway.Closed += _ => st.Closed = true;
            }

            try
            {
                var gw = st.Gateway;
                var sessions = (await gw.RequestAsync(MuseRoutes.SessionsList(), ct).ConfigureAwait(false)).Result();
                var tasks = (await gw.RequestAsync(MuseRoutes.TasksList(), ct).ConfigureAwait(false)).Result();
                var runs = (await gw.RequestAsync(MuseRoutes.TasksRuns(RunsLimit, null), ct).ConfigureAwait(false)).Result();
                var identity = await ReadIdentityAsync(gw, st, avatars, now, ct, log).ConfigureAwait(false);
                var snapshot = new MuseSnapshot(
                    MuseLinkState.Connected, StatusFor(MuseLinkState.Connected),
                    ParseChats(sessions, live, now), ParseTasks(tasks, runs), identity);
                PublishLive(snapshot, ct);
                return new MuseStepResult(snapshot, ConnectedEvery);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                // A reply that does not parse, a reset, a timeout, a closed socket:
                // all the same to the user, and all retried by reconnecting. The type
                // is logged and nothing else, since a message can quote chat text.
                (log ?? DiagnosticsLog.Write)($"muse: a poll step failed: {e.GetType().Name}");
                await Drop(st);
                var lost = before with { Link = MuseLinkState.Unreachable, StatusText = StatusFor(MuseLinkState.Unreachable) };
                PublishLive(lost, ct);
                return new MuseStepResult(lost, IdleEvery);
            }
        }

        // The agent's name, theme colour and still avatar (CB-521 addendum). Asked on a
        // new connection and then every IdentityEvery; an unchanged picture costs no
        // download, because the cache file's name carries the revision. It never fails
        // the step: any error keeps what was last known and tries again in a minute.
        internal static async Task<MuseIdentity?> ReadIdentityAsync(
            IMuseGateway gw, MuseStepState st, MuseAvatarCache? avatars, DateTime now, CancellationToken ct, Action<string>? log)
        {
            if (st.IdentityAt is { } at && now - at < IdentityEvery) return st.Identity;
            st.IdentityAt = now;
            try
            {
                var reply = await gw.RequestAsync(MuseRoutes.Identity(), ct).ConfigureAwait(false);
                var info = MuseIdentityParse.Parse(reply.Result());
                if (info == null) { st.IdentityAt = now - IdentityEvery + IdentityRetry; return st.Identity; }
                string? light = null, dark = null;
                if (avatars != null)
                {
                    if (info.ImagePath != null) light = await avatars.FetchAsync(gw, info.ImagePath, info.Revision, info.UpdatedMs, ct).ConfigureAwait(false);
                    if (light != null && info.DarkImagePath != null) dark = await avatars.FetchAsync(gw, info.DarkImagePath, info.Revision, info.UpdatedMs, ct).ConfigureAwait(false);
                    avatars.Prune(light, dark);
                }
                var clips = info.Videos == null && info.DarkVideos == null ? null
                    : new MuseClips(info.Revision, info.UpdatedMs, info.Videos ?? EmptyClips, info.DarkVideos ?? EmptyClips);
                return st.Identity = new MuseIdentity(info.Name, info.ThemeColor, light, dark, clips);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                (log ?? DiagnosticsLog.Write)($"muse: reading the identity failed: {e.GetType().Name}");
                st.IdentityAt = now - IdentityEvery + IdentityRetry;
                return st.Identity;
            }
        }

        private static async Task Drop(MuseStepState st)
        {
            var gw = st.Gateway;
            st.Gateway = null;
            st.Closed = false;
            st.GatewayChanged = true;
            st.IdentityAt = null;   // a new connection reads /identity again
            if (gw != null)
            {
                try { await gw.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* already gone */ }
            }
        }

        // The subscription: runs until the stream ends or ct fires, and says so
        // by returning, which the loop reads as "this gateway is finished".
        internal static async Task SubscribeAsync(
            IMuseGateway gw, MuseLiveState live, Func<string?> primaryId, Func<DateTime> now,
            Action onChange, CancellationToken ct)
        {
            try
            {
                await foreach (var record in gw.SubscribeAsync(MuseRoutes.ChatSubscribe(null), ct).ConfigureAwait(false))
                {
                    var changed = live.Apply(record, now(), primaryId());
                    if (live.TakeRefreshWanted() || changed) onChange();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { /* the gateway's Closed already says so */ }
        }

        // ---- parsing -----------------------------------------------------------

        internal static IReadOnlyList<MuseChat> ParseChats(JsonElement result, MuseLiveState live, DateTime now)
        {
            if (!result.TryGetProperty("sessions", out var list) || list.ValueKind != JsonValueKind.Array) return [];
            var chats = new List<MuseChat>();
            foreach (var s in list.EnumerateArray())
            {
                var id = Str(s, "session_id");
                if (id.Length == 0) continue;
                chats.Add(new MuseChat(
                    id, Str(s, "title"), Bool(s, "is_primary"), Bool(s, "pinned"), Bool(s, "archived"),
                    live.IsGenerating(id, now) ? "generating" : "idle",
                    Str(s, "snippet"), (int)Math.Min(Num(s, "unread_count") ?? 0, int.MaxValue),
                    FromMs(Num(s, "updated_at_ms")) ?? DateTime.MinValue));
            }
            return chats;
        }

        // next_run_at_utc and scheduled_for_utc are numbers whose unit was never
        // stated: a value above 1e11 is read as milliseconds and anything else as
        // seconds, the same rule the Firefox cookie expiry needs. ASSUMED.
        internal static DateTime? FromEpoch(double? n) =>
            n is not { } v ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)(v > 1e11 ? v : v * 1000)).UtcDateTime;

        private static DateTime? FromMs(double? n) =>
            n is not { } v ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)v).UtcDateTime;

        internal static IReadOnlyList<MuseTask> ParseTasks(JsonElement schedules, JsonElement runs)
        {
            if (!schedules.TryGetProperty("schedules", out var list) || list.ValueKind != JsonValueKind.Array) return [];

            // The newest run per job, by when it was scheduled.
            var last = new Dictionary<string, (double At, JsonElement Run)>(StringComparer.Ordinal);
            if (runs.TryGetProperty("runs", out var rs) && rs.ValueKind == JsonValueKind.Array)
                foreach (var r in rs.EnumerateArray())
                {
                    var job = Str(r, "job_id");
                    var at = Num(r, "scheduled_for_utc") ?? 0;
                    if (job.Length > 0 && (!last.TryGetValue(job, out var old) || at >= old.At)) last[job] = (at, r);
                }

            var tasks = new List<MuseTask>();
            foreach (var t in list.EnumerateArray())
            {
                var id = Str(t, "id");
                if (id.Length == 0) continue;
                var cadence = t.TryGetProperty("cadence", out var c) ? Str(c, "kind") : "";
                string? status = null, summary = null;
                DateTime? ran = null;
                if (last.TryGetValue(id, out var l))
                {
                    status = Str(l.Run, "status") is { Length: > 0 } st ? st : null;
                    var text = Str(l.Run, "result_summary");
                    if (text.Length == 0) text = Str(l.Run, "error_text");
                    summary = text.Length > 0 ? text : null;
                    ran = FromEpoch(l.At);
                }
                tasks.Add(new MuseTask(id, Str(t, "title"), Bool(t, "enabled"), Bool(t, "is_heartbeat"), cadence,
                    FromEpoch(Num(t, "next_run_at_utc")), status, summary, ran));
            }
            return tasks;
        }

        private static string Str(JsonElement e, string n) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        private static bool Bool(JsonElement e, string n) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;

        private static double? Num(JsonElement e, string n) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }
}
