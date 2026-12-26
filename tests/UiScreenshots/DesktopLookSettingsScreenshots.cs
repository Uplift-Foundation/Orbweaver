using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Xunit;

namespace Orbweaver.Tests;

// CB-598: the Claude Desktop look block of Settings, one capture per state the
// state line can be in, drawn through real Skia. The state reader is a fake and
// the profiles are the test's own, so a capture depends on nothing on the
// machine; each case is written out by hand, as this project's screenshot
// cases are.
[Collection("Settings")]
public class DesktopLookSettingsScreenshots : IDisposable
{
    private const string Folder = "Claude-cb598-shot";

    private sealed class FakeState(DesktopLookReading reading) : IDesktopLookStateSource
    {
        public DesktopLookReading Read(ProfileView profile) => reading;
    }

    private sealed class FakeFacts : IDesktopLookAppFacts
    {
        public string? AppVersion(ProfileView profile) => "19.39161.4";
        public DateTimeOffset? LastLaunch(ProfileView profile) => null;
    }

    private readonly IDesktopLookAppFacts _facts = SettingsWindow.LookAppFacts;
    private readonly IDesktopLookStateSource _state = SettingsWindow.LookStateSource;
    private readonly Func<IReadOnlyList<ProfileView>> _profiles = SettingsWindow.LookProfilesSource;

    public DesktopLookSettingsScreenshots()
    {
        OrbweaverSettings.SetProfileColor(Folder, "purple");
        SettingsWindow.LookProfilesSource = () => [Profile()];
        SettingsWindow.LookAppFacts = new FakeFacts();
    }

    public void Dispose()
    {
        SettingsWindow.LookStateSource = _state;
        SettingsWindow.LookAppFacts = _facts;
        SettingsWindow.LookProfilesSource = _profiles;
        OrbweaverSettings.RemoveProfile(Folder);
    }

    private static ProfileView Profile() =>
        new(DisplayName: "Acme Corp", Directory: "/tmp/" + Folder, IsDefault: false, IsRunning: false,
            Pid: 0, Activity: ProfileActivity.None, Message: null, ThemeMode: "system");

    private static DesktopLookReading Reading(
        DesktopLookStatus status, string? reason = null, string[]? dropped = null, string[]? problems = null) =>
        new(Folder, status, reason, "20.3155.1", "2.1.358", status == DesktopLookStatus.Applied, ["desktop"],
            new Dictionary<string, string>(), dropped ?? [], problems ?? [], [], null);

    private static SettingsWindow NewWindow() =>
        (SettingsWindow)typeof(SettingsWindow)
            .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!
            .Invoke(null);

    private static void Capture(DesktopLookReading reading, string file)
    {
        SettingsWindow.LookStateSource = new FakeState(reading);
        var card = NewWindow().DesktopLookCard()!;
        var window = new Window
        {
            Content = new Border { Child = card, Width = 640, Margin = new Thickness(12) },
            Background = new SolidColorBrush(Color.Parse("#2B2B2E")),
            SizeToContent = SizeToContent.WidthAndHeight
        };
        window.Show();
        try
        {
            ScreenshotHelper.Flush();
            ScreenshotHelper.CaptureAlreadyShown(window, file);
        }
        finally
        {
            window.Close();
        }
    }

