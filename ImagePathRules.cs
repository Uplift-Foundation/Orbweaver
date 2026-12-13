using System;

namespace Orbweaver
{
    // CB-552: the one rule for "is this token a rooted path to a picture", moved out of OpenClawSessions so the
    // CLI transcript parsers (which tests/TranscriptTests compiles without the OpenClaw files) can call it rather
    // than restate it. OpenClawSessions.LooksLikeAnImagePath forwards here, and so does OpenClawCronRecovery's
    // trigger through it, so the two cannot drift. Nothing here changed when it moved: same five extensions, same
    // refusals (not rooted, `//`, `..`, a space, a newline).
    internal static class ImagePathRules
    {
        internal static readonly string[] ImageExtensions =
            { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

        internal static bool HasImageExtension(string text) =>
            Array.Exists(ImageExtensions, ext => text.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

        internal static bool LooksLikeAnImagePath(string text) => IsSafeRootedPath(text) && HasImageExtension(text);

        // The only structural guard OpenClaw has on a path an agent wrote: rooted at `/` or `~/`, not a network
        // `//host`, no traversal, and a single token.
        internal static bool IsSafeRootedPath(string text) =>
            (text.StartsWith('/') || text.StartsWith("~/", StringComparison.Ordinal))
            && !text.StartsWith("//", StringComparison.Ordinal)
            && !text.Contains("..", StringComparison.Ordinal)
            && !text.Contains(' ') && !text.Contains('\n');
    }
}
