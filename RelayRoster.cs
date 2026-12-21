using System.Text.Json;

namespace Orbweaver
{
    // What a paired phone is told about this machine's sessions: the plaintext
    // inside `ct` for milestone 2's `roster` and `delta` (CB-314 plan §2.4).
    // Pure — no sockets, no clock, no settings — so every rule about which
    // session is offered, what it is called and when a change becomes a frame
    // is a unit test away.
    //
    // Three pieces, in the order a scan flows through them:
    //
    //  * Project — the scan's SessionStatus objects into immutable rows. Runs
    //    on the scan's own thread, synchronously, because SessionStatus is
    //    mutable and the scan reuses it; nothing downstream ever holds one.
    //  * RelaySessionBook — the machine's current rows plus when each entered
    //    its state. One per desktop, shared by every phone, so two phones never
    //    disagree about `since`.
    //  * RelayPhoneStream — one per phone, numbering frames. `seq` starts at 1
    //    on every roster and counts up through deltas; a phone that sees a gap
    //    asks for a resync and gets a fresh roster.
    //
    // A delta can only carry state, title and since (plan §2.4), so anything
    // else changing — a session arriving, its folder, its lead, its persona —
    // is sent as a whole roster. Rosters are a few hundred bytes per session,
    // and arrivals are rare next to state flips, which is what deltas are for.
    //
    // CB-321 adds Id and ImageHash (frames-v5 roster_changes), written after
    // the v2 three so a v4 phone's decoder ignores them. A changed id or hash
    // is a changed record, so SameShape re-sends the whole roster for it.
    //
    // CB-521 round 2 (frames-v21) adds, after those and in this order, the Muse clips (the hash of the waking and of
    // the working clip, written as a `clips` object with its keys sorted) and the tint (#rrggbb). Plain fields rather than a
    // dictionary so the record's value equality, which SameShape leans on, still holds.
    internal sealed record RelayPersona(string Name, string Initials, string? Color, string? Id = null, string? ImageHash = null,
        string? ClipWaking = null, string? ClipWorking = null, string? Tint = null);

    internal sealed record RelaySession(
        string SessionId,
        string Cli,
        string Title,
        string Cwd,
        string State,
        string? ParentSessionId,
        RelayPersona? Persona,
        string? Broke = null,
        bool Unseen = false,
        // CB-521 round 2 (frames-v21), written after persona and only as stated: `kind` on a Muse task row ("cron" or
        // "heartbeat"), `dim` on a Muse orb drawn parked (sign-in expired or never made), `detail` the orb's first hover
        // line cut to 200 bytes, only on a dim orb (the line that says why it is dim), `clip` ("waking" or "working") only when the clip being played is not the one the
        // row's state implies. All four are part of the shape, so a change re-sends the roster.
        string? MuseKind = null,
        bool MuseDim = false,
        string? MuseDetail = null,
        string? MuseClip = null,
        // CB-521 (contract 2.14), a task row's schedule as numbers the phone words against its own clock, after clip:
        // `next_run`, `last_run` (Unix seconds), `last_status` (at most 40 bytes) and `last_summary` (at most 200).
        long? MuseNextRun = null,
        long? MuseLastRun = null,
        string? MuseLastStatus = null,
        string? MuseLastSummary = null,
        // CB-524 (frames-v22): where Paperclip runs, on a Paperclip row only, after last_summary; null writes nothing.
        string? Host = null,
        // CB-556 (frames-v29): a code naming a problem the phone words itself, written after host, only on a local
        // CLI row; today only "tmux_unreachable" (TmuxReach). Part of the shape, so a change re-sends the roster; never
        // a delta.
        string? Warn = null,
        // CB-577 (frames-v30): the colour name the desktop orb draws for this session (SessionColor), written after warn on
        // any row. Part of the shape, so a change re-sends the roster; never a delta.
        string? Color = null,
        // CB-584 (frames-v31): JSON true after color, only on a local CLI row this desk can take pictures for
        // (PictureSendHandler.TakesPictures). Part of the shape, so a change re-sends the roster; never a delta.
        bool Pics = false)
    {
        // When this session entered State, as this desktop saw it. Not part of
        // what Project produces — the book stamps it — and not compared when
        // deciding whether anything changed.
        internal DateTimeOffset Since { get; init; }

        // CB-428 (frames-v16): the why of a Paperclip row whose mark is Broke (run_failed, timed_out or error), else null. Like State it is not
        // part of the shape: a break is a delta (carrying the "broke" push), never a roster.
        internal bool SameShape(RelaySession other) =>
            Cli == other.Cli && Cwd == other.Cwd && ParentSessionId == other.ParentSessionId && Persona == other.Persona
            && MuseKind == other.MuseKind && MuseDim == other.MuseDim && MuseClip == other.MuseClip
            && MuseNextRun == other.MuseNextRun && MuseLastRun == other.MuseLastRun
            && MuseLastStatus == other.MuseLastStatus && MuseLastSummary == other.MuseLastSummary && Host == other.Host
            && Warn == other.Warn && Color == other.Color && Pics == other.Pics;
        // `detail` is deliberately not in the shape (contract 2.13): it changes with every message, and is sent in a
        // roster when there is one and afterwards as a throttled delta.
    }

