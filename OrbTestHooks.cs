using System.Text.Json;
using Avalonia.Threading;

namespace Orbweaver
{
    // Which orb a key named: one, or none with the keys that were candidates (empty for no match at all).
    internal sealed record OrbMatch(OrbWindow? Orb, IReadOnlyList<string> Candidates);

    // One right-click menu row as the real Opening handler leaves it.
    internal sealed record OrbMenuRow(string Header, bool Visible, bool Enabled, string Tip, bool Submenu);

    // CB-437: a test seam for driving an orb's right-click menu on a machine where synthetic input cannot open
    // one (measured on the Windows box: VK_APPS, WM_RBUTTON*, WM_CONTEXTMENU and mouse_event all failed to raise
    // it). Off unless the environment says ORBWEAVER_ORB_MENU_TEST_HOOKS=1 explicitly: no default, no setting, no UI,
    // and with it unset nothing here is started, so no timer runs and no file is read.
    //
    // Local only. A harness running inside the user's session appends one JSON command per line to
    // orb-menu-cmd.txt in the settings directory; the app takes the file (renames it away, so a command is
    // handled once) and appends one JSON answer per command to orb-menu-events.txt. There is no socket and no
    // listener, so nothing is reachable from the network beyond what a person on the machine could already
    // reach by writing into the settings directory.
    //
    // Commands, each {"id":"…","op":"…","key":"…","header":"…"}:
    //   menu   — opens the orb's menu through the real Opening handler and answers every top-level row with its
    //            header, visibility, enabled state and tooltip, as the handler left them
    //   click  — clicks the row with that header ("end" names the End row, whatever it says now) through the
    //            same Click handler a user's click reaches, refusing a row a user could not click. On the End
    //            row it then reports the row's text every time it changes, as {"op":"row"} events with the
    //            same id, until it reaches a final state (anything but "Ending on …", or the orb gone) or 40 s
    //   read   — the row now showing that header, read back: how the End row's text is watched as it changes
    //            ("Ending on …" → "Couldn't end: …", or the menu closing on success)
    //   close  — the menu closing, which releases what the rows were holding
    // `key` is an exact session key, or a substring naming exactly one orb; a substring that names several is
    // refused with the candidates listed, never a guess.
    internal static class OrbTestHooks
    {
        internal const string CommandFile = "orb-menu-cmd.txt";
        internal const string AnswerFile = "orb-menu-events.txt";
        internal static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);

        internal static bool Enabled(Func<string, string?> env) => BrandEnv.Get(BrandEnv.OrbTestHooks, env) == "1";

        private static DispatcherTimer? _timer;

        // Started once, on the UI thread, by SessionManager.Start. Returns whether it started.
        internal static bool StartIfEnabled(Func<string, OrbMatch> find) =>
            StartIfEnabled(Enabled(Environment.GetEnvironmentVariable), OrbweaverSettings.Directory, find);

        internal static bool StartIfEnabled(bool enabled, string dir, Func<string, OrbMatch> find)
        {
            if (!enabled || _timer is not null) return false;
            Directory.CreateDirectory(dir);
            _timer = new DispatcherTimer { Interval = PollEvery };
            _timer.Tick += (_, _) => Poll(dir, find);
            _timer.Start();
            return true;
        }

        internal static void StopForTests()
        {
            _timer?.Stop();
            _timer = null;
        }

        internal static bool Running => _timer is not null;

        // The orb for a key: exact, else the one whose key contains it. Two or more is refused with their keys,
        // so a harness never acts on the wrong orb and can see which ones it meant.
        internal static OrbMatch Resolve(string key, IReadOnlyDictionary<string, OrbWindow> orbs)
        {
            if (string.IsNullOrEmpty(key)) return new(null, []);
            if (orbs.TryGetValue(key, out var exact)) return new(exact, [key]);
            var hits = orbs.Where(o => o.Key.Contains(key, StringComparison.Ordinal)).ToList();
            return hits.Count == 1 ? new(hits[0].Value, [hits[0].Key]) : new(null, hits.Select(h => h.Key).OrderBy(k => k, StringComparer.Ordinal).ToList());
        }

        // End-row watches begun by a click: reported on each poll until final or timed out.
        private sealed record Watch(string Id, string Key, string Header, string? Last, DateTime Deadline);
        private static readonly List<Watch> Watches = [];
        internal static readonly TimeSpan WatchFor = TimeSpan.FromSeconds(40);

        internal static void ForgetWatchesForTests() { lock (Watches) Watches.Clear(); }