    // The tone's fill has to reach the screen: Note() draws at 0.75, which blends
    // a fill into the card, so the darkest text pixel in the state line's row is
    // read back from the real Skia render and compared with the fill.
    [AvaloniaTheory]
    [InlineData("WaitingForSession")]
    [InlineData("NotSupported")]
    [InlineData("LayerDropped")]
    public void TheStateLineIsDrawnInItsFullFill(string statusName)
    {
        var status = Enum.Parse<DesktopLookStatus>(statusName);
        SettingsWindow.LookStateSource = new FakeState(Reading(status, "why"));
        var window0 = NewWindow();
        var card = window0.DesktopLookCard()!;
        var window = new Window
        {
            Content = new Border { Child = card, Width = 640, Margin = new Thickness(12) },
            Background = new SolidColorBrush(Color.Parse("#2B2B2E")),
            SizeToContent = SizeToContent.WidthAndHeight
        };
        window.Show();
        try
        {
            ScreenshotHelper.Flush();
            var line = card.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == "LookState-" + Folder);
            var fill = ((SolidColorBrush)line.Foreground!).Color;
            var origin = line.TranslatePoint(new Point(0, 0), window)!.Value;
            var size = new PixelSize((int)Math.Ceiling(window.Bounds.Width), (int)Math.Ceiling(window.Bounds.Height));
            using var target = new Avalonia.Media.Imaging.RenderTargetBitmap(size);
            ScreenshotHelper.Render(window, target);
            using var stream = new MemoryStream();
            target.Save(stream);
            stream.Position = 0;
            using var bitmap = SkiaSharp.SKBitmap.Decode(stream);

            int x0 = (int)origin.X, y0 = (int)origin.Y, w = (int)line.Bounds.Width, h = (int)line.Bounds.Height;
            var back = bitmap.GetPixel(x0, y0);
            SkiaSharp.SKColor best = back;
            var bestDistance = 0;
            for (var y = y0; y < y0 + h && y < bitmap.Height; y++)
            {
                for (var x = x0; x < x0 + w && x < bitmap.Width; x++)
                {
                    var p = bitmap.GetPixel(x, y);
                    var d = Math.Abs(p.Red - back.Red) + Math.Abs(p.Green - back.Green) + Math.Abs(p.Blue - back.Blue);
                    if (d > bestDistance) { bestDistance = d; best = p; }
                }
            }

            Assert.True(bestDistance > 60, "no text pixel was found in the state line's row");
            Assert.InRange(best.Red, fill.R - 12, fill.R + 12);
            Assert.InRange(best.Green, fill.G - 12, fill.G + 12);
            Assert.InRange(best.Blue, fill.B - 12, fill.B + 12);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TheLookAppliedToAProfile() =>
        Capture(Reading(DesktopLookStatus.Applied), "claude-desktop-look-applied.png");

    [AvaloniaFact]
    public void TheLookWaitingForASession() =>
        Capture(Reading(DesktopLookStatus.WaitingForSession, "no state file yet"), "claude-desktop-look-waiting.png");

    [AvaloniaFact]
    public void TheLookRecheckingAfterAnAppUpdate() =>
        Capture(Reading(DesktopLookStatus.Rechecking, "the app was updated to 20.3200.0"), "claude-desktop-look-rechecking.png");

    [AvaloniaFact]
    public void TheLookNotSupportedOnThisVersion() =>
        Capture(Reading(DesktopLookStatus.NotSupported, problems: ["palette: refused"]), "claude-desktop-look-not-supported.png");

    [AvaloniaFact]
    public void TheLookOnAnAppNotYetSeenWorking() =>
        Capture(Reading(DesktopLookStatus.AppPredatesMods, "the reader's reason"), "claude-desktop-look-app-not-seen-yet.png");

    [AvaloniaFact]
    public void TheLookWhoseFileCouldNotBeRead() =>
        Capture(Reading(DesktopLookStatus.LookFileUnusable, "the look file is not readable JSON"), "claude-desktop-look-file-unusable.png");

    [AvaloniaFact]
    public void TheLookWithALayerDropped() =>
        Capture(Reading(DesktopLookStatus.LayerDropped, dropped: ["badge"], problems: ["badge: refused"]), "claude-desktop-look-layer-dropped.png");

    // CB-598: colours switched off, and the app refused the reset that clears
    // them, read by the real reader from a mod-shaped state file.
    [AvaloniaFact]
    public void TheLookWhosePaletteResetWasRefused()
    {
        DesktopLookLayerStore.Set(Folder, new DesktopLookLayers(Palette: false, Badge: true, Backdrop: false, Style: false, Sound: false));
        var json = "{\"version\":1,\"profile\":\"" + Folder + "\",\"appVersion\":\"20.3155.1\",\"drawn\":true,"
            + "\"layers\":{\"palette\":\"set\",\"badge\":\"drawn\",\"backdrop\":\"off\",\"style\":\"off\",\"sound\":\"off\"},"
            + "\"problems\":[\"palette reset refused: Error: the theme was not accepted\"]}";
        Capture(DesktopLookState.Interpret(Folder, json, null, "20.3155.1", null), "claude-desktop-look-palette-reset-refused.png");
    }

    [AvaloniaFact]
    public void TheLookWithEveryLayerSwitchedOff()
    {
        DesktopLookLayerStore.Set(Folder, new DesktopLookLayers(Palette: false, Badge: false, Backdrop: false, Style: false, Sound: false));
        Capture(Reading(DesktopLookStatus.Applied), "claude-desktop-look-layers-off.png");
    }

    // The preview's badge reads a logo file through Skia: a file that is not a
    // picture must fall back to the initials rather than throw. Headless
    // Avalonia's null renderer does not decode, so only this project can say.
    [AvaloniaFact]
    public void ABadgeWhoseLogoIsNotAPictureFallsBackToTheInitials()
    {
        var file = Path.Combine(Path.GetTempPath(), "cb598-notapng-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllText(file, "not a picture");
        try
        {
            var frame = DesktopLookPreview.Compose(
                DesktopLookPreview.Parse(DesktopLookFiles.LookJson(new DesktopLookEntry(
                    "Claude-Acme", "/tmp/x", new AccountLook("Acme", "blue", Color.Parse("#3B82F6"), "AB", null, null, false), file)))!,
                dark: false);

            var canvas = (Canvas)SettingsWindow.PreviewOf(frame, "p");
            var badge = canvas.Children.Single(c => c.Name == "LookBadge");

            Assert.Empty(badge.GetLogicalDescendants().OfType<Image>());
            Assert.Equal("AB", badge.GetLogicalDescendants().OfType<TextBlock>().First().Text);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
