using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Media;
using Xunit;

namespace Orbweaver.Tests;

// CB-593: desktop-look/ on a real disk, and the files it holds run through
// Anthropic's generator (the copy the mod ships, mods/orbweaver-account-look/
// hooks/make-colors.js) under Node, exactly as the mod's paletteFor calls it.
// That generator is the judge of whether Desktop will paint a palette; a C#
// paraphrase of its contrast rules would be a second opinion, not its answer.
[Collection("Settings")]
public class DesktopLookWriterTests
{
    private static string NewDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "cb593-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static DesktopLookEntry Entry(string id, Color colour, string name = "Acme", string? logo = null) =>
        new(id, "/tmp/profiles/" + id, new AccountLook(name, "x", colour, "AC", null, null, false), logo);


    // ---- writing ------------------------------------------------------------

    [Fact]
    public void ASyncWritesEachLookFileAndTheIndex()
    {
        var settings = NewDir();
        var changes = DesktopLookWriter.Sync(settings,
            new[] { Entry("Claude", Color.Parse("#5B7A94")), Entry("Claude-work", Color.Parse("#00AFAF")) });

        Assert.Equal(3, changes);
        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(DesktopLookPaths.Directory(settings), "index.json")))!;
        Assert.Equal(2, index["profiles"]!.AsArray().Count);
        Assert.Equal("Claude-work",
            JsonNode.Parse(File.ReadAllText(DesktopLookPaths.LookFile(settings, "Claude-work")))!["profile"]!.GetValue<string>());
        Assert.Empty(Directory.EnumerateFiles(DesktopLookPaths.Directory(settings), "*.tmp"));
    }

    [Fact]
    public void ASecondSyncOfTheSameProfilesWritesNothing()
    {
        var settings = NewDir();
        var entries = new[] { Entry("Claude-work", Color.Parse("#00AFAF")) };
        DesktopLookWriter.Sync(settings, entries);
        var look = DesktopLookPaths.LookFile(settings, "Claude-work");
        var stamp = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(look, stamp);

        Assert.Equal(0, DesktopLookWriter.Sync(settings, entries));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(look));
    }

    [Fact]
    public void AChangedIdentityRewritesOnlyThatProfilesFile()
    {
        var settings = NewDir();
        DesktopLookWriter.Sync(settings, new[] { Entry("Claude-a", Color.Parse("#00AFAF")), Entry("Claude-b", Color.Parse("#D75F5F")) });

        var changes = DesktopLookWriter.Sync(settings,
            new[] { Entry("Claude-a", Color.Parse("#00AFAF"), name: "Renamed"), Entry("Claude-b", Color.Parse("#D75F5F")) });

        Assert.Equal(1, changes);
        Assert.Equal("Renamed", JsonNode.Parse(File.ReadAllText(DesktopLookPaths.LookFile(settings, "Claude-a")))!["name"]!.GetValue<string>());
    }

    // A removed profile's look file goes, and the index stops naming it; the
    // mod's own state folder is never Orbweaver's to clear.
    [Fact]
    public void ARemovedProfilesLookFileGoesAndTheStateFolderStays()
    {
        var settings = NewDir();
        DesktopLookWriter.Sync(settings, new[] { Entry("Claude-a", Color.Parse("#00AFAF")), Entry("Claude-b", Color.Parse("#D75F5F")) });
        var state = DesktopLookPaths.StateFile(settings, "Claude-b");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, "{}");

        var changes = DesktopLookWriter.Sync(settings, new[] { Entry("Claude-a", Color.Parse("#00AFAF")) });

        Assert.Equal(2, changes); // the index, and the deletion
        Assert.False(File.Exists(DesktopLookPaths.LookFile(settings, "Claude-b")));
        Assert.True(File.Exists(state));
        Assert.DoesNotContain("Claude-b", File.ReadAllText(Path.Combine(DesktopLookPaths.Directory(settings), "index.json")));
    }

    [Fact]
    public void AMachineWithNoProfilesGetsNoFolder()
    {
        var settings = NewDir();

        Assert.Equal(0, DesktopLookWriter.Sync(settings, Array.Empty<DesktopLookEntry>()));
        Assert.False(Directory.Exists(DesktopLookPaths.Directory(settings)));
    }

    [Fact]
    public void TheLastProfileGoingEmptiesTheIndex()
    {
        var settings = NewDir();
        DesktopLookWriter.Sync(settings, new[] { Entry("Claude-a", Color.Parse("#00AFAF")) });

        DesktopLookWriter.Sync(settings, Array.Empty<DesktopLookEntry>());

        Assert.False(File.Exists(DesktopLookPaths.LookFile(settings, "Claude-a")));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(Path.Combine(DesktopLookPaths.Directory(settings), "index.json")))!["profiles"]!.AsArray());
    }

    // The atomic write replaces a file in one rename, and leaves no temp file
    // behind even when it fails (a directory standing where the file should be).
    [Fact]
    public void AWriteThatFailsLeavesNoTempFile()
    {
        var dir = NewDir();
        var target = Path.Combine(dir, "blocked.json");
        Directory.CreateDirectory(target);

        // macOS answers the rename with an IOException, Windows with
        // UnauthorizedAccessException; the writer's callers catch both.
        var failure = Record.Exception(() => DesktopLookWriter.WriteIfChanged(target, "{}"));
        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString() ?? "no exception");
        Assert.Empty(Directory.EnumerateFiles(dir));
    }

    // ---- the profiles the tray knows, as entries ---------------------------

    private static ProfileView View(string directory, bool isDefault = false, string name = "Work") =>
        new(name, directory, isDefault, false, 0, ProfileActivity.None, null, "system");

    [Fact]
    public void EntriesCarryTheProfilesLookAndALogoOnlyWhenItsFileExists()
    {
        var icons = NewDir();
        const string icon = "0123456789ab-0123456789abcdef.png";
        File.WriteAllBytes(Path.Combine(icons, icon), new byte[] { 1 });
        var key = "account:/tmp/cb593-" + Guid.NewGuid().ToString("N");
        var withLogo = "Claude-cb593a-" + Guid.NewGuid().ToString("N")[..8];
        var missing = "Claude-cb593b-" + Guid.NewGuid().ToString("N")[..8];
        OrbweaverSettings.SetProfileAccount(withLogo, key);
        OrbweaverSettings.SetAccountOrbOverride(key, new AccountOrbOverride("AC", "Acme", icon, Color: "purple"));
        var otherKey = key + "-other";
        OrbweaverSettings.SetProfileAccount(missing, otherKey);
        OrbweaverSettings.SetAccountOrbOverride(otherKey, new AccountOrbOverride(null, null, "fedcba987654-0123456789abcdef.png"));

        var entries = DesktopLookWriter.EntriesFor(
            new[] { View("/tmp/profiles/" + withLogo), View("/tmp/profiles/" + missing), View("/tmp/profiles/..") }, icons);

        Assert.Equal(2, entries.Count); // ".." is not a profile id
        Assert.Equal(Path.GetFullPath(Path.Combine(icons, icon)), entries[0].Logo);
        Assert.Equal("Acme", entries[0].Look.Name);
        Assert.Equal("purple", entries[0].Look.ColourName);
        Assert.Equal("/tmp/profiles/" + withLogo, entries[0].UserData);
        Assert.Null(entries[1].Logo);
        OrbweaverSettings.SetAccountOrbOverride(key, null);
        OrbweaverSettings.SetAccountOrbOverride(otherKey, null);
    }

    // Layers are per profile: two entries with different switches each get
    // their own in their own file, so one profile's choice rewrites no other.
    [Fact]
    public void EachLookFileCarriesItsOwnProfilesLayers()
    {
        var settings = NewDir();
        DesktopLookWriter.Sync(settings, new[]
        {
            Entry("Claude-a", Color.Parse("#00AFAF")) with { Layers = new DesktopLookLayers(Badge: false) },
            Entry("Claude-b", Color.Parse("#D75F5F")) with { Layers = new DesktopLookLayers(Sound: true) }
        });

        var a = JsonNode.Parse(File.ReadAllText(DesktopLookPaths.LookFile(settings, "Claude-a")))!["layers"]!;
        var b = JsonNode.Parse(File.ReadAllText(DesktopLookPaths.LookFile(settings, "Claude-b")))!["layers"]!;
        Assert.False(a["badge"]!.GetValue<bool>());
        Assert.False(a["sound"]!.GetValue<bool>());
        Assert.True(b["badge"]!.GetValue<bool>());
        Assert.True(b["sound"]!.GetValue<bool>());
    }

    [Fact]
    public void EntriesForAsksForEachProfilesLayersByItsId()
    {
        var asked = new List<string>();
        var entries = DesktopLookWriter.EntriesFor(
            new[] { View("/tmp/profiles/Claude-cb593-x"), View("/tmp/profiles/Claude-cb593-y") }, NewDir(),
            id => { asked.Add(id); return new DesktopLookLayers(Style: id.EndsWith("y", StringComparison.Ordinal)); });

        Assert.Equal(new[] { "Claude-cb593-x", "Claude-cb593-y" }, asked);
        Assert.False(entries[0].Layers!.Style);
        Assert.True(entries[1].Layers!.Style);
        Assert.Null(DesktopLookWriter.EntriesFor(new[] { View("/tmp/profiles/Claude-cb593-x") }, NewDir())[0].Layers);
    }

    [Fact]
    public void SyncProfilesWritesUnderTheSettingsDirectory()
    {
        var settings = NewDir();
        var before = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", settings);
        OrbweaverSettings.ReloadForTests();
        try
        {
            DesktopLookWriter.SyncProfiles(new[] { View("/tmp/profiles/Claude", isDefault: true, name: "Default") });

            var look = JsonNode.Parse(File.ReadAllText(DesktopLookPaths.LookFile(settings, "Claude")))!;
            Assert.Equal("Default", look["name"]!.GetValue<string>());
            Assert.Equal("#5B7A94", look["accent"]!.GetValue<string>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", before);
            OrbweaverSettings.ReloadForTests();
        }
    }

    // A refresh must survive a folder it cannot write: the failure is reported
    // and swallowed, and the next refresh tries again.
    [Fact]
    public void SyncProfilesSwallowsAWriteFailureAndReportsIt()
    {
        var settings = NewDir();
        File.WriteAllText(DesktopLookPaths.Directory(settings), "a file where the folder should be");
        var before = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", settings);
        OrbweaverSettings.ReloadForTests();
        Exception? reported = null;
        void Report(Exception e) => reported = e;
        DesktopLookWriter.SyncFailed += Report;
        try
        {
            DesktopLookWriter.SyncProfiles(new[] { View("/tmp/profiles/Claude-x") });

            Assert.IsAssignableFrom<IOException>(reported);
        }
        finally
        {
            DesktopLookWriter.SyncFailed -= Report;
            Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", before);
            OrbweaverSettings.ReloadForTests();
        }
    }

    // ---- failures, case and crashed temps (CB-593 QA) --------------------------------

    // One profile's file that cannot be written costs that file only: the
    // others, the index and the sweep still happen, the failure is reported,
    // and the next sync writes it once it can.
    [Fact]
    public void OneUnwritableProfileDoesNotStopTheOthersOrTheIndex()
    {
        var settings = NewDir();
        Directory.CreateDirectory(DesktopLookPaths.Directory(settings));
        var stale = Path.Combine(DesktopLookPaths.Directory(settings), "Claude-gone.json");
        File.WriteAllText(stale, "{}");
        var blocked = DesktopLookPaths.LookFile(settings, "Claude-b");
        Directory.CreateDirectory(blocked); // a directory where b's file goes: no write can land
        var entries = new[] { Entry("Claude-a", Color.Parse("#00AFAF")), Entry("Claude-b", Color.Parse("#D75F5F")), Entry("Claude-c", Color.Parse("#875FD7")) };

        var failures = new List<Exception>();
        void Report(Exception e) => failures.Add(e);
        DesktopLookWriter.SyncFailed += Report;
        try
        {
            DesktopLookWriter.Sync(settings, entries);
        }
        finally
        {
            DesktopLookWriter.SyncFailed -= Report;
        }

        Assert.True(File.Exists(DesktopLookPaths.LookFile(settings, "Claude-a")));
        Assert.True(File.Exists(DesktopLookPaths.LookFile(settings, "Claude-c")));
        Assert.Equal(3, JsonNode.Parse(File.ReadAllText(Path.Combine(DesktopLookPaths.Directory(settings), "index.json")))!["profiles"]!.AsArray().Count);
        Assert.False(File.Exists(stale));
        Assert.Single(failures);
        Assert.Empty(Directory.EnumerateFiles(DesktopLookPaths.Directory(settings), "*.tmp"));

        Directory.Delete(blocked);
        Assert.Equal(1, DesktopLookWriter.Sync(settings, entries));
        Assert.True(File.Exists(blocked));
    }

    // APFS and NTFS ignore case, so a file left as claude-work.json is the one
    // Claude-Work writes to. The sweep must not delete it straight after; a
    // differently named stale file still goes.
    [Fact]
    public void AFileDifferingOnlyInCaseIsNotSweptAway()
    {
        var settings = NewDir();
        var dir = DesktopLookPaths.Directory(settings);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "claude-work.json"), "{ \"old\": true }");
        File.WriteAllText(Path.Combine(dir, "Claude-gone.json"), "{}");
        var entry = Entry("Claude-Work", Color.Parse("#00AFAF"));

        DesktopLookWriter.Sync(settings, new[] { entry });

        var written = Directory.EnumerateFiles(dir, "*.json").Select(Path.GetFileName)
            .Where(n => n != "index.json").ToList();
        var look = Assert.Single(written);
        Assert.Equal("claude-work.json", look!.ToLowerInvariant());
        Assert.Equal(DesktopLookFiles.LookJson(entry), File.ReadAllText(Path.Combine(dir, look)));
        Assert.Equal(0, DesktopLookWriter.Sync(settings, new[] { entry })); // and it stays
    }

    [Fact]
    public void ATempFileACrashLeftIsSweptOnceItIsOld()
    {
        var settings = NewDir();
        var dir = DesktopLookPaths.Directory(settings);
        Directory.CreateDirectory(dir);
        var hex = new string('a', 32);
        var old = Path.Combine(dir, "Claude-a.json." + hex + ".tmp");
        var fresh = Path.Combine(dir, "index.json." + new string('b', 32) + ".tmp");
        var notOurs = Path.Combine(dir, "notes.tmp");
        foreach (var f in new[] { old, fresh, notOurs }) File.WriteAllText(f, "{");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(notOurs, DateTime.UtcNow.AddMinutes(-2));

        DesktopLookWriter.Sync(settings, new[] { Entry("Claude-a", Color.Parse("#00AFAF")) });

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));   // another sync may be mid-write
        Assert.True(File.Exists(notOurs)); // not a name this writer makes
    }

    // Rewrite writes even when nothing changed: the file's write time moves and
    // its text stays, through the writer's own temp naming.
    [Fact]
    public void RewriteTouchesTheFileEvenWhenTheTextIsTheSame()
    {
        var dir = NewDir();
        var path = Path.Combine(dir, "Claude-a.json");
        File.WriteAllText(path, "{ \"same\": true }\n");
        var past = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(path, past);

        Assert.False(DesktopLookWriter.WriteIfChanged(path, "{ \"same\": true }\n")); // the control: unchanged is skipped
        Assert.Equal(past, File.GetLastWriteTimeUtc(path));

        Assert.True(DesktopLookWriter.Rewrite(path, "{ \"same\": true }\n"));

        Assert.True(File.GetLastWriteTimeUtc(path) > past.AddMinutes(30));
        Assert.Equal("{ \"same\": true }\n", File.ReadAllText(path));
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));
    }

    [Fact]
    public void ARewriteThatFailsIsReportedLikeASyncFailure()
    {
        var dir = NewDir();
        var path = Path.Combine(dir, "Claude-a.json");
        Directory.CreateDirectory(path); // nothing can be written here

        var failures = new List<Exception>();
        void Report(Exception e) => failures.Add(e);
        DesktopLookWriter.SyncFailed += Report;
        try
        {
            Assert.False(DesktopLookWriter.Rewrite(path, "{}"));
        }
        finally
        {
            DesktopLookWriter.SyncFailed -= Report;
        }

        Assert.Single(failures);
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));
    }

    [Theory]
    [InlineData("Claude-a.json.0123456789abcdef0123456789abcdef.tmp", true)]
    [InlineData("index.json.0123456789abcdef0123456789abcdef.tmp", true)]
    [InlineData("Claude-a.json.0123456789ABCDEF0123456789abcdef.tmp", false)]
    [InlineData("Claude-a.json.0123456789abcdef0123456789abcde.tmp", false)]
    [InlineData("Claude-a.txt.0123456789abcdef0123456789abcdef.tmp", false)]
    [InlineData("Claude-a.json-0123456789abcdef0123456789abcdef.tmp", false)]
    [InlineData("notes.tmp", false)]
    [InlineData("Claude-a.json", false)]
    public void WriterTempNamesAreRecognisedExactly(string name, bool expected)
    {
        Assert.Equal(expected, DesktopLookWriter.IsWriterTemp(name));
    }

    // ---- the generator's verdict ----------------------------------------------

    // Every colour a profile can have, an arbitrary picked one, and the
    // neutral fallbacks: written by the real writer, read back off disk by the
    // generator the mod ships, no "Desktop won't paint this theme" line for any.
    [Fact]
    public void TheGeneratorPaintsEveryLookOrbweaverWrites()
    {
        var settings = NewDir();
        var colours = ClaudeDesktopColors.EveryColourAProfileCanGet
            .Concat(new[] { "#3366CC", "#FFFF00", "#3A0000", "#808080", "#FFFFFF", "#000000" }.Select(Color.Parse))
            .ToList();
        var entries = colours.Select((c, i) => Entry("Claude-c" + i, c)).ToList();
        DesktopLookWriter.Sync(settings, entries);

        var verdicts = RunGenerator(entries.Select(e => DesktopLookPaths.LookFile(settings, e.Id)).ToList());

        Assert.Equal(entries.Count, verdicts.Count);
        foreach (var (path, verdict) in verdicts)
        {
            Assert.Null(verdict.Threw);
            Assert.True(verdict.Lines.Count == 0, $"{path}: {string.Join(" | ", verdict.Lines)}");
        }

        // The fallback is in the files, not only in the C#.
        var grey = JsonNode.Parse(File.ReadAllText(DesktopLookPaths.LookFile(settings, "Claude-c" + (colours.Count - 3))))!;
        Assert.True(grey["neutral"]!.GetValue<bool>());
    }

    // The real control: anchors in the right order but too close to read. The
    // generator does not throw on these; it returns "won't paint" lines in
    // `problems`, which is exactly what the filter above must see. Built from a
    // file the writer wrote, with only dark text-muted moved onto dark
    // surface-3, so it differs from a passing palette by one anchor.
    [Fact]
    public void TheGeneratorHarnessSeesAContrastRefusalInProblems()
    {
        var settings = NewDir();
        DesktopLookWriter.Sync(settings, new[] { Entry("Claude-blue", ClaudeDesktopColors.ByName("blue")) });
        var path = DesktopLookPaths.LookFile(settings, "Claude-blue");
        var look = JsonNode.Parse(File.ReadAllText(path))!;
        var dark = look["anchors"]!["dark"]!;
        dark["text-muted"] = dark["surface-3"]!.GetValue<string>();
        File.WriteAllText(path, look.ToJsonString());

        var verdict = RunGenerator(new[] { path })[path];

        Assert.Null(verdict.Threw);
        Assert.NotEmpty(verdict.Lines);
        Assert.All(verdict.Lines, l => Assert.StartsWith("Desktop won't paint this theme", l));
    }

    // The other control: a palette makeColors throws on (text lighter than its
    // page) is reported too, as the mod reports it.
    [Fact]
    public void TheGeneratorHarnessReportsAThrowAsARefusal()
    {
        var dir = NewDir();
        var path = Path.Combine(dir, "bad.json");
        File.WriteAllText(path, """
            { "version": 1, "profile": "bad", "accent": "#777777",
              "anchors": { "light": { "surface-0": "#777777", "text-primary": "#787878" },
                           "dark":  { "surface-0": "#777777", "text-primary": "#787878" } } }
            """);

        var verdict = RunGenerator(new[] { path })[path];

        Assert.NotNull(verdict.Threw);
        Assert.NotEmpty(verdict.Lines);
    }

    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Orbweaver.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("no Orbweaver.csproj above " + AppContext.BaseDirectory);
    }

    // The mod's own call (register.tsx paletteFor), over each file. A throw is
    // the mod's verdict too: it reports it as a won't-paint line. Which of the
    // two it was comes back as well, so a control can show that the filter on
    // `problems` sees a real contrast refusal and not only a throw.
    private const string Script = """
        import { readFileSync } from 'node:fs'
        import { pathToFileURL } from 'node:url'
        const [generator, ...files] = process.argv.slice(2)
        const { makeColors } = await import(pathToFileURL(generator).href)
        const out = {}
        for (const file of files) {
          const look = JSON.parse(readFileSync(file, 'utf8'))
          try {
            const made = makeColors({
              label: look.name || 'Orbweaver account',
              roles: { accent: look.accent },
              light: { gray: { anchors: look.anchors.light } },
              dark: { gray: { anchors: look.anchors.dark } },
            })
            out[file] = { lines: made.problems.filter(l => l.startsWith("Desktop won't paint this theme")), threw: null }
          } catch (e) {
            out[file] = { lines: ["Desktop won't paint this theme: makeColors refused it: " + String(e)], threw: String(e) }
          }
        }
        process.stdout.write(JSON.stringify(out))
        """;

    private sealed record Verdict(List<string> Lines, string? Threw);

    private static Dictionary<string, Verdict> RunGenerator(IReadOnlyList<string> files)
    {
        var script = Path.Combine(NewDir(), "judge.mjs");
        File.WriteAllText(script, Script);
        var generator = Path.Combine(RepoRoot, "mods", "orbweaver-account-look", "hooks", "make-colors.js");

        var start = new ProcessStartInfo(Node())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(generator);
        foreach (var f in files) start.ArgumentList.Add(f);

        using var node = Process.Start(start)!;
        var stdout = node.StandardOutput.ReadToEndAsync();
        var stderr = node.StandardError.ReadToEndAsync();
        Assert.True(node.WaitForExit(60_000), "node did not finish in 60 s");
        Assert.True(node.ExitCode == 0, "node failed: " + stderr.Result);

        var result = JsonNode.Parse(stdout.Result)!.AsObject();
        return result.ToDictionary(p => p.Key, p => new Verdict(
            p.Value!["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList(),
            p.Value!["threw"]?.GetValue<string>()));
    }

    // Node from PATH. Both CI runner images carry it; a machine without it
    // fails here by name rather than passing on a skipped judge.
    private static string Node()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "node.exe" } : new[] { "node" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
        throw new InvalidOperationException("node is not on PATH; the generator check needs it");
    }
}
