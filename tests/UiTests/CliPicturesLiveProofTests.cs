using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-552 live proof, local path: the real ChatPanel bound to a real LocalCliChatSession over a real transcript a real
// CLI wrote, resolving real files on this machine's disk. Skipped unless ORBWEAVER_CB552_LIVE_TRANSCRIPT is set, so no
// suite run ever reads a machine's own sessions.
//
//   ORBWEAVER_CB552_LIVE_TRANSCRIPT  the transcript (.jsonl, a Codex rollout, or a Grok updates.jsonl). Required.
//   ORBWEAVER_CB552_LIVE_CWD         the session's working directory, recorded and set on the status. Optional.
//   ORBWEAVER_CB552_LIVE_CLI         claude | codex | grok. Optional: read off the file name when absent.
//   ORBWEAVER_CB552_LIVE_EXPECT      how many picture rows should draw. Optional; asserted when set.
//   ORBWEAVER_CB552_LIVE_OUT         where the report goes (default TestResults/cb552-live-pictures.txt in the repo).
//
//   ORBWEAVER_CB552_LIVE_TRANSCRIPT=~/.claude/projects/<dir>/<id>.jsonl ORBWEAVER_CB552_LIVE_EXPECT=13 \
//   dotnet test tests/UiTests -c Release -- --filter-class Orbweaver.Tests.CliPicturesLiveProofTests
//
// The whole transcript is paged in (every backlog page), so a picture far up a long session counts. The report has one
// line per picture row: its index in the panel's history, its transcript key (uuid, with #pic<n> for a picture sharing
// its reply's row), whether it is a path picture or inline (a Read result or attachment), the path, and the decoded
// bitmap size, or "none" for a row that drew nothing. Then the panel's own count of drawn thumbnails.
[Collection("Settings")]
public class CliPicturesLiveProofTests
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    private static string Expand(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;

    private static SessionSource SourceFor(string transcript, string? cli) => (cli?.ToLowerInvariant()) switch
    {
        "codex" => SessionSource.Codex,
        "grok" => SessionSource.Grok,
        "claude" => SessionSource.ClaudeCode,
        _ => Path.GetFileName(transcript) == "updates.jsonl" ? SessionSource.Grok
            : Path.GetFileName(transcript).StartsWith("rollout-", StringComparison.Ordinal) ? SessionSource.Codex
            : SessionSource.ClaudeCode,
    };

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Orbweaver.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }

    private static void Pump(Func<bool> done, int timeoutMs)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!done() && DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void A_real_transcript_draws_its_pictures_in_the_real_panel()
    {
        var transcriptEnv = Env("ORBWEAVER_CB552_LIVE_TRANSCRIPT");
        Assert.SkipUnless(transcriptEnv is not null, "set ORBWEAVER_CB552_LIVE_TRANSCRIPT to run the CB-552 live proof");
        var transcript = Expand(transcriptEnv!);
        Assert.True(File.Exists(transcript), "no transcript at " + transcript);
        var cwd = Env("ORBWEAVER_CB552_LIVE_CWD") is { } c ? Expand(c) : null;
        var source = SourceFor(transcript, Env("ORBWEAVER_CB552_LIVE_CLI"));
        var output = Env("ORBWEAVER_CB552_LIVE_OUT") is { } o ? Expand(o) : Path.Combine(RepoRoot(), "TestResults", "cb552-live-pictures.txt");
        int? expect = int.TryParse(Env("ORBWEAVER_CB552_LIVE_EXPECT"), out var e) ? e : null;

        var report = new StringBuilder();
        void Say(string line) => report.AppendLine($"{DateTimeOffset.Now:HH:mm:ss.fff}  {line}");
        Say($"transcript {transcript}");
        Say($"cwd {cwd ?? "(not set)"}  cli {source}  machine {Environment.MachineName}  os {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");

        var session = new LocalCliChatSession("cb552-live-" + Guid.NewGuid().ToString("N"), new SessionStatus
        {
            Source = source, TranscriptPath = transcript, Cwd = cwd ?? "", State = "idle", Title = "cb552 live proof",
        }) { Pictures = new ChatPictureSource() };
        var orb = new OrbWindow(Guid.NewGuid().ToString());
        try
        {
            session.Start();
            Pump(() => session.State == RemoteChatState.Connected, 20_000);
            Assert.Equal(RemoteChatState.Connected, session.State);
            ChatPanel.OpenFor(orb, session);

            var pages = 0;
            while (session.HasMore)
            {
                var load = session.LoadOlderAsync(CancellationToken.None);
                Pump(() => load.IsCompleted, 60_000);
                pages++;
            }
            Say($"history {session.History.Count} turns after {pages} backlog page(s)");

            List<ChatTurn> Pictures() => session.History.Where(t => t.PicturePath is not null || t.ImageBytes is not null).ToList();
            // Every path picture either draws or is refused; wait until the drawn count stops moving.
            var last = -1;
            var stableSince = DateTime.UtcNow;
            Pump(() =>
            {
                var drawn = Pictures().Count(t => t.ImageBytes is not null);
                if (drawn != last) { last = drawn; stableSince = DateTime.UtcNow; }
                return expect is { } n ? drawn >= n && (DateTime.UtcNow - stableSince).TotalSeconds > 1
                    : (DateTime.UtcNow - stableSince).TotalSeconds > 3;
            }, 60_000);

            // Keys as the session holds them: the same parser and re-keying over the whole file.
            var rows = ChatPicturePaths.KeyPictureRows(CliChatFormat.For(source).Map(File.ReadAllLines(transcript)))
                .Where(r => r.Turn.PicturePath is not null || r.Turn.ImageBytes is not null).ToList();

            var pictures = Pictures();
            var drawnCount = 0;
            for (var i = 0; i < pictures.Count; i++)
            {
                var t = pictures[i];
                var key = i < rows.Count ? rows[i].Uuid ?? "-" : "?";
                string size = "none";
                if (t.ImageBytes is { } bytes)
                {
                    using var bitmap = SKBitmap.Decode(bytes);
                    size = bitmap is null ? $"undecodable ({bytes.Length} B)" : $"{bitmap.Width}x{bitmap.Height} ({bytes.Length} B)";
                    if (bitmap is not null) drawnCount++;
                }
                var kind = t.PicturePath is not null ? "path" : "inline";
                Say($"picture {i + 1,2}  history#{session.History.ToList().IndexOf(t),-4} key {key}  {kind,-6}  {t.PicturePath ?? (t.Role == ChatRole.User ? "(attached)" : "(Read)")}  {size}");
            }

            var panel = ChatPanelTestAccess.Instance!;
            Pump(() => false, 500);
            var thumbnails = panel.FindControl<ItemsControl>("Turns")!.GetVisualDescendants().OfType<Image>()
                .Count(im => im.Width == 228 && im.Source is not null);
            Say($"picture rows {pictures.Count}, drawn {drawnCount}, panel thumbnails {thumbnails}");

            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, report.ToString());

            if (expect is { } want) Assert.Equal(want, drawnCount);
            Assert.True(thumbnails >= Math.Min(drawnCount, 1), "the panel drew no picture although the session resolved some");
        }
        finally
        {
            if (!File.Exists(output)) { Directory.CreateDirectory(Path.GetDirectoryName(output)!); File.WriteAllText(output, report.ToString()); }
            ChatPanel.CloseFor(session.SessionId);
            session.Dispose();
        }
    }
}