    // From is the state the session left (null when the state did not change):
    // CB-316's `done` push rides only the delta that moves generating -> idle.
    // BrokeWhy: set when the row's mark became Broke on this scan (frames-v16 broke_push.fires). The delta then
    // always carries State and Since, restated when they did not change, so a break that moves
    // neither still has a frame for the push to ride.
    internal sealed record RelayDelta(string SessionId, string? State, string? Title, DateTimeOffset? Since, bool Removed, string? From = null, string? BrokeWhy = null,
        // CB-521 (contract 2.13): a Muse row's `detail` changing, after removed. The empty string means it has none now.
        string? Detail = null)
    {
        internal bool Finished => From == RelayRoster.Generating && State == RelayRoster.Idle;
        internal bool Broke => BrokeWhy is not null;
    }

    internal readonly record struct RelayUpdate(bool NeedsRoster, IReadOnlyList<RelayDelta> Deltas)
    {
        internal bool IsEmpty => !NeedsRoster && Deltas.Count == 0;
    }

    internal static class RelayRoster
    {
        internal const string Idle = "idle";
        internal const string Generating = "generating";
        internal const string Waiting = "waiting";
        internal const string Ended = "ended";

        // The orb's own vocabulary is already the spec's for the live states —
        // the hook writes "generating" and "waiting", OrbWindow.ApplyState
        // animates exactly those two, and treats everything else as idle. So
        // does this, rather than guessing a fourth state the phone would have
        // to draw.
        // frames-v16 e.why, from the mark's reason as PaperclipApi.MarkFor words it. Nothing Paperclip wrote
        // beyond that prefix is kept: an agent's error reason can hold a path.
        internal static string WhyOf(string? markReason) =>
            markReason is not null && markReason.StartsWith("Last run failed", StringComparison.Ordinal) ? "run_failed"
            : markReason is not null && markReason.StartsWith("Last run timed out", StringComparison.Ordinal) ? "timed_out"
            : "error";

        internal static string MapState(string? state) => state switch
        {
            Generating => Generating,
            Waiting => Waiting,
            _ => Idle,
        };

        // A local CLI session only, as the LAN roster offers — an OpenClaw
        // conversation, a Remote Control bridge or a cloud session is not a
        // session on this machine, and a peer's mirrored orb is the peer's to
        // report. Ordered by id so two projections of one scan are equal.
        internal static IReadOnlyList<RelaySession> Project(
            IEnumerable<(string SessionId, SessionStatus Status)> sessions,
            Func<SessionStatus, RelayPersona?>? persona = null) =>
            Project(sessions, (_, status) => persona?.Invoke(status));

