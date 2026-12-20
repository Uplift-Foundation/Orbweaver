using System.Text;
using Xunit;

namespace Orbweaver.Tests;

// QA-mac round 1: ReadWindow paging, by byte offsets, across a row longer than a page. Each page reads
// [to - page, to) and continues from the From it reports, as LoadOlderAsync does; it must always move.
public class CliPagingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb552-paging-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    // The first window aligned just past the big row, so the next page ends exactly on its newline.
    [Fact]
    public void Every_page_moves_and_the_first_row_is_reached()
    {
        const int page = 1024 * 1024;
        var path = Path.Combine(_root, "t.jsonl");
        var head = "first-row\n";
        var big = new string('b', page + page / 2) + "\n";
        File.WriteAllText(path, head + big + "a-later-row\n", new UTF8Encoding(false));

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long to = head.Length + big.Length;   // where the first window aligned: just past the big row
        var seen = new List<string>();
        for (var pages = 0; to > 0; pages++)
        {
            Assert.True(pages < 10, "paging did not reach the top");
            var (lines, from) = LocalCliChatSession.ReadWindow(fs, Math.Max(0, to - page), to);
            Assert.True(from < to, $"page {pages} reported no progress ({from} from {to})");
            seen.InsertRange(0, lines);
            to = from;
        }
        Assert.Equal("first-row", seen[0]);
    }
}
