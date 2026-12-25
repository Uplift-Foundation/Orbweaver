namespace Orbweaver
{
    // CB-287: what the user has chosen for one usage orb, as stored. Every field
    // is optional and null means "no override" — the derived label, letters and
    // colour still apply for whatever is null. IconFile is a bare file name
    // minted by AccountOrbIcons, never a path: settings.json travels (the data
    // dir is migrated, tests redirect it), and a stored path would not.
    //
    // CB-340: UpdatedAt is when this PC last changed the override, in Unix
    // seconds, so a phone that hears from two PCs can tell whose edit is newer.
    // It is not part of what the override *is*: IsEmpty ignores it, and null
    // means a file that predates the stamp, which the phone is told as 0.
    //
    // CB-592: Color is a palette name (ClaudeDesktopColors.Names), the colour a
    // Claude Desktop profile linked to this account wears. Anything else
    // normalises to null, so a hand-edited "chartreuse" is no choice rather
    // than a colour nothing can draw.
    internal sealed record AccountOrbOverride(
        string? Initials, string? Name, string? IconFile, long? UpdatedAt = null, string? Color = null)
    {
        // Trims every field and turns blank into null. Applied on the way in
        // and on load, so a hand-edited file and a UI write reach the same
        // shape and "nothing set" is spelled exactly one way.
        internal AccountOrbOverride Normalise() =>
            new(Empty(OrbGlyph.Clip(Initials, twoLetter: true)), Empty(OrbGlyph.ClipText(Blank(Name), MaxNameElements).Trim()), Blank(IconFile), UpdatedAt,
                ClaudeDesktopColors.Canonical(Color));

        // Whether two overrides draw the same thing, whatever either's stamp
        // says. A write that changes nothing must not be re-stamped, or merely
        // re-saving the editor would make this PC's look the newest everywhere.
        internal static bool SameLook(AccountOrbOverride? a, AccountOrbOverride? b) => LookOf(a) == LookOf(b);

        // Nothing is the same as an override that overrides nothing.
        private static AccountOrbOverride LookOf(AccountOrbOverride? o) =>
            (o ?? new AccountOrbOverride(null, null, null)).Normalise() with { UpdatedAt = null };

        // The display name feeds the tooltip and the card, so a hand-edited
        // 5000-character value is cut here, on every path in (UI write and
        // file load alike), by the same text-element rule the initials use.
        internal const int MaxNameElements = 64;

        private static string? Empty(string s) => s.Length == 0 ? null : s;

        // True when this overrides nothing — the entry is removed rather than
        // stored, the same rule SetOrbTurnSound applies.
        internal bool IsEmpty
        {
            get
            {
                var n = Normalise();
                return n.Initials is null && n.Name is null && n.IconFile is null && n.Color is null;
            }
        }

        private static string? Blank(string? s) =>
            string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    // Which account an orb draws, as the UI surfaces (the editor, the Settings
    // rows) need to name it: the key overrides are stored under, the CLI it
    // belongs to, and the label the poller derived for it. The derived label is
    // here so an editor can show "was: foo@bar.com" beside an empty field.
    internal sealed record AccountOrbIdentity(
        string AccountKey,
        string PositionKey,
        AccountUsageSource Source,
        string DerivedLabel);
}
