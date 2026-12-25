using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Xunit;

namespace Orbweaver.Tests;

// CB-592: the Claude Desktop tray section with one profile linked to a usage
// account and one linked to none, drawn through real Skia. The tray menu itself
// is a NativeMenu, which no headless platform draws, so each row is the real
// menu item ClaudeDesktopSection builds (its swatch bitmap and its label) laid
// out the way the menu lays it out. Below it, the Settings row that makes the
// link, with its account picker.
[Collection("Settings")]
public class AccountLookScreenshots : IDisposable
{
    private readonly Func<IReadOnlyList<AccountOrbIdentity>> _accounts = SettingsWindow.UsageAccounts;
    private readonly Action<string, bool> _repaint = ClaudeDesktopManager.RepaintProfile;
    private readonly AccountOrbIdentity _work =
        new("/tmp/cb592-shot-work", AccountOrbs.PositionKey("/tmp/cb592-shot-work"), AccountUsageSource.ClaudeCode, "acme-work");

    public AccountLookScreenshots()
    {
        ClaudeDesktopManager.RepaintProfile = (_, _) => { };
        SettingsWindow.UsageAccounts = () => new[] { _work };
        AccountOrbCustomization.Reset(_work.PositionKey);
    }

    public void Dispose()
    {
        AccountOrbCustomization.Reset(_work.PositionKey);
        SettingsWindow.UsageAccounts = _accounts;
        ClaudeDesktopManager.RepaintProfile = _repaint;
    }

    private static ProfileView Profile(string folder, bool running) =>
        new(DisplayName: AccountLooks.ForProfile(folder, isDefault: false).Name,
            Directory: "/tmp/" + folder, IsDefault: false, IsRunning: running,
            Pid: running ? 1 : 0, Activity: ProfileActivity.None, Message: null, ThemeMode: "system");

    [AvaloniaFact]
    public void TheTraySectionWithALinkedAndAnUnlinkedProfile()
    {
        const string linked = "Claude-cb592-shot-linked";
        const string plain = "Claude-cb592-shot-plain";
        OrbweaverSettings.SetProfileAccount(linked, _work.PositionKey);
        OrbweaverSettings.SetProfileAccount(plain, null);
        AccountOrbCustomization.SetName(_work.PositionKey, "Acme Corp (work)");
        AccountOrbCustomization.SetColour(_work.PositionKey, "purple");

        var menu = new StackPanel { Spacing = 2, Margin = new Thickness(6) };
        foreach (var profile in new[] { Profile(linked, running: true), Profile(plain, running: false) })
        {
            var item = ClaudeDesktopSection.BuildProfileItem(profile);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(6, 4) };
            row.Children.Add(new Image { Source = AtNinetySixDpi(item.Icon!), Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = item.Header, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
            menu.Children.Add(row);
        }

        var settingsRow = NewWindow().Row(Profile(linked, running: true));
        var root = new StackPanel { Spacing = 10, Width = 520 };
        root.Children.Add(menu);
        root.Children.Add(settingsRow);

        var window = new Window
        {
            Content = root,
            Background = new SolidColorBrush(Color.Parse("#2B2B2E")),
            SizeToContent = SizeToContent.WidthAndHeight
        };
        window.Show();
        try
        {
            ScreenshotHelper.Flush();
            ScreenshotHelper.CaptureAlreadyShown(window, "claude-desktop-tray-account-look.png");
        }
        finally
        {
            window.Close();
        }
    }

    // ---- the usage orb's rim (CB-592) ----------------------------------------

    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly AccountUsage Usage =
        new(null, "acme", true, "team", new UsageWindow(40, Now.AddHours(3)), new UsageWindow(70, Now.AddDays(3)), null, Now);

    private static byte[] Png(AccountOrbWindow orb)
    {
        orb.Show();
        ScreenshotHelper.Flush();
        using var bitmap = new RenderTargetBitmap(new PixelSize(
            Math.Max(1, (int)Math.Ceiling(orb.Bounds.Width)), Math.Max(1, (int)Math.Ceiling(orb.Bounds.Height))));
        ScreenshotHelper.Render(orb, bitmap);
        using var stream = new MemoryStream();
        bitmap.Save(stream);
        return stream.ToArray();
    }

    // An account with no colour draws exactly as before: an orb given a colour
    // and then none renders to the same bytes as one never given a colour.
    [AvaloniaFact]
    public void AnOrbWithNoColourDrawsTheSamePixelsAsBefore()
    {
        var never = new AccountOrbWindow("never");
        var cleared = new AccountOrbWindow("cleared");
        try
        {
            never.UpdateFrom(Usage, new AccountOrbLook("AC", "acme", null), Now);
            cleared.UpdateFrom(Usage, new AccountOrbLook("AC", "acme", null, "#D75F5F"), Now);
            var coloured = Png(cleared);
            cleared.UpdateFrom(Usage, new AccountOrbLook("AC", "acme", null), Now);

            Assert.Equal(Png(never), Png(cleared));
            Assert.NotEqual(coloured, Png(never)); // the control: a rim colour does change pixels
        }
        finally
        {
            never.Close();
            cleared.Close();
        }
    }

    [AvaloniaFact]
    public void AnOrbWearingItsAccountsColourOnTheRim()
    {
        var orb = new AccountOrbWindow("rim");
        try
        {
            orb.UpdateFrom(Usage, new AccountOrbLook("AC", "Acme Corp (work)", null, "#875FD7"), Now);
            orb.Show();
            ScreenshotHelper.Flush();
            ScreenshotHelper.CaptureAlreadyShown(orb, "account-orb-rim-colour.png");

            // The rim's top, (36, 22) in dips: purple, not the plain white rim.
            using var bitmap = SkiaSharp.SKBitmap.Decode(Png(orb));
            var scale = bitmap.Width / orb.Bounds.Width;
            var px = bitmap.GetPixel((int)(36 * scale), (int)Math.Round(22.6 * scale));
            Assert.True(px.Blue > px.Green + 40 && px.Red > px.Green, $"rim pixel {px}");
        }
        finally
        {
            orb.Close();
        }
    }

    // The swatch is a 192-dpi bitmap (the menu's retina size on macOS), and the
    // headless renderer reads its pixels 1:1, showing only a quarter of the dot:
    // the same disagreement ClaudeDesktopSection.Swatch's comment describes on
    // Windows. Its own pixels, re-labelled 96 dpi, show the whole dot.
    private static Bitmap AtNinetySixDpi(Bitmap swatch)
    {
        var copy = new WriteableBitmap(swatch.PixelSize, new Vector(96, 96), swatch.Format ?? PixelFormat.Bgra8888, swatch.AlphaFormat ?? AlphaFormat.Premul);
        using (var buffer = copy.Lock())
            swatch.CopyPixels(new PixelRect(swatch.PixelSize), buffer.Address, buffer.RowBytes * buffer.Size.Height, buffer.RowBytes);
        return copy;
    }

    private static SettingsWindow NewWindow() =>
        (SettingsWindow)typeof(SettingsWindow)
            .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!
            .Invoke(null);
}
