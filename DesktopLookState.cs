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
    //   1. Rechecking: the file's appVersion is not the profile's current one.
    //      Every verdict in the file is about another app version, so a "not
    //      supported" written before an update is exactly what has to be
    //      checked again rather than repeated (CB-600). An unknown current
    //      version never rechecks; a file with no appVersion against a known
    //      one does, since it says nothing about this version.
    //   2. NotSupported: palette `wont-paint` or `refused`.
    //   3. LayerDropped: any other layer `refused`, drawn or not, since the
    //      engine refuses a layer whether or not a client is attached.
    //   4. Applied when drawn; otherwise WaitingForSession ("no drawing client
    //      attached yet"), since applied means the engine said it draws.
    // Ahead of all four, a file this reader cannot trust for this launch is
    // WaitingForSession with the reason: none, empty, not JSON, not an object,
    // another contract version, another profile, no layers object, or written
    // before the profile's last launch.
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
    }

    internal sealed record DesktopLookReading(
        string ProfileId,
        DesktopLookStatus Status,
        // Why, in a sentence a person can read: always set for
        // WaitingForSession and Rechecking, null otherwise.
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
                json = File.ReadAllText(path);
                writtenAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                json = null;
                writtenAt = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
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
            if (json is null)
            {
                return Waiting(profileId, "no session has written a state file yet");
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                return Waiting(profileId, "the state file is empty, perhaps still being written");
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                return Waiting(profileId, "the state file is not readable JSON, perhaps still being written");
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return Waiting(profileId, "the state file is not a JSON object");
                }

                if (!root.TryGetProperty("version", out var version)
                    || version.ValueKind != JsonValueKind.Number
                    || !version.TryGetInt32(out var number)
                    || number != ContractVersion)
                {
                    return Waiting(profileId, $"the state file is not look contract version {ContractVersion}");
                }

                var fileProfile = StringOrNull(root, "profile");
                if (!string.Equals(fileProfile, profileId, StringComparison.Ordinal))
                {
                    return Waiting(profileId, $"the state file is for profile \"{fileProfile}\", not \"{profileId}\"");
                }

                if (!root.TryGetProperty("layers", out var layersElement) || layersElement.ValueKind != JsonValueKind.Object)
                {
                    return Waiting(profileId, "the state file has no layers");
                }

                var at = ReadAt(root);
                var writtenAt = at ?? fileWrittenAt;
                if (lastLaunch is { } launch && writtenAt is { } written && written < launch)
                {
                    return Waiting(profileId, "the state file is from before the profile's last launch");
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

                var appVersion = StringOrNull(root, "appVersion");
                var engineVersion = StringOrNull(root, "engineVersion");
                var drawn = root.TryGetProperty("drawn", out var d) && d.ValueKind == JsonValueKind.True;
                var surfaces = Strings(root, "surfaces");
                var problems = Strings(root, "problems");
                layers.TryGetValue(Palette, out var palette);

                DesktopLookStatus status;
                string? reason = null;
                if (currentAppVersion is not null && !string.Equals(appVersion, currentAppVersion, StringComparison.Ordinal))
                {
                    status = DesktopLookStatus.Rechecking;
                    reason = appVersion is null
                        ? $"the look was last checked in a session the desktop app did not start; this profile now runs {currentAppVersion}"
                        : $"the look was last checked on {appVersion}; this profile now runs {currentAppVersion}";
                }
                else if (palette is WontPaint or Refused)
                {
                    status = DesktopLookStatus.NotSupported;
                }
                else if (dropped.Count > 0)
                {
                    status = DesktopLookStatus.LayerDropped;
                }
                else if (drawn)
                {
                    status = DesktopLookStatus.Applied;
                }
                else
                {
                    status = DesktopLookStatus.WaitingForSession;
                    reason = "no drawing client attached yet";
                }

                return new DesktopLookReading(
                    profileId, status, reason, appVersion, engineVersion, drawn,
                    surfaces, layers, dropped, problems, unrecognised, at);
            }
        }

        private const string Palette = "palette";
        private const string Refused = "refused";
        private const string WontPaint = "wont-paint";

        // Contract v1's layers and the values each may take.
        private static readonly Dictionary<string, HashSet<string>> Known = new(StringComparer.Ordinal)
        {
            [Palette] = new(StringComparer.Ordinal) { "set", "off", Refused, WontPaint },
            ["badge"] = new(StringComparer.Ordinal) { "set", "off", Refused, "drawn", "not-asked" },
            ["backdrop"] = new(StringComparer.Ordinal) { "set", "off", Refused },
            ["style"] = new(StringComparer.Ordinal) { "set", "off", Refused },
            ["sound"] = new(StringComparer.Ordinal) { "set", "off", Refused },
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
