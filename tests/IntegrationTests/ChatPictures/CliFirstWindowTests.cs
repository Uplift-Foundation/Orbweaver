using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-552: a real picture Read row is 500-600 KB (Claude Code writes the bytes twice), so a fixed 512 KB first window
// held at most the newest one and lost its Read line and the reply after it. Six such Reads and a reply, on disk:
// the grown window opens with all of them; the fixed one (the paired negative) does not.
public class CliFirstWindowTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb552-window-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    private static readonly string Png = Convert.ToBase64String(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR4nGM4oaEBRwzEcQDRQxGBSNLB6wAAAABJRU5ErkJggg=="));

    // Tool ids unique to this run: the parser remembers a Read's path by its id process-wide, so a short shared id
    // would caption another test's picture with this test's file name.
    private static readonly string Run = Guid.NewGuid().ToString("N");

    private static string ReadCall(int i) => JsonSerializer.Serialize(new
    {
        type = "assistant", uuid = $"call-{i}", timestamp = "2026-12-11T18:00:00Z",
        message = new { role = "assistant", content = new object[] { new { type = "tool_use", id = $"toolu_window_{Run}_{i}", name = "Read", input = new { file_path = $"/Users/w/pics/option-{i:D2}.png" } } } }
    });

    // The picture in message.content, and the row padded past 512 KB the way the real one is: by the second copy of
    // the bytes in toolUseResult, which the parser never reads.
    private static string ReadResult(int i) => JsonSerializer.Serialize(new
    {
        type = "user", uuid = $"result-{i}", timestamp = "2026-12-11T18:00:01Z",
        message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = $"toolu_window_{Run}_{i}", content = new object[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data = Png } } } } } },
        toolUseResult = new { type = "image", file = new { base64 = new string('A', 540 * 1024) } }
    });

    private static string Reply() => JsonSerializer.Serialize(new
    {
        type = "assistant", uuid = "reply", timestamp = "2026-12-11T18:01:00Z",
        message = new { role = "assistant", content = new object[] { new { type = "text", text = "Those are all six." } } }
    });

    private LocalCliChatSession.Tail Open(bool grow)
    {
        var path = Path.Combine(_root, "t.jsonl");
        var rows = Enumerable.Range(1, 6).SelectMany(i => new[] { ReadCall(i), ReadResult(i) }).Append(Reply());
        File.WriteAllText(path, string.Join('\n', rows) + "\n");
        Assert.All(Enumerable.Range(1, 6), i => Assert.True(ReadResult(i).Length > 512 * 1024));

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return LocalCliChatSession.FirstWindow(fs, fs.Length,
            lines => LocalCliChatSession.MapWith(CliChatFormat.For(SessionSource.ClaudeCode), lines), grow);
    }

    [Fact]
    public void The_grown_first_window_holds_every_read_its_picture_and_the_reply()
    {
        var turns = Open(grow: true).Turns.Select(m => m.Turn).ToList();
        Assert.Equal(6, turns.Count(t => t.Text.StartsWith("· Read", StringComparison.Ordinal)));
        Assert.Equal(6, turns.Count(t => t.ImageBytes is not null));
        Assert.Equal("Those are all six.", turns[^1].Text);
    }

    [Fact]
    public void A_fixed_512_KB_window_loses_them()
    {
        var turns = Open(grow: false).Turns.Select(m => m.Turn).ToList();
        Assert.True(turns.Count(t => t.Text.StartsWith("· Read", StringComparison.Ordinal)) < 6);
        Assert.True(turns.Count(t => t.ImageBytes is not null) < 6);
    }
}
