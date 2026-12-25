namespace Orbweaver
{
    // CB-592: the colour names an account or a Claude Desktop profile can be
    // given, as settings.json stores them, with no Avalonia behind them. Kept
    // apart from ClaudeDesktopColors (which turns them into colours) because
    // AccountOrbOverride normalises a stored colour name and is compiled on
    // its own into tools/openclaw-probe, which has no UI library at all.
    internal static class AccountColourNames
    {
        // The order the folder hash indexes. Do not reorder.
        internal static readonly string[] Palette =
            { "green", "blue", "magenta", "teal", "orange", "purple", "yellow", "red" };

        // The Default profile's reserved colour, not an agent colour.
        internal const string Default = "slate";

        internal static IReadOnlyList<string> All { get; } = Palette.Append(Default).ToArray();

        // The stored spelling of a colour name, or null for anything that is
        // not one of ours: a hand-edited "GREEN" is green, "chartreuse" is no
        // choice at all.
        internal static string? Canonical(string? colourName)
        {
            if (colourName is not { Length: > 0 }) return null;
            foreach (var name in All)
            {
                if (string.Equals(name, colourName, StringComparison.OrdinalIgnoreCase)) return name;
            }

            return null;
        }
    }
}
