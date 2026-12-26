using System.Diagnostics;
using System.Text.Json;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests;

// CB-597: tools/install-desktop-look.sh and .ps1, run as real subprocesses
// against a scratch HOME, a scratch Orbweaver settings folder and a stand-in
// claude that records every call and keeps the same bookkeeping files the real
// one does (plugins/known_marketplaces.json, installed_plugins.json, the cached
// copy). The stand-in is what makes "nothing ran" checkable: an up-to-date
// config directory must not start claude at all. RealClaude below runs the same
// install, refresh and removal against the real CLI where one is installed.
public sealed class DesktopLookInstallerTests : IDisposable
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string Marketplace = Path.Combine(RepoRoot, "mods");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb597-inst-" + Guid.NewGuid().ToString("N")[..8]);
    private string Home => Path.Combine(_root, "home");
    private string Settings => Path.Combine(_root, "settings");
    private string Log => Path.Combine(_root, "claude.log");

    public DesktopLookInstallerTests()
    {
        Directory.CreateDirectory(Path.Combine(Home, ".claude"));
        Directory.CreateDirectory(Settings);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Orbweaver.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private void ListProfiles(params string[] names) =>
        File.WriteAllText(Path.Combine(Settings, "settings.json"),
            JsonSerializer.Serialize(new Dictionary<string, object> { ["claudeCodeProfileDirs"] = names }));

    private string[] Calls() => File.Exists(Log) ? File.ReadAllLines(Log) : Array.Empty<string>();

    private string Cached(string config) =>
        Path.Combine(Home, config, "plugins", "cache", "orbweaver", "orbweaver-account-look", "0.1.0");

    // ---- the stand-in claude, one per shell ----

    private const string FakeBash = """
        #!/bin/bash
        cfg="${CLAUDE_CONFIG_DIR:-$HOME/.claude}"
        echo "${CLAUDE_CONFIG_DIR:-UNSET}|$*" >> "$FAKE_CLAUDE_LOG"
        [[ -n "${FAKE_CLAUDE_FAIL:-}" && "$2 $3" == "$FAKE_CLAUDE_FAIL" ]] && exit 1
        [[ -n "${FAKE_CLAUDE_FAIL_FROM:-}" && "$2 $3" == "marketplace add" && "$4" == "$FAKE_CLAUDE_FAIL_FROM" ]] && exit 1
        [[ -n "${FAKE_CLAUDE_HANG:-}" && "$2 $3" == "$FAKE_CLAUDE_HANG" ]] && sleep 120
        p="$cfg/plugins"; mkdir -p "$p"
        case "$2 $3" in
          "marketplace add")
            printf '{\n  "orbweaver": {\n    "installLocation": "%s"\n  }\n}\n' "$4" > "$p/known_marketplaces.json" ;;
          "marketplace remove")
            [[ -f "$p/known_marketplaces.json" ]] || exit 1
            rm -rf "$p/known_marketplaces.json" "$p/installed_plugins.json" "$p/cache"
            rm -f "$cfg/settings.json" ;;
          "enable orbweaver-account-look@orbweaver")
            printf '{"enabledPlugins":{"orbweaver-account-look@orbweaver":true}}' > "$cfg/settings.json" ;;
          "disable orbweaver-account-look@orbweaver")
            printf '{"enabledPlugins":{"orbweaver-account-look@orbweaver":false}}' > "$cfg/settings.json" ;;
          "install orbweaver-account-look@orbweaver")
            [[ -z "${FAKE_CLAUDE_INSTALL_DISABLED:-}" ]] && printf '{"enabledPlugins":{"orbweaver-account-look@orbweaver":true}}' > "$cfg/settings.json"
            m=$(sed -n 's/.*"installLocation": "\(.*\)".*/\1/p' "$p/known_marketplaces.json")
            mkdir -p "$p/cache/orbweaver/orbweaver-account-look/0.1.0"
            cp -R "$m/orbweaver-account-look/." "$p/cache/orbweaver/orbweaver-account-look/0.1.0/"
            printf '{\n  "plugins": {\n    "orbweaver-account-look@orbweaver": []\n  }\n}\n' > "$p/installed_plugins.json" ;;
          "uninstall orbweaver-account-look@orbweaver")
            rm -rf "$p/installed_plugins.json" "$p/cache" ;;
        esac
        exit 0
        """;

    private const string FakePs = """
        $cfg = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $env:USERPROFILE '.claude' }
        $shown = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { 'UNSET' }
        Add-Content -LiteralPath $env:FAKE_CLAUDE_LOG -Value ("$shown|" + ($args -join ' '))
        $verb = "$($args[1]) $($args[2])"
        if ($env:FAKE_CLAUDE_FAIL -and $verb -eq $env:FAKE_CLAUDE_FAIL) { exit 1 }
        if ($env:FAKE_CLAUDE_FAIL_FROM -and $verb -eq 'marketplace add' -and $args[3] -eq $env:FAKE_CLAUDE_FAIL_FROM) { exit 1 }
        if ($env:FAKE_CLAUDE_HANG -and $verb -eq $env:FAKE_CLAUDE_HANG) { Start-Sleep -Seconds 120 }
        $p = Join-Path $cfg 'plugins'
        New-Item -ItemType Directory -Force -Path $p | Out-Null
        $known = Join-Path $p 'known_marketplaces.json'
        $installed = Join-Path $p 'installed_plugins.json'
        $cache = Join-Path $p 'cache'
        $userSettings = Join-Path $cfg 'settings.json'
        $enabled = '{"enabledPlugins":{"orbweaver-account-look@orbweaver":true}}'
        switch ($verb) {
          'marketplace add' { @{ orbweaver = @{ installLocation = $args[3] } } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $known -Encoding UTF8 }
          'marketplace remove' {
            if (-not (Test-Path -LiteralPath $known)) { exit 1 }
            Remove-Item -LiteralPath $known, $installed -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $cache -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $userSettings -Force -ErrorAction SilentlyContinue
          }
          'enable orbweaver-account-look@orbweaver' { Set-Content -LiteralPath $userSettings -Value $enabled -Encoding UTF8 }
          'disable orbweaver-account-look@orbweaver' { Set-Content -LiteralPath $userSettings -Value $enabled.Replace('true', 'false') -Encoding UTF8 }
          'install orbweaver-account-look@orbweaver' {
            if (-not $env:FAKE_CLAUDE_INSTALL_DISABLED) { Set-Content -LiteralPath $userSettings -Value $enabled -Encoding UTF8 }
            $m = (Get-Content -LiteralPath $known -Raw | ConvertFrom-Json).orbweaver.installLocation
            $to = Join-Path $cache 'orbweaver/orbweaver-account-look/0.1.0'
            New-Item -ItemType Directory -Force -Path $to | Out-Null
            $src = Join-Path $m 'orbweaver-account-look'
            foreach ($d in @('hooks', '.claude-plugin')) {
              New-Item -ItemType Directory -Force -Path (Join-Path $to $d) | Out-Null
              Get-ChildItem -LiteralPath (Join-Path $src $d) -File -Force | Copy-Item -Destination (Join-Path $to $d) -Force
            }
            @{ plugins = @{ 'orbweaver-account-look@orbweaver' = @(@{ scope = 'user' }) } } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $installed -Encoding UTF8
          }
          'uninstall orbweaver-account-look@orbweaver' {
            Remove-Item -LiteralPath $installed -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $cache -Recurse -Force -ErrorAction SilentlyContinue
          }
        }
        exit 0
        """;

    private string? RecordedLocation(string config)
    {
        using var known = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Home, config, "plugins", "known_marketplaces.json")));
        return known.RootElement.GetProperty("orbweaver").GetProperty("installLocation").GetString();
    }

    private string WriteFake(bool powershell)
    {
        var path = Path.Combine(_root, powershell ? "fake-claude.ps1" : "fake-claude");
        File.WriteAllText(path, (powershell ? FakePs : FakeBash).Replace("\r\n", "\n"));
        if (!powershell && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private sealed record Run(int Exit, string Output);

    private Run Install(string shell, string? claude = "fake", string? marketplace = null, string? fail = null, bool uninstall = false,
        string? failFrom = null, string? hang = null, int? callSeconds = null, bool installDisabled = false, bool checkEnabled = false)
    {
        var powershell = shell != "bash";
        var psi = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (powershell)
        {
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                         Path.Combine(RepoRoot, "tools", "install-desktop-look.ps1") })
                psi.ArgumentList.Add(a);
            if (uninstall) psi.ArgumentList.Add("-Uninstall");
            if (checkEnabled) psi.ArgumentList.Add("-CheckEnabled");
        }
        else
        {
            psi.ArgumentList.Add(Path.Combine(RepoRoot, "tools", "install-desktop-look.sh"));
            if (uninstall) psi.ArgumentList.Add("--uninstall");
            if (checkEnabled) psi.ArgumentList.Add("--check-enabled");
        }
        psi.Environment["HOME"] = Home;
        psi.Environment["USERPROFILE"] = Home;
        psi.Environment["ORBWEAVER_SETTINGS_DIR"] = Settings;
        psi.Environment["CB_MOD_MARKETPLACE"] = marketplace ?? Marketplace;
        psi.Environment["CB_CLAUDE_BIN"] = claude == "fake" ? WriteFake(powershell) : claude ?? Path.Combine(_root, "no-such-claude");
        psi.Environment["FAKE_CLAUDE_LOG"] = Log;
        if (fail is not null) psi.Environment["FAKE_CLAUDE_FAIL"] = fail;
        if (failFrom is not null) psi.Environment["FAKE_CLAUDE_FAIL_FROM"] = failFrom;
        if (hang is not null) psi.Environment["FAKE_CLAUDE_HANG"] = hang;
        if (installDisabled) psi.Environment["FAKE_CLAUDE_INSTALL_DISABLED"] = "1";
        if (callSeconds is not null) psi.Environment["CB_CLAUDE_CALL_SECONDS"] = callSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment.Remove("CLAUDE_CONFIG_DIR");
        psi.Environment.Remove("CLAUDE_CODE_PLUGIN_DIRS");
        psi.Environment.Remove("CLAUDE_BUDDY_SETTINGS_DIR");

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), "installer did not finish");
        return new Run(process.ExitCode, stdout.Result + stderr.Result);
    }

    // ---- the cases, shared by every shell ----

    private void InstallsIntoTheDefaultAndTheListedDirectoriesOnly(string shell)
    {
        Directory.CreateDirectory(Path.Combine(Home, ".claude-work"));
        Directory.CreateDirectory(Path.Combine(Home, "elsewhere"));
        ListProfiles(".claude-work", "../elsewhere", "a/b", "..", ".claude-missing");

        var run = Install(shell);

        Assert.Equal(0, run.Exit);
        Assert.True(File.Exists(Path.Combine(Cached(".claude"), "hooks", "register.tsx")), run.Output);
        Assert.True(File.Exists(Path.Combine(Cached(".claude-work"), "hooks", "register.tsx")), run.Output);
        Assert.False(Directory.Exists(Path.Combine(Home, "elsewhere", "plugins")));
        Assert.False(Directory.Exists(Path.Combine(Home, ".claude-missing")));
        var calls = Calls();
        // The default directory runs with CLAUDE_CONFIG_DIR unset; a listed one with it set.
        Assert.Contains(calls, c => c.StartsWith("UNSET|plugin install orbweaver-account-look@orbweaver --scope user", StringComparison.Ordinal));
        Assert.Contains(calls, c => c == Path.Combine(Home, ".claude-work") + "|plugin install orbweaver-account-look@orbweaver --scope user");
        // Only our marketplace and our plugin are ever named.
        Assert.All(calls, c => Assert.Matches(@"\|plugin (marketplace (add|remove) .*|install orbweaver-account-look@orbweaver --scope user)$", c));
        Assert.Contains("installed", run.Output);
    }

    private void ARerunWithNothingChangedStartsNoClaude(string shell)
    {
        Install(shell);
        var before = Calls().Length;

        var run = Install(shell);

        Assert.Equal(0, run.Exit);
        Assert.Equal(before, Calls().Length);
        Assert.Contains("up to date", run.Output);
    }

    private void AChangedShippedFileOrAMovedAppIsRefreshed(string shell)
    {
        var moved = Path.Combine(_root, "moved-mods");
        CopyTree(Marketplace, moved);
        Install(shell, marketplace: moved);
        var before = Calls().Length;

        // The app moved: same files, another marketplace folder.
        var elsewhere = Path.Combine(_root, "moved-again");
        CopyTree(moved, elsewhere);
        Install(shell, marketplace: elsewhere);
        var afterMove = Calls().Skip(before).ToArray();
        Assert.Contains(afterMove, c => c.EndsWith("|plugin marketplace add " + elsewhere, StringComparison.Ordinal));
        Assert.Contains(afterMove, c => c.EndsWith("|plugin install orbweaver-account-look@orbweaver --scope user", StringComparison.Ordinal));

        // An update changed a hook: refreshed, and the cached copy is the new one.
        File.AppendAllText(Path.Combine(elsewhere, "orbweaver-account-look", "hooks", "register.tsx"), "\n// changed\n");
        before = Calls().Length;
        var run = Install(shell, marketplace: elsewhere);
        Assert.Contains("installed", run.Output);
        Assert.True(Calls().Length > before);
        Assert.EndsWith("// changed\n", File.ReadAllText(Path.Combine(Cached(".claude"), "hooks", "register.tsx")).Replace("\r\n", "\n"));
    }

    private void UninstallRemovesOursAndLeavesAnUntouchedDirectoryAlone(string shell)
    {
        Directory.CreateDirectory(Path.Combine(Home, ".claude-work"));
        ListProfiles(".claude-work");
        Install(shell);
        // A third listed directory that never had the mod.
        Directory.CreateDirectory(Path.Combine(Home, ".claude-clean"));
        ListProfiles(".claude-work", ".claude-clean");
        var before = Calls().Length;

        var run = Install(shell, uninstall: true);

        Assert.Equal(0, run.Exit);
        Assert.False(Directory.Exists(Cached(".claude")));
        Assert.False(Directory.Exists(Cached(".claude-work")));
        var calls = Calls().Skip(before).ToArray();
        Assert.Contains(calls, c => c.StartsWith("UNSET|plugin uninstall orbweaver-account-look@orbweaver", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.StartsWith(Path.Combine(Home, ".claude-clean"), StringComparison.Ordinal));
        Assert.Contains("removed", run.Output);
    }

    private void NoClaudeIsOneLineAndNothingElse(string shell)
    {
        var run = Install(shell, claude: null);

        Assert.Equal(0, run.Exit);
        Assert.Contains("no claude binary found, skipped", run.Output);
        Assert.Empty(Calls());
        Assert.False(Directory.Exists(Path.Combine(Home, ".claude", "plugins")));
    }

    private void NoMarketplaceBesideTheScriptIsASkip(string shell)
    {
        var run = Install(shell, marketplace: Path.Combine(_root, "no-marketplace"));

        Assert.Equal(0, run.Exit);
        Assert.Contains("marketplace is not beside this script", run.Output);
        Assert.Empty(Calls());
    }

    // A first install that fails: nothing was there, nothing is left, and the
    // line says so truthfully.
    private void AFailedInstallIsReportedAndNeverFailsTheRun(string shell)
    {
        var run = Install(shell, fail: "marketplace add");

        Assert.Equal(0, run.Exit);
        Assert.Contains("could not be installed (claude refused it); nothing else was changed", run.Output);
        Assert.DoesNotContain(Calls(), c => c.Contains("|plugin install ", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Cached(".claude")));
    }

    // A refresh whose new copy fails to go in never leaves the person worse off:
    // the copy that was there is put back from where it was, and the line says so.
    private void AFailedRefreshPutsTheCopyItHadBack(string shell)
    {
        var before = Path.Combine(_root, "before-mods");
        CopyTree(Marketplace, before);
        Assert.Contains("installed", Install(shell, marketplace: before).Output);

        var moved = Path.Combine(_root, "moved-mods");
        CopyTree(Marketplace, moved);
        var run = Install(shell, marketplace: moved, failFrom: moved);

        Assert.Equal(0, run.Exit);
        Assert.Contains("could not be refreshed (claude refused it); the copy it had was put back", run.Output);
        // Parsed, not searched as text: inside JSON a Windows path's
        // backslashes are written doubled.
        Assert.Equal(before, RecordedLocation(".claude"));
        Assert.True(File.Exists(Path.Combine(Cached(".claude"), "hooks", "register.tsx")));
    }

    // When the put-back fails too, the line says the mod is gone, not that
    // things were left as they were.
    private void AFailedRefreshThatCannotPutBackSaysTheModIsGone(string shell)
    {
        var before = Path.Combine(_root, "before-mods");
        CopyTree(Marketplace, before);
        Install(shell, marketplace: before);

        var moved = Path.Combine(_root, "moved-mods");
        CopyTree(Marketplace, moved);
        var run = Install(shell, marketplace: moved, fail: "marketplace add");

        Assert.Equal(0, run.Exit);
        Assert.Contains("the copy it had could not be put back: the mod is not installed there now", run.Output);
        Assert.DoesNotContain("nothing else was changed", run.Output);
        Assert.False(Directory.Exists(Cached(".claude")));
    }

    // A claude that never answers is killed after the call limit and the
    // directory skipped, said so; the run still finishes, and exits 0.
    private void AClaudeThatHangsIsBoundedAndSkipped(string shell)
    {
        var clock = Stopwatch.StartNew();
        var run = Install(shell, hang: "marketplace add", callSeconds: 1);

        Assert.Equal(0, run.Exit);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"took {clock.Elapsed}");
        Assert.Contains("could not be installed (claude did not answer within 1s); nothing else was changed", run.Output);
    }

    // ---- enabled, not only installed (CB-597: the mini's refresh left the
    // default directory installed with no enabledPlugins entry, which `claude
    // plugin list` shows as disabled, and the up-to-date check never looked) ----

    private const string EnableCall = "|plugin enable orbweaver-account-look@orbweaver --scope user";

    private void WriteEnabled(string config, string? value) =>
        File.WriteAllText(Path.Combine(Home, config, "settings.json"),
            value is null ? """{"enabledPlugins":{}}""" : "{\"enabledPlugins\":{\"orbweaver-account-look@orbweaver\":" + value + "}}");

    private bool? Enabled(string config)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Home, config, "settings.json")));
        return doc.RootElement.TryGetProperty("enabledPlugins", out var e) && e.TryGetProperty("orbweaver-account-look@orbweaver", out var v)
            ? v.GetBoolean() : null;
    }

    private void InstalledButNotEnabledOnTheUpToDatePathIsEnabled(string shell)
    {
        Install(shell);
        WriteEnabled(".claude", null);
        var before = Calls().Length;

        var run = Install(shell);

        Assert.Equal(0, run.Exit);
        Assert.Contains("up to date", run.Output);
        Assert.Contains("had the mod installed but not enabled; enabled it", run.Output);
        Assert.Equal(new[] { "UNSET" + EnableCall }, Calls().Skip(before).ToArray());
        Assert.True(Enabled(".claude"));
    }

    private void ARefreshThatComesBackNotEnabledIsEnabled(string shell)
    {
        var run = Install(shell, installDisabled: true);

        Assert.Equal(0, run.Exit);
        Assert.Contains("installed", run.Output);
        Assert.Contains("had the mod installed but not enabled; enabled it", run.Output);
        Assert.Equal("UNSET" + EnableCall, Calls().Last());
        Assert.True(Enabled(".claude"));
    }

    private void AlreadyEnabledMakesNoEnableCall(string shell)
    {
        Install(shell);
        Install(shell);

        Assert.DoesNotContain(Calls(), c => c.EndsWith(EnableCall, StringComparison.Ordinal));
        Assert.True(Enabled(".claude"));
    }

    private void AFailedEnableIsReportedAndNeverFailsTheRun(string shell)
    {
        var run = Install(shell, installDisabled: true, fail: "enable orbweaver-account-look@orbweaver");

        Assert.Equal(0, run.Exit);
        Assert.Contains("has the mod installed but not enabled, and claude refused to enable it; the next install tries again", run.Output);
        Assert.DoesNotContain("enabled it", run.Output);
    }

    // An explicit false is what `claude plugin disable` writes (measured
    // against the real CLI); that is the person's own choice and is left.
    private void ADeliberateDisableIsLeftOff(string shell)
    {
        Install(shell);
        WriteEnabled(".claude", "false");
        var before = Calls().Length;

        var run = Install(shell);

        Assert.Contains("has the mod turned off in its plugins (claude plugin disable), left off", run.Output);
        Assert.Equal(before, Calls().Length);
        Assert.False(Enabled(".claude"));
    }

    // A refresh removes the marketplace (dropping the entry) and installs
    // (writing true), so the state is read first and a deliberate false put
    // back after it; a missing one comes out true.
    private string RefreshedMarketplace()
    {
        var moved = Path.Combine(_root, "moved-" + Guid.NewGuid().ToString("N")[..6]);
        CopyTree(Marketplace, moved);
        return moved;
    }

    private void ADeliberateDisableSurvivesARefresh(string shell)
    {
        Install(shell);
        WriteEnabled(".claude", "false");
        var before = Calls().Length;

        var run = Install(shell, marketplace: RefreshedMarketplace());

        Assert.Equal(0, run.Exit);
        Assert.Contains("installed", run.Output);
        Assert.Contains("has the mod turned off in its plugins (claude plugin disable), left off", run.Output);
        Assert.Equal("UNSET|plugin disable orbweaver-account-look@orbweaver --scope user", Calls().Last());
        Assert.DoesNotContain(Calls().Skip(before), c => c.EndsWith(EnableCall, StringComparison.Ordinal));
        Assert.False(Enabled(".claude"));
    }

    private void AMissingEntryIsOnAfterARefresh(string shell)
    {
        Install(shell);
        WriteEnabled(".claude", null);

        var run = Install(shell, marketplace: RefreshedMarketplace());

        Assert.Equal(0, run.Exit);
        Assert.Contains("installed", run.Output);
        Assert.DoesNotContain("left off", run.Output);
        Assert.True(Enabled(".claude"));
    }

    private void AFailedPutBackOfADisableIsReportedAndNeverFailsTheRun(string shell)
    {
        Install(shell);
        WriteEnabled(".claude", "false");

        var run = Install(shell, marketplace: RefreshedMarketplace(), fail: "disable orbweaver-account-look@orbweaver");

        Assert.Equal(0, run.Exit);
        Assert.Contains("had the mod turned off, and turning it off again after the refresh failed (claude refused it); it is on there now", run.Output);
        Assert.DoesNotContain("left off", run.Output);
    }

    // ---- --check-enabled, what the app runs at every start: only a missing
    // entry on an installed mod is touched, and nothing is ever refreshed ----

    private void CheckEnabledEnablesAMissingEntryAndNothingElse(string shell)
    {
        Install(shell);
        WriteEnabled(".claude", null);
        var before = Calls().Length;

        var run = Install(shell, checkEnabled: true);

        Assert.Equal(0, run.Exit);
        Assert.Contains("had the mod installed but not enabled; enabled it", run.Output);
        Assert.Equal(new[] { "UNSET" + EnableCall }, Calls().Skip(before).ToArray());
        Assert.True(Enabled(".claude"));
    }

    private void CheckEnabledLeavesAnExplicitFalseOffSilently(string shell)
    {
        Install(shell);
        WriteEnabled(".claude", "false");
        var before = Calls().Length;

        var run = Install(shell, checkEnabled: true);

        Assert.Equal(0, run.Exit);
        Assert.Equal(before, Calls().Length);
        Assert.DoesNotContain("Desktop look mod: ~", run.Output);
        Assert.False(Enabled(".claude"));
    }

    // Shipped files changed since the install, which a plain run would refresh:
    // this mode makes no marketplace or install call, only the enable.
    private void CheckEnabledNeverRefreshesStaleFiles(string shell)
    {
        var shipped = RefreshedMarketplace();
        Install(shell, marketplace: shipped);
        File.AppendAllText(Path.Combine(shipped, "orbweaver-account-look", "hooks", "register.tsx"), "\n// changed\n");
        WriteEnabled(".claude", null);
        var before = Calls().Length;

        var run = Install(shell, marketplace: shipped, checkEnabled: true);

        Assert.Equal(0, run.Exit);
        Assert.Equal(new[] { "UNSET" + EnableCall }, Calls().Skip(before).ToArray());
        Assert.DoesNotContain("// changed", File.ReadAllText(Path.Combine(Cached(".claude"), "hooks", "register.tsx")));
    }

    private void CheckEnabledDoesNothingWhereTheModIsNotInstalled(string shell)
    {
        var run = Install(shell, checkEnabled: true);

        Assert.Equal(0, run.Exit);
        Assert.Empty(Calls());
        Assert.False(Directory.Exists(Path.Combine(Home, ".claude", "plugins")));
        Assert.False(File.Exists(Path.Combine(Home, ".claude", "settings.json")));
    }

    private void CheckEnabledReportsAFailedEnableAndExitsZero(string shell)
    {
        Install(shell);
        WriteEnabled(".claude", null);

        var run = Install(shell, checkEnabled: true, fail: "enable orbweaver-account-look@orbweaver");

        Assert.Equal(0, run.Exit);
        Assert.Contains("claude refused to enable it; the next install tries again", run.Output);
    }

    // Orbweaver's settings can list the default directory too; it is visited once.
    private void TheDefaultDirectoryListedAgainIsVisitedOnce(string shell)
    {
        ListProfiles(".claude");

        var run = Install(shell);

        // One line for it, not "installed" and then a second "up to date".
        Assert.Single(run.Output.Split('\n'), l => l.Contains("Desktop look mod: ~", StringComparison.Ordinal));
        Assert.Single(Calls(), c => c.Contains("|plugin install ", StringComparison.Ordinal));
    }

    // ...and so is a listed link to it, compared by resolved path.
    private void ALinkToTheDefaultDirectoryIsVisitedOnce(string shell)
    {
        Directory.CreateSymbolicLink(Path.Combine(Home, ".claude-link"), Path.Combine(Home, ".claude"));
        Directory.CreateDirectory(Path.Combine(Home, ".claude-work"));
        ListProfiles(".claude-link", ".claude-work");

        var run = Install(shell);

        var lines = run.Output.Split('\n').Where(l => l.Contains("Desktop look mod: ~", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Contains(lines, l => l.Contains(".claude-work installed", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(".claude-link", StringComparison.Ordinal));
    }

    private static void CopyTree(string from, string to)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to), overwrite: true);
    }

    // ---- bash (macOS reads the listed profiles with osascript) ----

    [MacOnlyFact] public void Bash_InstallsIntoTheDefaultAndTheListedDirectoriesOnly() => InstallsIntoTheDefaultAndTheListedDirectoriesOnly("bash");
    [UnixFact] public void Bash_ARerunWithNothingChangedStartsNoClaude() => ARerunWithNothingChangedStartsNoClaude("bash");
    [UnixFact] public void Bash_AChangedShippedFileOrAMovedAppIsRefreshed() => AChangedShippedFileOrAMovedAppIsRefreshed("bash");
    [MacOnlyFact] public void Bash_UninstallRemovesOursAndLeavesAnUntouchedDirectoryAlone() => UninstallRemovesOursAndLeavesAnUntouchedDirectoryAlone("bash");
    [UnixFact] public void Bash_NoClaudeIsOneLineAndNothingElse() => NoClaudeIsOneLineAndNothingElse("bash");
    [UnixFact] public void Bash_NoMarketplaceBesideTheScriptIsASkip() => NoMarketplaceBesideTheScriptIsASkip("bash");
    [UnixFact] public void Bash_AFailedInstallIsReportedAndNeverFailsTheRun() => AFailedInstallIsReportedAndNeverFailsTheRun("bash");
    [MacOnlyFact] public void Bash_AFailedRefreshPutsTheCopyItHadBack() => AFailedRefreshPutsTheCopyItHadBack("bash");
    [MacOnlyFact] public void Bash_AFailedRefreshThatCannotPutBackSaysTheModIsGone() => AFailedRefreshThatCannotPutBackSaysTheModIsGone("bash");
    [UnixFact] public void Bash_AClaudeThatHangsIsBoundedAndSkipped() => AClaudeThatHangsIsBoundedAndSkipped("bash");

    [UnixFact] public void Bash_InstalledButNotEnabledOnTheUpToDatePathIsEnabled() => InstalledButNotEnabledOnTheUpToDatePathIsEnabled("bash");
    [UnixFact] public void Bash_ARefreshThatComesBackNotEnabledIsEnabled() => ARefreshThatComesBackNotEnabledIsEnabled("bash");
    [UnixFact] public void Bash_AlreadyEnabledMakesNoEnableCall() => AlreadyEnabledMakesNoEnableCall("bash");
    [UnixFact] public void Bash_AFailedEnableIsReportedAndNeverFailsTheRun() => AFailedEnableIsReportedAndNeverFailsTheRun("bash");
    [UnixFact] public void Bash_ADeliberateDisableIsLeftOff() => ADeliberateDisableIsLeftOff("bash");
    [UnixFact] public void Bash_CheckEnabledEnablesAMissingEntryAndNothingElse() => CheckEnabledEnablesAMissingEntryAndNothingElse("bash");
    [UnixFact] public void Bash_CheckEnabledLeavesAnExplicitFalseOffSilently() => CheckEnabledLeavesAnExplicitFalseOffSilently("bash");
    [UnixFact] public void Bash_CheckEnabledNeverRefreshesStaleFiles() => CheckEnabledNeverRefreshesStaleFiles("bash");
    [UnixFact] public void Bash_CheckEnabledDoesNothingWhereTheModIsNotInstalled() => CheckEnabledDoesNothingWhereTheModIsNotInstalled("bash");
    [UnixFact] public void Bash_CheckEnabledReportsAFailedEnableAndExitsZero() => CheckEnabledReportsAFailedEnableAndExitsZero("bash");
    [UnixFact] public void Bash_ADeliberateDisableSurvivesARefresh() => ADeliberateDisableSurvivesARefresh("bash");
    [UnixFact] public void Bash_AMissingEntryIsOnAfterARefresh() => AMissingEntryIsOnAfterARefresh("bash");
    [UnixFact] public void Bash_AFailedPutBackOfADisableIsReportedAndNeverFailsTheRun() => AFailedPutBackOfADisableIsReportedAndNeverFailsTheRun("bash");
    [MacOnlyFact] public void Bash_TheDefaultDirectoryListedAgainIsVisitedOnce() => TheDefaultDirectoryListedAgainIsVisitedOnce("bash");
    [MacOnlyFact] public void Bash_ALinkToTheDefaultDirectoryIsVisitedOnce() => ALinkToTheDefaultDirectoryIsVisitedOnce("bash");

    [UnixFact]
    public void Bash_AnUnknownOptionIsRefusedBeforeAnythingRuns()
    {
        var psi = new ProcessStartInfo("bash") { RedirectStandardError = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add(Path.Combine(RepoRoot, "tools", "install-desktop-look.sh"));
        psi.ArgumentList.Add("--everything");
        using var process = Process.Start(psi)!;
        process.WaitForExit(30_000);
        Assert.Equal(2, process.ExitCode);
    }

    // ---- Windows PowerShell 5.1, the shell the installer runs it under ----

    [WindowsPowerShellFact] public void Ps51_InstallsIntoTheDefaultAndTheListedDirectoriesOnly() => InstallsIntoTheDefaultAndTheListedDirectoriesOnly("powershell");
    [WindowsPowerShellFact] public void Ps51_ARerunWithNothingChangedStartsNoClaude() => ARerunWithNothingChangedStartsNoClaude("powershell");
    [WindowsPowerShellFact] public void Ps51_AChangedShippedFileOrAMovedAppIsRefreshed() => AChangedShippedFileOrAMovedAppIsRefreshed("powershell");
    [WindowsPowerShellFact] public void Ps51_UninstallRemovesOursAndLeavesAnUntouchedDirectoryAlone() => UninstallRemovesOursAndLeavesAnUntouchedDirectoryAlone("powershell");
    [WindowsPowerShellFact] public void Ps51_NoClaudeIsOneLineAndNothingElse() => NoClaudeIsOneLineAndNothingElse("powershell");
    [WindowsPowerShellFact] public void Ps51_NoMarketplaceBesideTheScriptIsASkip() => NoMarketplaceBesideTheScriptIsASkip("powershell");
    [WindowsPowerShellFact] public void Ps51_AFailedInstallIsReportedAndNeverFailsTheRun() => AFailedInstallIsReportedAndNeverFailsTheRun("powershell");
    [WindowsPowerShellFact] public void Ps51_AFailedRefreshPutsTheCopyItHadBack() => AFailedRefreshPutsTheCopyItHadBack("powershell");
    [WindowsPowerShellFact] public void Ps51_AFailedRefreshThatCannotPutBackSaysTheModIsGone() => AFailedRefreshThatCannotPutBackSaysTheModIsGone("powershell");
    [WindowsPowerShellFact] public void Ps51_AClaudeThatHangsIsBoundedAndSkipped() => AClaudeThatHangsIsBoundedAndSkipped("powershell");
    [WindowsPowerShellFact] public void Ps51_InstalledButNotEnabledOnTheUpToDatePathIsEnabled() => InstalledButNotEnabledOnTheUpToDatePathIsEnabled("powershell");
    [WindowsPowerShellFact] public void Ps51_ARefreshThatComesBackNotEnabledIsEnabled() => ARefreshThatComesBackNotEnabledIsEnabled("powershell");
    [WindowsPowerShellFact] public void Ps51_AlreadyEnabledMakesNoEnableCall() => AlreadyEnabledMakesNoEnableCall("powershell");
    [WindowsPowerShellFact] public void Ps51_AFailedEnableIsReportedAndNeverFailsTheRun() => AFailedEnableIsReportedAndNeverFailsTheRun("powershell");
    [WindowsPowerShellFact] public void Ps51_ADeliberateDisableIsLeftOff() => ADeliberateDisableIsLeftOff("powershell");
    [WindowsPowerShellFact] public void Ps51_CheckEnabledEnablesAMissingEntryAndNothingElse() => CheckEnabledEnablesAMissingEntryAndNothingElse("powershell");
    [WindowsPowerShellFact] public void Ps51_CheckEnabledLeavesAnExplicitFalseOffSilently() => CheckEnabledLeavesAnExplicitFalseOffSilently("powershell");
    [WindowsPowerShellFact] public void Ps51_CheckEnabledNeverRefreshesStaleFiles() => CheckEnabledNeverRefreshesStaleFiles("powershell");
    [WindowsPowerShellFact] public void Ps51_CheckEnabledDoesNothingWhereTheModIsNotInstalled() => CheckEnabledDoesNothingWhereTheModIsNotInstalled("powershell");
    [WindowsPowerShellFact] public void Ps51_CheckEnabledReportsAFailedEnableAndExitsZero() => CheckEnabledReportsAFailedEnableAndExitsZero("powershell");
    [WindowsPowerShellFact] public void Ps51_ADeliberateDisableSurvivesARefresh() => ADeliberateDisableSurvivesARefresh("powershell");
    [WindowsPowerShellFact] public void Ps51_AMissingEntryIsOnAfterARefresh() => AMissingEntryIsOnAfterARefresh("powershell");
    [WindowsPowerShellFact] public void Ps51_AFailedPutBackOfADisableIsReportedAndNeverFailsTheRun() => AFailedPutBackOfADisableIsReportedAndNeverFailsTheRun("powershell");
    [WindowsPowerShellFact] public void Ps51_TheDefaultDirectoryListedAgainIsVisitedOnce() => TheDefaultDirectoryListedAgainIsVisitedOnce("powershell");

    // ---- pwsh, wherever it is installed (the macOS runner has it) ----

    [DesktopLookPwshFact] public void Pwsh_InstallsIntoTheDefaultAndTheListedDirectoriesOnly() => InstallsIntoTheDefaultAndTheListedDirectoriesOnly("pwsh");
    [DesktopLookPwshFact] public void Pwsh_ARerunWithNothingChangedStartsNoClaude() => ARerunWithNothingChangedStartsNoClaude("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AChangedShippedFileOrAMovedAppIsRefreshed() => AChangedShippedFileOrAMovedAppIsRefreshed("pwsh");
    [DesktopLookPwshFact] public void Pwsh_UninstallRemovesOursAndLeavesAnUntouchedDirectoryAlone() => UninstallRemovesOursAndLeavesAnUntouchedDirectoryAlone("pwsh");
    [DesktopLookPwshFact] public void Pwsh_NoClaudeIsOneLineAndNothingElse() => NoClaudeIsOneLineAndNothingElse("pwsh");
    [DesktopLookPwshFact] public void Pwsh_NoMarketplaceBesideTheScriptIsASkip() => NoMarketplaceBesideTheScriptIsASkip("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AFailedInstallIsReportedAndNeverFailsTheRun() => AFailedInstallIsReportedAndNeverFailsTheRun("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AFailedRefreshPutsTheCopyItHadBack() => AFailedRefreshPutsTheCopyItHadBack("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AFailedRefreshThatCannotPutBackSaysTheModIsGone() => AFailedRefreshThatCannotPutBackSaysTheModIsGone("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AClaudeThatHangsIsBoundedAndSkipped() => AClaudeThatHangsIsBoundedAndSkipped("pwsh");
    [DesktopLookPwshFact] public void Pwsh_InstalledButNotEnabledOnTheUpToDatePathIsEnabled() => InstalledButNotEnabledOnTheUpToDatePathIsEnabled("pwsh");
    [DesktopLookPwshFact] public void Pwsh_ARefreshThatComesBackNotEnabledIsEnabled() => ARefreshThatComesBackNotEnabledIsEnabled("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AlreadyEnabledMakesNoEnableCall() => AlreadyEnabledMakesNoEnableCall("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AFailedEnableIsReportedAndNeverFailsTheRun() => AFailedEnableIsReportedAndNeverFailsTheRun("pwsh");
    [DesktopLookPwshFact] public void Pwsh_ADeliberateDisableIsLeftOff() => ADeliberateDisableIsLeftOff("pwsh");
    [DesktopLookPwshFact] public void Pwsh_CheckEnabledEnablesAMissingEntryAndNothingElse() => CheckEnabledEnablesAMissingEntryAndNothingElse("pwsh");
    [DesktopLookPwshFact] public void Pwsh_CheckEnabledLeavesAnExplicitFalseOffSilently() => CheckEnabledLeavesAnExplicitFalseOffSilently("pwsh");
    [DesktopLookPwshFact] public void Pwsh_CheckEnabledNeverRefreshesStaleFiles() => CheckEnabledNeverRefreshesStaleFiles("pwsh");
    [DesktopLookPwshFact] public void Pwsh_CheckEnabledDoesNothingWhereTheModIsNotInstalled() => CheckEnabledDoesNothingWhereTheModIsNotInstalled("pwsh");
    [DesktopLookPwshFact] public void Pwsh_CheckEnabledReportsAFailedEnableAndExitsZero() => CheckEnabledReportsAFailedEnableAndExitsZero("pwsh");
    [DesktopLookPwshFact] public void Pwsh_ADeliberateDisableSurvivesARefresh() => ADeliberateDisableSurvivesARefresh("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AMissingEntryIsOnAfterARefresh() => AMissingEntryIsOnAfterARefresh("pwsh");
    [DesktopLookPwshFact] public void Pwsh_AFailedPutBackOfADisableIsReportedAndNeverFailsTheRun() => AFailedPutBackOfADisableIsReportedAndNeverFailsTheRun("pwsh");
    [DesktopLookPwshFact] public void Pwsh_TheDefaultDirectoryListedAgainIsVisitedOnce() => TheDefaultDirectoryListedAgainIsVisitedOnce("pwsh");
    // Unix only: creating a symlink on Windows needs a privilege CI's runner may lack.
    [DesktopLookPwshUnixFact] public void Pwsh_ALinkToTheDefaultDirectoryIsVisitedOnce() => ALinkToTheDefaultDirectoryIsVisitedOnce("pwsh");

    // ---- the umbrella installers call it ----

    private Run Umbrella(string shell, string toolsDir, params string[] args)
    {
        var powershell = shell != "bash";
        var psi = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (powershell)
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(toolsDir, "install-hooks.ps1") })
                psi.ArgumentList.Add(a);
        else
            psi.ArgumentList.Add(Path.Combine(toolsDir, "install-hooks.sh"));
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["HOME"] = Home;
        psi.Environment["USERPROFILE"] = Home;
        psi.Environment["APPDATA"] = Path.Combine(_root, "roaming");
        psi.Environment["LOCALAPPDATA"] = Path.Combine(_root, "local");
        psi.Environment["ORBWEAVER_SETTINGS_DIR"] = Settings;
        psi.Environment["CB_MOD_MARKETPLACE"] = Marketplace;
        psi.Environment["CB_CLAUDE_BIN"] = WriteFake(powershell);
        psi.Environment["FAKE_CLAUDE_LOG"] = Log;
        // install-hooks.sh's keep-alive and ~/.zshenv halves, kept off this machine.
        psi.Environment["ORBWEAVER_LAUNCHAGENTS_DIR"] = Path.Combine(_root, "agents");
        psi.Environment["ORBWEAVER_KEEPALIVE_DRY_RUN"] = "1";
        psi.Environment["ORBWEAVER_KEEPALIVE_APP_CANDIDATES"] = Path.Combine(_root, "no-app");
        psi.Environment["ORBWEAVER_ZSHENV"] = Path.Combine(_root, "zshenv");
        psi.Environment.Remove("CLAUDE_CONFIG_DIR");
        psi.Environment.Remove("CLAUDE_CODE_PLUGIN_DIRS");
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(180_000), "install-hooks did not finish");
        return new Run(process.ExitCode, stdout.Result + stderr.Result);
    }

    // --keepalive-only is what the app install, the updater and the startup
    // repair run, so it is the path that has to add and refresh the mod.
    [MacOnlyFact]
    public void InstallHooksSh_KeepAliveOnlyAddsTheModAndUninstallRemovesIt()
    {
        var run = Umbrella("bash", Path.Combine(RepoRoot, "tools"), "--keepalive-only");
        Assert.Equal(0, run.Exit);
        Assert.Contains("Desktop look mod: ~/.claude installed", run.Output);
        Assert.True(Directory.Exists(Cached(".claude")));

        run = Umbrella("bash", Path.Combine(RepoRoot, "tools"), "--keepalive-only", "--uninstall");
        Assert.Equal(0, run.Exit);
        Assert.Contains("Desktop look mod: ~/.claude removed", run.Output);
        Assert.False(Directory.Exists(Cached(".claude")));
    }

    // A copy of install-hooks.sh with nothing beside it: the mod is skipped
    // with one line and the run is not failed for it.
    [MacOnlyFact]
    public void InstallHooksSh_WithoutTheModInstallerBesideItSaysSoAndCarriesOn()
    {
        var alone = Path.Combine(_root, "alone");
        Directory.CreateDirectory(alone);
        File.Copy(Path.Combine(RepoRoot, "tools", "install-hooks.sh"), Path.Combine(alone, "install-hooks.sh"));

        var run = Umbrella("bash", alone, "--keepalive-only");

        Assert.Equal(0, run.Exit);
        Assert.Contains("couldn't find install-desktop-look.sh, skipping", run.Output);
        Assert.Empty(Calls());
    }

    // Install mode only, as HookInstallerMigrationTests does: install-hooks.ps1
    // -Uninstall sweeps this machine's real WSL distros.
    [WindowsPowerShellFact]
    public void InstallHooksPs1_AddsTheMod()
    {
        var run = Umbrella("powershell", Path.Combine(RepoRoot, "tools"));
        Assert.Contains("Desktop look mod: ~\\.claude installed", run.Output);
        Assert.True(Directory.Exists(Cached(".claude")));
    }

    [WindowsPowerShellFact]
    public void InstallHooksPs1_WithoutTheModInstallerBesideItSaysSoAndCarriesOn()
    {
        var alone = Path.Combine(_root, "alone");
        Directory.CreateDirectory(alone);
        File.Copy(Path.Combine(RepoRoot, "tools", "install-hooks.ps1"), Path.Combine(alone, "install-hooks.ps1"));

        var run = Umbrella("powershell", alone);

        Assert.Contains("couldn't find install-desktop-look.ps1, skipping", run.Output);
        Assert.Empty(Calls());
    }

    // ---- the real CLI, where one is installed ----

    // Install, re-run, refresh and removal against the real claude, beside a
    // plugin of the person's own from another marketplace that must survive
    // every step. Skipped where no claude is on PATH, which includes CI.
    [RealClaudeFact]
    public void RealClaude_InstallsRefreshesAndRemovesOursAndLeavesThePersonsOwnPlugin()
    {
        var claude = RealClaudeFactAttribute.Find()!;
        // The person's own plugin, from a marketplace of theirs.
        var theirs = Path.Combine(_root, "theirs");
        Directory.CreateDirectory(Path.Combine(theirs, ".claude-plugin"));
        Directory.CreateDirectory(Path.Combine(theirs, "mine", ".claude-plugin"));
        File.WriteAllText(Path.Combine(theirs, ".claude-plugin", "marketplace.json"),
            """{ "name": "personal", "owner": { "name": "me" }, "plugins": [ { "name": "mine", "source": "./mine" } ] }""");
        File.WriteAllText(Path.Combine(theirs, "mine", ".claude-plugin", "plugin.json"), """{ "name": "mine", "version": "1.0.0" }""");
        RunClaude(claude, "plugin", "marketplace", "add", theirs);
        RunClaude(claude, "plugin", "install", "mine@personal", "--scope", "user");

        var installed = Path.Combine(Home, ".claude", "plugins", "installed_plugins.json");
        Assert.Equal(0, Install("bash", claude: claude).Exit);
        Assert.Contains("orbweaver-account-look@orbweaver", File.ReadAllText(installed));
        Assert.Contains("up to date", Install("bash", claude: claude).Output);

        var moved = Path.Combine(_root, "moved-mods");
        CopyTree(Marketplace, moved);
        Assert.Contains("installed", Install("bash", claude: claude, marketplace: moved).Output);
        Assert.Contains(moved, File.ReadAllText(Path.Combine(Home, ".claude", "plugins", "known_marketplaces.json")));

        Assert.Contains("removed", Install("bash", claude: claude, uninstall: true).Output);
        var after = File.ReadAllText(installed);
        Assert.DoesNotContain("orbweaver-account-look@orbweaver", after);
        Assert.Contains("mine@personal", after);
    }

    private void RunClaude(string claude, params string[] arguments)
    {
        var psi = new ProcessStartInfo(claude) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        psi.Environment["HOME"] = Home;
        psi.Environment.Remove("CLAUDE_CONFIG_DIR");
        psi.Environment.Remove("CLAUDE_CODE_PLUGIN_DIRS");
        using var process = Process.Start(psi)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit(60_000);
        Assert.Equal(0, process.ExitCode);
    }
}

public sealed class DesktopLookPwshFactAttribute : FactAttribute
{
    public DesktopLookPwshFactAttribute() { Skip = Shells.SkipPwsh(); }
}

public sealed class DesktopLookPwshUnixFactAttribute : FactAttribute
{
    public DesktopLookPwshUnixFactAttribute() { Skip = OperatingSystem.IsWindows() ? "symlinks need a privilege on Windows" : Shells.SkipPwsh(); }
}

public sealed class RealClaudeFactAttribute : FactAttribute
{
    public RealClaudeFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "the real-CLI case drives the bash installer";
        else if (Find() is null) Skip = "no claude on PATH";
    }

    internal static string? Find()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, "claude");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