        // CB-321: the persona by session id as well, since the id and picture
        // come from the LocalPersonas registry, which is keyed by it.
        internal static IReadOnlyList<RelaySession> Project(
            IEnumerable<(string SessionId, SessionStatus Status)> sessions,
            Func<string, SessionStatus, RelayPersona?> persona)
        {
            // CB-422 (frames-v15): a Paperclip agent is a row too, though not a
            // local CLI session. Its identity is the "paperclip:<uuid>" key the
            // scan already uses, its cwd is empty, its persona (CB-447) is the agent's name and picture and is
            // stripped by ForPhone for a phone that has not asked for it, and
            // it names a parent only when that lead is itself a row, so a lead
            // the scan folded away or never drew leaves the report a root.
            var admitted = sessions
                .Where(s => s.Status.IsLocalCli || s.Status.Source == SessionSource.Paperclip || s.Status.Source == SessionSource.Muse)
                .OrderBy(s => s.SessionId, StringComparer.Ordinal)
                .ToList();
            var paperclipIds = admitted.Where(s => s.Status.Source == SessionSource.Paperclip)
                .Select(s => s.SessionId).ToHashSet(StringComparer.Ordinal);
            var museIds = admitted.Where(s => s.Status.Source == SessionSource.Muse)
                .Select(s => s.SessionId).ToHashSet(StringComparer.Ordinal);
            return admitted.Select(s => s.Status.Source == SessionSource.Muse
                // CB-521: a Muse chat or task is a row with no cwd. Its parent is the main chat when that is itself a
                // row; a dim orb is one MuseScan parked (sign-in expired or never made), a task is Kind cron.
                ? new RelaySession(
                    s.SessionId,
                    MirrorProtocol.CliMuse,
                    TrayController.DisplayName(new TrayController.SessionEntry(s.SessionId, s.Status)),
                    "",
                    MapState(s.Status.State),
                    s.Status.Kind != SessionKind.Cron && museIds.Contains(s.Status.Lead) ? s.Status.Lead : null,
                    persona(s.SessionId, s.Status),
                    MuseKind: s.Status.Kind == SessionKind.Cron ? (s.Status.Heartbeat ? "heartbeat" : "cron") : null,
                    MuseDim: s.Status.Presence == OrbPresence.Parked,
                    MuseDetail: MuseScan.DetailOf(s.Status),
                    MuseClip: MuseClipOf(s.Status),
                    MuseNextRun: s.Status.Kind == SessionKind.Cron ? MuseScan.Seconds(s.Status.MuseNextRun) : null,
                    MuseLastRun: s.Status.Kind == SessionKind.Cron ? MuseScan.Seconds(s.Status.MuseLastRun) : null,
                    MuseLastStatus: s.Status.Kind == SessionKind.Cron ? MuseScan.LastStatusOf(s.Status) : null,
                    MuseLastSummary: s.Status.Kind == SessionKind.Cron ? MuseScan.LastSummaryOf(s.Status) : null,
                    Color: SessionColor(s.Status))
                : s.Status.Source == SessionSource.Paperclip
                ? new RelaySession(
                    s.SessionId,
                    MirrorProtocol.CliFor(s.Status.Source),
                    TrayController.DisplayName(new TrayController.SessionEntry(s.SessionId, s.Status)),
                    "",
                    MapState(s.Status.State),
                    paperclipIds.Contains(s.Status.Lead) ? s.Status.Lead : null,
                    persona(s.SessionId, s.Status),
                    s.Status.Mark == PaperclipMark.Broke ? WhyOf(s.Status.MarkReason) : null,
                    // PaperclipScan parks every row while the link is down and blanks its status: the mark is then
                    // unknown, not "none", and must not read as a recovery (CB-428 review).
                    s.Status.PaperclipAgentStatus == "",
                    Host: string.IsNullOrWhiteSpace(s.Status.PaperclipHost) ? null : s.Status.PaperclipHost,
                    Color: SessionColor(s.Status))
                : new RelaySession(
                    s.SessionId,
                    MirrorProtocol.CliFor(s.Status.Source),
                    TrayController.DisplayName(new TrayController.SessionEntry(s.SessionId, s.Status)),
                    s.Status.Cwd,
                    MapState(s.Status.State),
                    s.Status.Source == SessionSource.ClaudeCode && !string.IsNullOrEmpty(s.Status.Lead) ? s.Status.Lead : null,
                    persona(s.SessionId, s.Status),
                    Warn: TmuxReach.Code(s.Status),
                    Color: SessionColor(s.Status),
                    Pics: PictureSendHandler.TakesPictures(s.Status))).ToList();
        }

