using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-545 (frames-v27): a SendUserFile call is one `window` line, role `assistant`, whose text is composed by the desk.
/// Nothing on the wire changes, so the contract is the composed text and the line it rides in. Every case's expected text
/// and links are written out by hand below, independently of ChatSentFiles; the test runs the tool input through the
/// shipped ChatTranscript.Map and compares, then renders the committed frames-v27-vectors.json from the same table and
/// asserts byte equality. Orbweaver-Mobile's check_v27_vectors.py recomputes the text a third way, from the contract's
/// words. Regenerate with ORBWEAVER_WRITE_V27_VECTORS=&lt;path&gt;. The four real inputs are scrubbed live captures (one is a real relative path); every
/// Windows, `../` and refusal case is hand-built, since none of those has been captured from a real session.
/// </summary>
public class RelayV27VectorTests
{
    private const string Cwd = "/Users/dev/Source/Orbweaver";

    private const string Scratch =
        "/private/tmp/claude-501/-Users-dev-Source-Orbweaver/22222222-2222-4222-8222-222222222222/scratchpad/";

    private sealed record Link(string Label, string Path, bool Windows);

    private sealed record Case(string Name, string Origin, string Input, string? Cwd, string? Text, params Link[] Links)
    {
        // The row's own time: the real hero row was written at 06:49, the rest are stamped like the first real row.
        public string Timestamp { get; init; } = "2026-11-25T05:32:48.435Z";
    }

