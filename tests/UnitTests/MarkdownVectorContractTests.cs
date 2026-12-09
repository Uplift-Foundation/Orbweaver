using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-351: ChatMarkdown.Parse and ChatMarkdown.Inline against
/// Fixtures/markdown-vectors.json, the file Orbweaver-Mobile's iPhone and
/// Android ports are tested against (CB-338). Before this, the desktop's own
/// suites never read it, so CB-363's file links changed two of its 365 cases
/// and every desktop test stayed green while the phones drew them differently.
///
/// The fixture is generated, not written: tools/regen-markdown-vectors.sh runs
/// the mobile repo's generator over this checkout and copies the result into
/// both repos. A failure here names that script.
/// </summary>
public class MarkdownVectorContractTests
{
    private static readonly string Path_ = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "markdown-vectors.json");
    private static readonly string Fixture = File.ReadAllText(Path_);

    // The counts the file had when this suite was written (440 cases, 149
    // prefixes and 104 file_paths rows, stamped 86504898). A floor, not an equality: a regeneration that adds
    // inputs is welcome, one that loses them is a truncated copy, and an
    // equality would make the first the same kind of failure as the second.
    private const int CaseFloor = 440;
    private const int PrefixFloor = 149;
    private const int FilePathFloor = 104;

    // The major the app ships on (a self-contained publish, libcoreclr inside the bundle).
    private const int ShippedRuntimeMajor = 10;

    private static void AssertShippedRuntime() =>
        Assert.True(Environment.Version.Major == ShippedRuntimeMajor,
            $"This suite is running on .NET {Environment.Version}, but the app ships a self-contained .NET {ShippedRuntimeMajor} runtime, " +
            "and the vectors describe that one: System.Uri host rules differ on 11 (Uri.TryCreate(\"https://[::1]x/\") is false on 11.0.0, " +
            "true on 10, so host_ipv6_then_text and six more bracketed-IPv6 cases differ). " +
            "Run it on .NET 10; if the app is moving to a new major, regenerate the vectors with the phones first (tools/regen-markdown-vectors.sh).");

    [Fact]
    public void Every_case_and_every_streaming_prefix_is_what_ChatMarkdown_makes_today()
    {
        AssertShippedRuntime();
        var failures = MarkdownVectorContract.Differences(Fixture);

        Assert.True(failures.Count == 0,
            $"{failures.Count} vector(s) no longer match ChatMarkdown:\n  " + string.Join("\n  ", failures) +
            "\n" + MarkdownVectorContract.Remedy);
    }

    [Fact]
    public void The_fixture_is_stamped_and_is_not_a_truncated_copy()
    {
        using var doc = JsonDocument.Parse(Fixture);
        var root = doc.RootElement;

        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("_source").GetProperty("orbweaver_sha").GetString()),
            "_source.orbweaver_sha is empty: the file does not say which desktop rules it was generated from.");
        Assert.True(root.GetProperty("cases").GetArrayLength() >= CaseFloor,
            $"fewer than {CaseFloor} cases: a truncated copy of the vectors.");
        Assert.True(root.GetProperty("streaming").GetProperty("prefixes").GetArrayLength() >= PrefixFloor,
            $"fewer than {PrefixFloor} streaming prefixes: a truncated copy of the vectors.");
        Assert.True(root.GetProperty("file_paths").GetProperty("destinations").GetArrayLength() >= FilePathFloor,
            $"fewer than {FilePathFloor} file_paths rows: a truncated copy of the vectors.");
    }

    // --- negative controls -------------------------------------------------
    //
    // A comparer that never complains passes every test above, so each way a
    // vector can go wrong is introduced on purpose, and the comparer has to
    // name the case it was introduced in. Each mutation is also checked to have
    // changed the file, so a mutator that finds nothing to mutate cannot leave
    // a control passing for the wrong reason.

    private static JsonObject Doc() => JsonNode.Parse(Fixture)!.AsObject();

    private static JsonObject FirstCase(JsonObject doc, Func<JsonObject, bool> where) =>
        doc["cases"]!.AsArray().Select(c => c!.AsObject()).First(where);

    private static IEnumerable<JsonObject> Spans(JsonObject c) =>
        c["blocks"]!.AsArray().SelectMany(b => b!["spans"]?.AsArray() ?? []).Select(s => s!.AsObject());

    private static List<string> Run(JsonObject doc) => MarkdownVectorContract.Differences(doc.ToJsonString());

    private static void AssertFailsNaming(JsonObject mutated, string caseName, string field)
    {
        var failures = Run(mutated);
        var line = Assert.Single(failures, f => f.StartsWith($"case '{caseName}':"));
        Assert.Contains(field, line);
    }

    [Fact]
    public void The_untouched_file_passes_the_same_comparer_the_controls_use()
    {
        AssertShippedRuntime();
        Assert.Empty(Run(Doc()));
    }

    [Fact]
    public void A_changed_block_text_is_caught_and_names_the_case()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => c["blocks"]!.AsArray().Count > 0);
        var block = c["blocks"]![0]!.AsObject();
        block["text"] = block["text"]!.GetValue<string>() + " (edited)";

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "block 0 text");
    }

    [Fact]
    public void A_changed_span_style_is_caught_and_names_the_case()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => Spans(c).Any(s => s["style"]!.GetValue<string>() == "bold"));
        var span = Spans(c).First(s => s["style"]!.GetValue<string>() == "bold");
        span["style"] = "italic";

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "style");
    }

    [Fact]
    public void A_changed_span_url_is_caught_and_names_the_case()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => Spans(c).Any(s => s.ContainsKey("url")));
        var span = Spans(c).First(s => s.ContainsKey("url"));
        span["url"] = span["url"]!.GetValue<string>() + "/elsewhere";

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "url");
    }

    [Fact]
    public void A_changed_span_emphasis_is_caught_and_names_the_case()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => Spans(c).Any(s => s.ContainsKey("emphasis")));
        Spans(c).First(s => s.ContainsKey("emphasis"))["emphasis"] = "italic";

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "emphasis");
    }

    [Fact]
    public void An_emphasis_the_vectors_lost_is_caught_too()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => Spans(c).Any(s => s.ContainsKey("emphasis")));
        Spans(c).First(s => s.ContainsKey("emphasis")).Remove("emphasis");

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "emphasis");
    }

    [Fact]
    public void A_url_the_vectors_lost_is_caught_too()
    {
        // The two cases CB-363 changed are exactly this shape: the file says a
        // plain span, the desktop says a link with a url. Reproduced by
        // removing a link's url, which is the same disagreement reversed.
        var doc = Doc();
        var c = FirstCase(doc, c => Spans(c).Any(s => s.ContainsKey("url")));
        Spans(c).First(s => s.ContainsKey("url")).Remove("url");

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "url");
    }

    [Fact]
    public void A_dropped_block_is_caught_and_names_the_case()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => c["blocks"]!.AsArray().Count > 0);
        c["blocks"]!.AsArray().RemoveAt(0);

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "blocks: expected");
    }

    [Fact]
    public void A_changed_streaming_prefix_is_caught_and_names_its_length()
    {
        var doc = Doc();
        var prefix = doc["streaming"]!["prefixes"]!.AsArray().Select(p => p!.AsObject())
            .First(p => p["blocks"]!.AsArray().Count > 0);
        var length = prefix["length"]!.GetValue<int>();
        prefix["blocks"]![0]!["kind"] = "quote";

        var failures = Run(doc);
        var line = Assert.Single(failures, f => f.StartsWith($"streaming prefix of {length} characters:"));
        Assert.Contains("kind", line);
    }

    [Fact]
    public void A_fixture_with_no_cases_is_refused_not_passed()
    {
        var doc = Doc();
        doc["cases"] = new JsonArray();

        var e = Assert.Throws<InvalidDataException>(() => Run(doc));
        Assert.Contains("no cases", e.Message);
        Assert.Contains("regen-markdown-vectors.sh", e.Message);
    }

    [Fact]
    public void A_fixture_with_no_streaming_prefixes_is_refused_not_passed()
    {
        var doc = Doc();
        doc["streaming"]!["prefixes"] = new JsonArray();

        var e = Assert.Throws<InvalidDataException>(() => Run(doc));
        Assert.Contains("no streaming prefixes", e.Message);
    }

    // --- file_paths --------------------------------------------------------

    private static JsonArray Rows(JsonObject doc) => doc["file_paths"]!["destinations"]!.AsArray();

    private static string RowFailure(JsonObject doc, JsonObject row)
    {
        var dest = row["destination"]!.GetValue<string>();
        return Assert.Single(Run(doc), f => f.StartsWith($"file_paths destination \"{dest}\":"));
    }

    [Fact]
    public void A_changed_file_path_row_is_caught_and_names_the_destination()
    {
        var doc = Doc();
        var row = Rows(doc).Select(r => r!.AsObject()).First(r => r["path"] is not null);
        row["path"] = row["path"]!.GetValue<string>() + "/elsewhere";
        Assert.Contains("path", RowFailure(doc, row));
    }

    [Fact]
    public void A_refusal_the_vectors_call_acceptance_is_caught()
    {
        var doc = Doc();
        var row = Rows(doc).Select(r => r!.AsObject()).First(r => r["path"] is null);
        row["path"] = "/accepted";
        row["windows"] = false;
        Assert.Contains("path: expected \"/accepted\", the desktop made <none>", RowFailure(doc, row));
    }

    [Fact]
    public void A_changed_windows_flag_is_caught()
    {
        var doc = Doc();
        var row = Rows(doc).Select(r => r!.AsObject()).First(r => r["windows"] is not null);
        row["windows"] = !row["windows"]!.GetValue<bool>();
        Assert.Contains("windows", RowFailure(doc, row));
    }

    [Fact]
    public void A_changed_is_file_form_is_caught()
    {
        var doc = Doc();
        var row = Rows(doc).Select(r => r!.AsObject()).First();
        row["is_file_form"] = !row["is_file_form"]!.GetValue<bool>();
        Assert.Contains("is_file_form", RowFailure(doc, row));
    }

    [Fact]
    public void A_fixture_with_no_file_path_rows_is_refused_not_passed()
    {
        var doc = Doc();
        doc["file_paths"]!["destinations"] = new JsonArray();

        var e = Assert.Throws<InvalidDataException>(() => Run(doc));
        Assert.Contains("no file_paths rows", e.Message);
    }

    // --- the comparer's own edges ------------------------------------------

    [Fact]
    public void Spans_on_a_code_block_are_refused_because_the_desktop_draws_it_verbatim()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => c["blocks"]!.AsArray().Any(b => b!["kind"]!.GetValue<string>() == "code"));
        var code = c["blocks"]!.AsArray().First(b => b!["kind"]!.GetValue<string>() == "code")!.AsObject();
        code["spans"] = new JsonArray();

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "spans");
    }

    [Fact]
    public void A_missing_spans_array_on_a_paragraph_is_refused()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => c["blocks"]!.AsArray().Any(b => b!["kind"]!.GetValue<string>() == "paragraph"));
        c["blocks"]!.AsArray().First(b => b!["kind"]!.GetValue<string>() == "paragraph")!.AsObject().Remove("spans");

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "spans");
    }

    [Fact]
    public void A_dropped_span_is_caught()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => c["blocks"]!.AsArray().Any(b => b!["spans"]?.AsArray().Count > 1));
        c["blocks"]!.AsArray().First(b => b!["spans"]?.AsArray().Count > 1)!["spans"]!.AsArray().RemoveAt(0);

        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "spans: expected");
    }

    [Fact]
    public void A_changed_marker_and_depth_are_caught()
    {
        var doc = Doc();
        var c = FirstCase(doc, c => c["blocks"]!.AsArray().Any(b => b!["kind"]!.GetValue<string>() == "bullet"));
        var bullet = c["blocks"]!.AsArray().First(b => b!["kind"]!.GetValue<string>() == "bullet")!.AsObject();
        bullet["marker"] = "-";
        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "marker");

        bullet["marker"] = "•";
        bullet["depth"] = 3;
        AssertFailsNaming(doc, c["name"]!.GetValue<string>(), "depth");
    }

    [Fact]
    public void Every_kind_and_style_the_parser_has_is_named_and_a_new_one_is_refused()
    {
        foreach (var k in Enum.GetValues<ChatMarkdown.MdKind>())
            Assert.False(string.IsNullOrEmpty(MarkdownVectorContract.Kind(k)));
        foreach (var s in Enum.GetValues<ChatMarkdown.MdStyle>())
            Assert.False(string.IsNullOrEmpty(MarkdownVectorContract.Style(s)));

        // A kind or style added to ChatMarkdown with no name here must stop the
        // suite rather than compare as the empty string.
        Assert.Throws<ArgumentOutOfRangeException>(() => MarkdownVectorContract.Kind((ChatMarkdown.MdKind)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => MarkdownVectorContract.Style((ChatMarkdown.MdStyle)99));
    }

    [Fact]
    public void The_CB_363_file_link_forms_the_vectors_were_regenerated_for_are_link_spans()
    {
        // The two cases that drifted before this suite existed, pinned by name
        // so the fix is visible: both are link spans on the desktop now.
        using var doc = JsonDocument.Parse(Fixture);
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);

        foreach (var (name, url) in new[] { ("non_http_file", "file:///etc/hosts"), ("non_http_custom_scheme", "vscode://file/x") })
        {
            var link = cases[name].GetProperty("blocks")[0].GetProperty("spans").EnumerateArray()
                .Single(s => s.GetProperty("style").GetString() == "link");
            Assert.Equal(url, link.GetProperty("url").GetString());
        }
    }
}
