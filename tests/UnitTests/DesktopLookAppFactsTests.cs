using Xunit;

namespace Orbweaver.Tests;

// CB-598: where the state reader's two inputs come from, and that the real
// state source hands them through. The bundle is a scratch .app with a text
// Info.plist; the package names are the registry's full names. The binary-plist
// read (plutil), the process table and the registry are the named gaps.
[Collection("Settings")]
public class DesktopLookAppFactsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb598-facts-" + Guid.NewGuid().ToString("N"));

    public DesktopLookAppFactsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static ProfileView Profile(string directory, bool running = false, int pid = 0) =>
        new(DisplayName: "Acme", Directory: directory, IsDefault: false, IsRunning: running, Pid: pid,
            Activity: ProfileActivity.None, Message: null, ThemeMode: "system");

    private string Bundle(string name, string plist)
    {
        var app = Path.Combine(_root, name, "Claude.app");
        Directory.CreateDirectory(Path.Combine(app, "Contents"));
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), plist);
        return app;
    }

    private const string Plist =
        "<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>CFBundleName</key><string>Claude</string>"
        + "<key>CFBundleShortVersionString</key><string>20.3155.1</string><key>CFBundleVersion</key><string>999</string></dict></plist>";

    [Fact]
    public void ABundlesVersionIsItsShortVersionStringThenItsBundleVersion()
    {
        Assert.Equal("20.3155.1", DesktopLookAppFacts.BundleVersion(Bundle("a", Plist)));
        Assert.Equal("7.1", DesktopLookAppFacts.BundleVersion(Bundle("b",
            "<plist><dict><key>CFBundleVersion</key><string>7.1</string></dict></plist>")));
    }

    [Theory]
    [InlineData("<plist><dict><key>Other</key><string>x</string></dict></plist>")]
    [InlineData("<plist><dict><key>CFBundleVersion</key><integer>5</integer></dict></plist>")]
    [InlineData("<plist><dict><key>CFBundleVersion</key><string></string></dict></plist>")]
    [InlineData("<plist><dict>")]
    public void APlistWithoutAStringVersionGivesNone(string plist) =>
        Assert.Null(DesktopLookAppFacts.BundleVersion(Bundle("c", plist)));

    [Fact]
    public void ABundleWithNoPlistGivesNone() =>
        Assert.Null(DesktopLookAppFacts.BundleVersion(Path.Combine(_root, "nothing")));

    [Fact]
    public void ABinaryPlistGoesToPlutilOnlyOnMacOS()
    {
        var app = Bundle("d", "bplist00-not-xml");

        // On macOS plutil refuses this text and gives none; elsewhere there is no plutil. Either way, no throw.
        Assert.Null(DesktopLookAppFacts.BundleVersion(app));
    }

    [Theory]
    [InlineData("Claude_20.3155.1.0_x64__pzs8sxrjxfjjc", "20.3155.1")]
    [InlineData("Claude_20.3155.1_x64__pzs", "20.3155.1")]
    [InlineData("Claude_20.3155.1.2_x64__pzs", "20.3155.1.2")]
    [InlineData("Other_1.0.0.0_x64__pzs", null)]
    [InlineData("Claude__x64__pzs", null)]
    [InlineData("Claude", null)]
    public void APackageFullNameGivesTheVersionTheAppReports(string fullName, string? expected) =>
        Assert.Equal(expected, DesktopLookAppFacts.VersionFromPackageFullName(fullName));

    [Fact]
    public void TheInstalledAppIsLookedForWhereTheManagerLooks()
    {
        var all = DesktopLookAppFacts.InstalledAppCandidates().ToArray();

        Assert.Equal(2, all.Length);
        Assert.Equal("/Applications/Claude.app", all[0]);
        Assert.EndsWith(Path.Combine("Applications", "Claude.app"), all[1]);
    }

    [Fact]
    public void AnXmlPlistWithNoDictOrNoSuchKeyHasNoValue()
    {
        Assert.Null(DesktopLookAppFacts.XmlPlistValue("<plist></plist>", "CFBundleVersion"));
        Assert.Null(DesktopLookAppFacts.XmlPlistValue("<plist><dict><key>Other</key><string>1</string></dict></plist>", "CFBundleVersion"));
    }

    [Fact]
    public void ALaunchTimeIsTheRunningProcessStartAndNothingWhenNotRunning()
    {
        var start = new DateTimeOffset(2026, 12, 24, 20, 0, 0, TimeSpan.Zero);
        var facts = new DesktopLookAppFacts(startTimeOf: pid => pid == 42 ? start : null);

        Assert.Equal(start, facts.LastLaunch(Profile("/tmp/Claude-A", running: true, pid: 42)));
        Assert.Null(facts.LastLaunch(Profile("/tmp/Claude-A", running: false, pid: 42)));
        Assert.Null(facts.LastLaunch(Profile("/tmp/Claude-A", running: true, pid: 0)));
        Assert.Null(facts.LastLaunch(Profile("/tmp/Claude-A", running: true, pid: 7)));
    }

    [Fact]
    public void TheVersionComesFromTheProfilesOwnCloneBeforeTheInstalledApp()
    {
        var previous = Environment.GetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT");
        Environment.SetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT", Path.Combine(_root, "bundles"));
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var windows = new DesktopLookAppFacts(windowsPackages: () => ["Other_1.0.0.0_x64__p", "Claude_20.3155.1.0_x64__p"]);
                Assert.Equal("20.3155.1", windows.AppVersion(Profile("/tmp/Claude-A")));
                Assert.Null(new DesktopLookAppFacts(windowsPackages: () => []).AppVersion(Profile("/tmp/Claude-A")));
                return;
            }

            var seen = new List<string>();
            var facts = new DesktopLookAppFacts(macVersionOf: app => { seen.Add(app); return "1.2.3"; });
            var clone = ClaudeDesktopBundles.PathFor("Claude-A");
            Directory.CreateDirectory(clone);

            Assert.Equal("1.2.3", facts.AppVersion(Profile("/tmp/Claude-A")));
            Assert.Equal(new[] { clone }, seen);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT", previous);
        }
    }

    // A profile with no clone reads the installed app when there is one.
    [Fact]
    public void AProfileWithNoCloneReadsTheInstalledAppOrNothing()
    {
        if (OperatingSystem.IsWindows()) return;

        var previous = Environment.GetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT");
        Environment.SetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT", Path.Combine(_root, "bundles"));
        try
        {
            var seen = new List<string>();
            var facts = new DesktopLookAppFacts(macVersionOf: app => { seen.Add(app); return "9.9"; });
            var installed = DesktopLookAppFacts.InstalledAppCandidates().Any(Directory.Exists);

            Assert.Equal(installed ? "9.9" : null, facts.AppVersion(Profile("/tmp/Claude-NoClone")));
            Assert.Equal(installed ? 1 : 0, seen.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORBWEAVER_BUNDLE_ROOT", previous);
        }
    }

    // ---- the real source, through the real reader ---------------------------------

    private sealed class Facts(string? version, DateTimeOffset? launch) : IDesktopLookAppFacts
    {
        public string? AppVersion(ProfileView profile) => version;
        public DateTimeOffset? LastLaunch(ProfileView profile) => launch;
    }

    private static string StateFile(string id, string appVersion, string at) =>
        "{\"version\":1,\"profile\":\"" + id + "\",\"at\":\"" + at + "\",\"appVersion\":\"" + appVersion + "\","
        + "\"engineVersion\":\"2.1.358\",\"surfaces\":[\"desktop\"],\"drawn\":true,"
        + "\"layers\":{\"palette\":\"set\",\"badge\":\"drawn\",\"backdrop\":\"set\",\"style\":\"set\",\"sound\":\"off\"},"
        + "\"problems\":[]}";

    private static DesktopLookReading Read(string id, string? text, IDesktopLookAppFacts facts)
    {
        var file = DesktopLookPaths.StateFile(id);
        try
        {
            if (text is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }
            return new DiskDesktopLookStateSource(facts).Read(Profile("/tmp/" + id));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public void TheRealSourceReadsTheProfilesStateFile()
    {
        const string id = "Claude-cb598-disk";

        Assert.Equal(DesktopLookStatus.WaitingForSession, Read(id, null, new Facts(null, null)).Status);
        Assert.Equal(DesktopLookStatus.Applied,
            Read(id, StateFile(id, "20.3155.1", "2026-12-24T20:00:00Z"), new Facts("20.3155.1", null)).Status);
    }

    [Fact]
    public void ANewerAppVersionThanTheFileReadsAsRechecking()
    {
        const string id = "Claude-cb598-recheck";

        Assert.Equal(DesktopLookStatus.Rechecking,
            Read(id, StateFile(id, "20.3155.1", "2026-12-24T20:00:00Z"), new Facts("20.3200.0", null)).Status);
    }

    [Fact]
    public void AFileOlderThanTheLastLaunchReadsAsNoFile()
    {
        const string id = "Claude-cb598-launch";
        var text = StateFile(id, "20.3155.1", "2026-12-24T20:00:00Z");

        Assert.Equal(DesktopLookStatus.WaitingForSession,
            Read(id, text, new Facts("20.3155.1", new DateTimeOffset(2026, 12, 24, 21, 0, 0, TimeSpan.Zero))).Status);
        Assert.Equal(DesktopLookStatus.Applied,
            Read(id, text, new Facts("20.3155.1", new DateTimeOffset(2026, 12, 24, 19, 0, 0, TimeSpan.Zero))).Status);
    }

    [Fact]
    public void AnAppOlderThanAnyBuildWithModsReadsAsTooOldWhenNoFileSaysOtherwise() =>
        Assert.Equal(DesktopLookStatus.AppPredatesMods, Read("Claude-cb598-old", null, new Facts("1.0.0", null)).Status);

    // A state file that leaves a layer key out reads that layer as not reported,
    // never as dropped, so the page shows no "dropped" line for it.
    [Fact]
    public void AMissingLayerKeyIsNotShownAsDropped()
    {
        const string id = "Claude-cb598-missing";
        var text = StateFile(id, "20.3155.1", "2026-12-24T20:00:00Z").Replace("\"sound\":\"off\"", "\"zzz\":\"off\"").Replace("\"badge\":\"drawn\",", "");

        var reading = Read(id, text, new Facts("20.3155.1", null));

        Assert.Empty(reading.DroppedLayers);
        Assert.NotEqual(DesktopLookStatus.LayerDropped, reading.Status);
        Assert.DoesNotContain("Dropped", DesktopLookStateText.For(reading).Text);
    }
}
