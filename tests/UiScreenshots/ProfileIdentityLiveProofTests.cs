using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Xunit;

namespace Orbweaver.Tests;

// CB-592's real-machine proof that changing an account's colour changes every
// surface a linked Claude Desktop profile wears, run by itself with nobody
// clicking, typing or looking, and without touching anything real.
//
// Off unless CB_PROFILE_IDENTITY_LIVE_PROOF=1 (a suite, CI and a developer's
// machine all skip it with the reason). It lives in UiScreenshots because that
// is the suite with real Skia behind it, which decoding an icon and reading a
// tray swatch's pixels both need.
//
//   CB_PROFILE_IDENTITY_LIVE_PROOF=1 dotnet test tests/UiScreenshots -c Release -- \
//     --filter-class Orbweaver.Tests.ProfileIdentityLiveProofTests
//
// SCRATCH ONLY. Settings, the bundle cache, the status root and the Claude
// Desktop profile root all move to one fresh temp directory through the
// ORBWEAVER_* seams before anything is read, so the real settings.json, the real
// cloned bundles and every real profile are never opened. The installed
// /Applications/Claude.app is read, never written: cp -Rc clones it into the
// scratch bundle root through the real ClaudeDesktopBundles.Ensure, exactly as a
// first launch does. Both scratch clones are unregistered from LaunchServices
// and deleted at the end.
//
// WHAT IT DRIVES. An old-shape settings.json (one profile coloured red, one with
// no colour, an unknown top-level key, no account link and no account colour)
// is written and read through the real loader. The red profile is linked through
// SettingsWindow.ApplyProfileAccount, the call the Settings row's picker makes,
// and the account's colour is then picked in a real AccountOrbEditorPanel,
// the editor the orb's right-click and the Settings account rows both open. What
// follows is the production chain: AccountOrbCustomization.Changed, the
// subscription the tray makes (WatchAccountLooks), the repaint fan-out, and
// RecolourDockIcon rebuilding the clone.
//
// WHAT IT READS BACK, from outside the model where there is an outside:
// - the clone's icon as macOS reports it (NSWorkspace iconForFile:, decoded and
//   reduced to its dominant hue), which must be the new colour;
// - the tray swatch's pixels, from the real ClaudeDesktopSection item;
// - the overlay's colour, through the call ClaudeDesktopOverlay makes;
// - the usage frame the real RelayUsage builds after settings are re-read from
//   disk, which must end with "color":"#RRGGBB" in frames-v32's grammar.
// And in the same run, the negative controls: the unlinked profile's clone is not
// rebuilt (same icon file mtime, same marker, same icon bytes) and wears its
// folder colour; an account with no colour sends no `color` key; and the old
// file's unknown key survives every save.
//
// On Windows there is no clone and no Dock icon; the transcript says so and the
// rest runs.
public class ProfileIdentityLiveProofTests : IDisposable
{
    private const string Gate = "CB_PROFILE_IDENTITY_LIVE_PROOF";

    // AvaloniaFactAttribute is sealed, so the gate is a dynamic skip at the top of the test.
    private static readonly string SkipReason =
        $"CB-592 live proof: set {Gate}=1 to run it (scratch directories only; clones the installed Claude app on macOS).";

    private static readonly string[] Seams = ["SETTINGS_DIR", "BUNDLE_ROOT", "STATUS_ROOT", "PROFILE_ROOT"];

    // RecolourDockIcon rebuilds a clone in about 0.3 s; the window is many times that.
    private static readonly TimeSpan RebuildWindow = TimeSpan.FromSeconds(30);

    private const string Linked = "Claude-cb592-live-linked";
    // The unlinked control derives a colour that is neither red (the linked
    // profile's before) nor purple (its after), so a surface that confused the
    // two profiles could not pass by coincidence.
    private static readonly string Plain = Enumerable.Range(0, 100)
        .Select(i => "Claude-cb592-live-plain-" + i)
        .First(f => ClaudeDesktopColors.DerivedName(f, isDefault: false) is not ("red" or "purple"));
    private const string UnknownKey = "cb592LiveProofUnknownKey";

    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb592-live-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Dictionary<string, string?> _envBefore = new();
    private readonly List<string> _transcript = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _armed;

