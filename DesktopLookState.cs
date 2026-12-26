using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Orbweaver
{
    // What a profile's Claude Desktop look is doing, read back from the state
    // file the orbweaver-account-look mod writes (CB-598, look contract v1
    // section 3). One reading per profile, for the Settings page, the overlay
    // rule (CB-599) and the version-change rule (CB-600).
    //
    // Pure: the profile's current app version and its last launch time are
    // arguments, so nothing here reads settings or a clock. Read() is the only
    // part that touches the disk (one file read and its write time); Interpret()
    // is the whole rule over that file's text.
    //
    // When several readings apply, the first of these wins:
    //   0. AppPredatesMods: the profile's app version is known and below
    //      FirstAppVersionWithMods, and no valid state file says otherwise (see
    //      the constant). First because, by definition, no file contradicts it.
    //   1. Rechecking: the file's appVersion is not the profile's current one.
    //      Every verdict in the file is about another app version, so a "not
    //      supported" written before an update is exactly what has to be
    //      checked again rather than repeated (CB-600). An unknown current
    //      version never rechecks, and neither does a file whose appVersion is
    //      null: that session was not started by the desktop app (the phone
    //      drew it), so the file says nothing about the Desktop version, and an
    //      unknown version is not a different one. Refused layers are still
    //      listed in DroppedLayers under Rechecking.
    //   2. LookFileUnusable: palette `unreadable`, the mod's word for a look
    //      file that was there and was not a look. Ahead of NotSupported
    //      because a corrupt file says nothing about what this app takes.
    //   3. NotSupported: palette `wont-paint` or `refused`.
    //   4. LayerDropped: any other layer `refused`, drawn or not, since the
    //      engine refuses a layer whether or not a client is attached. Also a
    //      refused palette reset (a problems line beginning `palette reset`,
    //      CB-598 with #650): the person turned the colours off, the mod sent
    //      the empty palette that clears ours, and the engine refused it or no
    //      client drew it, so the mod kept palette `set` to retry next session.
    //      The app is still painting our palette, which is not "Applied" to
    //      someone who just turned it off. Reason carries that problems line.
    //   5. Applied when drawn; otherwise WaitingForSession ("no drawing client
    //      attached yet"), since applied means the engine said it draws.
    // A layer the file leaves out, or gives a value contract v1 does not
    // define, is "not reported": never dropped, never an error (it is listed
    // in Unrecognised when the value is unknown).
    // Ahead of 1 to 5, a file this reader cannot trust for this launch is
    // WaitingForSession with the reason: none, empty, not JSON, not an object,
    // another contract version, another profile, no layers object, or written
    // before the profile's last launch (by its `at`; equal counts as after; the
    // write time on disk only when `at` is missing or unreadable). A file
    // caught mid-write reads that way this time and as whatever it parses to
    // next time: the reader never retries or sleeps.
    //
    // Since CB-597 the mod writes nothing from a session Desktop is not
    // attached to, so the first file of a launch arrives at the attach with
    // palette and drawn together, and a session that is not drawn never
    // replaces a drawn reading for the same app version. Older files (CB-594's
    // session.start write, surfaces [] and drawn false) still read correctly:
    // they are WaitingForSession until the attach rewrites them.
    internal enum DesktopLookStatus
    {
        // No usable state file for this launch: none, empty, half-written,
        // malformed, another contract version or profile, older than the last
        // launch, or not drawn yet. Reason says which.
        WaitingForSession,

        // The file describes another app version than the profile runs now.
        Rechecking,

        // The palette is `wont-paint` or `refused`: this app version does not
        // take the look.
        NotSupported,

        // The palette stands, but an enabled layer was refused; DroppedLayers
        // names each.
        LayerDropped,

        // Drawn, and nothing enabled was refused.
        Applied,

        // The profile's Claude Desktop is older than any build known to run
        // mods, and no state file shows mods working there (CB-600).
        AppPredatesMods,

        // Orbweaver's look file for this profile was there but was not a look
        // (contract v1 addendum): every layer `unreadable`, and the reason
        // from the mod's `look file unusable:` line. Not a refusal by the app.
        LookFileUnusable,
    }

    internal sealed record DesktopLookReading(
        string ProfileId,
        DesktopLookStatus Status,
        // Why, in a sentence a person can read: always set for
        // WaitingForSession, Rechecking and AppPredatesMods; for
        // LookFileUnusable the mod's own reason ("" when it gave none); for
        // LayerDropped from a refused palette reset, the mod's whole
        // `palette reset ...` problems line; null otherwise.
        string? Reason,
        // The file's `appVersion` (null when the session was not started by
        // the desktop app, or there is no usable file).
        string? AppVersion,
        string? EngineVersion,
        bool Drawn,
        IReadOnlyList<string> Surfaces,
        // Every layer the file names, unknown names and values included.
        IReadOnlyDictionary<string, string> Layers,
        // The enabled layers the engine refused, in the file's order.
        IReadOnlyList<string> DroppedLayers,
        IReadOnlyList<string> Problems,
        // Layer names or values this contract version does not define, kept
        // and reported rather than dropped ("glow=set", "style=shimmering").
        IReadOnlyList<string> Unrecognised,
        // The file's own `at`, when it has a readable one.
        DateTimeOffset? WrittenAt);

    internal static class DesktopLookState
    {
        public const int ContractVersion = 1;

        // The oldest Claude Desktop build we have seen write a state file, so
        // the oldest known to run mods. It is an upper bound, not the true
        // first version with mods: an older build may run them too, and nobody
        // has measured one. So a valid state file always beats it. A file whose
        // appVersion is at or below the profile's current version shows mods
        // work at the current version (they do not disappear in a later
        // build), and then the profile is never AppPredatesMods, whatever this
        // constant says. A file from a higher version (a downgrade) or with a
        // null appVersion is no evidence for the current version.
        public const string FirstAppVersionWithMods = "20.3155.1";

        // The one open the reader makes, shared for writing and deleting. While
        // it is held, another process can write the file in place or delete it.
        // On Windows it does NOT let a rename over the file through: File.Move
        // with overwrite was refused with access denied on the win-x64 CI leg
        // (run 51895473457) under exactly these flags. So the mod's
        // temp-and-rename write can still be refused during a read, which is
        // tracked under CB-598. The read is brief, and the next write lands.
        // Internal so a test can hold exactly this handle.
        internal static FileStream OpenStateFile(string path) =>
            new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        // Reads `desktop-look/state/<id>.json` under `settingsDirectory`.
        // `currentAppVersion` is the version of the Claude Desktop the profile
        // runs now (null when unknown); `lastLaunch` is when Orbweaver last saw
        // it launched (null when unknown). Never throws for anything the file
        // holds or lacks.
        public static DesktopLookReading Read(
            string settingsDirectory,
            string profileId,
            string? currentAppVersion,
            DateTimeOffset? lastLaunch)
        {
            if (!DesktopLookPaths.IsProfileId(profileId))
            {
                return Waiting(profileId, $"\"{profileId}\" is not a profile folder name");
            }

            var path = DesktopLookPaths.StateFile(settingsDirectory, profileId);
            string? json;
            DateTimeOffset? writtenAt;

            try
            {
                // Shared for writing and deleting rather than File.ReadAllText's
                // read share, so a writer can replace the content in place or
                // delete the file while this read is open (see OpenStateFile
                // for what that does not cover on Windows: a rename over it).
                // The write time comes off the same handle, so it is this file's.
                using var stream = OpenStateFile(path);
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                json = reader.ReadToEnd();
                writtenAt = new DateTimeOffset(File.GetLastWriteTimeUtc(stream.SafeFileHandle), TimeSpan.Zero);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                json = null;
                writtenAt = null;
            }
            // ArgumentException and NotSupportedException are a belt behind the
            // id check: a path the platform refuses reads as waiting, never thrown.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Waiting(profileId, "the state file could not be read: " + e.Message);
            }

            return Interpret(profileId, json, writtenAt, currentAppVersion, lastLaunch);
        }

        // The same, under Orbweaver's real settings directory.
        public static DesktopLookReading Read(
            string profileId,
            string? currentAppVersion,
            DateTimeOffset? lastLaunch) =>
            Read(OrbweaverSettings.Directory, profileId, currentAppVersion, lastLaunch);

        // The rule itself, over a state file's text (null: no file) and its
        // write time on disk (used only when the file has no readable `at`).
        public static DesktopLookReading Interpret(
            string profileId,
            string? json,
            DateTimeOffset? fileWrittenAt,
            string? currentAppVersion,
            DateTimeOffset? lastLaunch)
        {
            var file = Parse(profileId, json, out var untrusted);

            if (PredatesMods(currentAppVersion) && !ShowsModsAt(file, currentAppVersion!))
            {
                return Waiting(profileId, $"this profile runs Claude {currentAppVersion}, older than {FirstAppVersionWithMods}, the oldest build known to run mods") with
                {
                    Status = DesktopLookStatus.AppPredatesMods,
                };
            }

            if (file is null)
            {
                return Waiting(profileId, untrusted!);
            }

            var writtenAt = file.At ?? fileWrittenAt;
            if (lastLaunch is { } launch && writtenAt is { } written && written < launch)
            {
                return Waiting(profileId, "the state file is from before the profile's last launch");
            }

            file.Layers.TryGetValue(Palette, out var palette);

            DesktopLookStatus status;
            string? reason = null;
            if (currentAppVersion is not null && file.AppVersion is not null && !SameVersion(file.AppVersion, currentAppVersion))
            {
                status = DesktopLookStatus.Rechecking;
                reason = $"the look was last checked on {file.AppVersion}; this profile now runs {currentAppVersion}";
            }
            else if (palette is Unreadable)
            {
                status = DesktopLookStatus.LookFileUnusable;
                reason = file.Problems
                    .Where(line => line.StartsWith(UnusablePrefix, StringComparison.Ordinal))
                    .Select(line => line[UnusablePrefix.Length..].Trim())
                    .FirstOrDefault() ?? "";
            }
            else if (palette is WontPaint or Refused)
            {
                status = DesktopLookStatus.NotSupported;
            }
            else if (file.Problems.FirstOrDefault(line => line.StartsWith(PaletteResetPrefix, StringComparison.Ordinal)) is { } reset)
            {
                status = DesktopLookStatus.LayerDropped;
                reason = reset;
            }
            else if (file.Dropped.Count > 0)
            {
                status = DesktopLookStatus.LayerDropped;
            }
            else if (file.Drawn)
            {
                status = DesktopLookStatus.Applied;
            }
            else
            {
                status = DesktopLookStatus.WaitingForSession;
                reason = "no drawing client attached yet";
            }

            return new DesktopLookReading(
                profileId, status, reason, file.AppVersion, file.EngineVersion, file.Drawn,
                file.Surfaces, file.Layers, file.Dropped, file.Problems, file.Unrecognised, file.At);
        }

        // Compares dotted versions numerically per component, a missing
        // component counting as 0. Null when either is not all digits and dots.
        internal static int? CompareVersions(string a, string b)
        {
            var x = Components(a);
            var y = Components(b);
            if (x is null || y is null)
            {
                return null;
            }

            for (var k = 0; k < Math.Max(x.Length, y.Length); k++)
            {
                var c = (k < x.Length ? x[k] : 0).CompareTo(k < y.Length ? y[k] : 0);
                if (c != 0)
                {
                    return c;
                }
            }

            return 0;
        }

        private static long[]? Components(string version)
        {
            var parts = version.Split('.');
            var numbers = new long[parts.Length];
            for (var k = 0; k < parts.Length; k++)
            {
                if (parts[k].Length == 0 || !parts[k].All(char.IsAsciiDigit) || !long.TryParse(parts[k], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[k]))
                {
                    return null;
                }
            }

            return numbers;
        }

        private static bool PredatesMods(string? current) =>
            current is not null && CompareVersions(current, FirstAppVersionWithMods) < 0;

        private static bool ShowsModsAt(StateFile? file, string current) =>
            file?.AppVersion is { } written && CompareVersions(written, current) <= 0;

        private static bool SameVersion(string a, string b) =>
            CompareVersions(a, b) is { } c ? c == 0 : string.Equals(a, b, StringComparison.Ordinal);

        private sealed record StateFile(
            string? AppVersion,
            string? EngineVersion,
            bool Drawn,
            IReadOnlyList<string> Surfaces,
            IReadOnlyDictionary<string, string> Layers,
            IReadOnlyList<string> Dropped,
            IReadOnlyList<string> Problems,
            IReadOnlyList<string> Unrecognised,
            DateTimeOffset? At);

        // The file as contract v1 describes it, or null with the reason it
        // cannot be trusted. The launch-time check is the caller's, since a
        // file too old for this launch is still evidence of mods working.
        private static StateFile? Parse(string profileId, string? json, out string? untrusted)
        {
            untrusted = null;
            if (json is null)
            {
                untrusted = "no session has written a state file yet";
                return null;
            }

            json = json.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(json))
            {
                untrusted = "the state file is empty, perhaps still being written";
                return null;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                untrusted = "the state file is not readable JSON, perhaps still being written";
                return null;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    untrusted = "the state file is not a JSON object";
                    return null;
                }

                if (!root.TryGetProperty("version", out var version)
                    || version.ValueKind != JsonValueKind.Number
                    || !version.TryGetInt32(out var number)
                    || number != ContractVersion)
                {
                    untrusted = $"the state file is not look contract version {ContractVersion}";
                    return null;
                }

                var fileProfile = StringOrNull(root, "profile");
                if (!string.Equals(fileProfile, profileId, StringComparison.Ordinal))
                {
                    untrusted = $"the state file is for profile \"{fileProfile}\", not \"{profileId}\"";
                    return null;
                }

                if (!root.TryGetProperty("layers", out var layersElement) || layersElement.ValueKind != JsonValueKind.Object)
                {
                    untrusted = "the state file has no layers";
                    return null;
                }

                var unrecognised = new List<string>();
                var dropped = new List<string>();
                var layers = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var layer in layersElement.EnumerateObject())
                {
                    if (layer.Value.ValueKind != JsonValueKind.String)
                    {
                        unrecognised.Add($"{layer.Name}: not a string");
                        continue;
                    }

                    var value = layer.Value.GetString()!;
                    layers[layer.Name] = value;
                    if (!Known.TryGetValue(layer.Name, out var allowed) || !allowed.Contains(value))
                    {
                        unrecognised.Add($"{layer.Name}={value}");
                    }

                    // A refused layer was enabled, or the engine would not have
                    // been asked; an unknown layer refused counts too.
                    if (layer.Name != Palette && value == Refused)
                    {
                        dropped.Add(layer.Name);
                    }
                }

                // A fixed order, not the file's: the contract's layers in table
                // order, then unknown ones as the file lists them, so the reading
                // never depends on how another program orders its keys.
                dropped = dropped
                    .Select((name, index) => (name, index))
                    .OrderBy(d => Array.IndexOf(TableOrder, d.name) is var k and >= 0 ? k : TableOrder.Length)
                    .ThenBy(d => d.index)
                    .Select(d => d.name)
                    .ToList();

                return new StateFile(
                    StringOrNull(root, "appVersion"),
                    StringOrNull(root, "engineVersion"),
                    root.TryGetProperty("drawn", out var d) && d.ValueKind == JsonValueKind.True,
                    Strings(root, "surfaces"),
                    layers,
                    dropped,
                    Strings(root, "problems"),
                    unrecognised,
                    ReadAt(root));
            }
        }

        private const string Palette = "palette";
        private const string Refused = "refused";
        private const string WontPaint = "wont-paint";
        private const string Unreadable = "unreadable";
        private const string UnusablePrefix = "look file unusable:";

        // A palette reset the engine refused or did not draw (CB-598, with the
        // mod's all-off reset in #650). The two lines are a contract with the
        // mod: register.tsx writes them, and a shared fixture in the mod's test
        // folder carries each through this reader.
        internal const string PaletteResetPrefix = "palette reset ";
        internal const string PaletteResetRefusedPrefix = "palette reset refused: ";
        internal const string PaletteResetNotDrawnPrefix = "palette reset not drawn: ";

        private static readonly string[] TableOrder = { Palette, "badge", "backdrop", "style", "sound" };

        // Contract v1's layers and the values each may take.
        private static readonly Dictionary<string, HashSet<string>> Known = new(StringComparer.Ordinal)
        {
            [Palette] = new(StringComparer.Ordinal) { "set", "off", Refused, WontPaint, Unreadable },
            ["badge"] = new(StringComparer.Ordinal) { "set", "off", Refused, "drawn", "not-asked", Unreadable },
            ["backdrop"] = new(StringComparer.Ordinal) { "set", "off", Refused, Unreadable },
            ["style"] = new(StringComparer.Ordinal) { "set", "off", Refused, Unreadable },
            ["sound"] = new(StringComparer.Ordinal) { "set", "off", Refused, Unreadable },
        };

        private static readonly IReadOnlyList<string> None = Array.Empty<string>();

        private static DesktopLookReading Waiting(string profileId, string reason) =>
            new(profileId, DesktopLookStatus.WaitingForSession, reason, null, null, false,
                None, new Dictionary<string, string>(), None, None, None, null);

        private static string? StringOrNull(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static IReadOnlyList<string> Strings(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : None;

        private static DateTimeOffset? ReadAt(JsonElement root) =>
            StringOrNull(root, "at") is { } text
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : null;
    }
}
