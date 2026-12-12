using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-535: the open Group > Colour > Outline submenu, captured through real Skia.
// The submenu is built and opened by hand on a MenuItem inside a ContextMenu,
// since a headless run has no real right-click to open the orb's own menu with.
[Collection("Settings")]
public class GroupColourMenuScreenshots : IDisposable
{
    private string? _groupId;

    public void Dispose()
    {
        if (_groupId is not null) OrbweaverSettings.DeleteOrbGroup(_groupId);
    }

    [AvaloniaFact]
    public void TheColourOutlineSubmenuWithATickedSwatch()
    {
        var group = OrbweaverSettings.CreateOrbGroup("circle");
        _groupId = group.Id;
        OrbweaverSettings.SetOrbGroupStyle(group.Id, new GroupStyle(GroupColourMenu.Swatches[3].Hex, null, null, null));
        var orb = new OrbWindow(Guid.NewGuid().ToString()) { PositionKey = "colour-shot-" + Guid.NewGuid() };
        OrbweaverSettings.MoveOrbToGroup(orb.PositionKey, group.Id);
        orb.Show();
        orb.Width = 360;
        orb.Height = 560;
        ScreenshotHelper.Flush();

        orb.RebuildGroupSubmenu();
        var colour = orb.GroupMenuItem.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Colour"));
        var outline = colour.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Outline"));
        orb.GroupMenuItem.Items.Remove(colour);

        // Detach the outline submenu from its parents and show it as its own menu:
        // Avalonia's headless platform will not open nested popups on its own.
        colour.Items.Remove(outline);
        var swatches = outline.Items.Cast<object>().ToList();
        outline.Items.Clear();
        var menu = new ContextMenu { MinWidth = 160 };
        foreach (var item in swatches) menu.Items.Add(item);
        var root = orb.FindControl<Grid>("Root")!;
        menu.Open(root);
        ScreenshotHelper.Flush();

        try
        {
            ScreenshotHelper.CaptureControl(menu, "group-colour-outline-submenu.png");
        }
        finally
        {
            menu.Close();
        }
    }
}
