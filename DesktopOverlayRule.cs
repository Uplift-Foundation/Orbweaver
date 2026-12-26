namespace Orbweaver
{
    // A profile's choice for the Claude Desktop window overlay (CB-599).
    internal enum DesktopOverlayMode
    {
        // Only where the native look is not drawn: the default, because the
        // look Claude Desktop draws itself (CB-594..598) is the real thing and
        // the overlay is a stand-in for where it cannot be.
        Fallback,

        // Always, native look or not: what every profile had before CB-599.
        Always,

        // Never.
        Off,
    }

    // The settings.json spelling of a mode, and the migration from the switch
    // that came before it.
    internal static class DesktopOverlayModes
    {
        internal static string Name(DesktopOverlayMode mode) => mode switch
        {
            DesktopOverlayMode.Always => "always",
            DesktopOverlayMode.Off => "off",
            _ => "fallback",
        };

        // The stored "overlay" value, or when it is missing or not one of the
        // three, today's "tintWindow" switch: on reads as fallback and off as
        // off, so nobody's choice is lost on upgrade. On is fallback rather
        // than always because a profile with no native look (no mod, an app
        // too old for one) is shown the overlay in both, which is what it
        // shows today.
        internal static DesktopOverlayMode Read(string? stored, bool tintWindow) => stored switch
        {
            "fallback" => DesktopOverlayMode.Fallback,
            "always" => DesktopOverlayMode.Always,
            "off" => DesktopOverlayMode.Off,
            _ => tintWindow ? DesktopOverlayMode.Fallback : DesktopOverlayMode.Off,
        };
    }

    // Whether the overlay is drawn over a profile's window: a pure function of
    // the profile's setting and the state reader's reading for it (CB-598),
    // null when there is no reading at all.
    //
    // Fallback means "the overlay stands in when Claude is not drawing the
    // look" (the lead's final ruling), so it is decided from what is drawn,
    // not from the outcome's name. It is hidden only when all three hold:
    //   - the reading is current and usable: Applied or LayerDropped, never
    //     Rechecking, WaitingForSession, NotSupported, LookFileUnusable,
    //     AppPredatesMods or no reading;
    //   - a drawing client is attached (`drawn`);
    //   - at least one visual layer is on: palette `set`, badge `drawn`,
    //     backdrop `set` or style `set`. Sound is not visual and never counts.
    // So a dropped layer with the palette still set hides it (no double tint
    // over Desktop's own colours), colours switched off with the badge or
    // backdrop on hides it (the person turned colour off; the overlay must not
    // put it back), and a look with nothing visible on shows it.
    internal static class DesktopOverlayRule
    {
        internal static bool Shows(DesktopOverlayMode mode, DesktopLookReading? reading) => mode switch
        {
            DesktopOverlayMode.Always => true,
            DesktopOverlayMode.Off => false,
            _ => !LookIsDrawn(reading),
        };

        internal static bool LookIsDrawn(DesktopLookReading? reading) =>
            reading is { Status: DesktopLookStatus.Applied or DesktopLookStatus.LayerDropped, Drawn: true }
            && (Is(reading, "palette", "set") || Is(reading, "badge", "drawn") || Is(reading, "backdrop", "set") || Is(reading, "style", "set"));

        private static bool Is(DesktopLookReading reading, string layer, string value) =>
            reading.Layers.TryGetValue(layer, out var actual) && actual == value;
    }
}
