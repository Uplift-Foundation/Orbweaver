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
    // the profile's setting and the state reader's outcome for it (CB-598),
    // null when there is no reading at all. In fallback every outcome but
    // Applied shows it, waiting and re-checking included: the overlay is what
    // keeps the account's colour on screen until the native look is known to
    // be drawn, which is also what a profile with no mod installed sees today.
    internal static class DesktopOverlayRule
    {
        internal static bool Shows(DesktopOverlayMode mode, DesktopLookStatus? status) => mode switch
        {
            DesktopOverlayMode.Always => true,
            DesktopOverlayMode.Off => false,
            _ => status != DesktopLookStatus.Applied,
        };
    }
}