    private static readonly Case[] Cases =
    [
        new("real-icon", "captured",
            """{"files":["/private/tmp/claude-501/-Users-dev-Source-Orbweaver/22222222-2222-4222-8222-222222222222/scratchpad/orbweaver-icon.png"],"caption":"Orbweaver icon for the Instagram profile photo (save to Photos, then Edit profile \u2192 Change photo)","status":"normal","display":"render"}""",
            Cwd,
            "Orbweaver icon for the Instagram profile photo (save to Photos, then Edit profile \u2192 Change photo)\n\n"
                + "- [orbweaver-icon.png](file://" + Scratch + "orbweaver-icon.png)",
            new Link("orbweaver-icon.png", Scratch + "orbweaver-icon.png", false)),

        new("real-hero-clip", "captured",
            """{"files":["/private/tmp/claude-501/-Users-dev-Source-Orbweaver/22222222-2222-4222-8222-222222222222/scratchpad/clips-real/hero-30s-rough.mp4"],"caption":"First real recording (rough, no captions): Orbweaver 1.0.13 with 3 real Claude Code sessions on the Windows box. v2 coming with bigger orbs and zooms.","status":"normal"}""",
            Cwd,
            "First real recording (rough, no captions): Orbweaver 1.0.13 with 3 real Claude Code sessions on the Windows box. v2 coming with bigger orbs and zooms.\n\n"
                + "- [hero-30s-rough.mp4](file://" + Scratch + "clips-real/hero-30s-rough.mp4)",
            new Link("hero-30s-rough.mp4", Scratch + "clips-real/hero-30s-rough.mp4", false))
        {
            Timestamp = "2026-11-25T06:49:01.825Z"
        },

        new("real-relative-proof", "captured",
            """{"files":["./proof.pdf"],"caption":"CB-545 relative proof","status":"normal"}""",
            "/Users/dev/Source/cb545-proof",
            "CB-545 relative proof\n\n- [proof.pdf](file:///Users/dev/Source/cb545-proof/proof.pdf)",
            new Link("proof.pdf", "/Users/dev/Source/cb545-proof/proof.pdf", false))
        {
            Timestamp = "2026-12-13T05:31:47.787Z"
        },

        new("real-outside-control", "captured",
            """{"files":["/private/tmp/cb545-outside.pdf"],"caption":"CB-545 outside-root control","status":"normal"}""",
            "/Users/dev/Source/cb545-proof",
            "CB-545 outside-root control\n\n- [cb545-outside.pdf](file:///private/tmp/cb545-outside.pdf)",
            new Link("cb545-outside.pdf", "/private/tmp/cb545-outside.pdf", false))
        {
            Timestamp = "2026-12-13T05:31:49.719Z"
        },

        new("caption-and-two-files", "hand-built",
            """{"files":["/Users/dev/Docs/plan.pdf","/Users/dev/Docs/notes.md"],"caption":"The plan and the notes","status":"proactive","display":"attach"}""",
            Cwd,
            "The plan and the notes\n\n- [plan.pdf](file:///Users/dev/Docs/plan.pdf)\n- [notes.md](file:///Users/dev/Docs/notes.md)",
            new Link("plan.pdf", "/Users/dev/Docs/plan.pdf", false), new Link("notes.md", "/Users/dev/Docs/notes.md", false)),

        new("no-caption", "hand-built",
            """{"files":["/Users/dev/Docs/plan.pdf"],"status":"normal"}""",
            Cwd,
            "- [plan.pdf](file:///Users/dev/Docs/plan.pdf)",
            new Link("plan.pdf", "/Users/dev/Docs/plan.pdf", false)),

        new("relative-dot-slash", "hand-built",
            """{"files":["./out/report.pdf"],"caption":"Built"}""",
            Cwd,
            "Built\n\n- [report.pdf](file://" + Cwd + "/out/report.pdf)",
            new Link("report.pdf", Cwd + "/out/report.pdf", false)),

        new("relative-out-of-cwd", "hand-built",
            """{"files":["../Other/x.md","a/../b.txt"]}""",
            Cwd,
            "- [x.md](file:///Users/dev/Source/Other/x.md)\n- [b.txt](file://" + Cwd + "/b.txt)",
            new Link("x.md", "/Users/dev/Source/Other/x.md", false), new Link("b.txt", Cwd + "/b.txt", false)),

        new("awkward-names", "hand-built",
            """{"files":["/Users/dev/a b.pdf","/Users/dev/100%.pdf","/Users/dev/a (1).pdf","/Users/dev/caf\u00e9.pdf"]}""",
            Cwd,
            "- [a b.pdf](file:///Users/dev/a%20b.pdf)\n- [100%.pdf](file:///Users/dev/100%25.pdf)\n"
                + "- [a (1).pdf](file:///Users/dev/a%20%281%29.pdf)\n- [caf\u00e9.pdf](file:///Users/dev/caf%C3%A9.pdf)",
            new Link("a b.pdf", "/Users/dev/a b.pdf", false), new Link("100%.pdf", "/Users/dev/100%.pdf", false),
            new Link("a (1).pdf", "/Users/dev/a (1).pdf", false), new Link("caf\u00e9.pdf", "/Users/dev/caf\u00e9.pdf", false)),

        new("windows-drive-and-cwd", "hand-built",
            """{"files":["out\\r.pdf","C:\\Users\\dev\\a b.pdf","D:/data/c.txt"],"caption":"On Windows"}""",
            "C:\\Users\\dev\\proj",
            "On Windows\n\n- [r.pdf](file:///C:/Users/dev/proj/out/r.pdf)\n- [a b.pdf](file:///C:/Users/dev/a%20b.pdf)\n- [c.txt](file:///D:/data/c.txt)",
            new Link("r.pdf", "C:\\Users\\dev\\proj\\out\\r.pdf", true), new Link("a b.pdf", "C:\\Users\\dev\\a b.pdf", true),
            new Link("c.txt", "D:\\data\\c.txt", true)),

        new("plain-text-home-and-unc", "hand-built",
            """{"files":["~/x.pdf","\\\\srv\\share\\y.pdf"],"caption":"Not links"}""",
            Cwd,
            "Not links\n\n- ~/x.pdf\n- \\\\srv\\share\\y.pdf"),

        new("plain-text-no-cwd", "hand-built",
            """{"files":["rel.pdf"]}""",
            null,
            "- rel.pdf"),

        new("plain-text-bracket-name", "hand-built",
            """{"files":["/Users/dev/a]b.pdf"]}""",
            Cwd,
            "- /Users/dev/a]b.pdf"),

        new("mixed", "hand-built",
            """{"files":["/Users/dev/a.pdf","~/b.pdf","rel/c.pdf"],"caption":"Three"}""",
            Cwd,
            "Three\n\n- [a.pdf](file:///Users/dev/a.pdf)\n- ~/b.pdf\n- [c.pdf](file://" + Cwd + "/rel/c.pdf)",
            new Link("a.pdf", "/Users/dev/a.pdf", false), new Link("c.pdf", Cwd + "/rel/c.pdf", false)),

        new("empty-input", "hand-built", "{}", Cwd, null),
    ];

