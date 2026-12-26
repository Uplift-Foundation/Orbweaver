using System.Text.Json;

namespace Orbweaver
{
    // CB-598: what the Settings page draws for a profile's Claude Desktop look,
    // as numbers and colour strings. Pure: no window, no settings, no disk, so the
    // picture is asserted without drawing it, and so it can be compared with the
    // mod's own functions for the same inputs.
    //
    // It is a port, not an invention. The backdrop is mods/orbweaver-account-look
    // hooks/scene.ts (`sceneFor`): a 1600 by 1000 field, three accent discs and a
    // monogram pinned to the top-right corner, with the dark-mode opacities the
    // scene's own @media rule sets. The bubbles are hooks/style.ts (`styleFor`):
    // the person's bubble in the raw accent, the assistant's and the tool row's
    // in palette roles. DesktopLookPreviewTests pins every number below against
    // the values node computes from those two files for the same accents, so a
    // change to the mod that this port does not follow is a red test, not a page
    // that quietly shows something else.
    //
    // The input is the look file's own text (look contract v1, section 2), the
    // same bytes the mod reads, so a preview cannot show a colour the file does
    // not carry.
    internal sealed record DesktopLookView(
        string Profile, string Name, string Initials, string? Logo, string Accent, bool Neutral,
        IReadOnlyDictionary<string, string> Light, IReadOnlyDictionary<string, string> Dark,
        DesktopLookLayers Layers);

    internal sealed record PreviewDisc(double Cx, double Cy, double Radius, double Opacity);

    // The monogram as the scene draws it, in scene units: text-anchor end at
    // (X, Y), so the right edge of the letters sits at X.
    internal sealed record PreviewMonogram(string Text, double X, double Y, double FontSize, double Opacity);

    // `Fill` and `Text` are "#RRGGBB"; `Border` is null for none.
    internal sealed record PreviewBubble(string Fill, string Text, string? Border, double Radius, double PaddingX, double PaddingY);

    internal sealed record PreviewBadge(string Initials, string Name, string Colour, string? Logo);

    internal sealed record PreviewFrame(
        string Background, string Accent,
        IReadOnlyList<PreviewDisc> Discs, PreviewMonogram? Monogram,
        PreviewBubble User, PreviewBubble Assistant, PreviewBubble Tool,
        PreviewBadge? Badge);

    internal static class DesktopLookPreview
    {
        // scene.ts's field, and its slate for an accent that is not a colour.
        internal const double SceneWidth = 1600;
        internal const double SceneHeight = 1000;
        internal const string NeutralAccent = "#64748b";

        // scene.ts keeps the monogram in a 400 by 240 viewport that meets (it is
        // never cropped) and pins to the top right; the viewport is the full
        // field, so it scales by min(1600/400, 1000/240) = 4 with no offset.
        // Text at (360, 170) size 150 is therefore (1440, 680) size 600 here.
        private const double MonogramScale = 4;
        private const int MonogramMaxUnits = 8;

        // What the page shows for a layer that is switched off. Stand-ins, not
        // read from the app: Desktop's own colours are not something Orbweaver
        // can see, and the preview says so in words.
        internal const string AppLightBackground = "#FAF9F5";
        internal const string AppDarkBackground = "#262624";
        private const string AppLightSurface = "#F0EEE6";
        private const string AppDarkSurface = "#30302E";
        private const string AppLightText = "#141413";
        private const string AppDarkText = "#FAF9F5";
        private const string AppLightBubble = "#E8E6DC";
        private const string AppDarkBubble = "#3D3D3A";

        // Reads a look file's text. Null for anything that is not one: the page
        // then draws nothing for that profile rather than guessing.
        internal static DesktopLookView? Parse(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                var anchors = root.GetProperty("anchors");
                var layers = root.GetProperty("layers");
                return new DesktopLookView(
                    root.GetProperty("profile").GetString() ?? "",
                    root.GetProperty("name").GetString() ?? "",
                    root.GetProperty("initials").GetString() ?? "",
                    root.TryGetProperty("logo", out var logo) && logo.ValueKind == JsonValueKind.String ? logo.GetString() : null,
                    root.GetProperty("accent").GetString() ?? "",
                    root.GetProperty("neutral").GetBoolean(),
                    Anchors(anchors.GetProperty("light")),
                    Anchors(anchors.GetProperty("dark")),
                    new DesktopLookLayers(
                        layers.GetProperty("palette").GetBoolean(), layers.GetProperty("badge").GetBoolean(),
                        layers.GetProperty("backdrop").GetBoolean(), layers.GetProperty("style").GetBoolean(),
                        layers.GetProperty("sound").GetBoolean()));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return null;
            }
        }

