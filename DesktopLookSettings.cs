namespace Orbweaver
{
    // CB-598: where a profile's five layer switches live and how they reach its
    // look file. The switches sit on the profile's own settings entry, so one
    // profile's choice never touches another's, and the look file is rewritten
    // through DesktopLookWriter (CB-593), never by hand.
    internal static class DesktopLookLayerStore
    {
        // The layers for a profile id; DesktopLookWriter.SyncProfiles reads the
        // same mapping, so a tray refresh writes what the page stored.
        internal static DesktopLookLayers For(string profileId) => DesktopLookLayers.From(OrbweaverSettings.For(profileId));

        internal static void Set(string profileId, DesktopLookLayers layers) =>
            OrbweaverSettings.Update(profileId, entry =>
            {
                entry.LookPalette = layers.Palette;
                entry.LookBadge = layers.Badge;
                entry.LookBackdrop = layers.Backdrop;
                entry.LookStyle = layers.Style;
                entry.LookSound = layers.Sound;
            });

        // The five layers in the order the page lists them: the name on the
        // switch, the contract's key, and a line saying what it changes.
        internal static readonly (string Key, string Label, string Help)[] Layers =
        {
            ("palette", "Colours", "Tints the app's surfaces and text with this account's colour."),
            ("badge", "Badge", "Shows the account's name and logo above the message box."),
            ("backdrop", "Backdrop", "Draws soft discs and the account's initials behind the conversation."),
            ("style", "Message style", "Restyles message bubbles, headings and tool rows."),
            ("sound", "Sound", "Plays one soft cue when a reply finishes. Also needs the speaker switched on in the session."),
        };

        internal static bool IsOn(DesktopLookLayers layers, string key) => key switch
        {
            "palette" => layers.Palette,
            "badge" => layers.Badge,
            "backdrop" => layers.Backdrop,
            "style" => layers.Style,
            "sound" => layers.Sound,
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "not a look layer"),
        };

        internal static DesktopLookLayers With(DesktopLookLayers layers, string key, bool on) => key switch
        {
            "palette" => layers with { Palette = on },
            "badge" => layers with { Badge = on },
            "backdrop" => layers with { Backdrop = on },
            "style" => layers with { Style = on },
            "sound" => layers with { Sound = on },
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "not a look layer"),
        };
    }

    internal enum DesktopLookTone { Good, Waiting, Warning }

    // The colour of a state line, each at least 4.5:1 on the settings card in its
    // theme (the tests compute it). The card is white at 97% over the window on
    // a light theme (about #FDFDFE to #FFFFFF) and white at 12% over the window
    // on a dark one (about #363637 over a black wallpaper, lighter over a bright
    // one), so the dark colours are pinned to the nominal #363637.
    internal static class DesktopLookTones
    {
        internal static string Colour(DesktopLookTone tone, bool dark) => (tone, dark) switch
        {
            (DesktopLookTone.Good, false) => "#2E7A4A",
            (DesktopLookTone.Warning, false) => "#8A5A00",
            (_, false) => "#5F6670",
            (DesktopLookTone.Good, true) => "#6FCB8D",
            (DesktopLookTone.Warning, true) => "#E0A030",
            _ => "#A9AEB8",
        };
    }

    // The one line under a profile's preview: what its look is doing right now.
    internal sealed record DesktopLookStateLine(string Text, DesktopLookTone Tone, string? Detail);

    internal static class DesktopLookStateText
    {
        // The reading (DesktopLookState, CB-598 PR 1) as words. Pure, one branch
        // per status; the engine's own layer names are shown as the page names
        // them ("colours", not "palette") where it has a name for them.
        internal static DesktopLookStateLine For(DesktopLookReading reading, string? appVersion = null)
        {
            var line = Base(reading, appVersion);

            // A reading can be Rechecking (or waiting) and still carry layers
            // the engine refused; LayerDropped already names them.
            return reading.DroppedLayers.Count > 0 && reading.Status != DesktopLookStatus.LayerDropped
                ? line with { Text = line.Text + " Dropped: " + string.Join(", ", reading.DroppedLayers.Select(Named)) + "." }
                : line;
        }

        private static DesktopLookStateLine Base(DesktopLookReading reading, string? appVersion) => reading.Status switch
        {
            DesktopLookStatus.Applied => new("Applied. Claude Desktop is showing this look.", DesktopLookTone.Good, null),
            DesktopLookStatus.WaitingForSession => new(
                "Waiting for a session. The look appears the next time Claude Desktop starts a chat in this profile.",
                DesktopLookTone.Waiting, reading.Reason),
            DesktopLookStatus.Rechecking => new(
                "App updated, re-checking. The look is confirmed again in the next session.",
                DesktopLookTone.Waiting, reading.Reason),
            DesktopLookStatus.NotSupported => new(
                "Not supported on this version of Claude Desktop. This version did not take the colours.",
                DesktopLookTone.Warning, reading.Problems.FirstOrDefault()),
            // Only what is known: no build below the constant has been seen writing
            // a state file, which is not evidence that one cannot. The look is
            // still sent, and the first state file at that version clears this.
            DesktopLookStatus.AppPredatesMods => new(
                "Not seen working on " + (appVersion is { Length: > 0 } v ? "Claude " + v : "this version of Claude")
                + " yet. First seen on " + DesktopLookState.FirstAppVersionWithMods + ".",
                DesktopLookTone.Waiting,
                "The look is still sent. This clears at the first Code session that draws it."),
            DesktopLookStatus.LookFileUnusable => new(
                "Orbweaver's look file for this profile could not be read"
                + (reading.Reason is { Length: > 0 } why ? " (" + why + ")" : "") + ". Re-apply writes it again; this line updates at the next session.",
                DesktopLookTone.Warning, null),
            // A palette reset the app refused or did not draw: the person turned
            // the colours off and the app is still painting them. Any layer
            // also dropped is named after it.
            DesktopLookStatus.LayerDropped when reading.Reason?.StartsWith(DesktopLookState.PaletteResetPrefix, StringComparison.Ordinal) == true => new(
                "Claude Desktop is still showing this account's colours. Orbweaver asks again at the next session."
                + (reading.DroppedLayers.Count > 0 ? " Dropped: " + string.Join(", ", reading.DroppedLayers.Select(Named)) + "." : ""),
                DesktopLookTone.Warning, reading.Reason),
            DesktopLookStatus.LayerDropped => new(
                "Applied, but this version dropped: " + string.Join(", ", reading.DroppedLayers.Select(Named)) + ".",
                DesktopLookTone.Warning, reading.Problems.FirstOrDefault()),
            _ => throw new ArgumentOutOfRangeException(nameof(reading), reading.Status, "unknown look status"),
        };

        internal static string Named(string layer) =>
            DesktopLookLayerStore.Layers.FirstOrDefault(l => l.Key == layer).Label?.ToLowerInvariant() ?? layer;
    }

    // Where the page gets a reading from. The real one asks DesktopLookState;
    // a test hands the page a fake and never waits on a file or a clock.
    internal interface IDesktopLookStateSource
    {
        DesktopLookReading Read(ProfileView profile);
    }

    internal sealed class DiskDesktopLookStateSource(IDesktopLookAppFacts? facts = null) : IDesktopLookStateSource
    {
        private readonly IDesktopLookAppFacts _facts = facts ?? new DesktopLookAppFacts();

        // The profile's app version and last launch are what make "re-checking",
        // "not seen working yet" and "older than the last launch" reachable; both are null
        // when they cannot be read, which the reader treats as unknown.
        public DesktopLookReading Read(ProfileView profile) =>
            DesktopLookState.Read(Path.GetFileName(profile.Directory), _facts.AppVersion(profile), _facts.LastLaunch(profile));
    }

    // Which platforms the look controls exist on: wherever Claude Desktop does.
    // Orbweaver's installers are macOS and Windows only, and Claude Desktop has
    // no Linux build, so elsewhere the page is not drawn at all (hidden, not
    // greyed).
    internal static class DesktopLookPlatform
    {
        internal static bool Supported => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();
    }
}
