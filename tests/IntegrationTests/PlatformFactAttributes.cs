using Xunit;

namespace Orbweaver.Tests;

// OrbweaverHook.sh and OrbweaverHook.ps1 are twins of each other, one per
// platform, and only one of the two interpreters exists on any given CI
// runner or dev machine. These skip rather than fail to compile/run on the
// wrong OS, so a `dotnet test` run reports "skipped" for the twin that
// couldn't have run here instead of silently never exercising it.
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            Skip = "bash hook only runs on macOS/Linux";
    }
}

// The [Theory] twin of UnixFact, for a POSIX-shell seam run once per case
// (NewChatExecLineShellTests, one row per CLI).
public sealed class UnixTheoryAttribute : TheoryAttribute
{
    public UnixTheoryAttribute()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            Skip = "POSIX shells only run on macOS/Linux";
    }
}

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "ps1 hook only runs on Windows";
    }
}

// The bash hook, plus a python3 to build the process tree it is judged against.
//
// HookPidWalkShTests stages a parent process with a chosen argv[0] and no
// controlling terminal, and neither of those is available from bash on macOS —
// there is no setsid(1), and `exec -a` cannot detach a terminal. python3's
// os.setsid()/os.execv() do both in two lines; that file's header explains why
// each is load-bearing rather than convenient.
//
// Present on both CI runners this suite runs on. Skipped rather than failed if
// it ever isn't, so a missing interpreter reads as "not exercised here" instead
// of as a broken hook.
public sealed class PythonUnixFactAttribute : FactAttribute
{
    public PythonUnixFactAttribute()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Skip = "bash hook only runs on macOS/Linux";
            return;
        }

        if (Python3Path() is null)
            Skip = "needs python3 to stage a tty-less parent with a chosen argv[0]";
    }

    // Resolved by hand rather than left to the shell: this suite invokes
    // interpreters directly (UseShellExecute = false), so a bare "python3"
    // would depend on the launching environment's PATH being inherited, which
    // is exactly the assumption BackgroundJobs.Read had to stop making.
    public static string? Python3Path()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, "python3");
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}

// Opt-in, and it has to stay that way: a test wearing this starts a **real
// Claude Code session** on the machine's own logged-in account and talks to
// whatever other sessions that account can see. Left to run by default it would
// spend the user's quota on every `dotnet test`, and spend a CI runner's on
// every push — which is why the env var is required rather than merely
// respected. Run it deliberately:
//
//   ORBWEAVER_LIVE_BRIDGE_TESTS=1 dotnet test tests/IntegrationTests/Orbweaver.IntegrationTests.csproj
//
// The rest of the suite drives hook scripts, which are free and local; this is
// the first thing here with a bill attached, so it does not get to be quiet
// about it.
public sealed class LiveBridgeFactAttribute : FactAttribute
{
    public LiveBridgeFactAttribute()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Skip = "the Remote Control bridge is tmux-based, so macOS/Linux only";
            return;
        }

        // Through BrandEnv, so a shell that still exports the pre-rename
        // spelling opts in too.
        if (BrandEnv.Get(BrandEnv.LiveBridgeTests) != "1")
        {
            Skip = $"opt-in: starts a real Claude Code session and spends quota (set {BrandEnv.Name(BrandEnv.LiveBridgeTests)}=1)";
        }
    }
}

// open(1) is macOS's, and so is every claim made about it. UnixFact would let
// this run on Linux, where /usr/bin/open is either absent or a completely
// different program — a green run there would mean nothing, and a red one would
// be reporting on the wrong binary.
public sealed class MacOpenFactAttribute : FactAttribute
{
    public MacOpenFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "drives /usr/bin/open, which is macOS's";
            return;
        }

        if (!File.Exists("/usr/bin/open"))
        {
            Skip = "no /usr/bin/open on this machine";
            return;
        }

        Skip = LaunchSkipReason(Environment.GetEnvironmentVariable("CI"),
            BrandEnv.Get(BrandEnv.LaunchTests));
    }

    internal const string LaunchOptIn = BrandEnv.Prefix + BrandEnv.LaunchTests;

    // These cases launch real app bundles through LaunchServices, and a launch
    // lands in the session of whoever is logged in — on a developer's Mac that
    // is a blank Probe tile in their Dock per launch, staying after the probe
    // exits (CB-246: about fifty of them, mid-session). So by default they run
    // only where nobody is sitting: CI, which every GitHub runner announces
    // with CI=true, or a machine whose owner opted in. Skipped rather than
    // passed, with the reason naming the switch, so a local run says what it
    // did not cover. Pure, so the rule has its own cases.
    internal static string? LaunchSkipReason(string? ci, string? optIn) =>
        string.Equals(ci, "true", StringComparison.OrdinalIgnoreCase) || optIn == "1"
            ? null
            : $"launches apps through LaunchServices into the logged-in session (Dock tiles on a developer's Mac); runs in CI, or set {LaunchOptIn}=1 to run it here";
}

