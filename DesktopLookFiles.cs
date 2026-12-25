using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // CB-593: one profile as the look files describe it. Id is the profile's
    // folder name (DesktopLookPaths' id), UserData its absolute userData path,
    // Logo the absolute path of the account's PNG or null. Layers are this
    // profile's own switches, null for the contract's defaults: the switches are
    // per profile (CB-598's Settings look page), so one profile's choice never
    // rewrites another's file.
    internal sealed record DesktopLookEntry(string Id, string UserData, AccountLook Look, string? Logo, DesktopLookLayers? Layers = null);

    // The user's layer switches, with the contract's defaults, as each profile
    // stores them in ProfileSettings (set from CB-598's Settings look page).
    internal sealed record DesktopLookLayers(
        bool Palette = true, bool Badge = true, bool Backdrop = true, bool Style = true, bool Sound = false)
    {
        internal static DesktopLookLayers From(OrbweaverSettings.ProfileSettings p) =>
            new(p.LookPalette, p.LookBadge, p.LookBackdrop, p.LookStyle, p.LookSound);
    }

    // The text of index.json and of one look file (look contract v1, sections 1
    // and 2), in the contract's key order. Pure, so the shape a mod in another
    // process reads is asserted without a disk.
    internal static class DesktopLookFiles
    {
        internal const string IndexFileName = "index.json";

        internal static string LookJson(DesktopLookEntry entry) => LookJson(entry, entry.Layers ?? new DesktopLookLayers());

        internal static string LookJson(DesktopLookEntry entry, DesktopLookLayers layers)
        {
            var palette = AccountLookPalette.For(entry.Look.Colour);
            return Json(w =>
            {
                w.WriteNumber("version", 1);
                w.WriteString("profile", entry.Id);
                w.WriteString("name", entry.Look.Name);
                w.WriteString("initials", entry.Look.Glyph);
                if (entry.Logo is { } logo) w.WriteString("logo", logo);
                else w.WriteNull("logo");
                w.WriteString("accent", palette.Accent);
                w.WriteBoolean("neutral", palette.Neutral);
                w.WriteStartObject("anchors");
                Anchors(w, "light", palette.Light);
                Anchors(w, "dark", palette.Dark);
                w.WriteEndObject();
                w.WriteStartObject("layers");
                w.WriteBoolean("palette", layers.Palette);
                w.WriteBoolean("badge", layers.Badge);
                w.WriteBoolean("backdrop", layers.Backdrop);
                w.WriteBoolean("style", layers.Style);
                w.WriteBoolean("sound", layers.Sound);
                w.WriteEndObject();
            });
        }

        internal static string IndexJson(string settingsDirectory, IEnumerable<DesktopLookEntry> entries) =>
            Json(w =>
            {
                w.WriteNumber("version", 1);
                w.WriteStartArray("profiles");
                foreach (var entry in entries.OrderBy(e => e.Id, StringComparer.Ordinal))
                {
                    w.WriteStartObject();
                    w.WriteString("id", entry.Id);
                    w.WriteString("userData", entry.UserData);
                    w.WriteString("look", DesktopLookPaths.LookFile(settingsDirectory, entry.Id));
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            });

        private static void Anchors(Utf8JsonWriter w, string mode, IReadOnlyList<(string Role, string Hex)> anchors)
        {
            w.WriteStartObject(mode);
            foreach (var (role, hex) in anchors) w.WriteString(role, hex);
            w.WriteEndObject();
        }

        private static string Json(Action<Utf8JsonWriter> body)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                body(w);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
        }
    }

    // CB-593: keeps desktop-look/ in step with the profiles. A file is written
    // only when its text would change, always atomically (a temp file in the
    // same folder, then a rename over the old one, so the mod never reads half
    // a file), and a profile's look file goes when the profile does. The mod's
    // state/ folder is the mod's, and is never touched here.
    internal static class DesktopLookWriter
    {
        // Returns how many files were written or removed, 0 for a no-op sync.
        //
        // One file that cannot be written (an editor or a virus scanner holding
        // it) costs that file and nothing else: every other profile's file, the
        // index and the sweep still happen, and each failure is reported through
        // SyncFailed. Throwing out of the loop instead left every later profile
        // without its look until the lock cleared (CB-593 QA). Only a folder that
        // cannot be made at all stops the sync, and SyncProfiles reports that.
        internal static int Sync(string settingsDirectory, IReadOnlyList<DesktopLookEntry> entries)
        {
            var directory = DesktopLookPaths.Directory(settingsDirectory);

            // A machine with no Claude Desktop profile gets no folder at all,
            // rather than an empty index written on every refresh.
            if (entries.Count == 0 && !Directory.Exists(directory)) return 0;
            Directory.CreateDirectory(directory);
            var changes = 0;

            foreach (var entry in entries)
                changes += Try(() => WriteIfChanged(DesktopLookPaths.LookFile(settingsDirectory, entry.Id), DesktopLookFiles.LookJson(entry)));

            changes += Try(() => WriteIfChanged(Path.Combine(directory, DesktopLookFiles.IndexFileName),
                DesktopLookFiles.IndexJson(settingsDirectory, entries)));

            // Ignoring case, because APFS and NTFS do: on those, `claude-work.json`
            // left from an earlier profile IS `Claude-Work`'s file. Written over,
            // it keeps the old name's case, and an ordinal comparison then swept
            // away the file just written, so the profile had no look until the
            // next refresh. On a case-sensitive volume the cost of this is a
            // stale file left behind, which hides nothing anybody reads.
            var ids = entries.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, DesktopLookFiles.IndexFileName, StringComparison.OrdinalIgnoreCase)
                    || ids.Contains(Path.GetFileNameWithoutExtension(name))) continue;
                changes += Try(() => { File.Delete(file); return true; });
            }

            // A crash between writing a temp file and renaming it leaves the temp
            // behind for ever. Only this writer's own names, and only once they
            // are older than any write takes, because another sync may be
            // between those two steps right now.
            foreach (var file in Directory.EnumerateFiles(directory, "*.tmp"))
            {
                if (!IsWriterTemp(Path.GetFileName(file))) continue;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < OrphanedTempAge) continue;
                changes += Try(() => { File.Delete(file); return true; });
            }

            return changes;
        }

        internal static readonly TimeSpan OrphanedTempAge = TimeSpan.FromMinutes(1);

        // "<name>.json.<32 hex>.tmp", the shape WriteIfChanged gives its temp files.
        internal static bool IsWriterTemp(string fileName) =>
            fileName.EndsWith(".tmp", StringComparison.Ordinal)
            && fileName.Length > ".json.".Length + 32 + ".tmp".Length
            && fileName[..^".tmp".Length] is var stem
            && stem[^33] == '.'
            && stem[^32..].All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            && stem[..^33].EndsWith(".json", StringComparison.Ordinal);

        private static int Try(Func<bool> step)
        {
            try
            {
                return step() ? 1 : 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SyncFailed?.Invoke(e);
                return 0;
            }
        }

        internal static bool WriteIfChanged(string path, string content)
        {
            if (File.Exists(path) && File.ReadAllText(path) == content) return false;
            WriteAtomically(path, content);
            return true;
        }

        // An unconditional write, for a caller that must touch the file even
        // when its text is unchanged: CB-598's Re-apply, which the mod notices
        // by the write itself. The same temp-then-rename as every write here,
        // so the temp files keep the one naming scheme the crash sweep knows.
        // A failure is reported through SyncFailed, like a sync's, and answered
        // false rather than thrown.
        internal static bool Rewrite(string path, string content)
        {
            try
            {
                WriteAtomically(path, content);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SyncFailed?.Invoke(e);
                return false;
            }
        }

        private static void WriteAtomically(string path, string content)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        // The profiles as the tray knows them, turned into entries. A folder name
        // that is not a profile id (it could put a file outside desktop-look/)
        // is skipped rather than thrown on.
        internal static IReadOnlyList<DesktopLookEntry> EntriesFor(
            IEnumerable<ProfileView> profiles, string iconsDirectory, Func<string, DesktopLookLayers>? layersFor = null)
        {
            var entries = new List<DesktopLookEntry>();
            foreach (var profile in profiles)
            {
                var id = Path.GetFileName(profile.Directory);
                if (!DesktopLookPaths.IsProfileId(id)) continue;

                var look = AccountLooks.ForProfile(id, profile.IsDefault, profile.DisplayName);
                var logo = look.IconFile is { } icon && File.Exists(Path.Combine(iconsDirectory, icon))
                    ? Path.GetFullPath(Path.Combine(iconsDirectory, icon))
                    : null;
                entries.Add(new DesktopLookEntry(id, profile.Directory, look, logo, layersFor?.Invoke(id)));
            }
            return entries;
        }

        // What a refresh calls with the profiles it just published. A failure
        // to write (a full disk, a read-only folder) must never take the tray
        // scan down with it; the next refresh tries again.
        internal static int SyncProfiles(IReadOnlyList<ProfileView> profiles)
        {
            try
            {
                return Sync(OrbweaverSettings.Directory, EntriesFor(profiles, AccountOrbIcons.IconsDirectory,
                    id => DesktopLookLayers.From(OrbweaverSettings.For(id))));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SyncFailed?.Invoke(e);
                return 0;
            }
        }

        // Raised once for each file Sync could not write or remove, and when
        // SyncProfiles could not sync at all; a test hook, and the place a log
        // line would go.
        internal static event Action<Exception>? SyncFailed;
    }
}
