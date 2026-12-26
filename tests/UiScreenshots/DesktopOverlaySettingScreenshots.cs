using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-599: the profile rows with the overlay column, through real Skia. One
// profile on the default (fallback), one migrated from a tint switch that was
// off, one set to always.
[Collection("Settings")]
public class DesktopOverlaySettingScreenshots
{
    private static ProfileView Profile(string folder) =>
        new(folder, "/tmp/cb599-shot/" + folder, false, false, 0, ProfileActivity.None, null, "system");

    [AvaloniaFact]
    public void TheProfileRowsWithTheOverlayChoice()
    {
        OrbweaverSettings.Update("Claude-Work", p => { p.Name = "Work"; p.Overlay = DesktopOverlayMode.Fallback; });
        OrbweaverSettings.Update("Claude-Home", p => { p.Name = "Home"; p.Overlay = DesktopOverlayMode.Off; });
        OrbweaverSettings.Update("Claude-Demo", p => { p.Name = "Demo"; p.Overlay = DesktopOverlayMode.Always; });
        try
        {
            var ctor = typeof(SettingsWindow).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!;
            var settings = (SettingsWindow)ctor.Invoke(null);

            var rows = new StackPanel { Width = 620 };
            rows.Children.Add(SettingsWindow.ColumnLabels());
            rows.Children.Add(settings.Row(Profile("Claude-Work")));
            rows.Children.Add(settings.Row(Profile("Claude-Home")));
            rows.Children.Add(settings.Row(Profile("Claude-Demo")));

            var window = new Window { Width = 640, Height = 200, Content = rows };
            ScreenshotHelper.Capture(window, "settings-desktop-overlay-choice.png");
            window.Close();
        }
        finally
        {
            OrbweaverSettings.RemoveProfile("Claude-Work");
            OrbweaverSettings.RemoveProfile("Claude-Home");
            OrbweaverSettings.RemoveProfile("Claude-Demo");
        }
    }
}