        // Takes the command file (renaming it away first, so a command written during the run is kept for the
        // next poll), answers each line, then reports any watched row that changed. Returns how many lines it
        // wrote.
        internal static int Poll(string dir, Func<string, OrbMatch> find, Func<DateTime>? now = null)
        {
            now ??= () => DateTime.UtcNow;
            var written = new List<string>();

            var cmd = Path.Combine(dir, CommandFile);
            if (File.Exists(cmd))
            {
                var taken = cmd + ".taken";
                var moved = true;
                try { File.Move(cmd, taken, overwrite: true); }
                catch (IOException) { moved = false; }   // the harness still has it open; the next poll gets it

                if (moved)
                {
                    foreach (var line in File.ReadAllLines(taken).Where(l => l.Trim().Length > 0))
                        written.AddRange(HandleLine(line, find, now()));
                    File.Delete(taken);
                }
            }

            written.AddRange(ReportWatches(find, now()));
            if (written.Count > 0) File.AppendAllLines(Path.Combine(dir, AnswerFile), written);
            return written.Count;
        }

        // The answer, plus the first row report when the click began a watch on the End row.
        private static IEnumerable<string> HandleLine(string line, Func<string, OrbMatch> find, DateTime now)
        {
            var answer = Handle(line, find);
            yield return answer;

            using var doc = JsonDocument.Parse(answer);
            var r = doc.RootElement;
            if (r.GetProperty("op").GetString() != "click" || !r.GetProperty("ok").GetBoolean()) yield break;

            using var cmd = JsonDocument.Parse(line);
            string F(string n) => cmd.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            if (!string.Equals(F("header"), "end", StringComparison.OrdinalIgnoreCase)) yield break;

            lock (Watches) Watches.Add(new Watch(F("id"), F("key"), "end", null, now + WatchFor));
        }

        private static IEnumerable<string> ReportWatches(Func<string, OrbMatch> find, DateTime now)
        {
            var lines = new List<string>();
            lock (Watches)
            {
                for (var i = Watches.Count - 1; i >= 0; i--)
                {
                    var w = Watches[i];
                    var orb = find(w.Key).Orb;
                    var row = orb?.RowForTest(w.Header) is { } item ? OrbWindow.RowOf(item) : null;
                    var header = row?.Header;

                    var gone = orb is null;
                    var final = gone || (header is not null && !header.StartsWith("Ending on ", StringComparison.Ordinal));
                    var timedOut = !final && now >= w.Deadline;

                    if (header != w.Last || final || timedOut)
                        lines.Add(RowEvent(w.Id, row, gone, final || timedOut, timedOut));
                    if (final || timedOut) Watches.RemoveAt(i);
                    else Watches[i] = w with { Last = header };
                }
            }
            lines.Reverse();   // oldest watch first
            return lines;
        }

        private static string RowEvent(string id, OrbMenuRow? row, bool gone, bool final, bool timedOut)
        {
            var o = new Dictionary<string, object?>
            {
                ["id"] = id, ["op"] = "row", ["ok"] = true, ["final"] = final,
                ["at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            };
            if (row is not null) { o["header"] = row.Header; o["tip"] = row.Tip; o["enabled"] = row.Enabled; }
            if (gone) o["orb_gone"] = true;
            if (timedOut) o["timed_out"] = true;
            return JsonSerializer.Serialize(o);
        }

        internal static string Handle(string line, Func<string, OrbMatch> find)
        {
            string id = "", op = "";
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string Field(string name) =>
                    root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString()! : "";
                id = Field("id");
                op = Field("op");
                var key = Field("key");
                var header = Field("header");

                if (op is not ("menu" or "click" or "read" or "close")) return Answer(id, op, false, error: "unknown op");
                var match = find(key);
                if (match.Orb is not { } orb)
                    return Answer(id, op, false, error: match.Candidates.Count > 1 ? "ambiguous key" : "no such orb",
                        candidates: match.Candidates.Count > 1 ? match.Candidates : null);

                switch (op)
                {
                    case "menu":
                        return Answer(id, op, true, rows: orb.OpenMenuForTest());
                    case "click":
                    {
                        var refused = orb.ClickMenuItemForTest(header);
                        return Answer(id, op, refused is null, error: refused);
                    }
                    case "read":
                        return orb.RowForTest(header) is { } row
                            ? Answer(id, op, true, rows: [OrbWindow.RowOf(row)])
                            : Answer(id, op, false, error: "no such row");
                    default:
                        orb.CloseMenuForTest();
                        return Answer(id, op, true);
                }
            }
            catch (JsonException)
            {
                return Answer(id, op, false, error: "bad json");
            }
        }

        private static string Answer(string id, string op, bool ok, string? error = null, IReadOnlyList<OrbMenuRow>? rows = null, IReadOnlyList<string>? candidates = null)
        {
            var o = new Dictionary<string, object?>
            {
                ["id"] = id, ["op"] = op, ["ok"] = ok,
                ["at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            };
            if (error is not null) o["error"] = error;
            if (candidates is not null) o["candidates"] = candidates;
            if (rows is not null)
                o["rows"] = rows.Select(r => new Dictionary<string, object>
                {
                    ["header"] = r.Header, ["visible"] = r.Visible, ["enabled"] = r.Enabled, ["tip"] = r.Tip, ["submenu"] = r.Submenu,
                }).ToList();
            return JsonSerializer.Serialize(o);
        }
    }
}
