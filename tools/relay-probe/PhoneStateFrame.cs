using System.Text.Json;

namespace Orbweaver;

// CB-559: what the probe phone may assume about a decrypted state frame. A roster and a delta carry a `seq`; the
// personas, accounts, caps and usage frames the desk also sends on the state class do not, and the probe read
// `GetProperty("seq")` on every one, threw KeyNotFound, and died before it could unlink, leaving a paired
// "Probe iPhone" in the desk's list each time. Pure so a test can hand it the frames a real desk sent.
internal static class PhoneStateFrame
{
    internal static string Kind(JsonElement msg) =>
        msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString()! : "?";

    internal static long? Seq(JsonElement msg) =>
        msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n)
            ? n : null;

    // True for the two frames whose order the probe checks: a roster or a delta that says where it sits.
    internal static bool IsSequenced(JsonElement msg) => Kind(msg) is "roster" or "delta" && Seq(msg) is not null;

    // A roster row's session id, or null for a row without one (the probe skips it rather than throwing).
    internal static string? SessionId(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("session_id", out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    // One roster row in a line, tolerant of a missing title, state or since (the probe printed them with GetProperty
    // and died on the first row without one).
    internal static string Row(JsonElement row)
    {
        string S(string n) => row.ValueKind == JsonValueKind.Object && row.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "?";
        var since = row.ValueKind == JsonValueKind.Object && row.TryGetProperty("since", out var sv) && sv.ValueKind == JsonValueKind.Number && sv.TryGetInt64(out var n)
            ? n.ToString() : "?";
        // CB-577: a row's session colour (frames-v30), shown only when it carries one so an older desk's line is unchanged.
        return $"{S("title")}={S("state")} since {since}" + (Color(row) is { } color ? $" color {color}" : "");
    }

    // CB-577: a row's `color` name, or null when it has none (or not a string).
    internal static string? Color(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("color", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // CB-577: an `orb_colors` frame in a line: when it changed and each state's colour ("built-in" when absent), or
    // null for any other frame.
    internal static string? OrbColorsLine(JsonElement msg)
    {
        if (Kind(msg) != "orb_colors") return null;
        string State(string n) => msg.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "built-in";
        var at = msg.TryGetProperty("changed_at", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt64(out var n) ? n.ToString() : "?";
        return $"orb_colors changed_at={at} idle={State("idle")} generating={State("generating")} waiting={State("waiting")}";
    }
}
