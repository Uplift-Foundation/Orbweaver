using System.Diagnostics;
using System.Security.Cryptography;
using Xunit;

namespace Orbweaver.Tests;

// CB-556: install-hooks.sh reconciles the ~/.zshenv block from the app's
// headlessShellPath setting, on --keepalive-only (which is what the app install,
// the updater and the startup repair run) and on --uninstall. The setting is the
// single truth: absent or true adds, false removes. HOME, the settings folder,
// the LaunchAgents folder and the target file are all scratch.
public class InstallHooksHeadlessPathTests : IDisposable
{
    private static readonly string Tools = Path.Combine(FindRepoRoot(), "tools");
    private const string Start = "# >>> orbweaver headless-path >>>";
    private const string Created = "# >>> orbweaver headless-path (created this file) >>>";

    private readonly string _dir = Directory.CreateTempSubdirectory("cb-hp-install-").FullName;
    private string Settings => Path.Combine(_dir, "settings");
    private string Zshenv => Path.Combine(_dir, "zshenv");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tools", "install-hooks.sh"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find tools/install-hooks.sh above " + AppContext.BaseDirectory);
    }

    private (int Exit, string Out, string Err) Install(string script, params string[] args)
    {
        var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(script);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["HOME"] = _dir;
        psi.Environment["ORBWEAVER_SETTINGS_DIR"] = Settings;
        psi.Environment["ORBWEAVER_LAUNCHAGENTS_DIR"] = Path.Combine(_dir, "agents");
        psi.Environment["ORBWEAVER_KEEPALIVE_DRY_RUN"] = "1";
        psi.Environment["ORBWEAVER_KEEPALIVE_APP_CANDIDATES"] = Path.Combine(_dir, "no-app");
        psi.Environment["ORBWEAVER_ZSHENV"] = Zshenv;
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        var e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, o, e);
    }

    private (int Exit, string Out, string Err) KeepAliveOnly(params string[] more) =>
        Install(Path.Combine(Tools, "install-hooks.sh"), ["--keepalive-only", .. more]);

    private void WriteSettings(string json)
    {
        Directory.CreateDirectory(Settings);
        File.WriteAllText(Path.Combine(Settings, "settings.json"), json);
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [MacZshenvFact]
    public void No_settings_file_means_on_so_the_block_is_added_to_a_new_file()
    {
        var r = KeepAliveOnly();

        Assert.Equal(0, r.Exit);
        Assert.Contains("Headless shell PATH: add done", r.Out);
        Assert.StartsWith(Created, File.ReadAllText(Zshenv));
    }

    [MacZshenvTheory]
    [InlineData("{}")]
    [InlineData("{ \"headlessShellPath\": true }")]
    [InlineData("{ \"someOtherKey\": false }")]
    public void An_absent_or_true_key_adds_the_block(string settings)
    {
        WriteSettings(settings);
        File.WriteAllText(Zshenv, "export MINE=1\n");

        Assert.Equal(0, KeepAliveOnly().Exit);

        Assert.StartsWith(Start, File.ReadAllText(Zshenv));
        Assert.EndsWith("export MINE=1\n", File.ReadAllText(Zshenv));
    }

    [MacZshenvFact]
    public void False_removes_a_block_that_is_there_and_leaves_the_users_bytes()
    {
        File.WriteAllText(Zshenv, "export MINE=1\n");
        var before = Sha(Zshenv);
        KeepAliveOnly();
        Assert.NotEqual(before, Sha(Zshenv));

        WriteSettings("{ \"headlessShellPath\" :  false }");
        var r = KeepAliveOnly();

        Assert.Equal(0, r.Exit);
        Assert.Contains("Headless shell PATH: remove done", r.Out);
        Assert.Equal(before, Sha(Zshenv));
    }

    [MacZshenvFact]
    public void Uninstall_leaves_the_file_byte_identical_to_before_whatever_the_setting_says()
    {
        File.WriteAllBytes(Zshenv, "export MINE=1\nno newline"u8.ToArray());
        var before = Sha(Zshenv);
        WriteSettings("{ \"headlessShellPath\": true }");
        KeepAliveOnly();
        Assert.NotEqual(before, Sha(Zshenv));

        Assert.Equal(0, KeepAliveOnly("--uninstall").Exit);

        Assert.Equal(before, Sha(Zshenv));
    }

    [MacZshenvFact]
    public void A_file_the_installer_created_is_deleted_again_on_uninstall()
    {
        KeepAliveOnly();
        Assert.True(File.Exists(Zshenv));

        KeepAliveOnly("--uninstall");

        Assert.False(File.Exists(Zshenv));
    }

    [MacZshenvFact]
    public void The_bundled_layout_finds_the_script_beside_install_hooks()
    {
        var resources = Path.Combine(_dir, "App.app", "Contents", "Resources");
        Directory.CreateDirectory(resources);
        File.Copy(Path.Combine(Tools, "install-hooks.sh"), Path.Combine(resources, "install-hooks.sh"));
        File.Copy(Path.Combine(Tools, "headless-path.sh"), Path.Combine(resources, "headless-path.sh"));

        var r = Install(Path.Combine(resources, "install-hooks.sh"), "--keepalive-only");

        Assert.Equal(0, r.Exit);
        Assert.StartsWith(Created, File.ReadAllText(Zshenv));
    }

    [MacZshenvFact]
    public void A_missing_script_is_said_and_never_fatal()
    {
        var lone = Path.Combine(_dir, "lone");
        Directory.CreateDirectory(lone);
        File.Copy(Path.Combine(Tools, "install-hooks.sh"), Path.Combine(lone, "install-hooks.sh"));

        var r = Install(Path.Combine(lone, "install-hooks.sh"), "--keepalive-only");

        Assert.Equal(0, r.Exit);
        Assert.Contains("couldn't find headless-path.sh, skipping", r.Out);
        Assert.False(File.Exists(Zshenv));
    }

    [MacZshenvFact]
    public void A_damaged_block_is_reported_and_never_fails_the_install()
    {
        File.WriteAllText(Zshenv, Start + "\nno end\n");
        var before = Sha(Zshenv);

        var r = KeepAliveOnly();

        Assert.Equal(0, r.Exit);
        Assert.Contains("Headless shell PATH: add failed, left as it was", r.Err);
        Assert.Equal(before, Sha(Zshenv));
    }
}