    public ProfileIdentityLiveProofTests(ITestOutputHelper output) => _output = output;

    private void Say(string line)
    {
        var stamped = $"{DateTimeOffset.Now:HH:mm:ss.fff} +{_clock.Elapsed.TotalSeconds,7:0.000}s  {line}";
        _transcript.Add(stamped);
        _output.WriteLine(stamped);
    }

    [AvaloniaFact]
    public void ChangingTheAccountsColourChangesEverySurfaceOfALinkedProfileAndNothingElse()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(Gate) == "1", SkipReason);
        Arm();

        var mac = OperatingSystem.IsMacOS();
        var account = Path.Combine(_root, "claude-config-acme");
        var bare = Path.Combine(_root, "claude-config-bare");
        var key = AccountOrbs.PositionKey(account);
        var bareKey = AccountOrbs.PositionKey(bare);
        Say($"scratch root {_root}; settings file {OrbweaverSettings.Path_}");

        // ---- before: the old file, read by the real loader ----------------------
        Assert.Equal("red", ClaudeDesktopColors.NameFor(Linked, isDefault: false));
        var plainColour = ClaudeDesktopColors.DerivedName(Plain, isDefault: false);
        Assert.Equal(plainColour, ClaudeDesktopColors.NameFor(Plain, isDefault: false));
        Assert.Null(OrbweaverSettings.For(Linked).Account);
        Say($"before: {Linked} wears red (its own colour, unlinked); {Plain} wears {plainColour} (its folder colour)");

        // ---- clones, through the real first-launch path -----------------------------
        string? app = null;
        Snapshot? plainBefore = null;
        if (mac)
        {
            NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
            app = (string?)typeof(ClaudeDesktopManager).GetMethod("AppPath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
            Assert.SkipWhen(app is null, "no installed Claude Desktop to clone on this Mac");
            Say($"installed app found; cloning both profiles into the scratch bundle root");

            Assert.NotNull(ClaudeDesktopBundles.Ensure(Linked, app!, ClaudeDesktopColors.For(Linked, false)));
            Assert.True(ClaudeDesktopBundles.IconApplied, "macOS refused the clone's icon (NSWorkspace setIcon:)");
            Assert.NotNull(ClaudeDesktopBundles.Ensure(Plain, app!, ClaudeDesktopColors.For(Plain, false)));
            Assert.True(ClaudeDesktopBundles.IconApplied, "macOS refused the clone's icon (NSWorkspace setIcon:)");

            var linkedIcon = IconHue(Linked);
            Say($"{Linked} clone icon, as macOS reports it: dominant {linkedIcon.Hex}, nearest palette colour {linkedIcon.Nearest}");
            Assert.Equal("red", linkedIcon.Nearest);

            plainBefore = Snapshot.Of(Plain);
            Say($"{Plain} clone: icon file mtime {plainBefore.IconMtime:O}, marker '{plainBefore.Marker}', icon bytes sha256 {plainBefore.IconSha[..12]}…, nearest {IconHue(Plain).Nearest}");
        }
        else
        {
            Say("not macOS: Claude Desktop profiles have no cloned bundle and no Dock icon here, so the clone steps and their controls are not run");
        }

        // ---- link, then the account's colour from the orb editor -------------------
        ClaudeDesktopManager.WatchAccountLooks();
        SettingsWindow.ApplyProfileAccount(Linked, isDefault: false, key);
        Assert.Equal(key, OrbweaverSettings.For(Linked).Account);
        Assert.Equal("red", OrbweaverSettings.AccountOrbOverrideFor(key)?.Color);
        Assert.Equal("red", ClaudeDesktopColors.NameFor(Linked, false));
        Say($"linked {Linked} to the account: the account took the profile's red (copy on link), so the profile still wears red");

        var editor = new AccountOrbEditorPanel(new AccountOrbIdentity(account, key, AccountUsageSource.ClaudeCode, "acme-live"));
        var picked = Stopwatch.StartNew();
        editor.ColourBox.SelectedIndex = AccountOrbEditorPanel.ColourOptions.ToList().IndexOf("purple");
        Assert.Equal("purple", OrbweaverSettings.AccountOrbOverrideFor(key)?.Color);
        Say("picked purple in the account's orb editor");

        // ---- read back --------------------------------------------------------------
        if (mac)
        {
            var purple = ClaudeDesktopColors.ByName("purple").ToString();
            var marker = Path.Combine(ClaudeDesktopBundles.DirectoryFor(Linked), "icon-colour");
            while (picked.Elapsed < RebuildWindow && !(File.Exists(marker) && File.ReadAllText(marker).Trim() == purple && ClaudeDesktopBundles.HasCustomIcon(ClaudeDesktopBundles.PathFor(Linked))))
                Thread.Sleep(100);
            Say($"{Linked} clone rebuilt after {picked.Elapsed.TotalSeconds:0.00} s (marker '{(File.Exists(marker) ? File.ReadAllText(marker).Trim() : "absent")}')");
            Assert.True(picked.Elapsed < RebuildWindow, $"the clone was not rebuilt in purple within {RebuildWindow.TotalSeconds} s");

            var after = IconHue(Linked);
            Say($"{Linked} clone icon, as macOS reports it: dominant {after.Hex}, nearest palette colour {after.Nearest}");
            Assert.Equal("purple", after.Nearest);
        }

        var swatch = SwatchHue(Linked);
        Say($"{Linked} tray swatch pixels: dominant {swatch.Hex}, nearest {swatch.Nearest}");
        Assert.Equal("purple", swatch.Nearest);

        var overlay = ClaudeDesktopColors.For(Linked, isDefault: false);
        Say($"{Linked} overlay colour (ClaudeDesktopOverlay's call): {overlay}");
        Assert.Equal(ClaudeDesktopColors.ByName("purple"), overlay);

        // Settings re-read from the file, so the frame is built from what was saved.
        OrbweaverSettings.ReloadForTests();
        var frame = UsageJson(account, OrbweaverSettings.AccountOrbOverrideFor(key));
        Say($"usage account JSON from the saved settings: {frame}");
        var colour = Regex.Match(frame, "\"color\":\"([^\"]*)\"}$");
        Assert.True(colour.Success, "the account's JSON does not end with a color key");
        Assert.Matches("^#[0-9A-F]{6}$", colour.Groups[1].Value);
        Assert.Equal(ClaudeDesktopColors.HashHexOf("purple"), colour.Groups[1].Value);

        // ---- negative controls, same run ------------------------------------------
        var bareFrame = UsageJson(bare, OrbweaverSettings.AccountOrbOverrideFor(bareKey));
        Say($"control: an account with no colour: {bareFrame}");
        Assert.DoesNotContain("\"color\"", bareFrame);

        Assert.Equal(plainColour, ClaudeDesktopColors.NameFor(Plain, isDefault: false));
        var plainSwatch = SwatchHue(Plain);
        Say($"control: {Plain} still wears {ClaudeDesktopColors.NameFor(Plain, false)}; its tray swatch's nearest colour is {plainSwatch.Nearest}");
        Assert.Equal(plainColour, plainSwatch.Nearest);

        if (mac)
        {
            var plainAfter = Snapshot.Of(Plain);
            Say($"control: {Plain} clone: icon file mtime {plainAfter.IconMtime:O}, marker '{plainAfter.Marker}', icon bytes sha256 {plainAfter.IconSha[..12]}…");
            Assert.Equal(plainBefore, plainAfter);
        }

        var saved = JsonNode.Parse(File.ReadAllText(OrbweaverSettings.Path_))!.AsObject();
        Say($"control: the old file's unknown key after every save: {saved[UnknownKey]?.ToJsonString() ?? "MISSING"}; {Plain}'s entry: {saved["profiles"]?[Plain]?.ToJsonString()}");
        Assert.True(saved[UnknownKey]?["kept"]?.GetValue<bool>());
        Assert.Null(saved["profiles"]?[Plain]?["account"]);

        Say("PASS");
    }

    // ---- setup and teardown -----------------------------------------------------------

    private void Arm()
    {
        _armed = true;
        Directory.CreateDirectory(_root);
        foreach (var seam in Seams)
        {
            var name = "ORBWEAVER_" + seam;
            _envBefore[name] = Environment.GetEnvironmentVariable(name);
            var dir = Path.Combine(_root, seam.ToLowerInvariant());
            Directory.CreateDirectory(dir);
            Environment.SetEnvironmentVariable(name, dir);
        }

        // Profile folders, empty, under the scratch profile root, so a refresh
        // the repaint kicks finds them as profiles and nothing else.
        foreach (var folder in new[] { Linked, Plain })
            Directory.CreateDirectory(Path.Combine(ClaudeDesktopManager.ProfileRoot, folder));

        // The shape a settings.json had before CB-592: no account link, no
        // account colour, and a key this build does not know.
        File.WriteAllText(OrbweaverSettings.Path_, $$"""
            {
              "{{UnknownKey}}": { "kept": true },
              "profiles": {
                "{{Linked}}": { "color": "red", "showSwatch": true, "tintDockIcon": true, "tintWindow": true },
                "{{Plain}}": { "showSwatch": true, "tintDockIcon": true, "tintWindow": true }
              }
            }
            """);
        OrbweaverSettings.ReloadForTests();
    }

    public void Dispose()
    {
        if (!_armed) return;

        if (OperatingSystem.IsMacOS())
        {
            ClaudeDesktopBundles.Remove(Linked);
            ClaudeDesktopBundles.Remove(Plain);
        }

        var transcript = Environment.GetEnvironmentVariable("CB_PROFILE_IDENTITY_TRANSCRIPT") is { Length: > 0 } named
            ? named
            : Path.Combine(Directory.GetCurrentDirectory(), "TestResults", $"cb592-live-proof-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllLines(transcript, _transcript);
        _output.WriteLine("transcript: " + transcript);

        foreach (var (name, value) in _envBefore) Environment.SetEnvironmentVariable(name, value);
        OrbweaverSettings.ReloadForTests();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- read-backs -------------------------------------------------------------------

    private static string UsageJson(string configDir, AccountOrbOverride? over)
    {
        var reading = new AccountUsage(configDir, "acme-live", true, "max", null, null, null, DateTimeOffset.UtcNow);
        var look = AccountOrbs.LookFor(reading, over, Path.Combine(OrbweaverSettings.Directory, "account-icons"), _ => null);
        return RelayUsage.AccountJson(RelayUsage.From(reading, look: look));
    }

    private static Hue SwatchHue(string folder)
    {
        var view = new ProfileView(DisplayName: folder, Directory: Path.Combine(ClaudeDesktopManager.ProfileRoot, folder), IsDefault: false,
            IsRunning: false, Pid: 0, Activity: ProfileActivity.None, Message: null, ThemeMode: "system");
        return Hue.Of(ClaudeDesktopSection.BuildProfileItem(view).Icon!);
    }

    private static Hue IconHue(string folder)
    {
        var png = MacIcon.Png(ClaudeDesktopBundles.PathFor(folder));
        using var bitmap = new Bitmap(new MemoryStream(png));
        return Hue.Of(bitmap);
    }

    private sealed record Snapshot(DateTime IconMtime, string Marker, string IconSha)
    {
        internal static Snapshot Of(string folder) => new(
            File.GetLastWriteTimeUtc(Path.Combine(ClaudeDesktopBundles.PathFor(folder), "Icon\r")),
            File.ReadAllText(Path.Combine(ClaudeDesktopBundles.DirectoryFor(folder), "icon-colour")).Trim(),
            Convert.ToHexString(SHA256.HashData(MacIcon.Png(ClaudeDesktopBundles.PathFor(folder)))));
    }

    // The average of a picture's coloured pixels (opaque enough, and not grey),
    // and the palette colour whose hue is nearest it. The tint keeps the hue of
    // the colour it was given in every pixel it touches, so the nearest hue is a
    // fair name for what a person would call the icon's colour.
    private sealed record Hue(string Hex, string Nearest)
    {
        internal static Hue Of(Bitmap bitmap)
        {
            var size = bitmap.PixelSize;
            var stride = size.Width * 4;
            var pixels = new byte[stride * size.Height];
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try { bitmap.CopyPixels(new PixelRect(size), pinned.AddrOfPinnedObject(), pixels.Length, stride); }
            finally { pinned.Free(); }

            var rgbaOrder = bitmap.Format == PixelFormat.Rgba8888;
            var premultiplied = bitmap.AlphaFormat != AlphaFormat.Unpremul;
            double r = 0, g = 0, b = 0;
            var n = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var a = pixels[i + 3];
                if (a < 128) continue;
                var scale = premultiplied ? 255.0 / a : 1.0;
                var first = pixels[i] * scale;
                var third = pixels[i + 2] * scale;
                var (pr, pg, pb) = rgbaOrder ? (first, pixels[i + 1] * scale, third) : (third, pixels[i + 1] * scale, first);
                if (Math.Max(pr, Math.Max(pg, pb)) - Math.Min(pr, Math.Min(pg, pb)) < 40) continue;
                r += pr; g += pg; b += pb; n++;
            }

            Assert.True(n > 0, "no coloured pixels to read");
            var mean = Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n));
            var nearest = ClaudeDesktopColors.Names
                .OrderBy(name => Distance(HueOf(ClaudeDesktopColors.ByName(name)), HueOf(mean)))
                .First();
            return new Hue($"#{mean.R:X2}{mean.G:X2}{mean.B:X2}", nearest);
        }

        private static double Distance(double a, double b) => Math.Min(Math.Abs(a - b), 360 - Math.Abs(a - b));

        private static double HueOf(Color c) => c.ToHsv().H;
    }

    // The icon macOS shows for a path, from NSWorkspace iconForFile:, as a PNG.
    // AppKit is loaded by the test, as the app has it loaded. sips turns the
    // TIFF NSImage hands back into a PNG Skia can decode.
    private static class MacIcon
    {
        private const string Objc = "/usr/lib/libobjc.A.dylib";

        [DllImport(Objc)] private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(Objc)] private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr SendStr(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr SendPtr(IntPtr receiver, IntPtr selector, IntPtr arg);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nuint SendLength(IntPtr receiver, IntPtr selector);

        internal static byte[] Png(string path)
        {
            var nsPath = SendStr(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), path);
            var workspace = Send(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace"));
            Assert.NotEqual(IntPtr.Zero, workspace);
            var image = SendPtr(workspace, sel_registerName("iconForFile:"), nsPath);
            Assert.NotEqual(IntPtr.Zero, image);
            var data = Send(image, sel_registerName("TIFFRepresentation"));
            var length = (int)SendLength(data, sel_registerName("length"));
            var tiff = new byte[length];
            Marshal.Copy(Send(data, sel_registerName("bytes")), tiff, 0, length);

            var dir = Path.Combine(Path.GetTempPath(), "cb592-icon-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllBytes(Path.Combine(dir, "icon.tiff"), tiff);
                using var sips = Process.Start(new ProcessStartInfo("/usr/bin/sips", ["-s", "format", "png", "-Z", "256", Path.Combine(dir, "icon.tiff"), "--out", Path.Combine(dir, "icon.png")])
                    { RedirectStandardOutput = true, RedirectStandardError = true })!;
                sips.WaitForExit();
                Assert.Equal(0, sips.ExitCode);
                return File.ReadAllBytes(Path.Combine(dir, "icon.png"));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }
}