        // CB-577 (frames-v30): the colour name a phone rings the orb with, which is what the desktop orb draws: /color
        // first, then the team colour (SessionManager fills Color from the team only when /color is empty, and
        // OrbWindow.ApplyAccent reads Color). A hex (a Paperclip agent's derived colour) or an unknown name is not sent and does
        // not fall through to the other colour; PersonaFrom's own order (team first) is untouched.
        internal static string? SessionColor(SessionStatus status) =>
            PersonaColor(!string.IsNullOrEmpty(status.Color) ? status.Color : status.AgentColor);

        // frames-v21 `clip`: written only when the clip the desktop plays is not the one the row's state implies
        // (generating implies working, anything else idle). waking is the main chat while the VM wakes;
        // waiting_for_subagents is the working file, played while the main chat is idle and a side chat generates.
        internal static string? MuseClipOf(SessionStatus status) => status.MuseClipState switch
        {
            "waking" => "waking",
            "working" or "waiting_for_subagents" when status.State != Generating => "working",
            _ => null,
        };

        // frames-v21 prefs.muse_rows: a Muse row (and every delta for one) goes only to a phone that said so.
        internal const string MusePrefix = "muse:";
        internal static bool IsMuseKey(string sessionId) => sessionId.StartsWith(MusePrefix, StringComparison.Ordinal);

        // CB-447 (frames-v18): the roster one phone is sent. A Paperclip row's persona goes only to a phone whose
        // stored prefs say paperclip_personas true; every other phone gets the row exactly as frames-v15 had it, so
        // its roster is byte for byte what it was. The same list comes back when nothing needs stripping.
        internal static IReadOnlyList<RelaySession> ForPhone(IReadOnlyList<RelaySession> rows, bool paperclipPersonas, bool museRows = false)
        {
            // frames-v21: without muse_rows a phone's roster is byte for byte what it was before Muse was on it.
            if (!museRows && rows.Any(r => r.Cli == MirrorProtocol.CliMuse))
                rows = rows.Where(r => r.Cli != MirrorProtocol.CliMuse).ToList();
            if (paperclipPersonas || !rows.Any(r => r.Cli == "paperclip" && r.Persona is not null)) return rows;
            return rows.Select(r => r.Cli == "paperclip" && r.Persona is not null ? r with { Persona = null } : r).ToList();
        }

        // The persona a phone draws for a session: the name the persona files
        // give it, the orb's own two-letter glyph for that name, and the team
        // colour if Claude Code assigned one, else the session's /color. No
        // picture — milestone 2's roster carries none — and nothing at all
        // without a name, since initials of nothing are not a persona.
        //
        // CB-321: and the persona's id (PersonaFrames.PersonaId over origin, the
        // file that named it) and the picture's hash when this desktop can offer
        // one right now. id is present whenever the persona is.
        internal static RelayPersona? PersonaFrom(string? name, SessionStatus status, string? origin = null, string? imageHash = null)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var color = PersonaColor(status.AgentColor) ?? PersonaColor(status.Color);
            return new RelayPersona(name, OrbGlyph.Initials(name), color, PersonaFrames.PersonaId(origin, name), imageHash);
        }

        // The colour names a phone may be sent (CB-314 addendum 4): exactly the
        // /color names an orb itself draws (OrbWindow.AgentColors, pinned equal
        // by RelaySettingsAndServiceTests), lowercase, never hex. Published as
        // contracts/persona-colors.json. Anything else — a hex value, a name
        // Claude Code adds later — is omitted and the phone draws neutral.
        internal static readonly IReadOnlyList<string> PersonaColors =
        [
            "red", "orange", "yellow", "green", "teal", "cyan", "blue",
            "purple", "violet", "magenta", "pink", "gray", "grey", "white",
        ];

        internal static string? PersonaColor(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var lower = name.Trim().ToLowerInvariant();
            return PersonaColors.Contains(lower) ? lower : null;
        }

        // since on the wire: integer Unix seconds, the same type and unit as
        // the envelope's ts and presence's last_seen (addendum 4).
        internal static long Timestamp(DateTimeOffset t) => t.ToUnixTimeSeconds();

