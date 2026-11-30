using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Orbweaver
{
    // Turns whatever a person pastes or points at into the one cookie Muse needs.
    // Pure: text and a clock in, a sign-in or null out. Only hatch_sess is ever
    // kept (it alone completes the sign-in chain, measured in docs/muse-findings.md),
    // so nothing else in a jar is stored, logged or returned.
    //
    // Four shapes are accepted: a Netscape jar, JSON, a cookie line, and the bare
    // value copied out of developer tools. The first is the only one that carries an
    // expiry; for the rest ExpiresUtc is null and the UI says "expiry unknown".
    internal static class MuseCookies
    {
        internal const string CookieName = "hatch_sess";
        // A real hatch_sess is 881 characters. A bare token shorter than this is far
        // more likely a typo or the wrong cookie than a value worth sending to muse.ai.
        internal const int BareValueMinLength = 100;

        internal static MuseSignIn? Parse(string? text, DateTime utcNow, string source = "paste")
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = text.Trim();

            (string Value, DateTime? Expires)? found =
                text.StartsWith('{') ? FromJson(text)
                : text.Contains('\t') ? FromJar(text)
                : FromCookieLine(text) ?? FromBare(text);

            if (found is null || !IsCookieValue(found.Value.Value)) return null;
            return new MuseSignIn(found.Value.Value, found.Value.Expires, source, utcNow);
        }

        // RFC 6265 cookie-octets: printable ASCII except space, double quote, comma,
        // semicolon and backslash. One rule for every path into the Cookie header, so a
        // value carrying CR, LF, ';' or a control character can never be sent.
        internal static bool IsCookieValue(string? value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            foreach (var c in value)
                if (!(c == 0x21 || c is >= (char)0x23 and <= (char)0x2B || c is >= (char)0x2D and <= (char)0x3A
                      || c is >= (char)0x3C and <= (char)0x5B || c is >= (char)0x5D and <= (char)0x7E))
                    return false;
            return true;
        }

        private static (string, DateTime?)? FromJar(string text)
        {
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                // curl and browsers write HttpOnly cookies as "#HttpOnly_<host>": a
                // comment to a naive parser, and hatch_sess is HttpOnly.
                if (line.StartsWith("#HttpOnly_", StringComparison.Ordinal)) line = line["#HttpOnly_".Length..];
                if (line.Length == 0 || line[0] == '#') continue;
                var c = line.Split('\t');
                if (c.Length < 7) continue;
                var host = c[0].Trim().ToLowerInvariant();
                if (host != "muse.ai" && host != ".muse.ai") continue;
                if (c[5] != CookieName) continue;
                DateTime? expires = null;
                if (long.TryParse(c[4], NumberStyles.None, CultureInfo.InvariantCulture, out var secs) && secs > 0)
                {
                    // Out-of-range seconds would throw; treat an absurd value as unknown.
                    if (secs <= 253402300799L) expires = DateTimeOffset.FromUnixTimeSeconds(secs).UtcDateTime;
                }
                return (c[6].Trim(), expires);
            }
            return null;
        }

        private static (string, DateTime?)? FromJson(string text)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                // Parse routes only text starting with '{' here, so a valid document is an object.
                if (root.TryGetProperty("cookies", out var inner) && inner.ValueKind == JsonValueKind.Object) root = inner;
                if (root.TryGetProperty(CookieName, out var v) && v.ValueKind == JsonValueKind.String)
                    return (v.GetString()!.Trim(), null);
                return null;
            }
            catch (JsonException) { return null; }
        }

        private static (string, DateTime?)? FromCookieLine(string text)
        {
            if (!text.Contains('=')) return null;
            if (text.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) text = text["Cookie:".Length..];
            foreach (var part in text.Split(';'))
            {
                var p = part.Trim();
                var eq = p.IndexOf('=');
                // Match the whole name: a "datr=" inside another cookie's value, or a
                // cookie called "xhatch_sess", must not be taken for this one.
                if (eq > 0 && p[..eq].Trim() == CookieName) return (p[(eq + 1)..].Trim(), null);
            }
            return null;
        }

        private static (string, DateTime?)? FromBare(string text)
        {
            if (text.Length < BareValueMinLength) return null;
            foreach (var ch in text) if (char.IsWhiteSpace(ch) || ch == '=') return null;
            return (text, null);
        }
    }
}
