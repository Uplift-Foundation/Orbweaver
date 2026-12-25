using System.Diagnostics;
using System.Text.RegularExpressions;
using Xunit;

namespace Orbweaver.Tests;

// CB-598: the state reader against a real file system and against the mod's
// own path rule. Two seams the unit cases cannot reach: a writer replacing the
// file underneath the reader, and the mod (TypeScript, inside Claude Desktop)
// and Orbweaver (C#) agreeing where the state file is.
public class DesktopLookStateFileTests
{
    private const string App = "20.3155.1";

    // The mod writes the whole file under a temporary name and renames it over
    // the old one. A reader looping beside that must only ever see "waiting" or
    // a valid reading, and never throw; both are seen, since the writer also
    // deletes the file between rounds, as a fresh launch's first write would
    // find it.
    [Fact]
    public void AReaderBesideAWriterThatRenamesOverTheFileNeverThrows()
    {
        var settings = Path.Combine(Path.GetTempPath(), "cb598-race-" + Guid.NewGuid().ToString("N"));
        var target = DesktopLookPaths.StateFile(settings, "A");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        const string body = """{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"palette":"set"},"problems":[]}""";

        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            var n = 0;
            while (!stop.IsCancellationRequested)
            {
                var temp = $"{target}.{n++}.tmp";
                File.WriteAllText(temp, body);
                try { File.Move(temp, target, overwrite: true); } catch (IOException) { File.Delete(temp); }
                if (n % 3 == 0) { try { File.Delete(target); } catch (IOException) { } }
            }
        });

        var seen = new HashSet<DesktopLookStatus>();
        try
        {
            for (var i = 0; i < 200; i++)
            {
                var reading = DesktopLookState.Read(settings, "A", App, null);
                Assert.True(
                    reading.Status is DesktopLookStatus.Applied or DesktopLookStatus.WaitingForSession,
                    $"round {i}: {reading.Status} ({reading.Reason})");
                seen.Add(reading.Status);
            }

            // Keep reading until both outcomes have shown up, bounded.
            for (var i = 0; i < 20_000 && seen.Count < 2; i++)
            {
                seen.Add(DesktopLookState.Read(settings, "A", App, null).Status);
            }
        }
        finally
        {
            stop.Cancel();
            writer.Wait();
            Directory.Delete(settings, recursive: true);
        }

        Assert.Contains(DesktopLookStatus.Applied, seen);
        Assert.Contains(DesktopLookStatus.WaitingForSession, seen);
    }

    // The mod names its state file with statePathFor (register.tsx), from the
    // look file's path; Orbweaver reads DesktopLookPaths.StateFile. The two must
    // agree, in either separator. register.tsx cannot be imported outside the
    // engine (it is TSX), so its statePathFor is run under Node from the
    // function's own text, with only the type annotations taken off.
    [NodeFact]
    public void TheModsStatePathIsTheReadersStatePath()
    {
        var settings = OperatingSystem.IsWindows() ? @"C:\orbweaver settings" : "/tmp/orbweaver settings";
        foreach (var id in new[] { "Claude", "Claude-Profile-2", "Claude-My Work", "Claude-José" })
        {
            var look = DesktopLookPaths.LookFile(settings, id);
            Assert.Equal(DesktopLookPaths.StateFile(settings, id), ModStatePath(look, id));
        }

        // Both separators, whichever platform runs this.
        Assert.Equal(@"C:\o\desktop-look\state\A.json", ModStatePath(@"C:\o\desktop-look\A.json", "A"));
        Assert.Equal("/o/desktop-look/state/A.json", ModStatePath("/o/desktop-look/A.json", "A"));

        // Control: another id is another file.
        var a = DesktopLookPaths.LookFile(settings, "A");
        Assert.NotEqual(DesktopLookPaths.StateFile(settings, "A"), ModStatePath(a, "B"));
    }

    private static string ModStatePath(string lookPath, string profile)
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "mods", "orbweaver-account-look", "hooks", "register.tsx"));
        var match = Regex.Match(source, @"export function statePathFor\(lookPath: string, profile: string\): string \{.*?\n\}", RegexOptions.Singleline);
        Assert.True(match.Success, "statePathFor is not where this test expects it in register.tsx");
        var js = match.Value
            .Replace("export function statePathFor(lookPath: string, profile: string): string {", "function statePathFor(lookPath, profile) {");
        var script = js + "\nprocess.stdout.write(statePathFor(process.argv[1], process.argv[2]))\n";

        var psi = new ProcessStartInfo(NodeFactAttribute.Node!) { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(lookPath);
        psi.ArgumentList.Add(profile);
        using var node = Process.Start(psi)!;
        var output = node.StandardOutput.ReadToEnd();
        var error = node.StandardError.ReadToEnd();
        Assert.True(node.WaitForExit(30_000), "node did not finish");
        Assert.True(node.ExitCode == 0, error);
        return output;
    }

    private static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
}

// Runs only where a `node` is on PATH (both CI runners have one).
public sealed class NodeFactAttribute : FactAttribute
{
    public static readonly string? Node = Find();

    public NodeFactAttribute()
    {
        if (Node is null) Skip = "no node on PATH";
    }

    private static string? Find()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "node.exe" } : new[] { "node" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path)) return path;
            }
        }

        return null;
    }
}
