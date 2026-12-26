using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-597: the app-start enabled check, through its seams. No test starts a
// real process: the runner is always a fake.
public class DesktopLookEnabledHealTests
{
    private static readonly DesktopLookEnabledHeal.Command Mac =
        new("/bin/bash", ["/Applications/Orbweaver.app/Contents/Resources/install-desktop-look.sh", "--check-enabled"],
            "/Applications/Orbweaver.app/Contents/Resources/install-desktop-look.sh");

    [Fact]
    public void OnMacItRunsTheBundledScriptsEnabledCheckWithBash()
    {
        var command = DesktopLookEnabledHeal.CommandFor(onMac: true, onWindows: false,
            "/Applications/Orbweaver.app/Contents/MacOS/Orbweaver", "unused")!;

        // Separators normalised, as KeepAliveRepairRuleTests does: on the
        // Windows leg Path arithmetic writes backslashes into the same path.
        Assert.Equal("/bin/bash", command.File);
        Assert.Equal(new[] { Mac.Script, "--check-enabled" }, command.Arguments.Select(a => a.Replace('\\', '/')));
        Assert.Equal(Mac.Script, command.Script.Replace('\\', '/'));
    }

    [Fact]
    public void OnMacOutsideABundleThereIsNothingToRun() =>
        Assert.Null(DesktopLookEnabledHeal.CommandFor(onMac: true, onWindows: false, "/src/bin/Debug/Orbweaver", "unused"));

    [Fact]
    public void OnWindowsItRunsTheToolsScriptsEnabledCheckWithWindowsPowerShell()
    {
        var exe = Path.Combine("C:", "Program Files", "Orbweaver", "Orbweaver.exe");
        var system = Path.Combine("C:", "Windows", "System32");

        var command = DesktopLookEnabledHeal.CommandFor(onMac: false, onWindows: true, exe, system)!;

        var script = Path.Combine("C:", "Program Files", "Orbweaver", "tools", "install-desktop-look.ps1");
        Assert.Equal(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"), command.File);
        Assert.Equal(new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-CheckEnabled" }, command.Arguments);
        Assert.Equal(script, command.Script);
    }

    [Theory]
    [InlineData(false, false, "/x/Orbweaver")]
    [InlineData(false, true, null)]
    [InlineData(false, true, "")]
    public void ElsewhereOrWithNoProcessPathThereIsNothingToRun(bool onMac, bool onWindows, string? processPath) =>
        Assert.Null(DesktopLookEnabledHeal.CommandFor(onMac, onWindows, processPath, "C:/Windows/System32"));

    private sealed class Harness
    {
        public readonly List<string> Log = new();
        public readonly List<DesktopLookEnabledHeal.Command> Ran = new();
        public int Scheduled;

        public void Start(bool skip = false, DesktopLookEnabledHeal.Command? command = null, bool exists = true,
            Func<DesktopLookEnabledHeal.Command, (int, string)>? exec = null, Action<Action>? background = null,
            Action<string>? log = null) =>
            DesktopLookEnabledHeal.Start(skip, () => command, _ => exists,
                exec ?? (c => { Ran.Add(c); return (0, ""); }),
                background ?? (work => { Scheduled++; work(); }),
                log ?? Log.Add);
    }

    [Fact]
    public void ItRunsOnTheBackgroundRunnerAndLogsTheCountOfDirectoriesEnabled()
    {
        var h = new Harness();
        h.Start(command: Mac, exec: c =>
        {
            h.Ran.Add(c);
            return (0, "=== Desktop look mod: ~/.claude had the mod installed but not enabled; enabled it\n"
                       + "=== Desktop look mod: ~/.claude-work had the mod installed but not enabled; enabled it\n");
        });

        Assert.Equal(1, h.Scheduled);
        Assert.Equal(new[] { Mac }, h.Ran);
        Assert.Equal(new[] { "desktop look enabled check ran: 2 directories enabled" }, h.Log);
    }

    [Theory]
    [InlineData(0, "", "desktop look enabled check ran: 0 directories enabled")]
    [InlineData(0, "x had the mod installed but not enabled; enabled it", "desktop look enabled check ran: 1 directory enabled")]
    [InlineData(-1, "", "desktop look enabled check ran: 0 directories enabled (script exited -1)")]
    public void TheSummaryIsACountAndTheExitCodeOnlyWhenItFailed(int exit, string output, string expected) =>
        Assert.Equal(expected, DesktopLookEnabledHeal.Summary(exit, output));

    [Fact]
    public void TheLogLineCarriesNoPath()
    {
        var h = new Harness();
        h.Start(command: Mac, exec: _ => (0, "=== Desktop look mod: ~/.claude-secret had the mod installed but not enabled; enabled it"));

        Assert.DoesNotContain("claude-secret", Assert.Single(h.Log));
    }

    [Fact]
    public void WhenTheSeamSaysSkipNothingIsScheduledRunOrLogged()
    {
        var h = new Harness();
        h.Start(skip: true, command: Mac);

        Assert.Equal(0, h.Scheduled);
        Assert.Empty(h.Ran);
        Assert.Empty(h.Log);
    }

    [Fact]
    public void WithNoCommandNothingRunsOrIsLogged()
    {
        var h = new Harness();
        h.Start(command: null);

        Assert.Empty(h.Ran);
        Assert.Empty(h.Log);
    }

    [Fact]
    public void AMissingScriptIsLoggedAndNotRun()
    {
        var h = new Harness();
        h.Start(command: Mac, exists: false);

        Assert.Empty(h.Ran);
        Assert.Equal(new[] { "desktop look enabled check skipped: the installer script is not beside the app" }, h.Log);
    }

    [Fact]
    public void AThrowingRunnerDoesNotReachTheCaller()
    {
        var h = new Harness();
        var error = Record.Exception(() => h.Start(command: Mac, exec: _ => throw new InvalidOperationException("boom")));

        Assert.Null(error);
        Assert.Equal(new[] { "desktop look enabled check stopped: InvalidOperationException: boom" }, h.Log);
    }

    [Fact]
    public void ABackgroundThatCannotScheduleDoesNotReachTheCaller()
    {
        var h = new Harness();
        var error = Record.Exception(() => h.Start(command: Mac, background: _ => throw new InvalidOperationException("no pool")));

        Assert.Null(error);
        Assert.Equal(new[] { "desktop look enabled check not started: InvalidOperationException: no pool" }, h.Log);
    }

    // The whole run is bounded, and loosely enough for a few directories'
    // claude calls, each of which the script bounds at 30 s.
    [Fact]
    public void TheRunIsBoundedAboveSeveralClaudeCalls() =>
        Assert.InRange(DesktopLookEnabledHeal.RunTimeout, TimeSpan.FromSeconds(90), TimeSpan.FromMinutes(5));

    [Fact]
    public void ALogThatThrowsDoesNotReachTheCaller()
    {
        var h = new Harness();
        Assert.Null(Record.Exception(() => h.Start(command: Mac, log: _ => throw new IOException("disk"))));
        Assert.Null(Record.Exception(() => h.Start(command: Mac, background: _ => throw new InvalidOperationException(), log: _ => throw new IOException("disk"))));
    }
}
