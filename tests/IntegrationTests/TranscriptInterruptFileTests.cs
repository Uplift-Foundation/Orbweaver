using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-512 across its seam with the disk: the real file reader of the interrupted-turn rule, against real transcript files
/// with the shapes that matter for a bounded tail read (a row far larger than the window before the interrupted row, a file
/// still open for writing, a window that begins mid-line). The pure rule is pinned against a captured tail in the unit suite.
/// </summary>
public class TranscriptInterruptFileTests : IDisposable
{
    private static readonly DateTime HookWrote = new(2026, 11, 29, 1, 14, 34, DateTimeKind.Utc);
    private readonly string _dir = Directory.CreateTempSubdirectory("cb512-int-").FullName;

    public TranscriptInterruptFileTests() => TranscriptInterrupt.ForgetForTests();

    public void Dispose()
    {
        TranscriptInterrupt.ForgetForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string User(string text, string at) =>
        $$"""{"type":"user","message":{"role":"user","content":[{"type":"text","text":"{{text}}"}]},"timestamp":"{{at}}"}""";

    private static readonly string Interrupted = User("[Request interrupted by user for tool use]", "2026-11-29T01:15:19.919Z");
    private const string Bookkeeping = """{"type":"last-prompt","lastPrompt":"x","sessionId":"s"}""";

    // A row Claude Code writes after a rejected tool: an attachment of context, far larger than the tail window.
    private static string Huge(int bytes) => "{\"type\":\"attachment\",\"timestamp\":\"2026-11-29T01:15:19.918Z\",\"data\":\"" + new string('x', bytes) + "\"}";

    private string Write(IEnumerable<string> rows, DateTime writtenUtc)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllLines(path, rows);
        File.SetLastWriteTimeUtc(path, writtenUtc);
        return path;
    }

    [Fact]
    public void A_huge_row_before_the_interrupted_one_does_not_hide_it_from_the_bounded_tail_read()
    {
        // 200 KB before it, the way the real capture's 146 KB attachment sits before its interrupted row: the window begins
        // inside that row, its partial first line is dropped, and the interrupted row is read.
        var path = Write([User("ping", "2026-11-29T01:14:30.000Z"), Huge(200 * 1024), Interrupted, Bookkeeping, Bookkeeping], HookWrote.AddSeconds(45));
        Assert.True(new FileInfo(path).Length > TranscriptInterrupt.TailBytes * 3);
        Assert.True(TranscriptInterrupt.EndedAfter(path, HookWrote));
    }

    [Fact]
    public void A_row_after_the_interrupted_one_that_pushes_it_out_of_the_window_reads_as_still_generating()
    {
        // The safe side of the window's limit, named rather than hidden: if the newest rows are bigger than the whole tail
        // the interrupted row is not seen, the status file's `generating` stands, and nothing is wrongly ended.
        var path = Write([Interrupted, Huge(200 * 1024)], HookWrote.AddSeconds(45));
        Assert.False(TranscriptInterrupt.EndedAfter(path, HookWrote));
    }

    [Fact]
    public void A_file_still_open_for_writing_is_readable()
    {
        var path = Path.Combine(_dir, "open.jsonl");
        using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        using var text = new StreamWriter(writer) { AutoFlush = true };
        text.WriteLine(User("ping", "2026-11-29T01:14:30.000Z"));
        text.WriteLine(Interrupted);
        text.WriteLine(Bookkeeping);
        File.SetLastWriteTimeUtc(path, HookWrote.AddSeconds(45));
        Assert.True(TranscriptInterrupt.EndedAfter(path, HookWrote));
    }

    [Fact]
    public void A_short_file_is_read_whole_and_the_next_prompt_turns_the_answer_back()
    {
        var path = Write([User("ping", "2026-11-29T01:14:30.000Z"), Interrupted, Bookkeeping], HookWrote.AddSeconds(45));
        Assert.True(TranscriptInterrupt.EndedAfter(path, HookWrote));
        File.AppendAllLines(path, [User("go on", "2026-11-29T01:16:00.000Z")]);
        File.SetLastWriteTimeUtc(path, HookWrote.AddSeconds(100));
        Assert.False(TranscriptInterrupt.EndedAfter(path, HookWrote));
    }

    [Fact]
    public void A_transcript_that_vanishes_between_the_stat_and_the_read_is_not_ended_and_does_not_throw()
    {
        var path = Write([Interrupted], HookWrote.AddSeconds(45));
        File.Delete(path);
        Assert.False(TranscriptInterrupt.EndedAfter(path, HookWrote));
    }
}