    // The one line the desk sends for a case, canonical JSON, exactly as TranscriptWatch writes it.
    private static string LineOf(Case c)
    {
        var turn = ChatTranscript.Map(new[] { Cb545Captures.Row(c.Input, c.Cwd, c.Timestamp) }).Single().Turn;
        return TranscriptWatch.LineJson(TranscriptWatch.From(turn));
    }

    private static string Render()
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 27);
            w.WriteString("_source", "RelayV27VectorTests.Cases (CB-545); recomputed independently by check_v27_vectors.py");
            w.WriteString("_rule",
                "A SendUserFile call is one window line, role assistant, text = trim(caption) + a blank line + one '- ' bullet per file; "
                + "a file that resolves is [name](dest) and one that does not is the string as given. No new frame, key or cap.");
            w.WriteStartArray("cases");
            foreach (var c in Cases)
            {
                w.WriteStartObject();
                w.WriteString("name", c.Name);
                w.WriteString("origin", c.Origin);
                w.WritePropertyName("input");
                JsonDocument.Parse(c.Input).RootElement.WriteTo(w);
                if (c.Cwd is null) w.WriteNull("cwd"); else w.WriteString("cwd", c.Cwd);
                if (c.Text is null) w.WriteNull("text"); else w.WriteString("text", c.Text);
                w.WriteString("line", LineOf(c));
                w.WriteStartArray("links");
                foreach (var l in c.Links)
                {
                    w.WriteStartObject();
                    w.WriteString("label", l.Label);
                    w.WriteString("path", l.Path);
                    w.WriteBoolean("windows", l.Windows);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray()).Replace("\r\n", "\n") + "\n";
    }

    // A Windows checkout may turn the file's LF into CRLF (CI's does); the vectors are JSON, so line endings carry no meaning.
    private static string Committed =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v27-vectors.json")).Replace("\r\n", "\n");

    [Fact]
    public void Every_case_composes_the_text_the_vector_says_and_ships_it_as_one_assistant_line()
    {
        foreach (var c in Cases)
        {
            var input = JsonDocument.Parse(c.Input).RootElement;
            var call = ChatSentFiles.Read(input);
            Assert.Equal(c.Text, ChatSentFiles.Compose(call.Caption, call.Files, c.Cwd));

            var turn = ChatTranscript.Map(new[] { Cb545Captures.Row(c.Input, c.Cwd, c.Timestamp) }).Single().Turn;
            if (c.Text is null)
            {
                // No composable call: the desk sends the tool line it always did, so an old and a new desk agree.
                Assert.Equal(ChatRole.System, turn.Role);
                Assert.Equal("· SendUserFile", turn.Text);
            }
            else
            {
                Assert.Equal(ChatRole.Assistant, turn.Role);
                Assert.Equal(c.Text, turn.Text);
            }

            // The links a phone must open: each resolved label and decoded path, in order.
            var linked = new List<Link>();
            foreach (var span in ChatMarkdown.Parse(turn.Text).SelectMany(b => ChatMarkdown.Inline(b.Text)).Where(s => s.Style == ChatMarkdown.MdStyle.Link))
            {
                var link = FileLink.TryParse(span.Url)!.Value;
                linked.Add(new Link(span.Text, link.Path, link.IsWindowsPath));
            }

            Assert.Equal(c.Links, linked);
        }
    }

    [Fact]
    public void The_committed_vectors_are_what_the_table_renders()
    {
        if (Environment.GetEnvironmentVariable("ORBWEAVER_WRITE_V27_VECTORS") is { Length: > 0 } path)
            File.WriteAllText(path, Render());

        Assert.Equal(Render(), Committed);
    }

    [Fact]
    public void A_composed_turn_survives_the_peer_links_mirror_form_unchanged()
    {
        foreach (var c in Cases.Where(c => c.Text is not null))
        {
            var turn = ChatTranscript.Map(new[] { Cb545Captures.Row(c.Input, c.Cwd, c.Timestamp) }).Single().Turn;
            var mirrored = new MirrorProtocol.MirrorTurn(TranscriptWatch.RoleOf(turn.Role), turn.Text, At: turn.At.ToUnixTimeSeconds());
            var back = JsonSerializer.Deserialize<MirrorProtocol.MirrorTurn>(JsonSerializer.Serialize(mirrored))!;
            Assert.Equal(c.Text, back.Text);
            Assert.Equal("assistant", back.Role);
        }
    }
}
