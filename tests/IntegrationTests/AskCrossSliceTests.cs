using System.Diagnostics;
using System.Text;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: the two things the helper and the app each have half of.
//
// 1. A verdict written by the app's real AskRequests store, printed by the real
//    OrbweaverAsk.sh. The helper matches line 2 by its exact opening bytes, so it
//    depends on the order the store's writer emits keys; a harmless-looking reorder
//    there would turn every answer into "no decision". Run for an allow and a deny.
//    (bash helper only: the PowerShell twin reads the same file by the same rule and
//    is covered by AskHelperTests against a hand-written verdict; running this
//    through PowerShell needs the Windows CI leg.)
//
// 2. A parent that dies without signalling the helper (Claude Code killed with
//    SIGKILL leaves the hook orphaned with parent pid 1; measured by Ines). The
//    helper must notice at its next check and take its request away.
public class AskCrossSliceTests
{
    private static readonly string Helper = Path.Combine(FindRepoRoot(), "OrbweaverAsk.sh");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OrbweaverAsk.sh"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repo root from " + AppContext.BaseDirectory);
    }

    private static string Payload() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AskFixtures", "in-1797372600-47491.json")).Trim();

    private static ProcessStartInfo HelperStart(string root, string seconds)
    {
        var psi = new ProcessStartInfo("/bin/bash")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, StandardOutputEncoding = new UTF8Encoding(false),
        };
        psi.ArgumentList.Add(Helper);
        psi.ArgumentList.Add("ask");
        psi.ArgumentList.Add(seconds);
        psi.Environment["ORBWEAVER_STATUS_ROOT"] = root;
        psi.Environment["ORBWEAVER_ASK_CHECK_SECONDS"] = "1";
        return psi;
    }

    private static AskRequests Store(string root) => new(root, new AskSeams(
        () => DateTimeOffset.UtcNow, _ => true, Task.Delay,
        _ => new AskOverRule.Facts(false, false, false, null),
        _ => new List<string>(), Environment.ProcessId, _ => { }));

    private static string WaitForRequest(string ask)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < until)
        {
            var found = Directory.Exists(ask) ? Directory.GetFiles(ask, "*.req.json") : Array.Empty<string>();
            if (found.Length == 1) return Path.GetFileName(found[0])[..^".req.json".Length];
            Thread.Sleep(50);
        }

        throw new TimeoutException("the helper never wrote its request");
    }

    [UnixTheory]
    [InlineData("Yes", "\"behavior\":\"allow\"")]
    [InlineData("No", "\"behavior\":\"deny\"")]
    public async Task TheRealStoresVerdict_IsPrintedByTheRealHelper(string label, string expected)
    {
        var root = Directory.CreateTempSubdirectory("orbweaver-ask-rt-").FullName;
        try
        {
            using var store = Store(Path.Combine(root, "orbweaver"));
            Assert.True(store.Start(timer: false));

            using var helper = Process.Start(HelperStart(root, "60"))!;
            var bytes = new UTF8Encoding(false).GetBytes(Payload());
            helper.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            helper.StandardInput.Close();
            var stdout = helper.StandardOutput.ReadToEndAsync();

            var id = WaitForRequest(Path.Combine(root, "orbweaver", "ask"));
            store.Scan();
            var request = store.OpenFor("60c9df4b-b369-4cda-b499-d0f69083ca4c");
            Assert.NotNull(request);
            Assert.Equal(id, request!.Id);
            var key = request.Prompt.Options.First(o => o.Label == label).Key;

            var outcome = await store.AnswerAsync(id, request.StepHash, new AskAnswer(Key: key));

            Assert.Equal(AskOutcome.Took, outcome);
            Assert.True(helper.WaitForExit(20_000), "the helper did not end after its verdict");
            var printed = stdout.Result;
            Assert.StartsWith("{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{" + expected, printed);
            Assert.Equal(1, printed.Count(c => c == '\n'));
            Assert.Equal(0, helper.ExitCode);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [UnixFact]
    public void AParentThatIsKilledOutright_LeavesNoHelperWaitingAndNoRequest()
    {
        var root = Directory.CreateTempSubdirectory("orbweaver-ask-orphan-").FullName;
        var payload = Path.Combine(root, "payload.json");
        File.WriteAllText(payload, Payload());
        Directory.CreateDirectory(Path.Combine(root, "orbweaver", "ask"));
        File.WriteAllText(Path.Combine(root, "orbweaver", "ask", ".app"), $"{{\"v\":1,\"pid\":{Environment.ProcessId},\"beat\":1}}\n");
        try
        {
            // The parent is this shell. The helper is its background child, so its
            // PPID is the shell, as Claude Code is the PPID of a real hook.
            var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, UseShellExecute = false };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("/bin/bash \"$0\" ask 120 < \"$1\" >/dev/null 2>&1 & echo $!; wait");
            psi.ArgumentList.Add(Helper);
            psi.ArgumentList.Add(payload);
            psi.Environment["ORBWEAVER_STATUS_ROOT"] = root;
            psi.Environment["ORBWEAVER_ASK_CHECK_SECONDS"] = "1";
            using var parent = Process.Start(psi)!;
            var helperPid = int.Parse(parent.StandardOutput.ReadLine()!.Trim());

            WaitForRequest(Path.Combine(root, "orbweaver", "ask"));
            // Control: with its parent alive the helper is still there after several checks.
            Thread.Sleep(3000);
            Assert.True(Alive(helperPid), "the helper must wait while its parent lives");

            parent.Kill();   // SIGKILL: no chance to signal the child
            parent.WaitForExit();

            var until = DateTime.UtcNow.AddSeconds(20);
            while (Alive(helperPid) && DateTime.UtcNow < until) Thread.Sleep(100);
            Assert.False(Alive(helperPid), "an orphaned helper must end at its next check");
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "orbweaver", "ask"), "*.req.json"));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    private static bool Alive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }
}
