using System.Reflection;
using Avalonia.Controls;
using Avalonia.LogicalTree;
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

            // Sized to its content, not a fixed height: the rows are taller on
            // win-x64 (the Fluent controls' own templates), and a fixed 200px
            // cut the capture off after two rows there, hiding the "Always"
            // row the macOS capture showed (CB-592-qa on #647).
            var window = new Window { Content = rows, SizeToContent = SizeToContent.WidthAndHeight };
            window.Show();
            ScreenshotHelper.Flush();

            var modes = new[] { "Fallback", "Always", "Off" };
            var chosen = rows.GetLogicalDescendants().OfType<ComboBox>()
                .Where(c => c.Items.Count == modes.Length && c.Items.Cast<object>().Select(i => i as string).SequenceEqual(modes))
                .Select(c => c.SelectedItem as string).ToList();
            Assert.Equal(new[] { "Fallback", "Off", "Always" }, chosen);

            ScreenshotHelper.CaptureAlreadyShown(window, "settings-desktop-overlay-choice.png");

            Assert.True(
                window.Bounds.Height >= rows.Bounds.Height,
                $"the window is {window.Bounds.Height:0}px for {rows.Bounds.Height:0}px of rows");
            Assert.True(rows.Children.All(r => r.Bounds.Bottom <= window.Bounds.Height), "a row falls outside the capture");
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
