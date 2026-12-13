using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Orbweaver
{
    // One `claude agents --json` answer per Claude Code config directory, shared
    // by everything on this machine that asks for it, and re-asked only when
    // something it is made of has changed (CB-559).
    //
    // Why this exists. Every `claude` start reads its credentials through
    // /usr/bin/security, which is a keychain read. BackgroundJobs.States asked
    // every live account every ten seconds, and AgentRoster.Read asked again for
    // each peer hello and relay roster, so on a MacBook with four live accounts
    // Orbweaver launched about 22 of them a minute, around 130 keychain reads a
    // minute from this one app. securityd crashed on Warren's MacBook with no
    // test running, with the same stack as the test-run crashes, so steady
    // keychain load is part of what brings it down, and Orbweaver ran on every
    // user's Mac.
    //
    // What the listing is made of, read off a real machine rather than
    // remembered. A background row is a directory under `<dir>/jobs/<id>` whose
    // state.json holds `state`, `sessionId` and `name`; an interactive row is
    // `<dir>/sessions/<pid>.json` with `sessionId`, `name` and `status`; and
    // which jobs are listed at all is the daemon's `<dir>/daemon/roster.json`.
    // Nothing a consumer reads comes from anywhere else. So the fingerprint is
    // those fields and not the files' timestamps: a working job rewrites its
    // state.json every few seconds, and a modification-time signal would change
    // as often as the thing it is trying to avoid asking.
    //
    // Each poll costs a few small file reads and a liveness check per pid, with
    // no process. A changed fingerprint (a job's state, a session going from
    // busy to idle, a rename, a pid that died, a worker added to the roster)
    // asks `claude` at once. An unchanged one reuses the last good answer for up
    // to HardCap, which exists for the change a fingerprint cannot see — the
    // daemon alone knows something the files do not say yet.
    //
    // Only a good answer is kept. A failed run is returned to its caller as it
    // happened and the next call tries again, exactly as before.
    internal sealed class ClaudeAgentsListing
    {
        internal static readonly TimeSpan HardCap = TimeSpan.FromSeconds(120);

        private sealed class Slot
        {
            internal readonly object Gate = new();
            internal string? Fingerprint;
            internal DateTime At;
            internal AgentRoster.RunOutcome? Last;
        }

        private readonly Func<string?, AgentRoster.RunOutcome> _run;
        private readonly Func<string?, string> _fingerprint;
        private readonly Func<DateTime> _now;
        private readonly TimeSpan _cap;
        private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

        // Called after every real run with the config dir, the reason and the
        // outcome, so the app can log it and a test can count it.
        internal Action<string?, string, bool>? Ran;

        internal ClaudeAgentsListing(
            Func<string?, AgentRoster.RunOutcome> run,
            Func<string?, string> fingerprint,
            Func<DateTime>? now = null,
            TimeSpan? cap = null)
        {
            _run = run;
            _fingerprint = fingerprint;
            _now = now ?? (() => DateTime.UtcNow);
            _cap = cap ?? HardCap;
        }

        // What a run has to be to be kept.
        internal static bool Good(AgentRoster.RunOutcome run) =>
            run is { BinaryFound: true, Started: true, TimedOut: false, ExitCode: 0, Stdout: not null, Threw: null };

        // The listing for one account: null for the inherited one, the config
        // directory for any other. Held under the account's own gate across the
        // run, so callers that arrive together share one launch instead of each
        // starting their own.
        internal AgentRoster.RunOutcome Get(string? configDir)
        {
            var slot = _slots.GetOrAdd(configDir ?? "", _ => new Slot());

            lock (slot.Gate)
            {
                var fingerprint = _fingerprint(configDir);
                var now = _now();

                string reason;
                if (slot.Last is not { } last) reason = "first";
                else if (fingerprint != slot.Fingerprint) reason = "changed";
                else if (now - slot.At >= _cap) reason = "cap";
                else return last;

                var fresh = _run(configDir);
                var good = Good(fresh);

                if (good)
                {
                    slot.Last = fresh;
                    slot.Fingerprint = fingerprint;
                    slot.At = now;
                }
                else
                {
                    slot.Last = null;
                }

                Ran?.Invoke(configDir, reason, good);
                return fresh;
            }
        }

        // The next Get asks `claude` again. For a caller that has just changed
        // what the listing says — a job stopped — and must not read the old one.
        internal void Invalidate(string? configDir)
        {
            if (_slots.TryGetValue(configDir ?? "", out var slot))
                lock (slot.Gate) slot.Last = null;
        }

        // --- the shared instance -----------------------------------------------

        internal static ClaudeAgentsListing Shared { get; } = new ClaudeAgentsListing(RealRun, RealFingerprint)
        {
            Ran = (dir, reason, good) => MirrorLog.Say("agents-listing-run",
                $"dir={Path.GetFileName(dir ?? DefaultDir())} reason={reason} ok={good}")
        };

        // The directory a null config dir means: what this process inherited,
        // else ~/.claude, the same resolution BackgroundJobs.Accounts makes.
        internal static string DefaultDir() => DefaultDir(
            Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        internal static string DefaultDir(string? inherited, string home) =>
            string.IsNullOrWhiteSpace(inherited)
                ? Path.Combine(home, ".claude")
                : inherited.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Excluded from coverage: starts the `claude` CLI as a real subprocess.
        // What it prints is parsed elsewhere (AgentRoster.ParseAgentsJson,
        // BackgroundJobs.Parse) and what to do with a failure is Good/Interpret,
        // all covered; this is the launch, its timeout and the kill for a CLI
        // that never answers.
        [ExcludeFromCodeCoverage]
        private static AgentRoster.RunOutcome RealRun(string? configDir)
        {
            var claude = ClaudeBinary.Path;
            if (claude is null) return new AgentRoster.RunOutcome(false, false, false, 0, null, null);

            try
            {
                using var process = Process.Start(AgentRoster.AgentsProcess(claude, configDir));
                if (process is null) return new AgentRoster.RunOutcome(true, false, false, 0, null, null);

                // Both pipes drained before waiting, for two reasons: a blocking
                // read makes the timeout unreachable, and an undrained stderr can
                // deadlock a chatty child.
                var outTask = process.StandardOutput.ReadToEndAsync();
                var errTask = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(5000))
                {
                    try { ProcessTreeKill.Kill(process); } catch { }
                    return new AgentRoster.RunOutcome(true, true, true, 0, null, null);
                }

                var stdout = outTask.GetAwaiter().GetResult();
                errTask.GetAwaiter().GetResult();

                return new AgentRoster.RunOutcome(true, true, false, process.ExitCode, stdout, null);
            }
            catch (Exception ex)
            {
                return new AgentRoster.RunOutcome(true, true, false, 0, null, ex.GetType().Name);
            }
        }

        [ExcludeFromCodeCoverage]
        private static string RealFingerprint(string? configDir) =>
            Fingerprint(configDir ?? DefaultDir(), PidAlive);

        [ExcludeFromCodeCoverage]
        private static bool PidAlive(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        // --- the fingerprint -------------------------------------------------------

        // The fields the listing is made of, from the files that hold them. Pure
        // over a directory and a liveness check, so a test can build the files.
        // Unreadable or malformed files contribute a marker rather than throwing,
        // and a directory that is not there fingerprints as empty: either way the
        // answer is a string, and a changed string is a fresh ask.
        internal static string Fingerprint(string configDir, Func<int, bool> alive)
        {
            var lines = new List<string>();

            foreach (var jobDir in Dirs(Path.Combine(configDir, "jobs")))
            {
                var state = Path.Combine(jobDir, "state.json");
                if (!File.Exists(state)) continue;

                lines.Add($"job {Path.GetFileName(jobDir)} {Fields(state, "state", "sessionId", "name")}");
            }

            foreach (var session in Files(Path.Combine(configDir, "sessions"), "*.json"))
            {
                var pid = int.TryParse(Path.GetFileNameWithoutExtension(session), out var p) ? p : -1;
                lines.Add($"session {pid} alive={pid > 0 && alive(pid)} " +
                          Fields(session, "sessionId", "name", "status", "kind"));
            }

            lines.Add("roster " + Roster(Path.Combine(configDir, "daemon", "roster.json"), alive));

            lines.Sort(StringComparer.Ordinal);
            return string.Join('\n', lines);
        }

        private static IEnumerable<string> Dirs(string dir)
        {
            try { return Directory.Exists(dir) ? Directory.GetDirectories(dir) : []; }
            catch (IOException) { return []; }
            catch (UnauthorizedAccessException) { return []; }
        }

        private static IEnumerable<string> Files(string dir, string pattern)
        {
            try { return Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : []; }
            catch (IOException) { return []; }
            catch (UnauthorizedAccessException) { return []; }
        }

        private static string Fields(string path, params string[] names)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return "?";

                return string.Join('|', names.Select(n =>
                    doc.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : ""));
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                // A file caught mid-write reads as a marker, then as itself
                // next poll; either way the fingerprint moved.
                return "?";
            }
        }

        // The daemon's workers: which jobs it hosts, on which pid, alive or not.
        private static string Roster(string path, Func<int, bool> alive)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var parts = new List<string>();

                if (doc.RootElement.TryGetProperty("supervisorPid", out var sup) && sup.TryGetInt32(out var supPid))
                    parts.Add($"sup={supPid}:{alive(supPid)}");

                if (doc.RootElement.TryGetProperty("workers", out var workers) && workers.ValueKind == JsonValueKind.Object)
                    foreach (var w in workers.EnumerateObject())
                    {
                        var pid = w.Value.TryGetProperty("pid", out var pv) && pv.TryGetInt32(out var n) ? n : -1;
                        var session = w.Value.TryGetProperty("sessionId", out var sv) && sv.ValueKind == JsonValueKind.String
                            ? sv.GetString() : "";
                        parts.Add($"{w.Name}:{pid}:{session}:{pid > 0 && alive(pid)}");
                    }

                parts.Sort(StringComparer.Ordinal);
                return string.Join(',', parts);
            }
            catch (FileNotFoundException) { return "none"; }
            catch (DirectoryNotFoundException) { return "none"; }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                return "?";
            }
        }
    }
}
