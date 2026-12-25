using Avalonia.Media;

namespace Orbweaver
{
    // CB-593: the Claude Desktop palette anchors for one account colour, as look
    // contract v1 states them. Pure.
    //
    // Claude's generator (make-colors.js, vendored in the mod) takes an accent
    // and six or seven anchors per mode and derives the hundred-odd design-system
    // colours from them. Desktop silently refuses a whole palette if any text
    // pair falls under its contrast floor, so the anchors are the CB-581
    // findings' measured-safe derivation: every anchor carries the account
    // colour's hue at a fixed saturation and lightness, and the accent role is
    // the colour itself.
    //
    // The neutral fallback is about hue, not contrast. Measured on the pinned
    // generator (mods/orbweaver-account-look/hooks/make-colors.js as merged in
    // #636, develop 0f4672335, run under Node 26 on macOS, 24 Dec 2026), this
    // derivation produced no "Desktop won't paint" problem and no throw for any
    // accent at all: accents over 72 hues (every 5 degrees) by 6 saturations
    // (0 to 100% in steps of 20) by 11 lightnesses (0 to 100% in steps of 10),
    // each with the hue-carrying anchors and with grey ones, 9504 palettes,
    // none refused. Re-run the sweep if that file changes. What a grey, near-white or
    // near-black colour does have is no hue worth carrying. Its computed hue is
    // whatever the arithmetic falls on (0, red, for every pure grey), so a
    // hue-carrying look would tint the app a colour nobody chose. Below
    // NeutralChroma the anchors are therefore grey, and the file says so.
    //
    // So `neutral: true` in a look file means exactly this: the colour has no
    // usable hue (chroma under 0.10) and the anchors are grey. It does not mean
    // the generator refused the palette; under this derivation it never has, and
    // the writer's tests keep a palette it must refuse as their control.
    internal sealed record LookPalette(
        string Accent, bool Neutral,
        IReadOnlyList<(string Role, string Hex)> Light,
        IReadOnlyList<(string Role, string Hex)> Dark);

    internal static class AccountLookPalette
    {
        // Max minus min of the RGB channels, 0..1. Every colour a profile can
        // have sits well above it (slate, the least coloured, is 0.22).
        internal const double NeutralChroma = 0.10;

        // The contract's derivation, as (role, saturation %, lightness %).
        private static readonly (string Role, double S, double L)[] LightSteps =
        {
            ("surface-0", 22, 94), ("surface-1", 22, 96), ("surface-2", 22, 98),
            ("text-primary", 16, 11), ("text-secondary", 16, 25), ("text-muted", 16, 28)
        };

        private static readonly (string Role, double S, double L)[] DarkSteps =
        {
            ("surface-0", 14, 8), ("surface-1", 14, 11), ("surface-2", 14, 13), ("surface-3", 14, 14),
            ("text-primary", 16, 93), ("text-secondary", 16, 80), ("text-muted", 16, 72)
        };

        internal static LookPalette For(Color accent)
        {
            var neutral = Chroma(accent) < NeutralChroma;
            var hue = Hue(accent);
            return new LookPalette(
                Hex(accent), neutral,
                LightSteps.Select(s => (s.Role, FromHsl(hue, neutral ? 0 : s.S, s.L))).ToList(),
                DarkSteps.Select(s => (s.Role, FromHsl(hue, neutral ? 0 : s.S, s.L))).ToList());
        }

        internal static double Chroma(Color c) =>
            (Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B))) / 255.0;

        // Degrees, 0..360. A grey has no hue, and is given 0.
        internal static double Hue(Color c)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            var max = Math.Max(r, Math.Max(g, b));
            var d = max - Math.Min(r, Math.Min(g, b));
            if (d == 0) return 0;

            var h = max == r ? (g - b) / d % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
            h *= 60;
            return h < 0 ? h + 360 : h;
        }

        // CSS hsl() to "#RRGGBB", rounded half up as CSS and the generator's
        // own JavaScript do, not to even as Math.Round does by default.
        internal static string FromHsl(double h, double s, double l)
        {
            s /= 100;
            l /= 100;
            var a = s * Math.Min(l, 1 - l);

            double F(int n)
            {
                var k = (n + h / 30) % 12;
                return l - a * Math.Max(-1, Math.Min(k - 3, Math.Min(9 - k, 1)));
            }

            static int Byte(double v) => (int)Math.Round(v * 255, MidpointRounding.AwayFromZero);
            return $"#{Byte(F(0)):X2}{Byte(F(8)):X2}{Byte(F(4)):X2}";
        }

        internal static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }
}
