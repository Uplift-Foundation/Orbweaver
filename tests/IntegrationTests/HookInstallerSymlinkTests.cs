using Xunit;

namespace Orbweaver.Tests;

// The two Mac installers on a settings file that is a symbolic link (CB-561).
// They wrote through a temp file and renamed it over the path, which replaces
// a link with a plain file: the hooks landed in the new file, the link's target
// was left as it was and the script exited 0 saying nothing. Each case runs the
// real script against a scratch HOME, for a linked file, a plain file (the
// behaviour that must not change) and a link whose target is missing.
public class HookInstallerSymlinkTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb-hooklink-" + Guid.NewGuid().ToString("N"));
    private readonly string _home;

    public HookInstallerSymlinkTests()
    {
        _home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(_home, "cfg"));
        Directory.CreateDirectory(Path.Combine(_root, "dotfiles"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tools", "install-macos-hooks.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find tools/install-macos-hooks.sh from " + AppContext.BaseDirectory);
    }

    public static IEnumerable<object[]> Installers() => new[]
    {
        new object[] { "install-macos-hooks.sh", "--settings", "settings.json" },
        new object[] { "install-codex-hooks.sh", "--hooks-json", "hooks.json" },
    };

    private string Cfg(string name) => Path.Combine(_home, "cfg", name);
    private string Dot(string name) => Path.Combine(_root, "dotfiles", name);

    private HookInstallResult Run(string script, string flag, string path, bool uninstall = false)
    {
        var args = new List<string>
        {
            Path.Combine(RepoRoot, "tools", script), flag, path,
            "--hook-dir", Path.Combine(_home, "cfg", "orbweaver"), "--no-profiles",
        };
        if (uninstall) args.Add("--uninstall");
        return HookInstaller.Run("/bin/bash", args.ToArray(), script, environment: new Dictionary<string, string?>
        {
            ["HOME"] = _home,
            ["TMPDIR"] = _root + Path.DirectorySeparatorChar,
        });
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    [MacOnlyTheory]
    [MemberData(nameof(Installers))]
    public void ALinkedFileStaysALinkAndItsTargetGetsTheHooks(string script, string flag, string file)
    {
        File.WriteAllText(Dot(file), """{"model":"opus"}""");
        File.CreateSymbolicLink(Cfg(file), Dot(file));

        var installed = Run(script, flag, Cfg(file));

        Assert.Equal(HookInstallOutcome.Ok, installed.Outcome);
        Assert.True(IsLink(Cfg(file)));
        var text = File.ReadAllText(Dot(file));
        Assert.Contains("OrbweaverHook", text);
        Assert.Contains("opus", text);

        var removed = Run(script, flag, Cfg(file), uninstall: true);

        Assert.Equal(HookInstallOutcome.Ok, removed.Outcome);
        Assert.True(IsLink(Cfg(file)));
        text = File.ReadAllText(Dot(file));
        Assert.DoesNotContain("OrbweaverHook", text);
        if (file == "settings.json") Assert.Contains("opus", text);
    }

    [MacOnlyTheory]
    [MemberData(nameof(Installers))]
    public void AChainOfRelativeLinksIsFollowedToTheRealFile(string script, string flag, string file)
    {
        File.WriteAllText(Dot(file), "{}");
        File.CreateSymbolicLink(Path.Combine(_root, "dotfiles", "mid-" + file), file);
        File.CreateSymbolicLink(Cfg(file), Path.Combine("..", "..", "dotfiles", "mid-" + file));

        var result = Run(script, flag, Cfg(file));

        Assert.Equal(HookInstallOutcome.Ok, result.Outcome);
        Assert.True(IsLink(Cfg(file)));
        Assert.False(IsLink(Dot(file)));
        Assert.Contains("OrbweaverHook", File.ReadAllText(Dot(file)));
    }

    [MacOnlyTheory]
    [MemberData(nameof(Installers))]
    public void APlainFileIsRewrittenInPlaceAsBefore(string script, string flag, string file)
    {
        File.WriteAllText(Cfg(file), "{}");

        var result = Run(script, flag, Cfg(file));

        Assert.Equal(HookInstallOutcome.Ok, result.Outcome);
        Assert.False(IsLink(Cfg(file)));
        Assert.Contains("OrbweaverHook", File.ReadAllText(Cfg(file)));
    }

    [MacOnlyTheory]
    [MemberData(nameof(Installers))]
    public void ADanglingLinkFailsAndCreatesNothing(string script, string flag, string file)
    {
        File.CreateSymbolicLink(Cfg(file), Dot(file));

        var result = Run(script, flag, Cfg(file));

        Assert.Equal(HookInstallOutcome.Failed, result.Outcome);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("symbolic link", result.Error);
        Assert.True(IsLink(Cfg(file)));
        Assert.False(File.Exists(Dot(file)));
        Assert.False(Directory.Exists(Path.Combine(_home, "cfg", "orbweaver")));
        Assert.False(File.Exists(Cfg(file) + ".orbweaver-backup"));
    }

    [MacOnlyFact]
    public void ALinkLoopIsRefusedToo()
    {
        File.CreateSymbolicLink(Cfg("settings.json"), Cfg("other.json"));
        File.CreateSymbolicLink(Cfg("other.json"), Cfg("settings.json"));

        var result = Run("install-macos-hooks.sh", "--settings", Cfg("settings.json"));

        Assert.Equal(HookInstallOutcome.Failed, result.Outcome);
    }
}
