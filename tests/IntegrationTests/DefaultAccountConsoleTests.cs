using System.ComponentModel;
using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

// CB-525: a default-account launch on Windows builds ConsoleStartInfo, which TerminalLauncher.StartConsole
// scrubs and then starts. Since CB-413 it threw at that start, every time, because the builder shell-executed
// and .NET refuses a shell-execute start whose Environment was read. Here the start info is run for real
// through cmd (the same way NamedAccountConsoleTests does, minus conhost's window, which a CI runner must not
// open), after the very Scrubbed call the launcher makes. The control reproduces the throw .NET raised.
//
// Windows only: every case returns early where there is no cmd.exe.
public class DefaultAccountConsoleTests
{
    private static string PowerShell =>
        Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    private static readonly string[] Report = ["-NoProfile", "-Command", "'cb525:' + $env:CLAUDE_CODE_SESSION_ID"];

    [Fact]
    public void The_default_account_console_is_scrubbed_and_starts()
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = NewChatCommand.ConsoleStartInfo(PowerShell, Path.GetTempPath(), Report);
        // An identity this process might have inherited: the scrub must drop it from the child.
        start.Environment["CLAUDE_CODE_SESSION_ID"] = "poison";

        AgentEnvironment.Scrubbed(start);

        Assert.Equal("conhost.exe", start.FileName);
        var cmd = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            WorkingDirectory = start.WorkingDirectory,
        };
        var args = start.ArgumentList.ToList();
        Assert.Equal(new[] { "cmd.exe", "/k" }, args.Take(2));
        cmd.ArgumentList.Add("/c");
        foreach (var a in args.Skip(2)) cmd.ArgumentList.Add(a);
        foreach (var (k, v) in start.Environment) cmd.Environment[k] = v;

        using var p = Process.Start(cmd)!;
        var output = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(30_000));
        Assert.Equal(0, p.ExitCode);
        Assert.Equal("cb525:", output.Trim());
    }

    // The negative control: what the old builder handed the launcher. With the guard bypassed (Environment
    // read directly, as Scrubbed used to), .NET refuses the start, so the test above could not have passed
    // on the old builder and this one proves it can see the bug.
    [Fact]
    public void Control_a_shell_execute_start_with_its_environment_read_throws_in_dotnet()
    {
        // Windows only: on a Mac the same start is not refused, it is handed to `open`.
        if (!OperatingSystem.IsWindows()) return;
        var old = new ProcessStartInfo("cmd.exe") { UseShellExecute = true };
        AgentEnvironment.Scrub(old.Environment);
        var e = Assert.Throws<InvalidOperationException>(() => Process.Start(old));
        Assert.Contains("UseShellExecute", e.Message);
    }

    // A start the OS refuses: the reason reaches the note as the exception's type and message, and
    // StartConsole returns null for the runner to turn into launch_failed.
    [Fact]
    public void A_start_the_os_refuses_hands_its_reason_to_the_note()
    {
        if (!OperatingSystem.IsWindows()) return;
        var missing = Path.Combine(Path.GetTempPath(), "cb525-no-such-folder-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = missing };
        var notes = new List<string>();

        Assert.Null(TerminalLauncher.StartConsole(start, notes.Add));

        var note = Assert.Single(notes);
        // .NET's own message for this names the folder (measured on the Windows PC, CB-525); the note must not.
        Assert.StartsWith(nameof(Win32Exception) + ": ", note);
        Assert.DoesNotContain(missing, note, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cb525-no-such-folder", note);
    }
}
