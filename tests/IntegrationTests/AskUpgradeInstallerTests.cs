using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: install-macos-hooks.sh --upgrade, what the app runs at startup so a Mac
// that already has OrbweaverHook gets the answer helper without a re-install. It
// is a deliberate exception to "never touches settings.json", so every limit it
// was approved with has its own case, run across several account folders at once
// so a limit that holds for one file and not for the next is caught:
//
//   - only a settings.json that already invokes OrbweaverHook (current name);
//   - only our entries added, everything else kept;
//   - a backup first, an atomic write;
//   - a file that does not parse is left exactly as it is;
//   - once per file, recorded, so removing the entries is not overruled.
//
// Real installer, real osascript, scratch HOME; macOS only. Not covered, and
// named: that the app actually launches this at startup (HookFreshness
// .StartInBackground binds it, and is excluded from coverage), and a crash
// between the temp write and the rename (the rename is the only step that changes
// the file, and a leftover temp is asserted absent on every success path).
public class AskUpgradeInstallerTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static string Installer => Path.Combine(RepoRoot, "tools", "install-macos-hooks.sh");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OrbweaverAsk.sh")) &&
                File.Exists(Path.Combine(dir.FullName, "tools", "install-macos-hooks.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repo root from " + AppContext.BaseDirectory);
    }

    private sealed class Home : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("orbweaver-ask-up-").FullName;
        public string Settings(string account) => Path.Combine(Root, account, "settings.json");
        public string Record => Path.Combine(Root, "Library", "Application Support", "Orbweaver", "ask-upgraded.txt");
        public string Helper => Path.Combine(Root, ".claude", "orbweaver", "OrbweaverAsk.sh");
        public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch { } }

        public void SaveProfiles(params string[] names)
        {
            var path = Path.Combine(Root, "Library", "Application Support", "Orbweaver", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, new JsonObject
            {
                ["claudeCodeProfileDirs"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()),
            }.ToJsonString());
        }

        public string Write(string account, string text)
        {
            var path = Settings(account);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public string[] Recorded() =>
            File.Exists(Record) ? File.ReadAllLines(Record).Where(l => l.Length > 0).ToArray() : Array.Empty<string>();
    }

    // What an install before CB-560 left: the eight state hooks, plus things that
    // are not ours (a foreign hook in a shared event, a model, a permissions block).
    internal static string Wired(string hookName = "OrbweaverHook.sh", bool withAsk = false)
    {
        var states = new (string Event, string? Matcher, string State)[]
        {
            ("SessionStart", null, "idle"), ("UserPromptSubmit", null, "generating"),
            ("PreToolUse", ".*", "generating"), ("Stop", null, "idle"), ("SessionEnd", null, "ended"),
            ("Notification", "permission_prompt", "waiting"), ("Notification", "elicitation_dialog", "waiting"),
            ("Notification", "elicitation_complete", "generating"),
        };
        var hooks = new JsonObject();
        foreach (var (ev, matcher, state) in states)
        {
            var group = new JsonObject
            {
                ["hooks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = $"bash \"$HOME/.claude/orbweaver/{hookName}\" {state}",
                }),
            };
            if (matcher is not null) group["matcher"] = matcher;
            if (hooks[ev] is JsonArray existing) existing.Add(group);
            else hooks[ev] = new JsonArray(group);
        }

        // A foreign hook: its own event, and one sharing PermissionRequest's slot.
        hooks["Stop"]!.AsArray().Add(new JsonObject
        {
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "/usr/local/bin/their-stop" }),
        });
        hooks["PermissionRequest"] = new JsonArray(new JsonObject
        {
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "/usr/local/bin/their-permission" }),
        });
        if (withAsk)
            hooks["SessionStart"]!.AsArray().Add(new JsonObject
            {
                ["hooks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = "bash \"$HOME/.claude/orbweaver/OrbweaverAsk.sh\" hello",
                }),
            });

        return new JsonObject
        {
            ["model"] = "opus",
            ["permissions"] = new JsonObject { ["allow"] = new JsonArray("Bash(ls:*)") },
            ["hooks"] = hooks,
        }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static (int Exit, string Out, string Err) Upgrade(Home h, params string[] more) =>
        RunInstaller(h, Installer, new[] { "--upgrade" }.Concat(more));

    private static (int Exit, string Out, string Err) RunInstaller(
        Home h, string script, IEnumerable<string> args, string? pathPrefix = null)
    {
        var psi = new ProcessStartInfo("/bin/bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(script);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["HOME"] = h.Root;
        if (pathPrefix is not null)
            psi.Environment["PATH"] = pathPrefix + ":" + Environment.GetEnvironmentVariable("PATH");
        foreach (var k in new[] { "CODEX_HOME", "GROK_HOME", "CLAUDE_CONFIG_DIR",
                     BrandEnv.Name(BrandEnv.SettingsDir), BrandEnv.LegacyPrefix + BrandEnv.SettingsDir })
            psi.Environment.Remove(k);

        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(120_000)) { p.Kill(entireProcessTree: true); Assert.Fail("installer did not exit"); }
        p.WaitForExit();
        return (p.ExitCode, o.Result, e.Result);
    }

    private sealed record Entry(string Event, string? Matcher, string Command, int? Timeout);

    private static List<Entry> Entries(string path)
    {
        var list = new List<Entry>();
        var hooks = (JsonNode.Parse(File.ReadAllText(path))!["hooks"] as JsonObject)!;
        foreach (var (name, groups) in hooks)
            foreach (var group in groups!.AsArray())
                foreach (var h in group!["hooks"]!.AsArray())
                    list.Add(new Entry(name, group["matcher"]?.GetValue<string>(),
                        h!["command"]!.GetValue<string>(), h["timeout"]?.GetValue<int>()));
        return list;
    }

    private static void AssertUpgraded(string path, string original)
    {
        var after = Entries(path);
        var before = Entries(path + ".orbweaver-pre-ask-backup");

        // Exactly three entries are new, and they are the helper's.
        var added = after.Where(e => e.Command.Contains("OrbweaverAsk.")).ToList();
        Assert.Equal(3, added.Count);
        var permission = Assert.Single(added, e => e.Event == "PermissionRequest");
        Assert.Equal("bash \"$HOME/.claude/orbweaver/OrbweaverAsk.sh\" ask 86400", permission.Command);
        Assert.Equal(86430, permission.Timeout);
        Assert.Equal("*", permission.Matcher);
        Assert.Contains(added, e => e.Event == "SessionStart" && e.Command.EndsWith(" hello"));
        Assert.Contains(added, e => e.Event == "UserPromptSubmit" && e.Command.EndsWith(" hello"));
        Assert.DoesNotContain(added, e => e.Event == "Interrupt");

        // The two "hello" entries are async; the permission one is not.
        var raw = JsonNode.Parse(File.ReadAllText(path))!["hooks"]!;
        foreach (var ev in new[] { "SessionStart", "UserPromptSubmit" })
            Assert.Contains(raw[ev]!.AsArray().SelectMany(g => g!["hooks"]!.AsArray()),
                hk => hk!["command"]!.GetValue<string>().EndsWith(" hello") && hk["async"]?.GetValue<bool>() == true);
        Assert.All(raw["PermissionRequest"]!.AsArray().SelectMany(g => g!["hooks"]!.AsArray())
            .Where(hk => hk!["command"]!.GetValue<string>().Contains("OrbweaverAsk.")), hk => Assert.Null(hk!["async"]));

        // Everything that was there is still there, in the same order, unchanged.
        Assert.Equal(before, after.Where(e => !e.Command.Contains("OrbweaverAsk.")).ToList());
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("opus", root["model"]!.GetValue<string>());
        Assert.Equal("Bash(ls:*)", root["permissions"]!["allow"]![0]!.GetValue<string>());

        // The backup is the file as it was, byte for byte.
        Assert.Equal(original, File.ReadAllText(path + ".orbweaver-pre-ask-backup"));
        Assert.Empty(Temps(path));
    }

    [MacInstallerFact]
    public void Upgrade_AcrossSeveralAccounts_TouchesOnlyWiredFiles_AndAddsOnlyOurEntries()
    {
        using var h = new Home();
        h.SaveProfiles(".claude-work", ".claude-other", ".claude-plain", ".claude-broken", ".claude-legacy", ".claude-has");
        var wired = Wired();
        h.Write(".claude", wired);
        h.Write(".claude-work", wired);
        h.Write(".claude-other", wired);
        // Not wired: some other tool's settings, and nothing of ours.
        var plain = h.Write(".claude-plain", "{\n  \"model\": \"sonnet\",\n  \"hooks\": { \"Stop\": [] }\n}\n");
        // Cannot be parsed.
        var broken = h.Write(".claude-broken", "{ \"hooks\": { oops ");
        // Still on the pre-rename script: already wired, so it gets the new entries
        // too (see the dedicated case below); the rest of it is not migrated.
        var legacy = h.Write(".claude-legacy", Wired("ClaudeBuddyHook.sh"));
        // Already has the helper's entries.
        var has = h.Write(".claude-has", Wired(withAsk: true));
        // A backup somebody else made with the installer's own name must survive.
        File.WriteAllText(h.Settings(".claude") + ".orbweaver-backup", "mine");
        var original = new Dictionary<string, byte[]>
        {
            [plain] = File.ReadAllBytes(plain), [broken] = File.ReadAllBytes(broken),
            [has] = File.ReadAllBytes(has),
        };
        var legacyOriginal = File.ReadAllText(legacy);

        var r = Upgrade(h);

        Assert.True(r.Exit == 0, r.Out + r.Err);
        foreach (var account in new[] { ".claude", ".claude-work", ".claude-other" })
            AssertUpgraded(h.Settings(account), wired);

        foreach (var (path, bytes) in original)
        {
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".orbweaver-pre-ask-backup"), path);
        }
        Assert.Contains("not valid JSON", r.Err);
        Assert.Equal("mine", File.ReadAllText(h.Settings(".claude") + ".orbweaver-backup"));

        // The helper was copied, and is executable.
        Assert.Equal(File.ReadAllBytes(Path.Combine(RepoRoot, "OrbweaverAsk.sh")), File.ReadAllBytes(h.Helper));
        Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(h.Helper) & UnixFileMode.UserExecute);

        // The pre-rename file got the new entries and nothing else changed in it.
        var legacyAfter = Entries(legacy);
        Assert.Equal(3, legacyAfter.Count(e => e.Command.Contains("OrbweaverAsk.")));
        Assert.Equal(Entries(legacy + ".orbweaver-pre-ask-backup"), legacyAfter.Where(e => !e.Command.Contains("OrbweaverAsk.")).ToList());
        Assert.Equal(legacyOriginal, File.ReadAllText(legacy + ".orbweaver-pre-ask-backup"));
        Assert.All(legacyAfter.Where(e => e.Command.Contains("ClaudeBuddyHook.")), e => Assert.Contains("ClaudeBuddyHook.sh", e.Command));
        Assert.DoesNotContain(legacyAfter, e => e.Command.Contains("OrbweaverHook."));

        // Recorded: the four we changed and the one that already had them. Not the
        // unwired or the unparseable ones, which a later run should look at again.
        Assert.Equal(
            new[] { h.Settings(".claude"), h.Settings(".claude-work"), h.Settings(".claude-other"), legacy, has }.OrderBy(x => x),
            h.Recorded().OrderBy(x => x));
    }

    [MacInstallerFact]
    public void Upgrade_IsOncePerFile_ARemovedEntryIsNotPutBack_AndANewlyWiredFileStillIs()
    {
        using var h = new Home();
        h.SaveProfiles(".claude-work", ".claude-late");
        var wired = Wired();
        h.Write(".claude", wired);
        h.Write(".claude-work", wired);
        Assert.Equal(0, Upgrade(h).Exit);
        var upgraded = File.ReadAllBytes(h.Settings(".claude-work"));

        // The person removes the helper's entries from one account.
        var stripped = Wired();
        h.Write(".claude-work", stripped);
        // A third account gets wired later, which no earlier run saw.
        h.Write(".claude-late", wired);
        var firstAfter = File.ReadAllBytes(h.Settings(".claude"));

        var again = Upgrade(h);

        Assert.True(again.Exit == 0, again.Out + again.Err);
        // Control: the new file is upgraded by this very run ...
        AssertUpgraded(h.Settings(".claude-late"), wired);
        // ... while the one whose entries were removed is exactly as they left it.
        Assert.Equal(stripped, File.ReadAllText(h.Settings(".claude-work")));
        Assert.NotEqual(upgraded, File.ReadAllBytes(h.Settings(".claude-work")));
        Assert.Contains("already handled", again.Out);
        // And an upgraded file is not rewritten again.
        Assert.Equal(firstAfter, File.ReadAllBytes(h.Settings(".claude")));
        Assert.Equal(3, h.Recorded().Length);
    }

    [MacInstallerFact]
    public void Upgrade_ARemovedEntryIsNotPutBack_EvenInAFileThatAlreadyHadThemFromAFullInstall()
    {
        using var h = new Home();
        var path = h.Write(".claude", Wired(withAsk: true));
        Assert.Equal(0, Upgrade(h).Exit);
        Assert.Contains(path, h.Recorded());

        var stripped = Wired();
        h.Write(".claude", stripped);
        Assert.Equal(0, Upgrade(h).Exit);

        Assert.Equal(stripped, File.ReadAllText(path));
    }

    [MacInstallerFact]
    public void Upgrade_KeepsTheFilesPermissionBits_AndLeavesNoTemporaryFile()
    {
        using var h = new Home();
        var path = h.Write(".claude", Wired());
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        Assert.Equal(0, Upgrade(h).Exit);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            File.GetUnixFileMode(path));
        Assert.Empty(Temps(path));
    }

    [MacInstallerFact]
    public void Upgrade_WithoutAHelperToInstall_ChangesNothing_AndRecordsNothing()
    {
        using var h = new Home();
        var path = h.Write(".claude", Wired());
        var before = File.ReadAllBytes(path);
        // An installer laid out like a bundle that has no helper beside it or
        // one level up.
        var bundle = Path.Combine(h.Root, "bundle", "tools");
        Directory.CreateDirectory(bundle);
        File.Copy(Installer, Path.Combine(bundle, "install-macos-hooks.sh"));

        var r = RunInstaller(h, Path.Combine(bundle, "install-macos-hooks.sh"), new[] { "--upgrade" });

        Assert.True(r.Exit == 0, r.Out + r.Err);
        Assert.Contains("OrbweaverAsk.sh", r.Err);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".orbweaver-pre-ask-backup"));
        Assert.Empty(h.Recorded());

        // Control: the repo's own installer, which has the helper, does it.
        Assert.Equal(0, Upgrade(h).Exit);
        AssertUpgraded(path, Encoding_(before));
    }

    private static string Encoding_(byte[] bytes) => System.Text.Encoding.UTF8.GetString(bytes);

    [MacInstallerFact]
    public void Upgrade_RefusesToBeCombinedWithUninstall_AndTouchesNothing()
    {
        using var h = new Home();
        var path = h.Write(".claude", Wired());
        var before = File.ReadAllBytes(path);

        var r = Upgrade(h, "--uninstall");

        Assert.Equal(2, r.Exit);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [MacInstallerFact]
    public void Upgrade_WithNoSettingsFilesAtAll_IsANoOp()
    {
        using var h = new Home();
        var r = Upgrade(h);
        Assert.True(r.Exit == 0, r.Out + r.Err);
        Assert.False(File.Exists(h.Helper));
        Assert.Empty(h.Recorded());
    }

    [MacInstallerFact]
    public void Upgrade_AProfileGivenAsAPath_IsSkippedWithAMessage()
    {
        using var h = new Home();
        h.Write(".claude", Wired());
        var r = Upgrade(h, "--profile-dir", "../elsewhere");
        Assert.True(r.Exit == 0, r.Out + r.Err);
        Assert.Contains("expected a directory name", r.Err);
    }

    [MacInstallerFact]
    public void Upgrade_WithAnUnreadableSavedProfileList_StillDoesTheDefaultAccount_AndSaysSo()
    {
        using var h = new Home();
        h.Write(".claude", Wired());
        var list = Path.Combine(h.Root, "Library", "Application Support", "Orbweaver", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(list)!);
        File.WriteAllText(list, "{ not json");

        var r = Upgrade(h);

        Assert.Equal(3, r.Exit);
        AssertUpgraded(h.Settings(".claude"), Wired());
    }

    [MacInstallerFact]
    public void Upgrade_AsymlinkedSettingsFile_IsWrittenThroughToItsTarget_AndStaysALink()
    {
        using var h = new Home();
        var real = Path.Combine(h.Root, "dotfiles", "claude-settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(real)!);
        var original = Wired();
        File.WriteAllText(real, original);
        var link = h.Settings(".claude");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, real);

        var r = Upgrade(h);

        Assert.True(r.Exit == 0, r.Out + r.Err);
        // The link is still a link to the same target, and the target is what changed.
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal(real, new FileInfo(link).ResolveLinkTarget(true)!.FullName);
        AssertUpgraded(real, original);
        Assert.False(File.Exists(link + ".orbweaver-pre-ask-backup"));
        Assert.Empty(Temps(link));
        Assert.Contains(link, h.Recorded());
    }

    [MacInstallerFact]
    public void Upgrade_ABrokenLink_IsLeftAlone_AndNotRecorded()
    {
        using var h = new Home();
        var link = h.Settings(".claude");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, Path.Combine(h.Root, "nowhere.json"));

        var r = Upgrade(h);

        Assert.Equal(0, r.Exit);
        Assert.Empty(h.Recorded());
    }

    // Claude Code writes settings.json too. A fake osascript, first on PATH, changes
    // the file right after the installer has read it and built its replacement, which
    // is the moment the check exists for.
    [MacInstallerFact]
    public void Upgrade_AFileThatChangesWhileItIsBeingUpgraded_IsLeftAlone_NotRecorded_AndRetriedNextTime()
    {
        using var h = new Home();
        var path = h.Write(".claude", Wired());
        var bin = Path.Combine(h.Root, "fakebin");
        Directory.CreateDirectory(bin);
        var fake = Path.Combine(bin, "osascript");
        File.WriteAllText(fake, """
            #!/bin/bash
            out="$(/usr/bin/osascript "$@")"; code=$?
            prev=""
            for a in "$@"; do
              if [ "$a" = add ]; then printf '\n' >> "$prev"; fi
              prev="$a"
            done
            printf '%s' "$out"
            exit $code
            """.Replace("\r", ""));
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var r = RunInstaller(h, Installer, new[] { "--upgrade" }, pathPrefix: bin);

        Assert.True(r.Exit == 0, r.Out + r.Err);
        Assert.Contains("changed while it was being upgraded", r.Err);
        // Exactly what the other writer left, no upgrade, no backup, no temp, no record.
        Assert.Equal(Wired() + "\n", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".orbweaver-pre-ask-backup"));
        Assert.Empty(Temps(path));
        Assert.Empty(h.Recorded());

        // The next start, with nobody writing, upgrades it from what is there now.
        var again = Upgrade(h);
        Assert.True(again.Exit == 0, again.Out + again.Err);
        AssertUpgraded(path, Wired() + "\n");
        Assert.Contains(path, h.Recorded());
    }

    private static string FakeBin(Home h, string name, string script)
    {
        var bin = Path.Combine(h.Root, "fakebin");
        Directory.CreateDirectory(bin);
        var path = Path.Combine(bin, name);
        File.WriteAllText(path, script.Replace("\r", ""));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return bin;
    }

    // The window the first version left open: a write after the file was compared but
    // before the backup was taken. A fake cp, first on PATH, changes the file right
    // before it copies the backup. The newer content must survive, with no backup and
    // no temp file left, nothing recorded, and a clean retry must then upgrade it.
    [MacInstallerFact]
    public void Upgrade_AFileThatChangesJustBeforeTheBackupIsCopied_KeepsTheNewerContent_AndLeavesNothingBehind()
    {
        using var h = new Home();
        var path = h.Write(".claude", Wired());
        var bin = FakeBin(h, "cp", """
            #!/bin/bash
            first=""; last=""
            for a in "$@"; do
              case "$a" in -*) ;; *) [ -z "$first" ] && first="$a"; last="$a" ;; esac
            done
            case "$last" in *orbweaver-pre-ask-backup*) printf '\n' >> "$first" ;; esac
            exec /bin/cp "$@"
            """);

        var r = RunInstaller(h, Installer, new[] { "--upgrade" }, pathPrefix: bin);

        Assert.True(r.Exit == 0, r.Out + r.Err);
        Assert.Contains("changed while it was being upgraded", r.Err);
        Assert.Equal(Wired() + "\n", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*orbweaver-pre-ask-backup*"));
        Assert.Empty(Temps(path));
        Assert.Empty(h.Recorded());

        var again = Upgrade(h);
        Assert.True(again.Exit == 0, again.Out + again.Err);
        AssertUpgraded(path, Wired() + "\n");
        Assert.Contains(path, h.Recorded());
    }

    // An earlier backup is not lost to a run that then backs out.
    [MacInstallerFact]
    public void Upgrade_ABackedOutRun_LeavesAnEarlierBackupAsItWas()
    {
        using var h = new Home();
        var path = h.Write(".claude", Wired());
        File.WriteAllText(path + ".orbweaver-pre-ask-backup", "an earlier backup");
        var bin = FakeBin(h, "cp", """
            #!/bin/bash
            first=""; last=""
            for a in "$@"; do
              case "$a" in -*) ;; *) [ -z "$first" ] && first="$a"; last="$a" ;; esac
            done
            case "$last" in *orbweaver-pre-ask-backup*) printf '\n' >> "$first" ;; esac
            exec /bin/cp "$@"
            """);

        Assert.Equal(0, RunInstaller(h, Installer, new[] { "--upgrade" }, pathPrefix: bin).Exit);

        Assert.Equal("an earlier backup", File.ReadAllText(path + ".orbweaver-pre-ask-backup"));
    }

    [MacInstallerFact]
    public void Upgrade_AMessageForALinkedFile_NamesTheBackupBesideTheTarget()
    {
        using var h = new Home();
        var real = Path.Combine(h.Root, "dotfiles", "s.json");
        Directory.CreateDirectory(Path.GetDirectoryName(real)!);
        File.WriteAllText(real, Wired());
        var link = h.Settings(".claude");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, real);

        var r = Upgrade(h);

        // readlink resolves /var to /private/var on a Mac, so compare the tail.
        Assert.Contains("/dotfiles/s.json.orbweaver-pre-ask-backup)", r.Out);
        Assert.DoesNotContain(link + ".orbweaver-pre-ask-backup", r.Out);
    }

    // A stop part-way leaves no temp file: a fake osascript stalls the "add", and the
    // installer is terminated while it is stuck there.
    // The settings temp ("<file>.orbweaver-upgrade.XXXXXX") and the backup's temp
    // ("<file>.orbweaver-pre-ask-backup.XXXXXX") have different names; a leftover of
    // either is a leftover.
    private static string[] Temps(string settings)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(settings))!;
        var name = Path.GetFileName(settings);
        return Directory.GetFiles(dir)
            .Where(f => Path.GetFileName(f).StartsWith(name + ".orbweaver-upgrade.", StringComparison.Ordinal)
                     || Path.GetFileName(f).StartsWith(name + ".orbweaver-pre-ask-backup.", StringComparison.Ordinal))
            .ToArray();
    }

    // Stalls the installer at one step with a fake first on PATH, terminates it, and
    // checks that nothing is left behind. "tool" is what is faked and "when" is the
    // argument that marks the step: the JXA "add" (the settings temp exists), or the
    // copy to the backup's temp name (both temps exist).
    private static void StoppedAt(string tool, string marker, int expectedTemps)
    {
        using var h = new Home();
        var path = h.Write(".claude", Wired());
        var gate = Path.Combine(h.Root, "stalled");
        var real = tool == "cp" ? "/bin/cp" : "/usr/bin/osascript";
        var bin = FakeBin(h, tool, $$"""
            #!/bin/bash
            for a in "$@"; do
              case "$a" in {{marker}}) : > "{{gate}}"; exec sleep 30 ;; esac
            done
            exec {{real}} "$@"
            """);
        var psi = new ProcessStartInfo("/bin/bash") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add(Installer);
        psi.ArgumentList.Add("--upgrade");
        psi.Environment["HOME"] = h.Root;
        psi.Environment["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH");
        foreach (var k in new[] { "CODEX_HOME", "GROK_HOME", "CLAUDE_CONFIG_DIR",
                     BrandEnv.Name(BrandEnv.SettingsDir), BrandEnv.LegacyPrefix + BrandEnv.SettingsDir })
            psi.Environment.Remove(k);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(gate) && DateTime.UtcNow < until) Thread.Sleep(50);
        Assert.True(File.Exists(gate), "the installer never reached the stalled step");
        // The control for the assertion below: while it is stalled the temps exist.
        Assert.Equal(expectedTemps, Temps(path).Length);

        // bash runs its trap when the foreground child ends, so end the stalled child
        // too (in real life it is a quick osascript or cp).
        using var kill = Process.Start("kill", new[] { "-TERM", p.Id.ToString() })!;
        kill.WaitForExit();
        using var child = Process.Start("pkill", new[] { "-TERM", "-P", p.Id.ToString() })!;
        child.WaitForExit();
        Assert.True(p.WaitForExit(20_000), "the installer did not stop");

        Assert.Empty(Temps(path));
        Assert.False(File.Exists(path + ".orbweaver-pre-ask-backup"));
        Assert.Equal(Wired(), File.ReadAllText(path));
        Assert.Empty(h.Recorded());
    }

    [MacInstallerFact]
    public void Upgrade_StoppedBuildingTheNewFile_LeavesNoTemporaryFile() => StoppedAt("osascript", "add", 1);

    [MacInstallerFact]
    public void Upgrade_StoppedCopyingTheBackup_LeavesNeitherTemporaryFile() => StoppedAt("cp", "*orbweaver-pre-ask-backup.*", 2);
}
