using Xunit;

namespace Orbweaver.Tests;

// CB-552: the shared first-load rule. The window doubles while it is short of conversation (pictures not counted),
// stops at the start of the file, stops at 8 MiB, and a reader's own limit keeps the last window that fitted.
public class ChatTailWindowTests
{
    // A fake transcript: each span reads `turnsPerKb` text turns per KiB plus as many picture turns, from `length` back.
    private sealed record W(long Span, long From, List<ChatTurn> Turns);

    private static W Read(long span, long length, double textPerKb, int picturesPerText = 0)
    {
        var from = Math.Max(0, length - span);
        var text = (int)((length - from) / 1024 * textPerKb);
        var turns = new List<ChatTurn>();
        for (var i = 0; i < text; i++)
        {
            turns.Add(new ChatTurn { Text = "t" });
            for (var p = 0; p < picturesPerText; p++) turns.Add(new ChatTurn { PicturePath = "/p.png", Text = "p.png", IsPicture = true });
        }
        return new W(span, from, turns);
    }

    private static W Grow(long length, double textPerKb, int pictures = 0, Func<W, bool>? fits = null)
    {
        const long start = 512 * 1024;
        return ChatTailWindow.Grow(start, Read(start, length, textPerKb, pictures), s => Read(s, length, textPerKb, pictures),
            w => w.From, w => ChatTailWindow.ConversationTurns(w.Turns), fits);
    }

    [Fact]
    public void A_window_with_enough_conversation_does_not_grow()
    {
        var w = Grow(length: 64L * 1024 * 1024, textPerKb: 1);
        Assert.Equal(512 * 1024, w.Span);
    }

    [Fact]
    public void A_sparse_window_doubles_until_it_has_forty_turns()
    {
        // 1 turn per 32 KiB: 16 at 512 KiB, 32 at 1 MiB, 64 at 2 MiB.
        var w = Grow(length: 64L * 1024 * 1024, textPerKb: 1.0 / 32);
        Assert.Equal(2L * 1024 * 1024, w.Span);
    }

    [Fact]
    public void Picture_turns_do_not_count_toward_enough()
    {
        // Same sparse text as above, ten pictures per reply: counting pictures would stop at 512 KiB.
        var w = Grow(length: 64L * 1024 * 1024, textPerKb: 1.0 / 32, pictures: 10);
        Assert.Equal(2L * 1024 * 1024, w.Span);
        Assert.Equal(64, ChatTailWindow.ConversationTurns(w.Turns));
    }

    [Fact]
    public void It_stops_at_the_start_of_the_file_and_at_eight_mebibytes()
    {
        Assert.Equal(0, Grow(length: 700 * 1024, textPerKb: 0).From);
        var capped = Grow(length: 100L * 1024 * 1024, textPerKb: 0);
        Assert.Equal(ChatTailWindow.MaxTailBytes, capped.Span);
    }

    [Fact]
    public void A_reader_limit_keeps_the_last_window_that_fitted()
    {
        var w = Grow(length: 64L * 1024 * 1024, textPerKb: 0, fits: x => x.Span <= 1024 * 1024);
        Assert.Equal(1024 * 1024, w.Span);
    }

    [Fact]
    public void A_picture_turn_is_the_marker_never_the_text()
    {
        Assert.True(ChatTailWindow.IsPictureTurn(new ChatTurn { PicturePath = "/a.png", Text = "a.png", IsPicture = true }));
        Assert.True(ChatTailWindow.IsPictureTurn(new ChatTurn { ImageBytes = [1], Text = "image", IsPicture = true }));
        // Empty text and bytes without the marker (a user's pasted picture) is conversation.
        Assert.False(ChatTailWindow.IsPictureTurn(new ChatTurn { ImageBytes = [1] }));
        Assert.False(ChatTailWindow.IsPictureTurn(new ChatTurn { Text = "words" }));
    }
}
