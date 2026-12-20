namespace Orbweaver
{
    // CB-577 (frames-v30): the `orb_colors` frame, desktop to phone, class state, push none, ck Ck(ck_key, "orb_colors").
    // It says which colour this desk draws each state in (null = the built-in one) and when they last changed, so a
    // phone with several paired desks can follow the one changed most recently. Sent like `caps`: the link drops an
    // unchanged one and sends the latest to a phone coming online.
    internal static class RelayOrbColors
    {
        internal const string Ck = "orb_colors";

        // Canonical key order: t, changed_at, idle, generating, waiting; a built-in state writes no key.
        internal static string Frame(long changedAt, string? idle, string? generating, string? waiting) =>
            "{\"t\":\"orb_colors\",\"changed_at\":" + changedAt.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (idle is null ? "" : ",\"idle\":\"" + idle + "\"")
            + (generating is null ? "" : ",\"generating\":\"" + generating + "\"")
            + (waiting is null ? "" : ",\"waiting\":\"" + waiting + "\"") + "}";

        // The frame for what this desk has configured right now.
        internal static string Frame() =>
            Frame(OrbweaverSettings.OrbColorsChangedAt, OrbColors.Wire("idle"), OrbColors.Wire("generating"), OrbColors.Wire("waiting"));
    }
}
