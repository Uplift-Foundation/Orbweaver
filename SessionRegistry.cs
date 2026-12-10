using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // Claude Code's own per-session registry at ~/.claude/sessions/<pid>.json —
    // NOT a Buddy invention, and not the same file AgentRoster reads. AgentRoster
    // asks a running `claude agents --json` for an in-memory list; this reads
    // what each session (including a headless one with no terminal to ask
    // anything of) writes to disk on its own, unprompted. A real, redacted
    // example:
    //
    //     {"pid":40957,"sessionId":"01991a2c-...","cwd":"/some/path",
    //      "version":"2.1.261","peerProtocol":1,
    //      "peerFeatures":["notify_idle","reply_across_default_dirs","artifact_yield"],
    //      "kind":"bg","entrypoint":"cli",
    //      "messagingSocketPath":"/tmp/cc-socks/40957.sock",
    //      "name":"job-hunter","jobId":"94f106","status":"idle",
    //      "bridgeSessionId":"..."}
    //
    // A sibling file in the same directory, `<pid>.<sha256hex(socketPath)>.key`,
    // holds the bearer token a caller needs to write to that socket —
    // `{"peerToken":"<32 lowercase hex>", ...}`. It is named off the socket
    // path rather than the pid alone because the pid is reused across restarts
    // and the socket is not; hashing the path is what SessionMessenger's caller
    // needs to find the right key without this file naming the pid twice.
    //
    // Kept pure and read-only, the same split AgentRoster and every registry
    // reader in this repo makes: this file only turns bytes already on disk
    // into an Entry, and never opens the socket it describes — that is
    // SessionMessenger's job, against a real Seams.
    internal static class SessionRegistry
    {
        // Only the fields a caller here can act on. PeerProtocol defaults to 0
        // when the JSON omits it, so an old session that predates the field
        // reads as "does not speak it" rather than accidentally matching
        // SupportedPeerProtocol by coincidence of a shared default.
        internal readonly record struct Entry(
            int Pid,
            string SessionId,
            string? Name,
            string Kind,
            int PeerProtocol,
            string SocketPath,
            string? Status,
            string? KeyPath,
            // The config root whose sessions/ directory this entry was read from.
            // Null when built by hand (Parse alone has no directory to name).
            string? ConfigRoot = null,
            // The Remote Control bridge session a headless job registered, when
            // it has one (CB-306). Null when absent or not a well-formed id.
            string? BridgeSessionId = null,
            // The Claude Code version that wrote the row ("version", e.g.
            // "2.1.317"; read off live rows 2026-11-03). Null when absent. Only
            // ever quoted back to the person, never compared (CB-306).
            string? Version = null);

        // The messaging protocol version this build of Buddy knows how to
        // speak. A registry entry naming a higher number is a newer Claude
        // Code than this app has been taught, and Speaks below refuses it
        // rather than guessing at a frame shape that may have changed.
        internal const int SupportedPeerProtocol = 1;

        // One registration, or null for anything that isn't a complete one.
        // Never throws — a corrupt or half-written status file (this one is
        // rewritten on every status change, so a reader can catch it mid-write)
        // is exactly as absent as a file that was never there.
        //
        // keyPath is not read from the JSON — the registry file doesn't name
        // its own key file — it is handed in by the caller, which for Scan
        // below means deriving it from the socket path first via KeyFileName.
        internal static Entry? Parse(string json, string? keyPath)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                if (!root.TryGetProperty("pid", out var pidEl)
                    || pidEl.ValueKind != JsonValueKind.Number
                    || !pidEl.TryGetInt32(out var pid))
                {
                    return null;
                }

                var sessionId = Str(root, "sessionId");
                if (string.IsNullOrWhiteSpace(sessionId)) return null;

                var socketPath = Str(root, "messagingSocketPath");
                if (string.IsNullOrWhiteSpace(socketPath)) return null;

                var peerProtocol = 0;
                if (root.TryGetProperty("peerProtocol", out var ppEl)
                    && ppEl.ValueKind == JsonValueKind.Number)
                {
                    ppEl.TryGetInt32(out peerProtocol);
                }

                return new Entry(
                    pid,
                    sessionId!,
                    Str(root, "name"),
                    Str(root, "kind") ?? "",
                    peerProtocol,
                    socketPath!,
                    Str(root, "status"),
                    keyPath,
                    BridgeSessionId: ClaudeCloudRoster.IsWellFormedId(Str(root, "bridgeSessionId"))
                        ? Str(root, "bridgeSessionId") : null,
                    Version: string.IsNullOrWhiteSpace(Str(root, "version")) ? null : Str(root, "version")!.Trim());
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // Named off the socket path rather than the pid, for the reason the
        // header comment gives: the pid is reused, the socket path is not, and
        // a caller matching a key to an entry must match on the thing that is
        // actually unique to this run.
        //
        // CB-546: on Windows Claude Code hashes the LOWERCASED pipe path (a
        // pipe namespace is case-insensitive). Measured on 2 of 2 real Windows
        // sessions: `\\.\pipe\LOCAL\cc-msg-e1581a26...` as-is hashes to a file that does
        // not exist, lowercased to the real key file. Unix paths are hashed as
        // they are (case-sensitive filesystem).
        internal static string KeyFileName(int pid, string socketPath)
        {
            var hashed = PipeNameOf(socketPath) is null ? socketPath : socketPath.ToLowerInvariant();
            return $"{pid}.{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hashed)))}.key";
        }

        // Every registration under every config root — one Claude Code account
        // can be running several background sessions at once, and a machine
        // with more than one account (ClaudeConfigRoots.All) has one registry
        // per account, none of which know about the others.
        //
        // One bad file must not stop the scan of the rest, the same rule
        // AgentRoster.ParseAgentsJson follows for one bad row: a session
        // mid-write to its own status file is not a reason to lose every
        // other session's entry.
        internal static IReadOnlyList<Entry> Scan(IReadOnlyList<string> configRoots)
        {
            Interlocked.Increment(ref _walksMade);
            var found = new List<Entry>();

            foreach (var root in configRoots)
            {
                var sessionsDir = Path.Combine(root, "sessions");
                if (!Directory.Exists(sessionsDir)) continue;

                foreach (var file in Directory.GetFiles(sessionsDir, "*.json"))
                {
                    try
                    {
                        var json = File.ReadAllText(file);

                        // Parsed once without a key to learn the socket path,
                        // then re-parsed — cheaper than threading the socket
                        // path back out separately — with whichever key file
                        // actually exists on disk for it.
                        var withoutKey = Parse(json, null);
                        if (withoutKey is null) continue;

                        var keyPath = Path.Combine(
                            sessionsDir, KeyFileName(withoutKey.Value.Pid, withoutKey.Value.SocketPath));

                        found.Add(File.Exists(keyPath)
                            ? withoutKey.Value with { KeyPath = keyPath, ConfigRoot = root }
                            : withoutKey.Value with { ConfigRoot = root });
                    }
                    catch
                    {
                        // Not readable, not JSON, or gone between the listing
                        // and the read — same as any other file this app polls
                        // on a live, changing directory.
                    }
                }
            }

            return found;
        }

        // CB-415: how long ScanCached holds a walk. RemoteMirrorServer asks
        // once per session while a roster is built on the peer pump, and each
        // ask was a full walk of every registry on disk. Claude Code writes
        // these files from its own process, so there is no in-process write to
        // invalidate on; the hold is kept short instead. A session that
        // registers is seen within this window, and a session that exits is
        // never mistaken for live because callers re-check the pid on every
        // lookup rather than trusting the cached row.
        internal static readonly TimeSpan ScanHeldFor = TimeSpan.FromSeconds(2);

        // Every call of Scan, whoever made it. Counted inside Scan so a test can
        // tell how many walks a build cost on the old path as well as the new.
        private static int _walksMade;
        internal static int WalksMade => Volatile.Read(ref _walksMade);

        // Seams so a test can count walks and move the clock without sleeping.
        internal static Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;
        internal static Func<IReadOnlyList<string>, IReadOnlyList<Entry>> Walk { get; set; } = Scan;

        private static readonly object CacheGate = new();
        private static (DateTime At, string Roots, IReadOnlyList<Entry> Entries)? _held;

        // Scan, answered from the last walk when it is younger than ScanHeldFor
        // and was made over the same roots.
        internal static IReadOnlyList<Entry> ScanCached(IReadOnlyList<string> configRoots)
        {
            var key = string.Join('\n', configRoots);
            var now = Now();
            lock (CacheGate)
                if (_held is { } h && h.Roots == key && now - h.At < ScanHeldFor) return h.Entries;

            var entries = Walk(configRoots);
            lock (CacheGate) _held = (now, key, entries);
            return entries;
        }

        internal static void ForgetScan() { lock (CacheGate) _held = null; }

        // The one live entry for a session id, or null.
        //
        // Ordinal, not ignore-case: session ids are GUIDs Claude Code assigns,
        // never something a person typed, so there is no casing mismatch to be
        // lenient about — unlike AgentRoster.Resolve's peer *names*.
        //
        // pidAlive is a caller-supplied delegate rather than ProcessLiveness
        // called directly, the same seam AgentRoster and every other liveness
        // check in this repo takes, so a stale registry entry left behind by a
        // session that has since exited (its own status file is not always
        // cleaned up on a crash) is never mistaken for a live one.
        internal static Entry? Find(IReadOnlyList<Entry> entries, string sessionId, Func<int, bool> pidAlive)
        {
            foreach (var entry in entries)
            {
                if (!string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal)) continue;
                if (pidAlive(entry.Pid)) return entry;
            }

            return null;
        }

        // Whether this entry is something SessionMessenger can actually write
        // to: a protocol version this build understands and a socket path that
        // is present. Claude Code on Windows names its endpoint
        // `\\.\pipe\LOCAL\cc-msg-<hex>`, a named pipe rather than a Unix
        // socket; SessionMessenger.WriteToSocket dials either (CB-546), so a
        // pipe path speaks too. Before CB-546 it was refused here because
        // .NET's UnixDomainSocketEndPoint cannot dial it.
        internal static bool Speaks(Entry e) =>
            e.PeerProtocol == SupportedPeerProtocol
            && !string.IsNullOrEmpty(e.SocketPath);

        private const string PipePrefix = @"\\.\pipe\";

        // The pipe's name after `\\.\pipe\`, or null for a Unix socket path
        // (or an empty one): the one decision WriteToSocket branches on.
        internal static string? PipeNameOf(string? socketPath) =>
            !string.IsNullOrEmpty(socketPath) && socketPath.StartsWith(PipePrefix, StringComparison.Ordinal)
                ? socketPath[PipePrefix.Length..]
                : null;

        private static string? Str(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }
}
