using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-545: a SendUserFile call read off a real file on disk by the phone's watcher, which re-parses the whole
// transcript on every change. The file is the two scrubbed real rows, and what the watcher yields must be, byte for
// byte, the lines frames-v27-vectors.json commits to for them.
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

    [Fact]
    public void TheWatcherYieldsTheVectorsLineForEachRealRow()
    {
        var path = Path.Combine(_dir, "sent.jsonl");
        File.Copy(Repo("TranscriptTests/Captures/cb545/claude-senduserfile.jsonl"), path);

        var lines = TranscriptWatcher.ParseFile(path, SessionSource.ClaudeCode)!;

        var vectors = JsonDocument.Parse(File.ReadAllText(Repo("UnitTests/Fixtures/relay/frames-v27-vectors.json"))).RootElement;
        var real = vectors.GetProperty("cases").EnumerateArray().Where(c => c.GetProperty("origin").GetString() == "captured").ToList();

        Assert.Equal(2, lines.Count);
        Assert.Equal(2, real.Count);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("assistant", lines[i].Role);
            Assert.Equal(real[i].GetProperty("line").GetString(), TranscriptWatch.LineJson(lines[i]));
        }
    }
}
