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

    // What the reader's sharing (FileShare.ReadWrite | FileShare.Delete) does
    // deliver while its own handle is held, pinned without threads or timing.
    // A second handle can write the file in place, and the held handle sees
    // the new bytes. The file can be deleted. Once the handle closes, a fresh
    // file at the name reads Applied. What the flags do NOT deliver on Windows
    // is a rename over the held file: File.Move(overwrite) was refused with
    // UnauthorizedAccessException on the win-x64 CI leg (run 51895473457), so
    // this case no longer claims it. Whether the mod's own rename meets that
    // refusal while Orbweaver reads is a separate CB-598 question.
    [Fact]
    public void TheReadersOpenLetsTheFileBeWrittenInPlaceAndDeletedWhileHeld()
    {
        var settings = Path.Combine(Path.GetTempPath(), "cb598-hold-" + Guid.NewGuid().ToString("N"));
        var target = DesktopLookPaths.StateFile(settings, "A");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        const string before = """{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":false,"layers":{"palette":"set"},"problems":[]}""";
        const string after = """{"version":1,"profile":"A","appVersion":"20.3155.1","drawn":true,"layers":{"palette":"set"},"problems":[]}""";
        File.WriteAllText(target, before);

        using (var held = DesktopLookState.OpenStateFile(target))
        {
            using (var writer = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(after);
                writer.Write(bytes);
                writer.SetLength(bytes.Length);
            }

            using (var seen = new StreamReader(held, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true))
            {
                Assert.Equal(after, seen.ReadToEnd());
            }

            File.Delete(target);
        }

        Assert.False(File.Exists(target));
        File.WriteAllText(target, after);
        Assert.Equal(DesktopLookStatus.Applied, DesktopLookState.Read(settings, "A", App, null).Status);
        Directory.Delete(settings, recursive: true);
    }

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
                try { File.Move(temp, target, overwrite: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { File.Delete(temp); }
                if (n % 3 == 0) { try { File.Delete(target); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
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

    // The mod's isProfileId and DesktopLookPaths.IsProfileId must give one
    // verdict for every row of the id table, under this platform's rule.
    [NodeFact]
    public void TheModsProfileIdRuleIsTheReaders()
    {
        var ids = DesktopLookIdTable.Ids.ToList();
        var windows = OperatingSystem.IsWindows();
        var js = ModFunction(
            @"export function isProfileId\(value: unknown, windows: boolean\): value is string \{.*?\n\}",
            "export function isProfileId(value: unknown, windows: boolean): value is string {",
            "function isProfileId(value, windows) {");
        var script = js + "\nconst ids = JSON.parse(require('fs').readFileSync(0, 'utf8'))\n"
            + "process.stdout.write(JSON.stringify(ids.map(id => isProfileId(id, process.argv[1] === 'true'))))\n";

        var output = RunNode(script, System.Text.Json.JsonSerializer.Serialize(ids), windows ? "true" : "false");
        var verdicts = System.Text.Json.JsonSerializer.Deserialize<bool[]>(output)!;

        Assert.Equal(ids.Count, verdicts.Length);
        var disagreements = ids
            .Select((id, i) => (id, mod: verdicts[i], reader: DesktopLookPaths.IsProfileId(id)))
            .Where(row => row.mod != row.reader)
            .Select(row => $"{System.Text.Json.JsonSerializer.Serialize(row.id)}: mod {row.mod}, reader {row.reader}")
            .ToList();
        Assert.True(disagreements.Count == 0, string.Join("\n", disagreements));

        // Control: the table really holds ids each side refuses and passes.
        Assert.Contains(verdicts, v => v);
        Assert.Contains(verdicts, v => !v);
    }

    private static string ModFunction(string pattern, string typedHeader, string plainHeader)
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "mods", "orbweaver-account-look", "hooks", "register.tsx"));
        var match = Regex.Match(source, pattern, RegexOptions.Singleline);
        Assert.True(match.Success, $"{typedHeader} is not where this test expects it in register.tsx");
        return match.Value.Replace(typedHeader, plainHeader);
    }

    private static string RunNode(string script, string? stdin, params string[] args)
    {
        Assert.True(NodeFactAttribute.Node is not null, "CI=true and no node on PATH: this test must not skip in CI");
        // Node writes UTF-8; without this Windows decodes it in the OEM code page
        // and a non-ASCII id like Claude-José comes back mangled.
        var psi = new ProcessStartInfo(NodeFactAttribute.Node!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var node = Process.Start(psi)!;
        node.StandardInput.Write(stdin ?? "");
        node.StandardInput.Close();
        var output = node.StandardOutput.ReadToEnd();
        var error = node.StandardError.ReadToEnd();
        Assert.True(node.WaitForExit(30_000), "node did not finish");
        Assert.True(node.ExitCode == 0, error);
        return output;
    }

    private static string ModStatePath(string lookPath, string profile)
    {
        var js = ModFunction(
            @"export function statePathFor\(lookPath: string, profile: string\): string \{.*?\n\}",
            "export function statePathFor(lookPath: string, profile: string): string {",
            "function statePathFor(lookPath, profile) {");
        var script = js + "\nprocess.stdout.write(statePathFor(process.argv[1], process.argv[2]))\n";
        return RunNode(script, null, lookPath, profile);
    }

    private static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
}

// Runs where a `node` is on PATH (both CI runners have one). Off CI a missing
// node skips; with CI=true it runs and fails, so CI can never skip it silently.
public sealed class NodeFactAttribute : FactAttribute
{
    public static readonly string? Node = Find();

    public NodeFactAttribute()
    {
        if (Node is null && !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "no node on PATH";
        }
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
