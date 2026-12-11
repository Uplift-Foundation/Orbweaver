using Xunit;

namespace Orbweaver.Tests;

// CB-552: which paths in a CLI reply are pictures. Each arm of the rule gets a case that matches and one that
// does not, so a rule that matched everything (or nothing) fails here.
public class ChatPicturePathsTests
{
    [Theory]
    [InlineData("/Users/w/a.png")]
    [InlineData("~/Pictures/a.jpg")]
    [InlineData(@"C:\Users\w\a.png")]
    [InlineData("C:/Users/w/a.png")]
    [InlineData(@"d:\pics\a.webp")]
    [InlineData("/a/b.PNG")]
    [InlineData("/a/b.Jpeg")]
    [InlineData("/a/b.gif")]
    [InlineData("/a/b.WEBP")]
    [InlineData("/a/b.jpg")]
    public void A_rooted_or_drive_path_with_an_image_extension_is_a_picture(string path) =>
        Assert.True(ChatPicturePaths.IsImagePath(path));

    [Theory]
    [InlineData(@"\\host\share\a.png")]      // UNC
    [InlineData("//host/share/a.png")]       // network form of the rooted arm
    [InlineData("/a/../b.png")]              // traversal, rooted
    [InlineData(@"C:\a\..\b.png")]           // traversal, drive
    [InlineData("C:/a/../b.png")]
    [InlineData("~/../b.png")]
    [InlineData("/a/b.txt")]
    [InlineData("/a/b.mp4")]
    [InlineData(@"C:\a\b.mp4")]
    [InlineData("a/b.png")]                  // relative
    [InlineData("b.png")]                    // bare name
    [InlineData("https://x.test/b.png")]     // url
    [InlineData("file:///a/b.png")]
    [InlineData("C:b.png")]                  // drive-relative
    [InlineData("")]
    public void Anything_else_is_not(string path) =>
        Assert.False(ChatPicturePaths.IsImagePath(path));

    [Fact]
    public void A_token_longer_than_the_path_ceiling_is_not_a_picture()
    {
        var path = "/" + new string('a', ChatPicturePaths.LongestPath) + ".png";
        Assert.False(ChatPicturePaths.IsImagePath(path));
        Assert.Empty(ChatPicturePaths.PathsIn("see " + path));
    }

    [Fact]
    public void A_drive_path_with_a_space_or_newline_is_not_a_single_token_picture()
    {
        Assert.False(ChatPicturePaths.IsWindowsImagePath(@"C:\My Pictures\a.png"));
        Assert.False(ChatPicturePaths.IsWindowsImagePath("C:\\a\nb.png"));
        Assert.False(ChatPicturePaths.IsWindowsImagePath("C:\\a\tb.png"));
    }

    [Theory]
    [InlineData("Here it is: /Users/w/a.png", "/Users/w/a.png")]                // trailing token
    [InlineData("/Users/w/a.png", "/Users/w/a.png")]                            // own line
    [InlineData("- /Users/w/a.png", "/Users/w/a.png")]
    [InlineData("* /Users/w/a.png", "/Users/w/a.png")]
    [InlineData("1. /Users/w/a.png", "/Users/w/a.png")]
    [InlineData("Saved `/Users/w/a.png` for you", "/Users/w/a.png")]          // backticked
    [InlineData("See [the picture](/Users/w/a.png) here", "/Users/w/a.png")]  // markdown link
    [InlineData("I wrote /Users/w/a.png, then stopped.", "/Users/w/a.png")]    // mid-sentence, trailing comma
    [InlineData("Done (/Users/w/a.png).", "/Users/w/a.png")]
    [InlineData("**/Users/w/a.png**", "/Users/w/a.png")]
    [InlineData("/Users/w/My Pictures/a.png", "/Users/w/My Pictures/a.png")]  // whole line with spaces
    [InlineData("- /Users/w/My Pictures/a.png", "/Users/w/My Pictures/a.png")]
    [InlineData("Saved `/Users/w/My Pictures/a.png` ok", "/Users/w/My Pictures/a.png")]
    [InlineData(@"Saved to C:\Users\w\a.png.", @"C:\Users\w\a.png")]
    [InlineData("line one\r\n~/x/a.gif\r\n", "~/x/a.gif")]
    // Delimited paths with spaces (the CB-552 ruling): a backtick span or a line of its own, both arms, both OSes.
    [InlineData(@"Saved `C:\Users\w\My Pictures\spaced one.png` for you", @"C:\Users\w\My Pictures\spaced one.png")]
    [InlineData(@"C:\Users\w\My Pictures\spaced one.png", @"C:\Users\w\My Pictures\spaced one.png")]
    [InlineData(@"- C:\Users\w\My Pictures\spaced one.png", @"C:\Users\w\My Pictures\spaced one.png")]
    [InlineData("Wrote `~/Library/Application Support/Orbweaver/shot one.png` just now", "~/Library/Application Support/Orbweaver/shot one.png")]
    [InlineData("~/Library/Application Support/Orbweaver/shot one.png", "~/Library/Application Support/Orbweaver/shot one.png")]
    public void Each_shape_yields_the_path(string text, string expected) =>
        Assert.Equal([expected], ChatPicturePaths.PathsIn(text));

