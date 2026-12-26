using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-594: the orbweaver-account-look mod as files on disk, and the two installers
// that ship it. The mod loads in Claude Desktop's sessions, not in this process,
// so what this suite can hold it to is that the folder the launch points at is a
// mod the engine would load: a manifest, a hooks.json naming a module that is
// there, Anthropic's generator beside it unchanged, and both installers putting
// those files where DesktopLookLaunch.LocateMod looks. The mod's own behaviour is
// covered by its tests under `claude plugin test` (mods/orbweaver-account-look/tests).
public class DesktopLookModFilesTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string ModRoot = Path.Combine(RepoRoot, "mods", "orbweaver-account-look");

    // Copied from Claude Code 2.1.353's plugin-authoring skill. Refreshing the
    // generator is a release step (plan, story 9): copy both files in again from
    // the skill of the build being shipped against, rerun the mod's tests, and
    // update these two values in the same commit.
    private const string MakeColorsJsSha256 = "975ef2eb73b3071c2557ff1c1f18722922105194e6d457d882af48afebc9c425";
    private const string MakeColorsDtsSha256 = "8c24d70588648581434441047ac2215d6115c01a20a3197bade8a6c4b722a146";

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tools", "Orbweaver.iss"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repository root from " + AppContext.BaseDirectory);
    }

    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    [Fact]
    public void TheManifestNamesTheMod()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(ModRoot, ".claude-plugin", "plugin.json")));

        Assert.Equal("orbweaver-account-look", manifest.RootElement.GetProperty("name").GetString());
        Assert.Equal(DesktopLookLaunch.ModName, manifest.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void HooksJsonNamesAModuleThatIsThere()
    {
        using var hooks = JsonDocument.Parse(File.ReadAllText(Path.Combine(ModRoot, "hooks", "hooks.json")));
        var modules = hooks.RootElement.GetProperty("modules").EnumerateArray().Select(m => m.GetString()!).ToArray();

        Assert.Single(modules);
        Assert.True(File.Exists(Path.Combine(ModRoot, "hooks", modules[0])), modules[0]);
    }

    [Fact]
    public void TheGeneratorIsVendoredUnchangedWithItsHeader()
    {
        var js = Path.Combine(ModRoot, "hooks", "make-colors.js");

        Assert.StartsWith(
            "// make-colors.js: copy this file into your mod's hooks folder, and leave it as it is.",
            File.ReadAllText(js));
        Assert.Equal(MakeColorsJsSha256, Sha256(js));
        Assert.Equal(MakeColorsDtsSha256, Sha256(Path.Combine(ModRoot, "hooks", "make-colors.d.ts")));
    }

    // The mod's half of the contract with the state reader, held on the source
    // against the two fixtures both sides share (a mod test cannot read a JSON
    // file: a hooks module imports code only). The not-drawn line must be the
    // fixture's exactly; the refused line must carry the fixture's prefix. The
    // reader matches the broader prefix "palette reset ", so any future mod line
    // beginning that way reads as a reset.
    [Fact]
    public void TheModsFailedResetLinesAreTheOnesTheSharedFixturesCarry()
    {
        string Problem(string name)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(ModRoot, "tests", "fixtures", "state-palette-reset-" + name + ".json")));
            return doc.RootElement.GetProperty("problems").EnumerateArray().Single().GetString()!;
        }

        var source = File.ReadAllText(Path.Combine(ModRoot, "hooks", "register.tsx"));

        Assert.Contains("'" + Problem("not-drawn") + "'", source);
        var refused = Problem("refused");
        Assert.StartsWith("palette reset refused: ", refused);
        Assert.Contains("'palette reset refused:'", source);
    }

    [Fact]
    public void TheModuleReadsOnlyTheVariablesThatFindTheLook()
    {
        // The look contract's privacy rule, held on the source: the mod never asks
        // who the account is and never clears another mod's theme. CB-597 adds
        // what finding an unlaunched profile's look takes: whether the desktop app
        // started the session and its session id, and the variables that name
        // Orbweaver's data directory as OrbweaverSettings.Directory does.
        // Code lines only, every module: the comments name both calls to say why not.
        var source = string.Join('\n', Directory.GetFiles(Path.Combine(ModRoot, "hooks"))
            .Where(f => f.EndsWith(".ts", StringComparison.Ordinal) || f.EndsWith(".tsx", StringComparison.Ordinal))
            .Where(f => !f.EndsWith(".d.ts", StringComparison.Ordinal))
            .SelectMany(File.ReadAllLines)
            .Where(l => !l.TrimStart().StartsWith("//")));

        Assert.DoesNotContain("identity(", source);
        Assert.DoesNotContain("theme.clear(", source);
        var variables = System.Text.RegularExpressions.Regex.Matches(source, @"\$\.env\.get\('([A-Z_]+)'\)")
            .Select(m => m.Groups[1].Value).Distinct().OrderBy(v => v, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[]
            {
                "APPDATA", "CLAUDE_CODE_DESKTOP_APP_VERSION", "CLAUDE_CODE_HOST_SESSION_ID", "HOME",
                "ORBWEAVER_DESKTOP_LOOK", "ORBWEAVER_SETTINGS_DIR",
            },
            variables);
    }

    [Fact]
    public void LocateModFindsTheRepositoryFolderFromATestBinFolder()
    {
        Assert.Equal(Path.GetFullPath(ModRoot), DesktopLookLaunch.LocateMod());
    }

    [Fact]
    public void LocateModReadsTheBundleLayoutOffTheRealFileSystem()
    {
        var root = Path.Combine(Path.GetTempPath(), "cb594-bundle-" + Guid.NewGuid());
        try
        {
            var exeDir = Path.Combine(root, "Orbweaver.app", "Contents", "MacOS");
            var mod = Path.Combine(root, "Orbweaver.app", "Contents", "Resources", "mods", "orbweaver-account-look");
            Directory.CreateDirectory(exeDir);
            Directory.CreateDirectory(Path.Combine(mod, ".claude-plugin"));

            // A folder with no manifest is not the mod: the walk goes on past it.
            Assert.NotEqual(Path.GetFullPath(mod), DesktopLookLaunch.LocateMod(exeDir));

            File.WriteAllText(Path.Combine(mod, ".claude-plugin", "plugin.json"), "{}");
            Assert.Equal(Path.GetFullPath(mod), DesktopLookLaunch.LocateMod(exeDir));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheWindowsInstallerShipsTheManifestAndHooksBesideTheExe()
    {
        var code = InstallerScriptTests.CodeLines(File.ReadAllText(Path.Combine(RepoRoot, "tools", "Orbweaver.iss"))).ToArray();

        Assert.Contains(code, l =>
            l.Contains(@"Source: ""..\mods\orbweaver-account-look\.claude-plugin\plugin.json""")
            && l.Contains(@"DestDir: ""{app}\mods\orbweaver-account-look\.claude-plugin"""));
        Assert.Contains(code, l =>
            l.Contains(@"Source: ""..\mods\orbweaver-account-look\hooks\*""")
            && l.Contains(@"DestDir: ""{app}\mods\orbweaver-account-look\hooks"""));
        Assert.DoesNotContain(code, l => l.Contains(@"orbweaver-account-look\tests"));
    }

    // CB-597: the marketplace the user-scope install comes from, its installer,
    // and a [Run] line that refreshes it on every install and silent update.
    [Fact]
    public void TheWindowsInstallerShipsTheMarketplaceAndRunsTheModInstaller()
    {
        var code = InstallerScriptTests.CodeLines(File.ReadAllText(Path.Combine(RepoRoot, "tools", "Orbweaver.iss"))).ToArray();

        Assert.Contains(code, l =>
            l.Contains(@"Source: ""..\mods\.claude-plugin\marketplace.json""")
            && l.Contains(@"DestDir: ""{app}\mods\.claude-plugin"""));
        Assert.Contains(code, l =>
            l.Contains(@"Source: ""..\tools\install-desktop-look.ps1""") && l.Contains(@"DestDir: ""{app}\tools"""));
        Assert.Contains(code, l => l.Contains(@"-File """"{app}\tools\install-desktop-look.ps1"""""));
    }

    // The marketplace names exactly the plugin the installers install, at the
    // folder beside it.
    [Fact]
    public void TheMarketplaceNamesTheModBesideIt()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "mods", ".claude-plugin", "marketplace.json")));
        Assert.Equal("orbweaver", doc.RootElement.GetProperty("name").GetString());
        var plugin = Assert.Single(doc.RootElement.GetProperty("plugins").EnumerateArray());
        Assert.Equal("orbweaver-account-look", plugin.GetProperty("name").GetString());
        Assert.Equal("./orbweaver-account-look", plugin.GetProperty("source").GetString());
        Assert.True(File.Exists(Path.Combine(RepoRoot, "mods", "orbweaver-account-look", ".claude-plugin", "plugin.json")));
    }

    [UnixFact]
    public void TheMacBuildCopiesTheModIntoResourcesWithoutItsTests()
    {
        // The block between `MOD=orbweaver-account-look` and the first blank line
        // after it, run as the build script runs it, against a scratch bundle.
        var script = File.ReadAllLines(Path.Combine(RepoRoot, "tools", "build-macos-app.sh"));
        var start = Array.FindIndex(script, l => l == "MOD=orbweaver-account-look");
        Assert.True(start > 0, "the mod's copy block is in build-macos-app.sh");
        var block = script.Skip(start).TakeWhile(l => l.Trim().Length > 0).ToArray();

        var contents = Path.Combine(Path.GetTempPath(), "cb594-contents-" + Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(Path.Combine(contents, "Resources", "mods", "stale"));
            var startInfo = new ProcessStartInfo("/bin/bash") { WorkingDirectory = RepoRoot, RedirectStandardError = true };
            startInfo.ArgumentList.Add("-euo");
            startInfo.ArgumentList.Add("pipefail");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(string.Join('\n', block));
            startInfo.Environment["CONTENTS"] = contents;
            using var bash = Process.Start(startInfo)!;
            var stderr = bash.StandardError.ReadToEnd();
            Assert.True(bash.WaitForExit(30_000));
            Assert.True(bash.ExitCode == 0, stderr);

            var shipped = Path.Combine(contents, "Resources", "mods", "orbweaver-account-look");
            var files = Directory.GetFiles(shipped, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(shipped, f).Replace('\\', '/'))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(
                new[]
                {
                    ".claude-plugin/plugin.json",
                    "hooks/hooks.json",
                    "hooks/make-colors.d.ts",
                    "hooks/make-colors.js",
                    "hooks/register.tsx",
                    "hooks/resolve.ts",
                    "hooks/scene.ts",
                    "hooks/sound.ts",
                    "hooks/style.ts",
                },
                files);
            Assert.False(Directory.Exists(Path.Combine(contents, "Resources", "mods", "stale")), "the mods folder is rebuilt, not added to");
            Assert.True(File.Exists(Path.Combine(contents, "Resources", "mods", ".claude-plugin", "marketplace.json")), "the marketplace ships beside the mod");
            Assert.Equal(Path.GetFullPath(shipped),
                DesktopLookLaunch.LocateMod(Path.Combine(contents, "MacOS")));
        }
        finally
        {
            Directory.Delete(contents, recursive: true);
        }
    }
}
