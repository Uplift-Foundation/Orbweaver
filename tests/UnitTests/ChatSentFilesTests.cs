using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-545: SendUserFile's input read, each path resolved, and the turn text composed. Pure strings, one case per
/// arm. The real captured rows are covered by Cb545Captures (through TranscriptSuite); every relative-path case
/// here is hand-built, since no relative path has been captured.
/// </summary>
public class ChatSentFilesTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    // --- Read ---

    [Fact]
    public void ReadTakesTheCaptionAndEveryStringPath()
    {
        var call = ChatSentFiles.Read(Json("""{"files":["/a/x.pdf","/a/y.md"],"caption":"here","status":"proactive","display":"attach"}"""));
        Assert.Equal("here", call.Caption);
        Assert.Equal(new[] { "/a/x.pdf", "/a/y.md" }, call.Files);
    }

    [Fact]
    public void ReadSkipsNonStringEntriesAndTreatsAMissingCaptionAsNone()
    {
        var call = ChatSentFiles.Read(Json("""{"files":["/a/x.pdf",7,null,{"p":1}]}"""));
        Assert.Null(call.Caption);
        Assert.Equal(new[] { "/a/x.pdf" }, call.Files);
    }

    [Theory]
    [InlineData("""{"caption":5,"files":"/a/x.pdf"}""")]
    [InlineData("""{}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""null""")]
    public void ReadOfAMalformedInputIsEmpty(string json)
    {
        var call = ChatSentFiles.Read(Json(json));
        Assert.Null(call.Caption);
        Assert.Empty(call.Files);
    }

    // --- Resolve ---

    [Theory]
    [InlineData("/Users/dev/a.pdf", null, "/Users/dev/a.pdf", false)]
    [InlineData("C:\\Users\\dev\\a.pdf", null, "C:\\Users\\dev\\a.pdf", true)]
    [InlineData("C:/Users/dev/a.pdf", null, "C:\\Users\\dev\\a.pdf", true)]
    [InlineData("a.pdf", "/Users/dev/proj", "/Users/dev/proj/a.pdf", false)]
    [InlineData("./out/a.pdf", "/Users/dev/proj/", "/Users/dev/proj/out/a.pdf", false)]
    [InlineData("../a.pdf", "/Users/dev/proj", "/Users/dev/a.pdf", false)]
    [InlineData("a.pdf", "/", "/a.pdf", false)]
    [InlineData("out\\a.pdf", "C:\\Users\\dev", "C:\\Users\\dev\\out\\a.pdf", true)]
    [InlineData("out/a.pdf", "C:\\Users\\dev\\", "C:\\Users\\dev\\out\\a.pdf", true)]
    [InlineData("a.pdf", "D:/work", "D:\\work\\a.pdf", true)]
    public void ResolveGivesTheAbsolutePathInItsOwnSyntax(string raw, string? cwd, string path, bool windows) =>
        Assert.Equal(new FileLink(path, windows), ChatSentFiles.Resolve(raw, cwd));

    [Theory]
    [InlineData(null, "/a")]
    [InlineData("", "/a")]
    [InlineData("   ", "/a")]
    [InlineData("~/x.pdf", "/a")]
    [InlineData("rel.pdf", null)]
    [InlineData("rel.pdf", "")]
    [InlineData("rel.pdf", "proj")]
    [InlineData("rel.pdf", "\\\\srv\\share")]
    [InlineData("\\\\srv\\share\\x.pdf", "/a")]
    [InlineData("//srv/x.pdf", "/a")]
    [InlineData("/a/b\u0007.pdf", "/a")]
    [InlineData("/a/b\u202e.pdf", "/a")]
    [InlineData("C:/a.txt:evil.exe", null)]
    [InlineData("a\\b.pdf", "/Users/dev")]
    public void ResolveRefusesWhatItCannotVouchFor(string? raw, string? cwd) =>
        Assert.Null(ChatSentFiles.Resolve(raw, cwd));

    // --- Compose ---

    [Fact]
    public void ComposeIsCaptionBlankLineThenOneBulletPerFile()
    {
        Assert.Equal(
            "Two files\n\n- [a.pdf](file:///Users/dev/a.pdf)\n- [b.md](file:///Users/dev/b.md)",
            ChatSentFiles.Compose("  Two files \n", new[] { "/Users/dev/a.pdf", "/Users/dev/b.md" }, null));
    }

    [Fact]
    public void ComposeWithoutACaptionStartsAtTheFirstBullet() =>
        Assert.Equal("- [a.pdf](file:///a.pdf)", ChatSentFiles.Compose(null, new[] { "/a.pdf" }, null));

    [Fact]
    public void ComposeOfACaptionAloneIsTheCaption() =>
        Assert.Equal("only words", ChatSentFiles.Compose(" only words ", Array.Empty<string>(), null));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void ComposeOfNothingIsNull(string? caption)
    {
        Assert.Null(ChatSentFiles.Compose(caption, Array.Empty<string>(), "/a"));
        Assert.Null(ChatSentFiles.Compose(caption, new[] { "", "  " }, "/a"));
    }

    [Fact]
    public void ComposeResolvesRelativeFilesAgainstTheCwd() =>
        Assert.Equal(
            "- [a.pdf](file:///Users/dev/proj/out/a.pdf)\n- [x.md](file:///Users/dev/x.md)",
            ChatSentFiles.Compose(null, new[] { "./out/a.pdf", "../x.md" }, "/Users/dev/proj"));

    [Fact]
    public void AFileItCannotResolveStaysAsTheAgentWroteItNeverALink()
    {
        var text = ChatSentFiles.Compose("c", new[] { "~/x.pdf", "\\\\srv\\share\\y.pdf", "rel.pdf" }, null);
        Assert.Equal("c\n\n- ~/x.pdf\n- \\\\srv\\share\\y.pdf\n- rel.pdf", text);
        Assert.DoesNotContain("](", text);
    }

    [Fact]
    public void MixedFilesKeepTheirOrderLinkOrText() =>
        Assert.Equal(
            "- [a.pdf](file:///a.pdf)\n- ~/b.pdf\n- [c.pdf](file:///c.pdf)",
            ChatSentFiles.Compose(null, new[] { "/a.pdf", "~/b.pdf", "/c.pdf" }, null));

    [Theory]
    [InlineData("/Users/dev/a b.pdf", "[a b.pdf](file:///Users/dev/a%20b.pdf)")]
    [InlineData("/Users/dev/100%.pdf", "[100%.pdf](file:///Users/dev/100%25.pdf)")]
    [InlineData("/Users/dev/a (1).pdf", "[a (1).pdf](file:///Users/dev/a%20%281%29.pdf)")]
    [InlineData("/Users/dev/caf\u00e9.pdf", "[caf\u00e9.pdf](file:///Users/dev/caf%C3%A9.pdf)")]
    [InlineData("/Users/dev/a-b_c~d.e", "[a-b_c~d.e](file:///Users/dev/a-b_c~d.e)")]
    [InlineData("C:\\Users\\dev\\a b.pdf", "[a b.pdf](file:///C:/Users/dev/a%20b.pdf)")]
    [InlineData("C:/Users/dev/r.pdf", "[r.pdf](file:///C:/Users/dev/r.pdf)")]
    public void EachLinkIsPercentEncodedAndNamedForTheFile(string raw, string item) =>
        Assert.Equal("- " + item, ChatSentFiles.Compose(null, new[] { raw }, null));

    [Theory]
    [InlineData("/Users/dev/a]b.pdf")]
    [InlineData("/Users/dev/*a*.pdf")]
    public void ANameTheMarkdownWouldReadDifferentlyIsPlainText(string raw) =>
        Assert.Equal("- " + raw, ChatSentFiles.Compose(null, new[] { raw }, null));

    // The plan listed a backtick as a refusal too; measured, ChatMarkdown reads a link whose label holds backticks
    // back as the same link, so the self-check passes it and it stays a link.
    [Fact]
    public void ABacktickInANameStillReadsBackAsTheLink() =>
        Assert.Equal("- [a`b`c.pdf](file:///Users/dev/a%60b%60c.pdf)", ChatSentFiles.Compose(null, new[] { "/Users/dev/a`b`c.pdf" }, null));

    [Fact]
    public void EveryLinkComposeMakesReadsBackAsOneFileLinkToTheSamePath()
    {
        var raws = new[] { "/Users/dev/a b.pdf", "/Users/dev/100%.pdf", "/Users/dev/a (1).pdf", "/Users/dev/caf\u00e9.pdf", "C:\\Users\\dev\\a b.pdf" };
        foreach (var raw in raws)
        {
            var text = ChatSentFiles.Compose(null, new[] { raw }, null)!;
            var span = Assert.Single(ChatMarkdown.Inline(text[2..]));
            Assert.Equal(ChatMarkdown.MdStyle.Link, span.Style);
            Assert.Equal(ChatSentFiles.Resolve(raw, null)!.Value.Path, FileLink.TryParse(span.Url)!.Value.Path);
        }
    }
}
