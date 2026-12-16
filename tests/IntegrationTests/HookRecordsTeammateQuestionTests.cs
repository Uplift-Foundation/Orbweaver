using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-562: OrbweaverHook.sh records an AskUserQuestion PreToolUse payload for the app to match to
// the lead's waiting form, and still prints nothing and exits 0. The payloads here are shaped like
// the ones measured on Claude Code 2.1.348 (tool_input, tool_use_id, transcript_path); the real
// teammate capture is the fixture test in TeammateQuestionCaptureTests.
public class HookRecordsTeammateQuestionTests
{
    private static readonly string HookScript = Path.Combine(FindRepoRoot(), "OrbweaverHook.sh");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OrbweaverHook.sh"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("could not find the repo root");
    }

    private const string Question =
        "\"tool_input\":{\"questions\":[{\"question\":\"Which venue?\",\"header\":\"Venue\",\"multiSelect\":false,\"options\":[{\"label\":\"Lakeside\"},{\"label\":\"Downtown\"}]}]}";

    private static string Payload(string tool, string id, string session = "mate-1") =>
        $"{{\"session_id\":\"{session}\",\"transcript_path\":\"/t/{session}.jsonl\",\"cwd\":\"/tmp\",\"hook_event_name\":\"PreToolUse\",\"tool_name\":\"{tool}\",{Question},\"tool_use_id\":\"{id}\"}}";

    private static (string Root, string Out, int Exit) Run(string payload, params string[] args)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return ("", "", 0);
        var root = Directory.CreateTempSubdirectory("cb562-").FullName;
        var psi = new ProcessStartInfo { FileName = "bash", RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(HookScript);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["ORBWEAVER_STATUS_ROOT"] = root;
        psi.Environment["TMPDIR"] = root;
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(payload);
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(30_000));
        return (root, stdout, p.ExitCode);
    }

    private static string NoteDir(string root) => Path.Combine(root, "orbweaver", "ask", "teammate");

    [Fact]
    public void An_AskUserQuestion_PreToolUse_is_recorded_whole_and_the_hook_stays_silent()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var (root, output, exit) = Run(Payload("AskUserQuestion", "toolu_01abc"), "claude", "generating");
        try
        {
            Assert.Equal(0, exit);
            Assert.Equal("", output);
            var note = Path.Combine(NoteDir(root), "toolu_01abc.note.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(note));
            Assert.Equal(1, doc.RootElement.GetProperty("v").GetInt32());
            Assert.True(doc.RootElement.GetProperty("at").GetInt64() > 0);
            var payload = doc.RootElement.GetProperty("payload");
            Assert.Equal("mate-1", payload.GetProperty("session_id").GetString());
            Assert.Equal("Which venue?", payload.GetProperty("tool_input").GetProperty("questions")[0].GetProperty("question").GetString());
            // The same note is one the app reads, and no temp file is left beside it.
            Assert.NotNull(TeammateQuestions.Parse(File.ReadAllText(note), "toolu_01abc"));
            Assert.Equal([note], Directory.GetFiles(NoteDir(root)));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(note));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(NoteDir(root)));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    // The negative controls: the same hook for any other tool, another state, or an id that is not
    // a plain one records nothing (the id becomes a file name).
    [Theory]
    [InlineData("Bash", "toolu_02", "generating")]
    [InlineData("AskUserQuestion", "toolu_03", "idle")]
    [InlineData("AskUserQuestion", "../../escape", "generating")]
    [InlineData("AskUserQuestion", "", "generating")]
    public void Nothing_else_is_recorded(string tool, string id, string state)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var (root, output, exit) = Run(Payload(tool, id), "claude", state);
        try
        {
            Assert.Equal(0, exit);
            Assert.Equal("", output);
            Assert.False(Directory.Exists(NoteDir(root)) && Directory.GetFileSystemEntries(NoteDir(root)).Length > 0);
        }
        finally { Directory.Delete(root, true); }
    }
}