        internal static byte[] RosterJson(long seq, IEnumerable<RelaySession> sessions)
        {
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteString("t", "roster");
                w.WriteNumber("seq", seq);
                w.WriteStartArray("sessions");
                foreach (var s in sessions)
                {
                    w.WriteStartObject();
                    w.WriteString("session_id", s.SessionId);
                    w.WriteString("cli", s.Cli);
                    w.WriteString("title", s.Title);
                    w.WriteString("cwd", s.Cwd);
                    w.WriteString("state", s.State);
                    w.WriteNumber("since", Timestamp(s.Since));
                    if (s.ParentSessionId is { } parent) w.WriteString("parent_session_id", parent);
                    if (s.Persona is { } p)
                    {
                        w.WriteStartObject("persona");
                        w.WriteString("name", p.Name);
                        w.WriteString("initials", p.Initials);
                        if (p.Color is { } color) w.WriteString("color", color);
                        if (p.Id is { } id) w.WriteString("id", id);
                        if (p.ImageHash is { } hash) w.WriteString("image_hash", hash);
                        if (p.ClipWaking is not null || p.ClipWorking is not null)
                        {
                            w.WriteStartObject("clips");
                            if (p.ClipWaking is { } waking) w.WriteString("waking", waking);
                            if (p.ClipWorking is { } working) w.WriteString("working", working);
                            w.WriteEndObject();
                        }
                        if (p.Tint is { } tint) w.WriteString("tint", tint);
                        w.WriteEndObject();
                    }
                    // CB-521 round 2 (frames-v21): after persona, only as stated, so every other row is byte for byte
                    // what it was.
                    if (s.MuseKind is { } kind) w.WriteString("kind", kind);
                    if (s.MuseDim) w.WriteBoolean("dim", true);
                    if (s.MuseDetail is { } detail) w.WriteString("detail", detail);
                    if (s.MuseClip is { } clip) w.WriteString("clip", clip);
                    if (s.MuseNextRun is { } next) w.WriteNumber("next_run", next);
                    if (s.MuseLastRun is { } last) w.WriteNumber("last_run", last);
                    if (s.MuseLastStatus is { } lastStatus) w.WriteString("last_status", lastStatus);
                    if (s.MuseLastSummary is { } lastSummary) w.WriteString("last_summary", lastSummary);
                    if (s.Host is { } host) w.WriteString("host", host);
                    if (s.Warn is { } warn) w.WriteString("warn", warn);
                    if (s.Color is { } sessionColor) w.WriteString("color", sessionColor);
                    if (s.Pics) w.WriteBoolean("pics", true);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return buffer.ToArray();
        }

        internal static byte[] DeltaJson(long seq, RelayDelta d)
        {
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteString("t", "delta");
                w.WriteNumber("seq", seq);
                w.WriteString("session_id", d.SessionId);
                if (d.State is { } state) w.WriteString("state", state);
                if (d.Title is { } title) w.WriteString("title", title);
                if (d.Since is { } since) w.WriteNumber("since", Timestamp(since));
                if (d.Removed) w.WriteBoolean("removed", true);
                if (d.Detail is { } detail) w.WriteString("detail", detail);
                w.WriteEndObject();
            }
            return buffer.ToArray();
        }
    }

    // The desktop's current rows, and what changed since the last scan.
    internal sealed class RelaySessionBook
    {
        private readonly Dictionary<string, RelaySession> _rows = new(StringComparer.Ordinal);

        // CB-521 (contract 2.13): the `detail` last sent for each Muse row, and when. A change is a delta, at most one
        // per row every DetailEvery, the latest value when the window ends; one that coincides with a state or title
        // delta rides it and does not wait.
        private readonly Dictionary<string, (string Value, DateTimeOffset At)> _detail = new(StringComparer.Ordinal);
        internal static readonly TimeSpan DetailEvery = TimeSpan.FromSeconds(10);

        internal RelaySession? Find(string sessionId) => _rows.GetValueOrDefault(sessionId);

        internal IReadOnlyList<RelaySession> Snapshot() =>
            _rows.Values.OrderBy(r => r.SessionId, StringComparer.Ordinal).ToList();

        internal RelayUpdate Update(IReadOnlyList<RelaySession> current, DateTimeOffset now)
        {
            var needsRoster = false;
            var deltas = new List<RelayDelta>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var raw in current)
            {
                var row = raw;
                seen.Add(row.SessionId);
                if (row.Unseen && _rows.TryGetValue(row.SessionId, out var prior)) row = row with { Broke = prior.Broke };
                if (!_rows.TryGetValue(row.SessionId, out var old))
                {
                    _rows[row.SessionId] = row with { Since = now };
                    if (row.Cli == MirrorProtocol.CliMuse) _detail[row.SessionId] = (row.MuseDetail ?? "", now);
                    needsRoster = true;
                    continue;
                }

                if (!row.SameShape(old)) needsRoster = true;

                var stateChanged = row.State != old.State;
                var titleChanged = row.Title != old.Title;
                var since = stateChanged ? now : old.Since;
                _rows[row.SessionId] = row with { Since = since };

                // CB-428: once per entry into Broke, and only for a row already known: a row first
                // seen Broke (start, reconnect, a new agent) is old news the roster already shows.
                var broke = row.Cli == MirrorProtocol.CliPaperclip && row.Broke is not null && old.Broke is null;

                // Muse detail: what the phones last heard against what the row says now.
                string? detailNow = null;
                if (row.Cli == MirrorProtocol.CliMuse)
                {
                    var (sentValue, sentAt) = _detail.TryGetValue(row.SessionId, out var d) ? d : (row.MuseDetail ?? "", now);
                    var cur = row.MuseDetail ?? "";
                    if (cur != sentValue && (stateChanged || titleChanged || now - sentAt >= DetailEvery))
                    {
                        detailNow = cur;
                        _detail[row.SessionId] = (cur, now);
                    }
                    else if (!_detail.ContainsKey(row.SessionId)) _detail[row.SessionId] = (sentValue, sentAt);
                }

                if (stateChanged || titleChanged || broke || detailNow is not null)
                    deltas.Add(new RelayDelta(row.SessionId,
                        stateChanged || broke ? row.State : null,
                        titleChanged ? row.Title : null,
                        stateChanged || broke ? since : null,
                        Removed: false,
                        // A Paperclip agent finishing a routine run is not news (principle 4):
                        // no From, so no `done` push and no summary.
                        From: stateChanged && row.Cli != MirrorProtocol.CliPaperclip && row.Cli != MirrorProtocol.CliMuse ? old.State : null,
                        BrokeWhy: broke ? row.Broke : null,
                        Detail: detailNow));
            }

            // Gone from the scan: one last delta saying it ended, and the row
            // goes. A later roster simply does not list it.
            var gone = new List<string>();
            foreach (var id in _rows.Keys)
                if (!seen.Contains(id)) gone.Add(id);
            foreach (var id in gone)
            {
                _rows.Remove(id);
                _detail.Remove(id);
                deltas.Add(new RelayDelta(id, RelayRoster.Ended, null, now, Removed: true));
            }

            return new RelayUpdate(needsRoster, deltas);
        }
    }

    // One phone's numbering. Not thread-safe; RelayClient owns one per phone
    // and touches it only from its send loop.
    internal sealed class RelayPhoneStream
    {
        internal long Seq { get; private set; }

        internal byte[] Roster(IEnumerable<RelaySession> sessions)
        {
            Seq = 1;
            return RelayRoster.RosterJson(Seq, sessions);
        }

        // Null before any roster: a delta numbered against nothing is a gap by
        // definition, so the phone must see a roster first.
        internal byte[]? Delta(RelayDelta delta)
        {
            if (Seq == 0) return null;
            Seq++;
            return RelayRoster.DeltaJson(Seq, delta);
        }

        // CB-316: the done delta goes to a phone that is offline too, because
        // the push is what reaches a backgrounded phone. Numbered even before
        // this process sent that phone a roster: the phone sees the gap and
        // resyncs, and it is sent a fresh roster on coming online anyway.
        internal byte[] DeltaForPush(RelayDelta delta)
        {
            Seq++;
            return RelayRoster.DeltaJson(Seq, delta);
        }
    }
}
