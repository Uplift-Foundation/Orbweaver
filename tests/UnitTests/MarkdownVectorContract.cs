using System.Text.Json;
using static Orbweaver.ChatMarkdown;

namespace Orbweaver.Tests;

/// <summary>
/// CB-351: the desktop's half of the contract with the phones' Markdown ports.
/// markdown-vectors.json (Orbweaver-Mobile <c>contracts/</c>) is what
/// ChatMarkdown.Parse and ChatMarkdown.Inline made of a fixed list of inputs;
/// both phones are tested against it. This reads the same file back through the
/// same two functions, so a rule changed here without regenerating it fails in
/// this suite instead of silently making the phones render differently.
///
/// The comparer is a plain function over a JSON string, not a test, so the
/// negative controls can hand it a mutated copy and see it object.
/// </summary>
internal static class MarkdownVectorContract
{
    /// <summary>What every failure points at, so nobody has to guess how to fix one.</summary>
    internal const string Remedy =
        "If the rule change is deliberate, run tools/regen-markdown-vectors.sh <Orbweaver-Mobile checkout> " +
        "and land the regenerated file in both repos in the same change; if it is not, the rule is what is wrong.";

    // The generator's names for ChatMarkdown's enums. Written once, here: the
    // comparer renders the desktop's answer through these, and nothing else in
    // the suite spells a kind or a style.
    internal static string Kind(MdKind k) => k switch
    {
        MdKind.Paragraph => "paragraph",
        MdKind.Heading => "heading",
        MdKind.Bullet => "bullet",
        MdKind.Ordered => "ordered",
        MdKind.Code => "code",
        MdKind.Quote => "quote",
        MdKind.Table => "table",
        _ => throw new ArgumentOutOfRangeException(nameof(k), k, "a block kind the vectors have no name for")
    };

    internal static string Style(MdStyle s) => s switch
    {
        MdStyle.Normal => "normal",
        MdStyle.Bold => "bold",
        MdStyle.Italic => "italic",
        MdStyle.BoldItalic => "boldItalic",
        MdStyle.Code => "code",
        MdStyle.Link => "link",
        _ => throw new ArgumentOutOfRangeException(nameof(s), s, "a span style the vectors have no name for")
    };

    /// <summary>
    /// Code and Table are drawn verbatim (TurnView.BuildBlock), so the vectors
    /// carry no spans for them and the desktop must not be asked for any.
    /// </summary>
    internal static bool HasSpans(MdKind k) => k is not (MdKind.Code or MdKind.Table);

    /// <summary>
    /// Every case, then every streaming prefix, against what the shipped parser
    /// does today. Returns one line per failing case, each naming the case and
    /// the first field that differs; empty means the file and the code agree.
    /// Throws when the file is not a usable vectors file, so a truncated or
    /// emptied copy cannot pass by having nothing to compare.
    /// </summary>
    internal static List<string> Differences(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var cases = root.GetProperty("cases");
        if (cases.GetArrayLength() == 0)
            throw new InvalidDataException("the vectors file has no cases; refusing to pass vacuously. " + Remedy);
        var streaming = root.GetProperty("streaming");
        var source = streaming.GetProperty("source").GetString()!;
        var prefixes = streaming.GetProperty("prefixes");
        if (prefixes.GetArrayLength() == 0)
            throw new InvalidDataException("the vectors file has no streaming prefixes; refusing to pass vacuously. " + Remedy);

        var rows = root.GetProperty("file_paths").GetProperty("destinations");
        if (rows.GetArrayLength() == 0)
            throw new InvalidDataException("the vectors file has no file_paths rows; refusing to pass vacuously. " + Remedy);

        var failures = new List<string>();
        foreach (var c in cases.EnumerateArray())
        {
            var name = $"case '{c.GetProperty("name").GetString()}'";
            var diff = FirstDifference(c.GetProperty("blocks"), c.GetProperty("input").GetString()!);
            if (diff is not null) failures.Add($"{name}: {diff}");
        }

        foreach (var p in prefixes.EnumerateArray())
        {
            var length = p.GetProperty("length").GetInt32();
            var name = $"streaming prefix of {length} characters";
            var diff = FirstDifference(p.GetProperty("blocks"), source[..length]);
            if (diff is not null) failures.Add($"{name}: {diff}");
        }

        // The phones assert these decoded paths, so a change to FileLink's
        // acceptance or decoding is a change to what they must show.
        foreach (var r in rows.EnumerateArray())
        {
            var dest = r.GetProperty("destination").GetString()!;
            var diff = FilePathDifference(r, dest);
            if (diff is not null) failures.Add($"file_paths destination \"{dest}\": {diff}");
        }

        return failures;
    }