    [Theory]
    [InlineData("I saved it to /Users/w/My Pictures/a.png yesterday")]   // spaces mid-sentence, no backticks
    [InlineData(@"I saved it to C:\Users\w\My Pictures\spaced one.png yesterday")]
    [InlineData("It is in ~/Library/Application Support/Orbweaver/shot one.png now")]
    [InlineData("see a.png")]
    [InlineData("https://example.test/a.png")]
    [InlineData("/Users/w/a.mov")]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData(null)]
    public void These_yield_nothing(string? text) =>
        Assert.Empty(ChatPicturePaths.PathsIn(text));

    [Fact]
    public void Several_paths_come_back_in_order_and_each_once()
    {
        var text = "First /b/2.png and /a/1.png\n`/b/2.png` again\n- /c/3.jpg";
        Assert.Equal(["/b/2.png", "/a/1.png", "/c/3.jpg"], ChatPicturePaths.PathsIn(text));
    }

    [Fact]
    public void Twenty_five_paths_give_twenty_four()
    {
        var text = string.Join("\n", Enumerable.Range(1, 25).Select(i => $"/p/{i:D2}.png"));
        var paths = ChatPicturePaths.PathsIn(text);
        Assert.Equal(ChatPicturePaths.MaxPerText, paths.Count);
        Assert.Equal("/p/24.png", paths[^1]);
    }

    [Fact]
    public void Picture_turns_follow_the_paths_captioned_with_the_file_name()
    {
        var at = DateTimeOffset.Parse("2026-12-11T10:00:00Z");
        var turns = ChatPicturePaths.PictureTurns("Here:\n/a/one.png\n" + @"C:\b\two.jpg", at);
        Assert.Equal(2, turns.Count);
        Assert.All(turns, t =>
        {
            Assert.Equal(ChatRole.Assistant, t.Role);
            Assert.Equal(t.ImageAlt, t.Text);
            Assert.True(t.IsPicture);
            Assert.True(t.IsComplete);
            Assert.Equal(at, t.At);
            Assert.Null(t.ImageBytes);
        });
        Assert.Equal(("one.png", "/a/one.png"), (turns[0].ImageAlt, turns[0].PicturePath));
        Assert.Equal(("two.jpg", @"C:\b\two.jpg"), (turns[1].ImageAlt, turns[1].PicturePath));
        Assert.Empty(ChatPicturePaths.PictureTurns("no pictures here", at));
    }

    [Fact]
    public void File_name_reads_either_separator_and_a_bare_name_is_itself()
    {
        Assert.Equal("a.png", ChatPicturePaths.FileName("/x/a.png"));
        Assert.Equal("a.png", ChatPicturePaths.FileName(@"C:\x\a.png"));
        Assert.Equal("a.png", ChatPicturePaths.FileName("a.png"));
    }

    [Fact]
    public void Inline_base64_decodes_within_the_cap_and_refuses_the_rest()
    {
        Assert.Equal([1, 2, 3], ChatPicturePaths.DecodeInline(Convert.ToBase64String([1, 2, 3])));
        Assert.Null(ChatPicturePaths.DecodeInline(null));
        Assert.Null(ChatPicturePaths.DecodeInline(""));
        Assert.Null(ChatPicturePaths.DecodeInline("not base64!!"));
        Assert.Null(ChatPicturePaths.DecodeInline(new string('A', ChatPicturePaths.MaxInlineBase64Chars + 4)));
    }

    // The move into ImagePathRules is a forward, not a copy: OpenClaw's predicate answers exactly as the shared rule
    // does, and the Windows arm exists only on the CLI side.
    [Theory]
    [InlineData("/a/b.png", true)]
    [InlineData("~/a/b.webp", true)]
    [InlineData("/a b/c.png", false)]
    [InlineData("//h/a.png", false)]
    [InlineData("/a/../b.png", false)]
    [InlineData(@"C:\a\b.png", false)]
    public void OpenClaw_answers_as_before_and_never_takes_the_drive_arm(string path, bool expected)
    {
        Assert.Equal(expected, OpenClawSessions.LooksLikeAnImagePath(path));
        Assert.Equal(expected, ImagePathRules.LooksLikeAnImagePath(path));
        Assert.Same(ImagePathRules.ImageExtensions, OpenClawSessions.ImageExtensions);
    }

    [Fact]
    public void Picture_turns_sharing_a_key_are_re_keyed_and_nothing_else_is()
    {
        var at = DateTimeOffset.Now;
        ChatTurn Text(string t) => new() { Role = ChatRole.System, Text = t, At = at };
        var rows = new List<ChatTranscript.Row>
        {
            new("a", Text("reply")),
            new("a", new ChatTurn { PicturePath = "/p/1.png", IsPicture = true }),
            new("a", new ChatTurn { PicturePath = "/p/2.png", IsPicture = true }),
            new("a", Text("second relay line sharing the row")),   // not a picture: left alone
            new("b", new ChatTurn { ImageBytes = [1], IsPicture = true }),   // first use of its key: left alone
            new("b", new ChatTurn { ImageBytes = [2], IsPicture = true }),
            new("b", new ChatTurn { ImageBytes = [3] }),          // bytes but no marker (a pasted picture): left alone
            new(null, new ChatTurn { PicturePath = "/p/3.png", IsPicture = true }),
        };
        Assert.Equal(["a", "a#pic1", "a#pic2", "a", "b", "b#pic1", "b", null], ChatPicturePaths.KeyPictureRows(rows).Select(r => r.Uuid));
    }
}
