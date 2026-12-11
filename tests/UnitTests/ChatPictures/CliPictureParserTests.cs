using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-552: the three CLI parsers' picture arms, one case per arm, from rows shaped like the real captures in
// tests/TranscriptTests/Captures/cb552 (whose full rows Cb552Captures checks).
public class CliPictureParserTests
{
    private static readonly string Pic = Convert.ToBase64String(ChatPictureSourceTests.Png(4, 4));

    private static List<ChatTurn> Claude(params string[] rows) => ChatTranscript.Map(rows).Select(r => r.Turn).ToList();
    private static List<ChatTurn> Codex(params string[] rows) => CodexTranscript.Map(rows).Select(r => r.Turn).ToList();
    private static List<ChatTurn> Grok(params string[] rows) => GrokTranscript.Map(rows).Select(r => r.Turn).ToList();

    private static string J(object o) => JsonSerializer.Serialize(o);

    // ---- Claude Code ----

    private static string ClaudeToolResult(params object[] parts) => J(new
    {
        type = "user", uuid = "r1", timestamp = "2026-12-11T18:08:41Z",
        message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "toolu_noname_" + Guid.NewGuid().ToString("N"), content = parts } } },
        toolUseResult = new { type = "image", file = new { base64 = Pic, type = "image/png" } }
    });

    private static object Image(string data) => new { type = "image", source = new { type = "base64", media_type = "image/png", data } };

    private static string ClaudeReply(string text, string block = "text") => J(new
    {
        type = "assistant", uuid = "a1", timestamp = "2026-12-11T18:09:00Z",
        message = new { role = "assistant", content = new object[] { block == "text" ? new { type = "text", text } : new { type = "thinking", thinking = text } } }
    });

    [Fact]
    public void Claude_a_read_result_is_one_system_picture_and_the_repeated_toolUseResult_is_not_counted()
    {
        var turns = Claude(ClaudeToolResult(Image(Pic)));
        var only = Assert.Single(turns);
        Assert.Equal(ChatRole.System, only.Role);
        // No Read call in this window, so the caption cannot be named.
        Assert.Equal(ChatPicturePaths.UnnamedCaption, only.Text);
        Assert.True(only.IsPicture);
        Assert.Equal(Convert.FromBase64String(Pic), only.ImageBytes);
    }

    [Fact]
    public void Claude_a_text_only_result_gives_nothing_and_a_mixed_one_gives_its_picture()
    {
        Assert.Empty(Claude(ClaudeToolResult(new { type = "text", text = "file contents" })));
        var mixed = Assert.Single(Claude(ClaudeToolResult(new { type = "text", text = "note" }, Image(Pic))));
        Assert.NotNull(mixed.ImageBytes);
        // A tool_result whose content is a plain string, as most are.
        Assert.Empty(Claude(J(new
        {
            type = "user", uuid = "r2",
            message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "t", content = "ok" } } }
        })));
    }

    [Fact]
    public void Claude_malformed_or_over_cap_base64_or_a_non_base64_source_gives_nothing()
    {
        Assert.Empty(Claude(ClaudeToolResult(Image("!!not base64!!"))));
        Assert.Empty(Claude(ClaudeToolResult(Image(new string('A', ChatPicturePaths.MaxInlineBase64Chars + 4)))));
        Assert.Empty(Claude(ClaudeToolResult(new { type = "image", source = new { type = "url", url = "https://x.test/a.png" } })));
        Assert.Empty(Claude(ClaudeToolResult(new { type = "image" })));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    public void Claude_a_reply_naming_n_paths_is_the_text_then_n_pictures_in_order(int n)
    {
        var paths = Enumerable.Range(1, n).Select(i => $"/Users/w/pics/option-{i:D2}.png").ToList();
        var turns = Claude(ClaudeReply("Here they are:\n" + string.Join("\n", paths)));
        Assert.Equal(n + 1, turns.Count);
        Assert.StartsWith("Here they are:", turns[0].Text);
        Assert.Equal(paths, turns.Skip(1).Select(t => t.PicturePath));
        Assert.All(turns.Skip(1), t => Assert.Equal((ChatRole.Assistant, ChatPicturePaths.FileName(t.PicturePath!), true), (t.Role, t.Text, t.IsPicture)));
    }

    [Fact]
    public void Claude_thinking_and_the_users_own_text_naming_a_path_give_no_picture()
    {
        Assert.All(Claude(ClaudeReply("look at /Users/w/a.png", block: "thinking")), t => Assert.Null(t.PicturePath));
        var user = J(new { type = "user", uuid = "u1", message = new { role = "user", content = "show /Users/w/a.png" } });
        Assert.All(Claude(user), t => Assert.Null(t.PicturePath));
    }

    // ---- Codex ----

    private static string CodexItem(int ordinal, object item) => J(new
    {
        timestamp = "2026-12-11T18:08:56Z", ordinal, type = "event_msg",
        payload = new { type = "item_completed", item }
    });

    [Theory]
    [InlineData("file:///Users/w/pics/option-01.png", "/Users/w/pics/option-01.png")]
    [InlineData("file:///Users/w/My%20Pictures/a.png", "/Users/w/My Pictures/a.png")]
    [InlineData("file:///C:/Users/w/a.png", "C:/Users/w/a.png")]
    [InlineData("/Users/w/plain.png", "/Users/w/plain.png")]
    [InlineData("file:///Users/w/%ZZ.png", "/Users/w/%ZZ.png")]
    public void Codex_an_image_view_is_a_tool_line_then_a_picture_of_its_path(string path, string expected)
    {
        var turns = Codex(CodexItem(1, new { type = "ImageView", id = "x", path }));
        Assert.Equal(2, turns.Count);
        Assert.Equal($"· view_image  {ChatPicturePaths.FileName(expected)}", turns[0].Text);
        Assert.Equal((ChatRole.System, ChatPicturePaths.FileName(expected), expected, true), (turns[1].Role, turns[1].Text, turns[1].PicturePath, turns[1].IsPicture));
    }

    [Theory]
    [InlineData("https://x.test/a.png")]
    [InlineData("file://server/share/a.png")]
    [InlineData("file:///Users/w/../etc/a.png")]
    [InlineData("file:///Users/w/a.txt")]
    public void Codex_an_image_view_that_is_not_a_safe_local_picture_is_the_tool_line_alone(string path)
    {
        var only = Assert.Single(Codex(CodexItem(1, new { type = "ImageView", id = "x", path })));
        Assert.StartsWith("· view_image", only.Text);
        Assert.Null(only.PicturePath);
    }

    [Fact]
    public void Codex_an_image_view_with_no_path_is_the_bare_tool_line()
    {
        var only = Assert.Single(Codex(CodexItem(1, new { type = "ImageView", id = "x" })));
        Assert.Equal("· view_image", only.Text);
    }

    [Fact]
    public void Codex_reply_paths_become_pictures_and_the_users_never_do()
    {
        var reply = Codex(CodexItem(2, new { type = "AgentMessage", content = new[] { new { type = "Text", text = "Done:\n/Users/w/a.png\n/Users/w/b.jpg" } } }));
        Assert.Equal([null, "/Users/w/a.png", "/Users/w/b.jpg"], reply.Select(t => t.PicturePath));
        var user = Codex(CodexItem(3, new { type = "UserMessage", content = new[] { new { type = "text", text = "open /Users/w/a.png" } } }));
        Assert.All(user, t => Assert.Null(t.PicturePath));
    }

    // ---- Grok ----

    private static string GrokUpdate(object update) => J(new { timestamp = 1790979715, method = "session/update", @params = new { update } });

    private static string GrokPictureUpdate(string status = "completed", string data = "") => GrokUpdate(new
    {
        sessionUpdate = "tool_call_update", toolCallId = "call_noname_" + Guid.NewGuid().ToString("N"), status,
        content = new object[] { new { type = "content", content = new { type = "image", data = data.Length > 0 ? data : Pic, mimeType = "image/png" } } },
        rawOutput = new { type = "ReadFile", ImageContent = new { data = Pic, mime_type = "image/png" } }
    });

    [Fact]
    public void Grok_a_completed_picture_update_is_one_system_picture_and_rawOutput_is_not_counted()
    {
        var only = Assert.Single(Grok(GrokPictureUpdate()));
        Assert.Equal((ChatRole.System, "image", true), (only.Role, only.Text, only.IsPicture));
        Assert.Equal(Convert.FromBase64String(Pic), only.ImageBytes);
    }

    [Fact]
    public void Grok_two_pictures_in_one_update_are_two_turns_with_distinct_keys()
    {
        var row = GrokUpdate(new
        {
            sessionUpdate = "tool_call_update", toolCallId = "c9", status = "completed",
            content = new object[]
            {
                new { type = "content", content = new { type = "image", data = Pic, mimeType = "image/png" } },
                new { type = "content", content = new { type = "text", text = "x" } },
                new { type = "content", content = new { type = "image", data = Pic, mimeType = "image/png" } },
            }
        });
        var rows = GrokTranscript.Map([row]);
        Assert.Equal(["image:c9", "image:c9#2"], rows.Select(r => r.Uuid));
    }

    [Fact]
    public void Grok_a_pending_or_text_update_or_bad_bytes_still_shows_nothing()
    {
        Assert.Empty(Grok(GrokPictureUpdate(status: "in_progress")));
        Assert.Empty(Grok(GrokPictureUpdate(data: "!!bad!!")));
        Assert.Empty(Grok(GrokUpdate(new
        {
            sessionUpdate = "tool_call_update", toolCallId = "call_noname_c2_" + Guid.NewGuid().ToString("N"), status = "completed",
            content = new object[] { new { type = "content", content = new { type = "text", text = "hello" } } }
        })));
    }

    [Fact]
    public void Grok_IsInteresting_admits_a_picture_update_and_not_a_plain_one()
    {
        Assert.True(GrokTranscript.IsInteresting(GrokPictureUpdate()));
        Assert.True(GrokTranscript.IsInteresting("""{"sessionUpdate": "tool_call_update", "content":{"type": "image"}}"""));
        Assert.False(GrokTranscript.IsInteresting(GrokUpdate(new { sessionUpdate = "tool_call_update", toolCallId = "c", status = "completed" })));
        Assert.False(GrokTranscript.IsInteresting("""{"type":"image"}"""));
    }

    [Fact]
    public void Grok_a_picture_row_over_the_text_ceiling_is_still_read()
    {
        // 3 MB of padding in a field the parser ignores: over the 2 MiB text-row ceiling, under the picture one.
        var row = GrokUpdate(new
        {
            sessionUpdate = "tool_call_update", toolCallId = "call_noname_c3_" + Guid.NewGuid().ToString("N"), status = "completed",
            content = new object[] { new { type = "content", content = new { type = "image", data = Pic, mimeType = "image/png" } } },
            rawOutput = new { pad = new string('x', 3 * 1024 * 1024) }
        });
        Assert.Single(Grok(row));
        // A text row that size is still skipped.
        Assert.Empty(Grok(GrokUpdate(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = new string('y', 3 * 1024 * 1024) } })));
    }

    [Fact]
    public void Grok_a_users_attached_picture_is_a_user_picture_turn_after_their_text()
    {
        var turns = Grok(
            GrokUpdate(new { sessionUpdate = "user_message_chunk", content = new { type = "text", text = "what is this?" } }),
            GrokUpdate(new { sessionUpdate = "user_message_chunk", content = new { type = "image", data = Pic, mimeType = "image/png", uri = "file:///Users/w/x.png" } }));
        Assert.Equal(2, turns.Count);
        Assert.Equal((ChatRole.User, "what is this?"), (turns[0].Role, turns[0].Text));
        Assert.Equal((ChatRole.User, "x.png", true), (turns[1].Role, turns[1].Text, turns[1].IsPicture));
        Assert.NotNull(turns[1].ImageBytes);
        // A bad attachment falls through to the text path, which has none.
        Assert.Empty(Grok(GrokUpdate(new { sessionUpdate = "user_message_chunk", content = new { type = "image", data = "!!", mimeType = "image/png" } })));
    }

    [Fact]
    public void Grok_a_reply_stitched_from_chunks_names_a_path_split_across_them()
    {
        var turns = Grok(
            GrokUpdate(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "Saved to /Users/w/pi" } }),
            GrokUpdate(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "cs/a.png" } }));
        Assert.Equal(2, turns.Count);
        Assert.Equal("/Users/w/pics/a.png", turns[1].PicturePath);
    }

    [Fact]
    public void Claude_a_read_picture_is_captioned_with_the_file_its_call_read()
    {
        string[] lines =
        [
            JsonSerializer.Serialize(new { type = "assistant", uuid = "c1", timestamp = "2026-12-11T18:00:00Z",
                message = new { role = "assistant", content = new object[] { new { type = "tool_use", id = "cap-read-1", name = "Read", input = new { file_path = "/Users/w/pics/sunset.png" } } } } }),
            JsonSerializer.Serialize(new { type = "user", uuid = "r1", timestamp = "2026-12-11T18:00:01Z",
                message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "cap-read-1", content = new object[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data = Pic } } } } } } }),
        ];
        var picture = Assert.Single(Claude(lines), t => t.IsPicture);
        Assert.Equal(("sunset.png", "sunset.png"), (picture.Text, picture.ImageAlt));
    }

    [Fact]
    public void A_caption_comes_from_a_name_a_file_url_or_falls_back_to_image()
    {
        Assert.Equal("a b.png", ChatPicturePaths.CaptionFor("file:///Users/w/a%20b.png"));
        Assert.Equal("c.png", ChatPicturePaths.CaptionFor(@"C:\x\c.png"));
        Assert.Equal("image", ChatPicturePaths.CaptionFor(null));
        Assert.Equal("image", ChatPicturePaths.CaptionFor("/Users/w/"));
        Assert.Equal("image", ChatPicturePaths.CaptionForCall(null));
        Assert.Equal("image", ChatPicturePaths.CaptionForCall("never-seen"));
        ChatPicturePaths.RememberCall("cap-text", "/Users/w/notes.txt");   // not a picture: not remembered
        Assert.Equal("image", ChatPicturePaths.CaptionForCall("cap-text"));
    }

    [Fact]
    public void The_call_memory_is_bounded_and_first_write_wins()
    {
        ChatPicturePaths.RememberCall("cap-first", "/a/one.png");
        ChatPicturePaths.RememberCall("cap-first", "/a/two.png");
        Assert.Equal("one.png", ChatPicturePaths.CaptionForCall("cap-first"));
        for (var i = 0; i < 1100; i++) ChatPicturePaths.RememberCall("cap-fill-" + i, "/a/f.png");
        Assert.Equal("image", ChatPicturePaths.CaptionForCall("cap-first"));
    }
}
