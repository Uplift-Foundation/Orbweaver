namespace Orbweaver
{
    // CB-535: the pure half of the Group › Colour submenu. Which swatches it
    // offers, which one is ticked, and what each click does to a group's style —
    // with no window or settings behind it, like GroupColour, so every arm is
    // asserted directly. A swatch touches only its own field (outline = Stroke,
    // fill = Fill) and never an opacity; Default clears only its own field; and a
    // style left with all four fields null collapses to null, which is how the
    // table already spells "inherit the global style".
    internal static class GroupColourMenu
    {
        internal readonly record struct Swatch(string Name, string Hex);

        // GroupColour.Palette in hue order, so the menu reads as a spectrum and
        // not the shuffled order the palette keeps for neighbouring groups.
        internal static readonly IReadOnlyList<Swatch> Swatches = new[]
        {
            new Swatch("Red", GroupColour.Palette[0]),
            new Swatch("Orange", GroupColour.Palette[7]),
            new Swatch("Amber", GroupColour.Palette[2]),
            new Swatch("Yellow", GroupColour.Palette[10]),
            new Swatch("Green", GroupColour.Palette[4]),
            new Swatch("Emerald", GroupColour.Palette[9]),
            new Swatch("Teal", GroupColour.Palette[1]),
            new Swatch("Sky", GroupColour.Palette[6]),
            new Swatch("Indigo", GroupColour.Palette[3]),
            new Swatch("Violet", GroupColour.Palette[8]),
            new Swatch("Magenta", GroupColour.Palette[5]),
            new Swatch("Rose", GroupColour.Palette[11]),
        };

        internal static GroupStyle? WithOutline(GroupStyle? style, string hex) =>
            Collapse((style ?? Empty) with { Stroke = hex });

        internal static GroupStyle? WithFill(GroupStyle? style, string hex) =>
            Collapse((style ?? Empty) with { Fill = hex });

        internal static GroupStyle? ClearOutline(GroupStyle? style) =>
            style is null ? null : Collapse(style with { Stroke = null });

        internal static GroupStyle? ClearFill(GroupStyle? style) =>
            style is null ? null : Collapse(style with { Fill = null });

        // Case-insensitive, and tolerant of the #AARRGGBB form the file may hold.
        internal static bool IsCurrent(string? current, Swatch swatch) =>
            current is not null
            && string.Equals(OrbGroups.NormalizeColor(current), OrbGroups.NormalizeColor(swatch.Hex),
                StringComparison.OrdinalIgnoreCase);

        private static readonly GroupStyle Empty = new(null, null, null, null);

        private static GroupStyle? Collapse(GroupStyle style) =>
            style is { Stroke: null, StrokeOpacity: null, Fill: null, FillOpacity: null } ? null : style;
    }
}
