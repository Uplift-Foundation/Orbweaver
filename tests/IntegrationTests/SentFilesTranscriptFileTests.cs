using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-545: a SendUserFile call read off a real file on disk by the phone's watcher, which re-parses the whole
// transcript on every change. The file is the two scrubbed real rows, and what the watcher yields must be, byte for
// byte, the lines frames-v28-vectors.json commits to for them.
public class SentFilesTranscriptFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb545-" + Guid.NewGuid().ToString("N"));

    public SentFilesTranscriptFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Repo(string relative, [CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", relative));

    [Theory]
    [InlineData("claude-senduserfile.jsonl", "real-icon", "real-hero-clip")]
    [InlineData("claude-senduserfile-relative.jsonl", "real-relative-proof", "real-outside-control")]
    public void TheWatcherYieldsTheVectorsLineForEachRealRow(string capture, string first, string second)
    {
        var path = Path.Combine(_dir, "sent.jsonl");
        File.Copy(Repo("TranscriptTests/Captures/cb545/" + capture), path);

        var lines = TranscriptWatcher.ParseFile(path, SessionSource.ClaudeCode)!;

        var vectors = JsonDocument.Parse(File.ReadAllText(Repo("UnitTests/Fixtures/relay/frames-v28-vectors.json"))).RootElement;
        var cases = vectors.GetProperty("cases").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);

        Assert.Equal(2, lines.Count);
        var expected = new[] { first, second };
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("captured", cases[expected[i]].GetProperty("origin").GetString());
            Assert.Equal("assistant", lines[i].Role);
            Assert.Equal(cases[expected[i]].GetProperty("line").GetString(), TranscriptWatch.LineJson(lines[i]));
        }
    }
}
