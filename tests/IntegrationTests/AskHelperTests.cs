using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// OrbweaverAsk.sh and OrbweaverAsk.ps1 (CB-560), run as real subprocesses the
// way Claude Code runs them: argv `ask <seconds>` / `hello`, the hook payload on
// stdin, ORBWEAVER_STATUS_ROOT pointed at a scratch folder.
//
// What is being pinned is the one thing that makes the helper dangerous: on a
// PermissionRequest hook, stdout *is* a decision. So every case that must print
// nothing is paired with a control that prints, in the same setup with one thing
// changed, otherwise "printed nothing" would be indistinguishable from "never
// got going". The fake app is this test process itself: a `.app` file naming our
// own pid, which is alive for exactly as long as the test runs.
//
// Both scripts share every case body below and differ only in how they are
// launched. The .ps1 cases run under Windows PowerShell 5.1 (what Claude Code
// invokes) and pwsh, and skip where the interpreter is absent, as the hook's own
// twin tests do.
//
// Not covered, and named: a verdict file owned by another user (needs a second
// account or root to create), the PowerShell parent-process check (the test host
// is the parent and cannot be killed), a PowerShell run killed by a signal
// (Windows has none to send), and a directory junction in place of ask/ on
// Windows. The shell versions of the first two and the signal are below.
public class AskHelperTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OrbweaverAsk.sh"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            "Could not find OrbweaverAsk.sh by walking up from " + AppContext.BaseDirectory);
    }

    // ---- launchers ----------------------------------------------------------

    private sealed record Launcher(
        string Name, Func<string, string?, ProcessStartInfo> Command, Func<ProcessStartInfo> Sleeper)
    {
        public override string ToString() => Name;
    }

    private static Launcher Sh() => new("sh",
        (mode, seconds) =>
        {
            var psi = new ProcessStartInfo("bash");
            psi.ArgumentList.Add(Path.Combine(RepoRoot, "OrbweaverAsk.sh"));
            if (mode.Length > 0) psi.ArgumentList.Add(mode);
            if (seconds is not null) psi.ArgumentList.Add(seconds);
            return psi;
        },
        () =>
        {
            var psi = new ProcessStartInfo("sleep");
            psi.ArgumentList.Add("60");
            return psi;
        });

    private static Launcher Ps(string exe) => new(exe,
        (mode, seconds) =>
        {
            var psi = new ProcessStartInfo(exe);
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                         Path.Combine(RepoRoot, "OrbweaverAsk.ps1") })
                psi.ArgumentList.Add(a);
            if (mode.Length > 0) { psi.ArgumentList.Add("-Mode"); psi.ArgumentList.Add(mode); }
            if (seconds is not null) { psi.ArgumentList.Add("-Seconds"); psi.ArgumentList.Add(seconds); }
            return psi;
        },
        () =>
        {
            var psi = new ProcessStartInfo(exe);
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 60" })
                psi.ArgumentList.Add(a);
            return psi;
        });

    // ---- the scratch world --------------------------------------------------

    private sealed class World : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("orbweaver-ask-").FullName;
        public string Status => Path.Combine(Root, "orbweaver");
        public string Ask => Path.Combine(Status, "ask");
        private readonly List<Process> _spawned = new();

        // Fast timings so no case waits out the real 10 s / 30 s / 60 s.
        public Dictionary<string, string?> Env { get; } = new()
        {
            ["ORBWEAVER_ASK_CHECK_SECONDS"] = "1",
            ["ORBWEAVER_ASK_FROZEN_SECONDS"] = "30",
            ["ORBWEAVER_ASK_FAST_SECONDS"] = "60",
        };

        public World(bool app = true)
        {
            Directory.CreateDirectory(Status);
            if (!OperatingSystem.IsWindows())
                Directory.CreateDirectory(Ask, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else
                Directory.CreateDirectory(Ask);
            if (app) WriteApp(Environment.ProcessId, 1);
        }

        public void WriteApp(int pid, int beat) =>
            File.WriteAllText(Path.Combine(Ask, ".app"), $"{{\"v\":1,\"pid\":{pid},\"beat\":{beat}}}\n");

        public Run Start(Launcher how, string mode, string? seconds, string stdin)
        {
            var psi = how.Command(mode, seconds);
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.UseShellExecute = false;
            psi.StandardOutputEncoding = new UTF8Encoding(false);
            psi.StandardErrorEncoding = new UTF8Encoding(false);
            psi.Environment["ORBWEAVER_STATUS_ROOT"] = Root;
            foreach (var (k, v) in Env)
            {
                if (v is null) psi.Environment.Remove(k); else psi.Environment[k] = v;
            }

            var process = Process.Start(psi) ?? throw new InvalidOperationException("could not start " + psi.FileName);
            var run = new Run(process);
            var bytes = new UTF8Encoding(false).GetBytes(stdin);
            process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            process.StandardInput.Close();
            _spawned.Add(process);
            return run;
        }

        public Process SpawnSleeper(Launcher how)
        {
            var psi = how.Sleeper();
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            var p = Process.Start(psi)!;
            _spawned.Add(p);
            return p;
        }

        public string WaitForRequest(Run run, int seconds = 20)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                var found = Directory.GetFiles(Ask, "*.req.json")
                    .FirstOrDefault(f => RequestPid(f) == run.Process.Id);
                if (found is not null) return found;
                if (run.Process.HasExited) break;
                Thread.Sleep(50);
            }

            Assert.Fail("no request file appeared for pid " + run.Process.Id
                + "; helper said: " + run.Describe());
            return "";
        }

        private static int RequestPid(string path)
        {
            try { return JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("pid").GetInt32(); }
            catch { return -1; }
        }

        public void Answer(string id, string line1, string? line2)
        {
            var temp = Path.Combine(Ask, $".{id}.ans.tmp");
            File.WriteAllText(temp, line1 + "\n" + (line2 is null ? "" : line2 + "\n"), new UTF8Encoding(false));
            File.Move(temp, Path.Combine(Ask, id + ".ans"));
        }

        public static string IdOf(string requestPath) =>
            Path.GetFileName(requestPath).Replace(".req.json", "");

        public string[] LeftOver() =>
            Directory.GetFiles(Ask).Select(Path.GetFileName).Where(n => n != ".app").Cast<string>().ToArray();

        public void Dispose()
        {
            foreach (var p in _spawned)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                try { p.Dispose(); } catch { }
            }
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    private sealed class Run
    {
        public Process Process { get; }
        private readonly Task<string> _out;
        private readonly Task<string> _err;

        public Run(Process process)
        {
            Process = process;
            _out = process.StandardOutput.ReadToEndAsync();
            _err = process.StandardError.ReadToEndAsync();
        }

        public (int Exit, string Out, string Err) Finish(int seconds = 20)
        {
            if (!Process.WaitForExit(seconds * 1000))
            {
                Process.Kill(entireProcessTree: true);
                Assert.Fail($"helper still running after {seconds}s");
            }
            Process.WaitForExit();
            return (Process.ExitCode, _out.Result, _err.Result);
        }

        public string Describe() => Process.HasExited
            ? $"exit {Process.ExitCode}, out '{_out.Result}', err '{_err.Result}'" : "still running";
    }

    private const string Allow =
        "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}}}";

    private const string Payload =
        "{\"session_id\":\"4a9c4185-5f5d-4718-bdac-fdefe3f177cc\",\"hook_event_name\":\"PermissionRequest\"," +
        "\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"ls\"}}";

    private static string Answer(string id) => "{\"v\":1,\"id\":\"" + id + "\",\"kind\":\"answer\"}";

    private static void AssertSilent((int Exit, string Out, string Err) r)
    {
        Assert.Equal(0, r.Exit);
        Assert.Equal("", r.Out);
        Assert.Equal("", r.Err);
    }

    // Start, wait for the request, return it with its id.
    private static (Run Run, string Req, string Id) Ask(World w, Launcher how, int seconds = 30, string payload = Payload)
    {
        var run = w.Start(how, "ask", seconds.ToString(), payload);
        var req = w.WaitForRequest(run);
        return (run, req, World.IdOf(req));
    }

    // ---- cases --------------------------------------------------------------

    private static void AnswerIsPrintedAndEverythingIsCleanedUp(Launcher how)
    {
        using var w = new World();
        var (run, _, id) = Ask(w, how);
        w.Answer(id, Answer(id), Allow);
        var r = run.Finish();
        Assert.Equal(0, r.Exit);
        Assert.Equal(Allow + "\n", r.Out.Replace("\r\n", "\n"));
        Assert.Equal("", r.Err);
        Assert.Empty(w.LeftOver());
    }

    private static void DenyWithAMessageIsPrinted(Launcher how)
    {
        using var w = new World();
        var deny = "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"deny\",\"message\":\"Declined from Orbweaver.\"}}}";
        var (run, _, id) = Ask(w, how);
        w.Answer(id, Answer(id), deny);
        Assert.Equal(deny + "\n", run.Finish().Out.Replace("\r\n", "\n"));
    }

    private static void RequestFileCarriesThePayloadByteForByte(Launcher how)
    {
        using var w = new World();
        // Pretty-printed with a non-ASCII value: the helper joins the lines and
        // otherwise passes the bytes through without parsing them.
        var pretty = "{\n  \"session_id\": \"s-1\",\n  \"tool_input\": {\"command\": \"echo café\"}\n}";
        var compact = "{  \"session_id\": \"s-1\",  \"tool_input\": {\"command\": \"echo café\"}}";
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (run, req, id) = Ask(w, how, 90, pretty);
        var text = File.ReadAllText(req, new UTF8Encoding(false));
        Assert.DoesNotContain("\n", text.TrimEnd('\n', '\r'));
        var doc = JsonDocument.Parse(text).RootElement;
        Assert.Equal(1, doc.GetProperty("v").GetInt32());
        Assert.Equal(id, doc.GetProperty("id").GetString());
        Assert.Equal(run.Process.Id, doc.GetProperty("pid").GetInt32());
        var at = doc.GetProperty("at").GetInt64();
        Assert.InRange(at, before - 2, before + 30);
        Assert.Equal(at + 90, doc.GetProperty("deadline").GetInt64());
        Assert.Matches("^[0-9a-f]{32}$", id);
        Assert.Contains(compact, text);
        Assert.Equal("s-1", doc.GetProperty("payload").GetProperty("session_id").GetString());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(req));
        w.Answer(id, Answer(id), null);
        run.Finish();
    }

    private static void AVerdictForAnotherRequestIsNotPrinted(Launcher how)
    {
        using var w = new World();
        var (run, _, id) = Ask(w, how);
        var other = new string(id.Reverse().ToArray());
        w.Answer(id, Answer(other), Allow);
        AssertSilent(run.Finish());
        Assert.Empty(w.LeftOver());
    }

    private static void AnswerForTheOtherOfTwoWaitingHelpersLandsOnlyThere(Launcher how)
    {
        using var w = new World();
        var a = Ask(w, how);
        var b = Ask(w, how);
        Assert.NotEqual(a.Id, b.Id);
        w.Answer(b.Id, Answer(b.Id), Allow);
        Assert.Equal(Allow + "\n", b.Run.Finish().Out.Replace("\r\n", "\n"));
        // A is still waiting, and still has its request on disk.
        Assert.False(a.Run.Process.WaitForExit(1500));
        Assert.True(File.Exists(a.Req));
        w.Answer(a.Id, "{\"v\":1,\"id\":\"" + a.Id + "\",\"kind\":\"withdrawn\"}", null);
        AssertSilent(a.Run.Finish());
    }

    private static void AWithdrawalEndsTheHelperWithoutOutput(Launcher how)
    {
        using var w = new World();
        var (run, _, id) = Ask(w, how);
        w.Answer(id, "{\"v\":1,\"id\":\"" + id + "\",\"kind\":\"withdrawn\"}", null);
        AssertSilent(run.Finish());
        Assert.Empty(w.LeftOver());
    }

    private static void MalformedVerdictsAreNotPrinted(Launcher how, string line1Kind, string? line2)
    {
        using var w = new World();
        var (run, _, id) = Ask(w, how);
        w.Answer(id, "{\"v\":1,\"id\":\"" + id + "\",\"kind\":\"" + line1Kind + "\"}", line2);
        AssertSilent(run.Finish());
        Assert.Empty(w.LeftOver());
    }

    private static void AnAnswerThatIsAnAnswerButNotADecisionIsNotPrinted(Launcher how)
    {
        // Each of these is the control's shape with one thing wrong.
        foreach (var bad in new[]
        {
            null,
            "",
            "not json at all",
            "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"ask\"}}}",
            "{\"hookSpecificOutput\":{\"hookEventName\":\"PreToolUse\",\"decision\":{\"behavior\":\"allow\"}}}",
            "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}}",
            "{\"decision\":\"approve\"}",
        })
            MalformedVerdictsAreNotPrinted(how, "answer", bad);
    }

    private static void AnUnknownKindIsNotPrinted(Launcher how) =>
        MalformedVerdictsAreNotPrinted(how, "approved", Allow);

    private static void AnAnswerWhoseEnvelopeIsNotExactlyOursIsNotPrinted(Launcher how)
    {
        using var w = new World();
        var (run, _, id) = Ask(w, how);
        w.Answer(id, "{\"v\":2,\"id\":\"" + id + "\",\"kind\":\"answer\"}", Allow);
        AssertSilent(run.Finish());
    }

    private static void ASymlinkedVerdictIsNotPrinted(Launcher how)
    {
        using var w = new World();
        var (run, _, id) = Ask(w, how);
        var real = Path.Combine(w.Root, "elsewhere.ans");
        File.WriteAllText(real, Answer(id) + "\n" + Allow + "\n");
        File.CreateSymbolicLink(Path.Combine(w.Ask, id + ".ans"), real);
        AssertSilent(run.Finish());
    }

    private static void ASymlinkedAppFileMeansNoApp(Launcher how)
    {
        using var w = new World(app: false);
        var real = Path.Combine(w.Root, "real.app");
        File.WriteAllText(real, $"{{\"v\":1,\"pid\":{Environment.ProcessId},\"beat\":1}}\n");
        File.CreateSymbolicLink(Path.Combine(w.Ask, ".app"), real);
        AssertSilent(w.Start(how, "ask", "30", Payload).Finish());
        Assert.Empty(w.LeftOver());
    }

    private static void ASymlinkedAskDirectoryIsRefused(Launcher how)
    {
        using var w = new World(app: false);
        Directory.Delete(w.Ask, recursive: true);
        var real = Path.Combine(w.Root, "real-ask");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, ".app"), $"{{\"v\":1,\"pid\":{Environment.ProcessId},\"beat\":1}}\n");
        Directory.CreateSymbolicLink(w.Ask, real);
        AssertSilent(w.Start(how, "ask", "30", Payload).Finish());
        Assert.Empty(Directory.GetFiles(real, "*.req.json"));

        var hello = w.Start(how, "hello", null, "{\"session_id\":\"abc\"}").Finish();
        AssertSilent(hello);
        Assert.False(Directory.Exists(Path.Combine(real, "seen")));
    }

    private static void NoAskDirectoryMeansNothingToDo(Launcher how)
    {
        using var w = new World(app: false);
        Directory.Delete(w.Ask, recursive: true);
        AssertSilent(w.Start(how, "ask", "30", Payload).Finish());
        Assert.False(Directory.Exists(w.Ask));
    }

    private static void NoAppFileMeansOrbweaverIsNotRunning(Launcher how)
    {
        using var w = new World(app: false);
        AssertSilent(w.Start(how, "ask", "30", Payload).Finish());
        Assert.Empty(w.LeftOver());
    }

    private static void AnAppFileNamingADeadPidMeansOrbweaverIsNotRunning(Launcher how)
    {
        using var w = new World(app: false);
        var gone = w.SpawnSleeper(how);
        gone.Kill(); gone.WaitForExit();
        w.WriteApp(gone.Id, 1);
        AssertSilent(w.Start(how, "ask", "30", Payload).Finish());
        Assert.Empty(w.LeftOver());
    }

    private static void AnAppFileWithNoPidMeansOrbweaverIsNotRunning(Launcher how)
    {
        using var w = new World(app: false);
        File.WriteAllText(Path.Combine(w.Ask, ".app"), "{\"v\":1,\"beat\":1}\n");
        AssertSilent(w.Start(how, "ask", "30", Payload).Finish());
        Assert.Empty(w.LeftOver());
    }

    private static void TheAppDyingWhileWaitingEndsTheHelper(Launcher how)
    {
        using var w = new World(app: false);
        var app = w.SpawnSleeper(how);
        w.WriteApp(app.Id, 1);
        var (run, req, _) = Ask(w, how);
        app.Kill(); app.WaitForExit();
        AssertSilent(run.Finish(15));
        Assert.False(File.Exists(req));
    }

    private static void AFrozenHeartbeatEndsTheHelper(Launcher how)
    {
        using var w = new World();
        w.Env["ORBWEAVER_ASK_FROZEN_SECONDS"] = "3";
        var (run, req, _) = Ask(w, how);
        // The pid is alive and the file never changes: a reused pid.
        AssertSilent(run.Finish(20));
        Assert.False(File.Exists(req));
    }

    private static void ABeatingHeartbeatKeepsTheHelperWaiting(Launcher how)
    {
        using var w = new World();
        w.Env["ORBWEAVER_ASK_FROZEN_SECONDS"] = "3";
        var (run, _, id) = Ask(w, how);
        // Same setup as the frozen case, plus a beat every half second, for
        // longer than the frozen window.
        for (var beat = 2; beat < 16; beat++)
        {
            w.WriteApp(Environment.ProcessId, beat);
            Thread.Sleep(500);
        }
        Assert.False(run.Process.HasExited, "a beating app must not end the helper");
        w.Answer(id, Answer(id), Allow);
        Assert.Equal(Allow + "\n", run.Finish().Out.Replace("\r\n", "\n"));
    }

    private static void TheDeadlineEndsTheHelperWithoutOutput(Launcher how)
    {
        using var w = new World();
        var (run, req, _) = Ask(w, how, seconds: 2);
        var watch = Stopwatch.StartNew();
        AssertSilent(run.Finish(15));
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 8);
        Assert.False(File.Exists(req));
    }

    private static void AnAnswerArrivingAfterTheFastPollingWindowIsStillPrinted(Launcher how)
    {
        using var w = new World();
        w.Env["ORBWEAVER_ASK_FAST_SECONDS"] = "1";
        var (run, _, id) = Ask(w, how);
        Thread.Sleep(2500);
        w.Answer(id, Answer(id), Allow);
        Assert.Equal(Allow + "\n", run.Finish().Out.Replace("\r\n", "\n"));
    }

    private static void BadTimingSettingsFallBackToTheDefaults(Launcher how)
    {
        using var w = new World();
        w.Env["ORBWEAVER_ASK_CHECK_SECONDS"] = "soon";
        w.Env["ORBWEAVER_ASK_FROZEN_SECONDS"] = "0";
        w.Env["ORBWEAVER_ASK_FAST_SECONDS"] = "99999";
        var (run, _, id) = Ask(w, how);
        w.Answer(id, Answer(id), Allow);
        Assert.Equal(Allow + "\n", run.Finish().Out.Replace("\r\n", "\n"));
    }

    private static void ArgumentsThatAreNotASaneDeadlineAreRefused(Launcher how)
    {
        foreach (var bad in new string?[] { null, "", "abc", "0", "-5", "1.5", "172801", "9999999" })
        {
            using var w = new World();
            AssertSilent(w.Start(how, "ask", bad, Payload).Finish());
            Assert.Empty(w.LeftOver());
        }

        // Control: the same call with a sane deadline gets as far as a request.
        using var ok = new World();
        var (run, _, id) = Ask(ok, how, seconds: 172800);
        ok.Answer(id, Answer(id), null);
        run.Finish();
    }

    private static void APayloadThatIsNotAJsonObjectIsRefused(Launcher how)
    {
        foreach (var bad in new[] { "", "hello", "[1,2]", "{unterminated" })
        {
            using var w = new World();
            AssertSilent(w.Start(how, "ask", "30", bad).Finish());
            Assert.Empty(w.LeftOver());
        }
    }

    private static void AnUnknownModeDoesNothing(Launcher how)
    {
        foreach (var mode in new[] { "", "ASK", "answer" })
        {
            using var w = new World();
            AssertSilent(w.Start(how, mode, "30", Payload).Finish());
            Assert.Empty(w.LeftOver());
            Assert.False(Directory.Exists(Path.Combine(w.Ask, "seen")));
        }
    }

    private static void HelloRecordsTheSessionWithoutNeedingTheApp(Launcher how)
    {
        using var w = new World(app: false);
        var r = w.Start(how, "hello", null,
            "{\"session_id\":\"4a9c4185-5f5d-4718-bdac-fdefe3f177cc\",\"hook_event_name\":\"SessionStart\"}").Finish();
        AssertSilent(r);
        Assert.True(File.Exists(Path.Combine(w.Ask, "seen", "4a9c4185-5f5d-4718-bdac-fdefe3f177cc")));
        Assert.Equal(0, new FileInfo(Path.Combine(w.Ask, "seen", "4a9c4185-5f5d-4718-bdac-fdefe3f177cc")).Length);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.Combine(w.Ask, "seen")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(w.Ask));
        }
    }

    private static void HelloCreatesTheFoldersWhenNoneExist(Launcher how)
    {
        using var w = new World(app: false);
        Directory.Delete(w.Status, recursive: true);
        AssertSilent(w.Start(how, "hello", null, "{\"session_id\":\"fresh\"}").Finish());
        Assert.True(File.Exists(Path.Combine(w.Ask, "seen", "fresh")));
    }

    private static void HelloRefusesAnythingThatIsNotAPlainSessionId(Launcher how)
    {
        // Controls first in each pair: "ok-1_2" is recorded, the rest are not.
        using var w = new World(app: false);
        foreach (var payload in new[]
        {
            "{\"session_id\":\"ok-1_2\"}",
            "{\"session_id\":\"../escape\"}",
            "{\"session_id\":\"a b\"}",
            "{\"session_id\":\"\"}",
            "{\"session_id\":\"" + new string('x', 129) + "\"}",
            "{\"nothing\":true}",
            "{\"prompt\":\"\\\"session_id\\\":\\\"sneaky\\\"\"}",
            "",
        })
            AssertSilent(w.Start(how, "hello", null, payload).Finish());

        var seen = Directory.GetFiles(Path.Combine(w.Ask, "seen")).Select(Path.GetFileName).ToArray();
        Assert.Equal(new[] { "ok-1_2" }, seen);
        Assert.False(File.Exists(Path.Combine(w.Root, "escape")));
    }

    // ---- shell: facts -------------------------------------------------------

    [UnixFact] public void Sh_Answer_IsPrintedAndEverythingIsCleanedUp() => AnswerIsPrintedAndEverythingIsCleanedUp(Sh());
    [UnixFact] public void Sh_Deny_WithAMessageIsPrinted() => DenyWithAMessageIsPrinted(Sh());
    [UnixFact] public void Sh_RequestFile_CarriesThePayloadByteForByte() => RequestFileCarriesThePayloadByteForByte(Sh());
    [UnixFact] public void Sh_AVerdictForAnotherRequest_IsNotPrinted() => AVerdictForAnotherRequestIsNotPrinted(Sh());
    [UnixFact] public void Sh_AnswerForOneOfTwoWaitingHelpers_LandsOnlyThere() => AnswerForTheOtherOfTwoWaitingHelpersLandsOnlyThere(Sh());
    [UnixFact] public void Sh_AWithdrawal_EndsTheHelperWithoutOutput() => AWithdrawalEndsTheHelperWithoutOutput(Sh());
    [UnixFact] public void Sh_AnAnswerThatIsNotADecision_IsNotPrinted() => AnAnswerThatIsAnAnswerButNotADecisionIsNotPrinted(Sh());
    [UnixFact] public void Sh_AnUnknownKind_IsNotPrinted() => AnUnknownKindIsNotPrinted(Sh());
    [UnixFact] public void Sh_AnEnvelopeThatIsNotExactlyOurs_IsNotPrinted() => AnAnswerWhoseEnvelopeIsNotExactlyOursIsNotPrinted(Sh());
    [UnixFact] public void Sh_ASymlinkedVerdict_IsNotPrinted() => ASymlinkedVerdictIsNotPrinted(Sh());
    [UnixFact] public void Sh_ASymlinkedAppFile_MeansNoApp() => ASymlinkedAppFileMeansNoApp(Sh());
    [UnixFact] public void Sh_ASymlinkedAskDirectory_IsRefused() => ASymlinkedAskDirectoryIsRefused(Sh());
    [UnixFact] public void Sh_NoAskDirectory_MeansNothingToDo() => NoAskDirectoryMeansNothingToDo(Sh());
    [UnixFact] public void Sh_NoAppFile_MeansOrbweaverIsNotRunning() => NoAppFileMeansOrbweaverIsNotRunning(Sh());
    [UnixFact] public void Sh_ADeadAppPid_MeansOrbweaverIsNotRunning() => AnAppFileNamingADeadPidMeansOrbweaverIsNotRunning(Sh());
    [UnixFact] public void Sh_AnAppFileWithNoPid_MeansOrbweaverIsNotRunning() => AnAppFileWithNoPidMeansOrbweaverIsNotRunning(Sh());
    [UnixFact] public void Sh_TheAppDyingWhileWaiting_EndsTheHelper() => TheAppDyingWhileWaitingEndsTheHelper(Sh());
    [UnixFact] public void Sh_AFrozenHeartbeat_EndsTheHelper() => AFrozenHeartbeatEndsTheHelper(Sh());
    [UnixFact] public void Sh_ABeatingHeartbeat_KeepsTheHelperWaiting() => ABeatingHeartbeatKeepsTheHelperWaiting(Sh());
    [UnixFact] public void Sh_TheDeadline_EndsTheHelperWithoutOutput() => TheDeadlineEndsTheHelperWithoutOutput(Sh());
    [UnixFact] public void Sh_AnAnswerAfterTheFastPollingWindow_IsStillPrinted() => AnAnswerArrivingAfterTheFastPollingWindowIsStillPrinted(Sh());
    [UnixFact] public void Sh_BadTimingSettings_FallBackToTheDefaults() => BadTimingSettingsFallBackToTheDefaults(Sh());
    [UnixFact] public void Sh_ArgumentsThatAreNotASaneDeadline_AreRefused() => ArgumentsThatAreNotASaneDeadlineAreRefused(Sh());
    [UnixFact] public void Sh_APayloadThatIsNotAJsonObject_IsRefused() => APayloadThatIsNotAJsonObjectIsRefused(Sh());
    [UnixFact] public void Sh_AnUnknownMode_DoesNothing() => AnUnknownModeDoesNothing(Sh());
    [UnixFact] public void Sh_Hello_RecordsTheSessionWithoutNeedingTheApp() => HelloRecordsTheSessionWithoutNeedingTheApp(Sh());
    [UnixFact] public void Sh_Hello_CreatesTheFoldersWhenNoneExist() => HelloCreatesTheFoldersWhenNoneExist(Sh());
    [UnixFact] public void Sh_Hello_RefusesAnythingThatIsNotAPlainSessionId() => HelloRefusesAnythingThatIsNotAPlainSessionId(Sh());

    // The two the PowerShell twin cannot have (see the header).

    [UnixFact]
    public void Sh_AnOversizedPayload_IsRefused()
    {
        using var w = new World();
        var big = "{\"x\":\"" + new string('a', 900_001) + "\"}";
        AssertSilent(w.Start(Sh(), "ask", "30", big).Finish());
        Assert.Empty(w.LeftOver());
    }

    [UnixFact]
    public void Sh_ASignal_CleansUpAndPrintsNothing()
    {
        using var w = new World();
        var (run, req, _) = Ask(w, Sh());
        using var kill = Process.Start("kill", new[] { "-TERM", run.Process.Id.ToString() })!;
        kill.WaitForExit();
        AssertSilent(run.Finish(10));
        Assert.False(File.Exists(req));
    }

    [UnixFact]
    public void Sh_ClaudeCodeGoingAway_EndsTheHelper()
    {
        using var w = new World();
        // The helper's parent is a bash that waits on it; killing that parent
        // leaves the helper with nobody to answer to.
        var psi = new ProcessStartInfo("bash");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("bash \"$0\" ask 60 <<'EOF' & wait\n" + Payload + "\nEOF");
        psi.ArgumentList.Add(Path.Combine(RepoRoot, "OrbweaverAsk.sh"));
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.Environment["ORBWEAVER_STATUS_ROOT"] = w.Root;
        psi.Environment["ORBWEAVER_ASK_CHECK_SECONDS"] = "1";
        using var parent = Process.Start(psi)!;
        var until = DateTime.UtcNow.AddSeconds(20);
        string? req = null;
        while (DateTime.UtcNow < until && (req = Directory.GetFiles(w.Ask, "*.req.json").FirstOrDefault()) is null)
            Thread.Sleep(50);
        Assert.NotNull(req);
        var helperPid = JsonDocument.Parse(File.ReadAllText(req!)).RootElement.GetProperty("pid").GetInt32();

        // Control: while the parent lives the helper stays.
        Thread.Sleep(2500);
        Assert.True(File.Exists(req));

        parent.Kill();
        parent.WaitForExit();
        var gone = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < gone && File.Exists(req)) Thread.Sleep(100);
        Assert.False(File.Exists(req), "the helper outlived its parent");
        _ = helperPid;
    }

    // ---- PowerShell: facts --------------------------------------------------

    private const string W51 = "powershell";

    [WindowsPowerShellFact] public void Ps51_Answer_IsPrintedAndEverythingIsCleanedUp() => AnswerIsPrintedAndEverythingIsCleanedUp(Ps(W51));
    [PwshFact] public void Pwsh_Answer_IsPrintedAndEverythingIsCleanedUp() => AnswerIsPrintedAndEverythingIsCleanedUp(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_Deny_WithAMessageIsPrinted() => DenyWithAMessageIsPrinted(Ps(W51));
    [PwshFact] public void Pwsh_Deny_WithAMessageIsPrinted() => DenyWithAMessageIsPrinted(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_RequestFile_CarriesThePayloadByteForByte() => RequestFileCarriesThePayloadByteForByte(Ps(W51));
    [PwshFact] public void Pwsh_RequestFile_CarriesThePayloadByteForByte() => RequestFileCarriesThePayloadByteForByte(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AVerdictForAnotherRequest_IsNotPrinted() => AVerdictForAnotherRequestIsNotPrinted(Ps(W51));
    [PwshFact] public void Pwsh_AVerdictForAnotherRequest_IsNotPrinted() => AVerdictForAnotherRequestIsNotPrinted(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AnswerForOneOfTwoWaitingHelpers_LandsOnlyThere() => AnswerForTheOtherOfTwoWaitingHelpersLandsOnlyThere(Ps(W51));
    [PwshFact] public void Pwsh_AnswerForOneOfTwoWaitingHelpers_LandsOnlyThere() => AnswerForTheOtherOfTwoWaitingHelpersLandsOnlyThere(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AWithdrawal_EndsTheHelperWithoutOutput() => AWithdrawalEndsTheHelperWithoutOutput(Ps(W51));
    [PwshFact] public void Pwsh_AWithdrawal_EndsTheHelperWithoutOutput() => AWithdrawalEndsTheHelperWithoutOutput(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AnAnswerThatIsNotADecision_IsNotPrinted() => AnAnswerThatIsAnAnswerButNotADecisionIsNotPrinted(Ps(W51));
    [PwshFact] public void Pwsh_AnAnswerThatIsNotADecision_IsNotPrinted() => AnAnswerThatIsAnAnswerButNotADecisionIsNotPrinted(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AnUnknownKind_IsNotPrinted() => AnUnknownKindIsNotPrinted(Ps(W51));
    [PwshFact] public void Pwsh_AnUnknownKind_IsNotPrinted() => AnUnknownKindIsNotPrinted(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AnEnvelopeThatIsNotExactlyOurs_IsNotPrinted() => AnAnswerWhoseEnvelopeIsNotExactlyOursIsNotPrinted(Ps(W51));
    [PwshFact] public void Pwsh_AnEnvelopeThatIsNotExactlyOurs_IsNotPrinted() => AnAnswerWhoseEnvelopeIsNotExactlyOursIsNotPrinted(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_NoAskDirectory_MeansNothingToDo() => NoAskDirectoryMeansNothingToDo(Ps(W51));
    [PwshFact] public void Pwsh_NoAskDirectory_MeansNothingToDo() => NoAskDirectoryMeansNothingToDo(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_NoAppFile_MeansOrbweaverIsNotRunning() => NoAppFileMeansOrbweaverIsNotRunning(Ps(W51));
    [PwshFact] public void Pwsh_NoAppFile_MeansOrbweaverIsNotRunning() => NoAppFileMeansOrbweaverIsNotRunning(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_ADeadAppPid_MeansOrbweaverIsNotRunning() => AnAppFileNamingADeadPidMeansOrbweaverIsNotRunning(Ps(W51));
    [PwshFact] public void Pwsh_ADeadAppPid_MeansOrbweaverIsNotRunning() => AnAppFileNamingADeadPidMeansOrbweaverIsNotRunning(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AnAppFileWithNoPid_MeansOrbweaverIsNotRunning() => AnAppFileWithNoPidMeansOrbweaverIsNotRunning(Ps(W51));
    [PwshFact] public void Pwsh_AnAppFileWithNoPid_MeansOrbweaverIsNotRunning() => AnAppFileWithNoPidMeansOrbweaverIsNotRunning(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_TheAppDyingWhileWaiting_EndsTheHelper() => TheAppDyingWhileWaitingEndsTheHelper(Ps(W51));
    [PwshFact] public void Pwsh_TheAppDyingWhileWaiting_EndsTheHelper() => TheAppDyingWhileWaitingEndsTheHelper(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AFrozenHeartbeat_EndsTheHelper() => AFrozenHeartbeatEndsTheHelper(Ps(W51));
    [PwshFact] public void Pwsh_AFrozenHeartbeat_EndsTheHelper() => AFrozenHeartbeatEndsTheHelper(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_ABeatingHeartbeat_KeepsTheHelperWaiting() => ABeatingHeartbeatKeepsTheHelperWaiting(Ps(W51));
    [PwshFact] public void Pwsh_ABeatingHeartbeat_KeepsTheHelperWaiting() => ABeatingHeartbeatKeepsTheHelperWaiting(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_TheDeadline_EndsTheHelperWithoutOutput() => TheDeadlineEndsTheHelperWithoutOutput(Ps(W51));
    [PwshFact] public void Pwsh_TheDeadline_EndsTheHelperWithoutOutput() => TheDeadlineEndsTheHelperWithoutOutput(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AnAnswerAfterTheFastPollingWindow_IsStillPrinted() => AnAnswerArrivingAfterTheFastPollingWindowIsStillPrinted(Ps(W51));
    [PwshFact] public void Pwsh_AnAnswerAfterTheFastPollingWindow_IsStillPrinted() => AnAnswerArrivingAfterTheFastPollingWindowIsStillPrinted(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_BadTimingSettings_FallBackToTheDefaults() => BadTimingSettingsFallBackToTheDefaults(Ps(W51));
    [PwshFact] public void Pwsh_BadTimingSettings_FallBackToTheDefaults() => BadTimingSettingsFallBackToTheDefaults(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_ArgumentsThatAreNotASaneDeadline_AreRefused() => ArgumentsThatAreNotASaneDeadlineAreRefused(Ps(W51));
    [PwshFact] public void Pwsh_ArgumentsThatAreNotASaneDeadline_AreRefused() => ArgumentsThatAreNotASaneDeadlineAreRefused(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_APayloadThatIsNotAJsonObject_IsRefused() => APayloadThatIsNotAJsonObjectIsRefused(Ps(W51));
    [PwshFact] public void Pwsh_APayloadThatIsNotAJsonObject_IsRefused() => APayloadThatIsNotAJsonObjectIsRefused(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_AnUnknownMode_DoesNothing() => AnUnknownModeDoesNothing(Ps(W51));
    [PwshFact] public void Pwsh_AnUnknownMode_DoesNothing() => AnUnknownModeDoesNothing(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_Hello_RecordsTheSessionWithoutNeedingTheApp() => HelloRecordsTheSessionWithoutNeedingTheApp(Ps(W51));
    [PwshFact] public void Pwsh_Hello_RecordsTheSessionWithoutNeedingTheApp() => HelloRecordsTheSessionWithoutNeedingTheApp(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_Hello_CreatesTheFoldersWhenNoneExist() => HelloCreatesTheFoldersWhenNoneExist(Ps(W51));
    [PwshFact] public void Pwsh_Hello_CreatesTheFoldersWhenNoneExist() => HelloCreatesTheFoldersWhenNoneExist(Ps("pwsh"));
    [WindowsPowerShellFact] public void Ps51_Hello_RefusesAnythingThatIsNotAPlainSessionId() => HelloRefusesAnythingThatIsNotAPlainSessionId(Ps(W51));
    [PwshFact] public void Pwsh_Hello_RefusesAnythingThatIsNotAPlainSessionId() => HelloRefusesAnythingThatIsNotAPlainSessionId(Ps("pwsh"));

    // Reparse points need a machine that will make them; skip where it will not.
    [AskPs51SymlinkFact] public void Ps51_ASymlinkedVerdict_IsNotPrinted() => ASymlinkedVerdictIsNotPrinted(Ps(W51));
    [AskPwshSymlinkFact] public void Pwsh_ASymlinkedVerdict_IsNotPrinted() => ASymlinkedVerdictIsNotPrinted(Ps("pwsh"));
    [AskPs51SymlinkFact] public void Ps51_ASymlinkedAppFile_MeansNoApp() => ASymlinkedAppFileMeansNoApp(Ps(W51));
    [AskPwshSymlinkFact] public void Pwsh_ASymlinkedAppFile_MeansNoApp() => ASymlinkedAppFileMeansNoApp(Ps("pwsh"));
    [AskPs51SymlinkFact] public void Ps51_ASymlinkedAskDirectory_IsRefused() => ASymlinkedAskDirectoryIsRefused(Ps(W51));
    [AskPwshSymlinkFact] public void Pwsh_ASymlinkedAskDirectory_IsRefused() => ASymlinkedAskDirectoryIsRefused(Ps("pwsh"));
}

// Windows PowerShell 5.1 or pwsh, on a machine that will make symbolic links.
public sealed class AskPs51SymlinkFactAttribute : FactAttribute
{
    public AskPs51SymlinkFactAttribute() { Skip = Shells.SkipWindowsPowerShell() ?? new SymlinkFactAttribute().Skip; }
}

public sealed class AskPwshSymlinkFactAttribute : FactAttribute
{
    public AskPwshSymlinkFactAttribute() { Skip = Shells.SkipPwsh() ?? new SymlinkFactAttribute().Skip; }
}