        private static Dictionary<string, string> Anchors(JsonElement mode) =>
            mode.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");

        internal static bool IsHex(string value) =>
            value.Length == 7 && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

        internal static PreviewFrame Compose(DesktopLookView view, bool dark)
        {
            var anchors = dark ? view.Dark : view.Light;
            var layers = view.Layers;
            var accent = IsHex(view.Accent) ? view.Accent : NeutralAccent;
            string Role(string name, string fallback) =>
                layers.Palette && anchors.TryGetValue(name, out var hex) && IsHex(hex) ? hex : fallback;

            var background = Role("surface-0", dark ? AppDarkBackground : AppLightBackground);
            var surface1 = Role("surface-1", dark ? AppDarkSurface : AppLightSurface);
            var surface2 = Role("surface-2", dark ? AppDarkSurface : AppLightSurface);
            var textPrimary = Role("text-primary", dark ? AppDarkText : AppLightText);
            var textSecondary = Role("text-secondary", dark ? AppDarkText : AppLightText);

            // style.ts: the user's bubble is the raw accent with no text colour,
            // so the app picks the words' colour to suit it; black or white by
            // contrast is the stand-in for that choice. Switched off, the
            // bubbles are the app's own neutral ones.
            PreviewBubble user, assistant, tool;
            if (layers.Style)
            {
                user = new PreviewBubble(accent, TextOn(accent), null, 14, 14, 10);
                assistant = new PreviewBubble(surface1, textPrimary, accent, 12, 12, 12);
                tool = new PreviewBubble(surface2, textSecondary, null, 8, 8, 4);
            }
            else
            {
                var plain = dark ? AppDarkBubble : AppLightBubble;
                user = new PreviewBubble(plain, textPrimary, null, 8, 12, 8);
                assistant = new PreviewBubble(background, textPrimary, null, 8, 12, 8);
                tool = new PreviewBubble(plain, textSecondary, null, 8, 8, 4);
            }

            // scene.ts: opacity 0.18, 0.13 and 0.10 in light; one `.d` rule
            // makes all three 0.24 in dark. The monogram goes 0.08 to 0.12.
            IReadOnlyList<PreviewDisc> discs = [];
            PreviewMonogram? monogram = null;
            if (layers.Backdrop)
            {
                discs = dark
                    ? [new(320, 260, 340, 0.24), new(1280, 780, 420, 0.24), new(1200, 170, 180, 0.24)]
                    : [new(320, 260, 340, 0.18), new(1280, 780, 420, 0.13), new(1200, 170, 180, 0.10)];
                if (view.Initials.Length is > 0 and <= MonogramMaxUnits)
                {
                    monogram = new PreviewMonogram(
                        view.Initials, 360 * MonogramScale, 170 * MonogramScale, 150 * MonogramScale, dark ? 0.12 : 0.08);
                }
            }

            var badge = layers.Badge
                ? new PreviewBadge(
                    BadgeInitials(view), view.Name == "" ? view.Profile : view.Name, accent, view.Logo)
                : null;

            return new PreviewFrame(background, accent.ToLowerInvariant(), discs, monogram, user, assistant, tool, badge);
        }

        // register.tsx's initialsOf: the look file's initials, or the name's
        // first letter in capitals, or a question mark.
        internal static string BadgeInitials(DesktopLookView view)
        {
            if (view.Initials.Trim().Length > 0) return view.Initials;
            var first = view.Name.Trim().EnumerateRunes().Select(r => r.ToString()).FirstOrDefault();
            return first is null ? "?" : first.ToUpperInvariant();
        }

        // scene.ts's `xMidYMid slice`: the field scaled to cover a w by h box,
        // centred, so the overflow is cropped equally on both sides.
        internal static (double Scale, double OffsetX, double OffsetY) Slice(double width, double height)
        {
            var scale = Math.Max(width / SceneWidth, height / SceneHeight);
            return (scale, (width - SceneWidth * scale) / 2, (height - SceneHeight * scale) / 2);
        }

        // Black or white, whichever has the higher WCAG contrast on `hex`.
        internal static string TextOn(string hex)
        {
            var luminance = Luminance(hex);
            var onBlack = (luminance + 0.05) / 0.05;
            var onWhite = 1.05 / (luminance + 0.05);
            return onBlack >= onWhite ? "#000000" : "#FFFFFF";
        }

        internal static double Luminance(string hex)
        {
            static double Channel(string pair)
            {
                var c = Convert.ToInt32(pair, 16) / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            return 0.2126 * Channel(hex[1..3]) + 0.7152 * Channel(hex[3..5]) + 0.0722 * Channel(hex[5..7]);
        }
    }
}