    /// <summary>
    /// One file_paths row: FileLink.LooksLikeFileForm must say what is_file_form
    /// says, and FileLink.TryParse must give the row's path and windows flag,
    /// or null where the row says the destination is refused.
    /// </summary>
    internal static string? FilePathDifference(JsonElement row, string dest)
    {
        var form = FileLink.LooksLikeFileForm(dest);
        var wantForm = row.GetProperty("is_file_form").GetBoolean();
        if (form != wantForm) return $"is_file_form: expected {wantForm}, the desktop made {form}";

        var link = FileLink.TryParse(dest);
        var wantPath = row.GetProperty("path").GetString();
        var diff = Field("file link", "path", wantPath, link?.Path);
        if (diff is not null) return diff;

        var wantWindows = row.GetProperty("windows");
        var wantWin = wantWindows.ValueKind == JsonValueKind.Null ? "<none>" : wantWindows.GetBoolean().ToString();
        var gotWin = link is null ? "<none>" : link.Value.IsWindowsPath.ToString();
        return wantWin == gotWin ? null : $"file link windows: expected {wantWin}, the desktop made {gotWin}";
    }

    /// <summary>
    /// Parse the input as ChatPanel does and compare it, block by block, with
    /// what the vectors recorded. Null when they agree; otherwise the first
    /// field that does not, with both values.
    /// </summary>
    internal static string? FirstDifference(JsonElement expected, string input)
    {
        var actual = Parse(input);
        var want = expected.EnumerateArray().ToList();

        // A dropped or an invented block both land here; say how many each side
        // had rather than which block, since the shorter side has no block to name.
        if (want.Count != actual.Count)
            return $"blocks: expected {want.Count}, the desktop made {actual.Count}";

        for (var i = 0; i < want.Count; i++)
        {
            var b = actual[i];
            var w = want[i];
            var at = $"block {i}";

            var diff = Field(at, "kind", w.GetProperty("kind").GetString(), Kind(b.Kind))
                ?? Field(at, "text", w.GetProperty("text").GetString(), b.Text)
                ?? Field(at, "marker", w.GetProperty("marker").GetString(), b.Marker)
                ?? Field(at, "depth", w.GetProperty("depth").GetInt32().ToString(), b.Depth.ToString());
            if (diff is not null) return diff;

            var hasSpans = w.TryGetProperty("spans", out var wantSpans);
            if (hasSpans != HasSpans(b.Kind))
                return $"{at} spans: the vectors {(hasSpans ? "carry" : "carry no")} spans for a {Kind(b.Kind)}, which the desktop {(HasSpans(b.Kind) ? "parses" : "draws verbatim")}";
            if (!hasSpans) continue;

            var spans = Inline(b.Text);
            var wantList = wantSpans.EnumerateArray().ToList();
            if (wantList.Count != spans.Count)
                return $"{at} spans: expected {wantList.Count}, the desktop made {spans.Count}";

            for (var s = 0; s < wantList.Count; s++)
            {
                var ws = wantList[s];
                var span = spans[s];
                var sat = $"{at} span {s}";
                var wantUrl = ws.TryGetProperty("url", out var u) ? u.GetString() : null;
                var wantEmphasis = ws.TryGetProperty("emphasis", out var e) ? e.GetString() : null;

                diff = Field(sat, "text", ws.GetProperty("text").GetString(), span.Text)
                    ?? Field(sat, "style", ws.GetProperty("style").GetString(), Style(span.Style))
                    ?? Field(sat, "url", wantUrl, span.Url)
                    ?? Field(sat, "emphasis", wantEmphasis, span.Emphasis == MdStyle.Normal ? null : Style(span.Emphasis));
                if (diff is not null) return diff;
            }
        }

        return null;
    }

    private static string? Field(string where, string field, string? expected, string? actual) =>
        expected == actual ? null : $"{where} {field}: expected {Show(expected)}, the desktop made {Show(actual)}";

    // null is a different answer from "", and a span without a url is the
    // whole point of the url field, so the two must not print alike.
    private static string Show(string? s) => s is null ? "<none>" : $"\"{s}\"";
}