// The cloned-bundle cache is a macOS feature end to end: ClaudeDesktopBundles
// short-circuits to null everywhere else, so a "passing" run on Windows would be
// asserting on a function that declined to do anything. It also reads
// CFBundleVersion through plutil, which is macOS's — hence the second check,
// mirroring MacOpenFact rather than assuming a stock install.
public sealed class MacFactAttribute : FactAttribute
{
    public MacFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "the cloned-bundle cache is macOS-only";
            return;
        }

        if (!File.Exists("/usr/bin/plutil"))
            Skip = "no /usr/bin/plutil on this machine";
    }
}

// CB-49's crash keep-alive LaunchAgent lives entirely in
// tools/install-hooks.sh, which is bash -- runnable on Linux too, but the
// feature itself (launchd, ~/Library/LaunchAgents) is macOS-only, so a green
// run anywhere else would be exercising bash syntax rather than the feature.
// CB-206: tools/stop-installed-buddy.sh, which `build-macos-app.sh --install`
// runs. Its tests stand in for Buddy with an ad-hoc re-signed copy of
// /bin/bash, because a copied platform binary is killed on exec until it is
// signed again.
public sealed class MacInstallFactAttribute : FactAttribute
{
    public MacInstallFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "build-macos-app.sh's install path is macOS-only";
            return;
        }

        if (!File.Exists("/usr/bin/codesign"))
            Skip = "no /usr/bin/codesign to re-sign the stand-in executable";
    }
}

// CB-556: tools/headless-path.sh writes a ~/.zshenv block and exits 0 without
// writing anywhere but macOS, so what it writes is only observable there.
public sealed class MacZshenvFactAttribute : FactAttribute
{
    public MacZshenvFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "the ~/.zshenv block is macOS-only";
    }
}

public sealed class MacZshenvTheoryAttribute : TheoryAttribute
{
    public MacZshenvTheoryAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "the ~/.zshenv block is macOS-only";
    }
}

public sealed class MacKeepAliveFactAttribute : FactAttribute
{
    public MacKeepAliveFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "the crash keep-alive LaunchAgent is macOS-only";
    }
}

// Creating a symbolic link is a privileged operation on Windows unless the
// machine is in Developer Mode, and the tests that need one are testing what
// happens when a persona's picture tries to leave its directory through a link
// — a question that only arises where links can be made at all. Probing rather
// than assuming the OS: a Windows CI runner with Developer Mode on should run
// these, and a Unix machine with an exotic filesystem that refuses them should
// not fail for it.
public sealed class SymlinkFactAttribute : FactAttribute
{
    public SymlinkFactAttribute()
    {
        if (!CanCreateSymlinks()) Skip = "this machine will not create symbolic links";
    }

    private static bool CanCreateSymlinks()
    {
        var probe = Path.Combine(Path.GetTempPath(), "cb-symlink-probe-" + Guid.NewGuid());
        try
        {
            File.CreateSymbolicLink(probe, Path.GetTempPath());
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (PlatformNotSupportedException) { return false; }
        finally
        {
            try { File.Delete(probe); } catch (IOException) { }
        }
    }
}

// ITermCommand's payload is decoded by /usr/bin/base64 -D, which is macOS's
// spelling — GNU coreutils' base64 wants -d and rejects -D — and iTerm2, the
// only thing that ever runs it, is macOS-only too. A run on Linux would be
// reporting on a different base64.
public sealed class MacITermShellFactAttribute : FactAttribute
{
    public MacITermShellFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "iTerm2's command runs on macOS only";
            return;
        }

        if (!File.Exists("/usr/bin/base64") || !File.Exists("/bin/zsh"))
            Skip = "no /usr/bin/base64 or /bin/zsh on this machine";
    }
}

// A real tmux, plus script(1) to give its client a terminal. The tmux
// placement tests start a private server and attach a client to it, which
// needs both; skipped where either is missing rather than failed, since a CI
// runner without tmux says nothing about the placement. macOS only because
// script(1)'s argument order differs on Linux.
public sealed class MacTmuxFactAttribute : FactAttribute
{
    public MacTmuxFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "drives tmux through macOS's script(1)";
            return;
        }

        if (Orbweaver.TerminalLauncher.ResolveTmux() is null || !File.Exists("/usr/bin/script"))
            Skip = "needs tmux and /usr/bin/script";
    }
}
