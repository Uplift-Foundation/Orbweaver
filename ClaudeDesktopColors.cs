using Avalonia.Media;

namespace Orbweaver
{
    // The colours a Claude Desktop profile can wear, and the folder-derived one
    // it wears when nothing has been chosen. Every surface that shows a
    // profile's colour (the tray swatch, the tinted Dock icon of its cloned
    // bundle, the window overlay) reads it through AccountLookSource, so they
    // cannot disagree.
    //
    // CB-592: the hex values used to be a hand-kept copy of OrbWindow's
    // AgentColors, "kept in sync by hand", which is exactly the kind of copy
    // that drifts. They are now looked up there by name, so the orb palette is
    // the one place a colour is defined. What stays here is the order (it is
    // what the folder hash indexes, so reordering it recolours every
    // unconfigured profile on somebody's machine) and the Default profile's
    // reserved slate, which is not an agent colour at all.
    internal static class ClaudeDesktopColors
    {
        // The order the folder hash indexes. Do not reorder.
        private static readonly string[] PaletteNames =
            { "green", "blue", "magenta", "teal", "orange", "purple", "yellow", "red" };

        // The original profile keeps the app's own idle slate, so "Default" is
        // recognisable at a glance and never collides with a created profile.
        internal const string DefaultName = "slate";
        private static readonly Color DefaultColor = Color.Parse("#5B7A94");

        // Names are what settings.json stores: a palette name survives a
        // palette retune, where a raw hex would silently drift out of the set.
        private static readonly (string Name, Color Color)[] Named =
            PaletteNames.Select(name => (name, OrbWindow.AgentColors[name]))
                .Append((DefaultName, DefaultColor))
                .ToArray();

        public static IReadOnlyList<string> Names { get; } =
            Named.Select(entry => entry.Name).ToArray();

        public static Color ByName(string colourName) =>
            Canonical(colourName) is { } name ? Named.First(e => e.Name == name).Color : DefaultColor;

        // The stored spelling of a colour name, or null for anything that is
        // not one of ours: a hand-edited "GREEN" is green, "chartreuse" is no
        // choice at all.
        internal static string? Canonical(string? colourName)
        {
            if (colourName is not { Length: > 0 }) return null;
            foreach (var (name, _) in Named)
            {
                if (string.Equals(name, colourName, StringComparison.OrdinalIgnoreCase)) return name;
            }

            return null;
        }

        // What a profile wears when nobody has chosen anything: the slate for
        // the Default profile, otherwise a palette entry fixed by the folder
        // name. Pure, which is what lets AccountLookSource stay pure.
        internal static string DerivedName(string folderName, bool isDefault) =>
            isDefault ? DefaultName : PaletteNames[(int)(Fnv1a(folderName) % (uint)PaletteNames.Length)];

        // The colour in effect for a profile, through the one identity source.
        // Kept under this name so the callers that only need a colour (the Dock
        // tint in the launch path among them) did not have to change.
        public static Color For(string folderName, bool isDefault) =>
            AccountLooks.ForProfile(folderName, isDefault).Colour;

        // The palette name currently in effect, for showing a selection in the UI.
        public static string NameFor(string folderName, bool isDefault) =>
            AccountLooks.ForProfile(folderName, isDefault).ColourName;

        internal static IReadOnlyList<Color> EveryColourAProfileCanGet =>
            PaletteNames.Select(ByName).Append(DefaultColor).ToArray();

        internal static IReadOnlyList<Color> NamedColours =>
            Named.Select(entry => entry.Color).ToArray();

        public static string HexFor(string folderName, bool isDefault)
        {
            var c = For(folderName, isDefault);
            return $"{c.R:X2}{c.G:X2}{c.B:X2}";
        }

        // FNV-1a, not string.GetHashCode: .NET randomises string hashing per
        // process, which would give a profile a different colour on every launch.
        private static uint Fnv1a(string value)
        {
            var hash = 2166136261u;
            foreach (var ch in value)
            {
                hash ^= ch;
                hash *= 16777619u;
            }
            return hash;
        }
    }
}
